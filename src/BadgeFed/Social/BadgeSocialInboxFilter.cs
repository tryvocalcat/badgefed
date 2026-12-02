using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using BadgeFed.Services;

namespace BadgeFed.Social;

public sealed class BadgeSocialInboxFilter(
    SocialIdentity identity, SocialStore store, SocialTransport transport, LocalScopedDb badges,
    ILogger<BadgeSocialInboxFilter> logger) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        if (identity.Enabled && HttpMethods.IsPost(context.HttpContext.Request.Method))
            await Inspect(context);
        if (context.Result == null) await next();
    }

    private async Task Inspect(ResourceExecutingContext context)
    {
        var request = context.HttpContext.Request;
        request.EnableBuffering();
        try
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int count;
            while ((count = await request.Body.ReadAsync(chunk, context.HttpContext.RequestAborted)) > 0)
            {
                if (buffer.Length + count > 256 * 1024)
                {
                    context.Result = new ObjectResult(new { error = "Activity exceeds 256 KiB." }) { StatusCode = 413 };
                    return;
                }
                buffer.Write(chunk, 0, count);
            }
            request.Body.Position = 0;
            using var document = JsonDocument.Parse(buffer.ToArray());
            var activity = document.RootElement;
            if (activity.ValueKind != JsonValueKind.Object)
                throw new SocialValidationException("Activity must be an object.");
            var type = String(activity, "type");
            if (!activity.TryGetProperty("object", out var obj))
            {
                return;
            }
            var objectId = Id(obj);
            var isReply = type is "Create" or "Update" && obj.ValueKind == JsonValueKind.Object
                && String(obj, "inReplyTo") != null;
            var isLike = type == "Like" || (type == "Undo" && String(obj, "type") == "Like");
            var isDelete = type == "Delete" && objectId != null && store.Reply(objectId) != null;
            if (!isReply && !isLike && !isDelete)
            {
                return;
            }
            var actor = String(activity, "actor") ?? throw new SocialValidationException("Activity actor is required.");
            var activityId = String(activity, "id") ?? throw new SocialValidationException("Activity ID is required.");
            if (SocialTransport.RemoteUri(activityId).Host != SocialTransport.RemoteUri(actor).Host)
                throw new SocialValidationException("Activity ID must belong to its actor's server.");
            if (!await transport.Verify(request, buffer.ToArray(), actor, context.HttpContext.RequestAborted))
            {
                logger.LogWarning("Rejected social activity signature for {Actor}", actor);
                context.Result = new UnauthorizedObjectResult(new { error = "Invalid activity signature." });
                return;
            }
            using var db = store.Open();
            using var transaction = db.BeginTransaction();
            using var receipt = SocialStore.Command(db, transaction,
                "INSERT OR IGNORE INTO SocialReceipts VALUES(@d,@id)", ("@d", request.Host.Host), ("@id", activityId));
            if (receipt.ExecuteNonQuery() == 0)
            {
                context.Result = new AcceptedResult();
                return;
            }

            var domain = request.Host.Host;
            if (isReply)
            {
                var parent = String(obj, "inReplyTo")!;
                BadgeSocialService.PublicBadge(badges, parent);
                if (String(obj, "attributedTo") != actor || objectId == null
                    || SocialTransport.RemoteUri(objectId).Host != SocialTransport.RemoteUri(actor).Host
                    || !(Contains(obj, "to", BadgeSocialService.Public) || Contains(obj, "cc", BadgeSocialService.Public)))
                    throw new SocialValidationException("Reply ownership or public audience is invalid.");
                if (store.Reply(objectId) is { } existing
                    && (existing.Actor != actor || existing.Parent != parent || existing.Deleted))
                    throw new SocialValidationException("Cannot replace this reply.");
                var text = WebUtility.HtmlDecode(Regex.Replace(String(obj, "content") ?? "",
                    "<[^>]*>", "", RegexOptions.None, TimeSpan.FromMilliseconds(100)));
                if (text.Length > 20_000) throw new SocialValidationException("Reply text is too long.");
                var images = new List<SocialImage>();
                if (obj.TryGetProperty("attachment", out var attachments) && attachments.ValueKind == JsonValueKind.Array)
                {
                    foreach (var attachment in attachments.EnumerateArray().Take(4))
                    {
                        var url = String(attachment, "url");
                        if (url != null && Uri.TryCreate(url, UriKind.Absolute, out var imageUri) && imageUri.Scheme == "https"
                            && String(attachment, "mediaType") is "image/jpeg" or "image/png" or "image/webp")
                            images.Add(new("", imageUri.AbsoluteUri, String(attachment, "name") ?? "View image on its original server"));
                    }
                }
                var reply = new SocialReply(objectId, domain, 0, parent, actor, actor, text,
                    DateTime.TryParse(String(obj, "published"), out var date) ? date.ToUniversalTime() : DateTime.UtcNow, images);
                using var cmd = SocialStore.Command(db, transaction, """
                    INSERT INTO SocialReplies(Id,Domain,OwnerId,Parent,Actor,Json) VALUES(@id,@d,0,@p,@a,@j)
                    ON CONFLICT(Id) DO UPDATE SET Json=excluded.Json WHERE SocialReplies.Deleted=0
                    """, ("@id", objectId), ("@d", domain), ("@p", parent), ("@a", actor), ("@j", JsonSerializer.Serialize(reply)));
                cmd.ExecuteNonQuery();
            }
            else if (isLike)
            {
                var parent = type == "Like" ? objectId : obj.TryGetProperty("object", out var target) ? Id(target) : null;
                if (parent == null || objectId == null)
                    throw new SocialValidationException("Like and Undo require an object ID.");
                BadgeSocialService.ResolveLikeTarget(store, badges, domain, parent, localOnly: true);
                if (type == "Undo" && String(obj, "actor") != actor)
                    throw new SocialValidationException("Cannot undo another actor's Like.");
                using var cmd = SocialStore.Command(db, transaction,
                    type == "Like" ? "INSERT OR IGNORE INTO SocialLikes VALUES(@d,@a,@p,@id)"
                        : "DELETE FROM SocialLikes WHERE Domain=@d AND Actor=@a AND Parent=@p AND ActivityId=@id",
                    ("@d", domain), ("@a", actor), ("@p", parent!),
                    ("@id", type == "Like" ? activityId : Id(obj)!));
                cmd.ExecuteNonQuery();
            }
            else
            {
                using var cmd = SocialStore.Command(db, transaction,
                    "UPDATE SocialReplies SET Deleted=1 WHERE Id=@id AND Actor=@a AND OwnerId=0 AND Domain=@d",
                    ("@id", objectId!), ("@a", actor), ("@d", domain));
                cmd.ExecuteNonQuery();
            }
            transaction.Commit();
            context.Result = new AcceptedResult();
        }
        catch (Exception ex) when (ex is SocialValidationException or JsonException or FormatException
            or CryptographicException or HttpRequestException or KeyNotFoundException or RegexMatchTimeoutException
            or ArgumentException)
        {
            logger.LogWarning(ex, "Rejected social inbox activity");
            context.Result = new BadRequestObjectResult(new { error = "Invalid or unverifiable social activity." });
        }
        catch (OperationCanceledException ex) when (!context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Social signature verification timed out");
            context.Result = new ObjectResult(new { error = "Actor verification timed out; retry later." }) { StatusCode = 503 };
        }
    }

    private static string? String(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item)
            && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private static string? Id(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : String(value, "id");
    private static bool Contains(JsonElement obj, string name, string value) =>
        obj.TryGetProperty(name, out var array) && (array.ValueKind == JsonValueKind.String
            ? array.GetString() == value : array.ValueKind == JsonValueKind.Array && array.EnumerateArray().Any(i => Id(i) == value));
}
