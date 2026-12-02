using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using BadgeFed.Wallet.Services;
using BadgeFed.Services;
using System.Text.Json;
using Microsoft.AspNetCore.RateLimiting;

namespace BadgeFed.Social;

[ApiController]
[Route("api/social")]
public sealed class BadgeSocialController(
    SocialIdentity identity, SocialStore store, BadgeSocialService social,
    SocialImageService images, LocalScopedDb badges, IAntiforgery antiforgery,
    WalletDbService wallet, ILogger<BadgeSocialController> logger, FeatureFlags features) : ControllerBase
{
    private string Origin => $"{Request.Scheme}://{Request.Host}";

    [HttpGet("status")]
    public IActionResult Status()
    {
        var user = identity.Resolve(User, Request.Host.Host);
        return Ok(new
        {
            authenticated = user != null, native = user != null, loggedIn = User.Identity?.IsAuthenticated == true,
            handle = user?.FediverseHandle,
            requestToken = antiforgery.GetAndStoreTokens(HttpContext).RequestToken
        });
    }

    [HttpPost("resolve"), ValidateAntiForgeryToken]
    [EnableRateLimiting("badge-social")]
    public IActionResult Resolve([FromBody] SocialResolve request)
    {
        var user = identity.Resolve(User, Request.Host.Host);
        if (user == null) return Unauthorized(new { error = "Native badge interactions are unavailable for this session." });
        return Guard(() =>
        {
            var parent = request.StatusUrl;
            BadgeSocialService.ResolveLikeTarget(store, badges, user.Domain, parent);
            return Ok(new { id = parent, favourited = store.Liked(user.Domain, SocialIdentity.Actor(user, Origin), parent) });
        });
    }

    [HttpPost("reply"), Authorize, ValidateAntiForgeryToken]
    [EnableRateLimiting("badge-social")]
    public IActionResult Reply([FromBody] SocialReplyRequest request)
    {
        if (!features.SocialReplies || (!features.SocialImages && request.MediaIds is { Count: > 0 })) return NotFound();
        var user = identity.Resolve(User, Request.Host.Host);
        if (user == null) return Forbid();
        return Guard(() => Ok(BadgeSocialService.Status(social.Reply(badges, user, Origin,
            request.StatusId, request.Content, request.MediaIds ?? [], request.RequestId))));
    }

    [HttpPost("favourite"), Authorize, ValidateAntiForgeryToken]
    [EnableRateLimiting("badge-social")]
    public IActionResult Like([FromBody] SocialResolve request) => SetLike(request.StatusUrl, true);

    [HttpPost("unfavourite"), Authorize, ValidateAntiForgeryToken]
    [EnableRateLimiting("badge-social")]
    public IActionResult Unlike([FromBody] SocialResolve request) => SetLike(request.StatusUrl, false);

    private IActionResult SetLike(string note, bool liked)
    {
        if (!features.SocialLikes) return NotFound();
        var user = identity.Resolve(User, Request.Host.Host);
        if (user == null) return Forbid();
        return Guard(() => Ok(new { favourited = social.Like(badges, user, Origin, note, liked) }));
    }

    [HttpDelete("reply"), Authorize, ValidateAntiForgeryToken]
    [EnableRateLimiting("badge-social")]
    public IActionResult Delete([FromQuery] string id)
    {
        var user = identity.ResolveOwner(User, Request.Host.Host);
        if (user == null) return Forbid();
        return Guard(() => { social.Delete(user, id); return Ok(new { deleted = true }); });
    }

    [HttpPost("upload"), Authorize, ValidateAntiForgeryToken]
    [EnableRateLimiting("badge-social-upload")]
    [RequestSizeLimit(11 * 1024 * 1024)]
    public async Task<IActionResult> Upload(IFormFile file, [FromForm] string description)
    {
        if (!features.SocialImages) return NotFound();
        var user = identity.Resolve(User, Request.Host.Host);
        if (user == null) return Forbid();
        try
        {
            var image = await images.Upload(user, Origin, file, description, HttpContext.RequestAborted);
            return Ok(new { id = image.Id, url = image.Url, preview_url = image.Url });
        }
        catch (SocialValidationException ex)
        {
            logger.LogWarning("Rejected social upload: {Reason}", ex.Message);
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("thread")]
    public IActionResult Thread([FromQuery] string note) => Guard(() =>
    {
        BadgeSocialService.PublicBadge(badges, note);
        return Ok(store.Replies(Request.Host.Host, note).Select(BadgeSocialService.Status));
    });

    [HttpGet("/social/notes/{id}")]
    public IActionResult Note(string id)
    {
        var reply = store.Reply($"{Origin}/social/notes/{id}");
        if (reply == null || reply.Domain != Request.Host.Host) return NotFound();
        if (reply.Deleted) return StatusCode(410, new { type = "Tombstone", id = reply.Id });
        return Guard(() =>
        {
            var badge = BadgeSocialService.PublicBadge(badges, reply.Parent);
            Response.Headers.Vary = "Accept";
            if (!Request.Headers.Accept.ToString().Contains("json", StringComparison.OrdinalIgnoreCase))
                return Redirect(NotesService.GetVerifyRecordUrl(badge) + "#reply-" + Uri.EscapeDataString(id));
            return Content(JsonSerializer.Serialize(BadgeSocialService.Note(reply, badge.IssuedBy)), "application/activity+json");
        });
    }

    [HttpGet("/social/media/{id}")]
    public IActionResult Image(string id)
    {
        try
        {
            using var db = store.Open();
            using var cmd = SocialStore.Command(db, null,
                "SELECT OwnerId,AttachedTo FROM SocialImages WHERE Id=@id AND Domain=@d",
                ("@id", id), ("@d", Request.Host.Host));
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return NotFound();
            if (reader.IsDBNull(1))
            {
                var user = identity.Resolve(User, Request.Host.Host);
                if (user?.Id != reader.GetInt64(0)) return NotFound();
                Response.Headers.CacheControl = "private, no-store";
            }
            else
            {
                var reply = store.Reply(reader.GetString(1));
                if (reply == null || reply.Deleted) return NotFound();
                BadgeSocialService.PublicBadge(badges, reply.Parent);
                Response.Headers.CacheControl = "public, max-age=60";
            }
            var path = SocialImageService.PathFor(id);
            if (!System.IO.File.Exists(path)) return NotFound();
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return PhysicalFile(path, "image/jpeg");
        }
        catch (SocialValidationException ex)
        {
            logger.LogWarning("Rejected social image access: {Reason}", ex.Message);
            return NotFound();
        }
    }

    [HttpGet("/@{slug}/outbox")]
    public IActionResult Outbox(string slug, [FromQuery] bool page = false, [FromQuery] long before = long.MaxValue)
    {
        var user = wallet.GetUserBySlug(Request.Host.Host, slug);
        if (user == null) return NotFound();
        var url = $"{Origin}/@{slug}/outbox";
        if (!page) return Content(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["@context"] = "https://www.w3.org/ns/activitystreams", ["id"] = url,
            ["type"] = "OrderedCollection", ["first"] = url + "?page=true"
        }), "application/activity+json");
        var posts = store.Outbox(user.Domain, user.Id, before);
        var items = new List<object>();
        foreach (var (_, reply) in posts)
        {
            try
            {
                var badge = BadgeSocialService.PublicBadge(badges, reply.Parent);
                items.Add(new
                {
                    id = reply.Id + "/activity", type = "Create", actor = reply.Actor,
                    to = new[] { BadgeSocialService.Public }, @object = BadgeSocialService.Note(reply, badge.IssuedBy)
                });
            }
            catch (SocialValidationException)
            {
                logger.LogDebug("Excluded reply {Reply} whose badge is no longer public", reply.Id);
            }
        }
        var result = new Dictionary<string, object>
        {
            ["@context"] = "https://www.w3.org/ns/activitystreams", ["id"] = $"{url}?page=true&before={before}",
            ["type"] = "OrderedCollectionPage", ["partOf"] = url, ["orderedItems"] = items
        };
        if (posts.Count == 20) result["next"] = $"{url}?page=true&before={posts[^1].Cursor}";
        return Content(JsonSerializer.Serialize(result), "application/activity+json");
    }

    private IActionResult Guard(Func<IActionResult> action)
    {
        try { return action(); }
        catch (SocialValidationException ex)
        {
            logger.LogWarning("Rejected badge interaction: {Reason}", ex.Message);
            return BadRequest(new { error = ex.Message });
        }
    }

    public sealed record SocialResolve(string StatusUrl);
    public sealed record SocialReplyRequest(string StatusId, string Content, List<string>? MediaIds, string RequestId);
}
