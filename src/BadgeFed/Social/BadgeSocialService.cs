using System.Data.SQLite;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BadgeFed.Wallet.Models;
using BadgeFed.Models;
using BadgeFed.Services;

namespace BadgeFed.Social;

public sealed class BadgeSocialService(SocialStore store, JobSignal signal)
{
    public const string Public = "https://www.w3.org/ns/activitystreams#Public";

    public static BadgeRecord PublicBadge(LocalDbService db, string note)
    {
        using var connection = db.GetConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT NoteId FROM BadgeRecord WHERE NoteId=@note AND IsExternal=0
            AND Visibility='Public' AND RevokedAt IS NULL AND AcceptedOn IS NOT NULL
            AND COALESCE(FingerPrint,'')<>'' LIMIT 1
            """;
        cmd.Parameters.AddWithValue("@note", note);
        if (cmd.ExecuteScalar() is not string canonical)
            throw new SocialValidationException("Only a published public badge on this server can be discussed.");
        return db.GetGrantByNoteId(canonical)
            ?? throw new SocialValidationException("Badge no longer exists.");
    }

    public SocialReply Reply(LocalDbService db, WalletUser user, string origin, string parent,
        string text, IReadOnlyList<string> imageIds, string requestId)
    {
        text = text.Trim();
        if (text.Length == 0 || text.EnumerateRunes().Count() > 5000)
            throw new SocialValidationException("Reply text must contain 1-5000 characters.");
        if (imageIds.Count > 4 || imageIds.Distinct().Count() != imageIds.Count)
            throw new SocialValidationException("Attach at most four different images.");
        if (!Guid.TryParse(requestId, out _))
            throw new SocialValidationException("A valid reply request ID is required.");
        var badge = PublicBadge(db, parent);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { parent, text, imageIds }))));

        using var connection = store.Open();
        using var transaction = connection.BeginTransaction();
        using (var prior = SocialStore.Command(connection, transaction,
            "SELECT Fingerprint,ReplyId FROM SocialRequests WHERE Domain=@d AND OwnerId=@o AND RequestId=@r",
            ("@d", user.Domain), ("@o", user.Id), ("@r", requestId)))
        {
            using var reader = prior.ExecuteReader();
            if (reader.Read())
            {
                if (reader.GetString(0) != fingerprint)
                    throw new SocialValidationException("This request ID was already used for a different reply.");
                var existingId = reader.GetString(1);
                reader.Close();
                transaction.Commit();
                var existing = store.Reply(existingId) ?? throw new InvalidOperationException("Reply request has no reply.");
                if (existing.Deleted)
                    throw new SocialValidationException("This reply was already deleted. Start a new draft to publish again.");
                return existing;
            }
        }

        var images = new List<SocialImage>();
        foreach (var id in imageIds)
        {
            using var cmd = SocialStore.Command(connection, transaction,
                "SELECT Description FROM SocialImages WHERE Id=@id AND OwnerId=@o AND Domain=@d AND AttachedTo IS NULL",
                ("@id", id), ("@o", user.Id), ("@d", user.Domain));
            if (cmd.ExecuteScalar() is not string description)
                throw new SocialValidationException("An image is unavailable or belongs to another account.");
            images.Add(new(id, $"{origin}/social/media/{id}", description));
        }
        var actor = SocialIdentity.Actor(user, origin);
        var reply = new SocialReply($"{origin}/social/notes/{Guid.NewGuid():N}", user.Domain, user.Id,
            parent, actor, user.DisplayName ?? user.Slug, text, DateTime.UtcNow, images);
        using (var cmd = SocialStore.Command(connection, transaction,
            "INSERT INTO SocialReplies(Id,Domain,OwnerId,Parent,Actor,Json) VALUES(@id,@d,@o,@p,@a,@j)",
            ("@id", reply.Id), ("@d", user.Domain), ("@o", user.Id), ("@p", parent),
            ("@a", actor), ("@j", JsonSerializer.Serialize(reply))))
            cmd.ExecuteNonQuery();
        foreach (var image in images)
        {
            using var cmd = SocialStore.Command(connection, transaction,
                "UPDATE SocialImages SET AttachedTo=@r WHERE Id=@id", ("@r", reply.Id), ("@id", image.Id));
            cmd.ExecuteNonQuery();
        }
        using (var cmd = SocialStore.Command(connection, transaction,
            "INSERT INTO SocialRequests VALUES(@d,@o,@r,@f,@id)", ("@d", user.Domain),
            ("@o", user.Id), ("@r", requestId), ("@f", fingerprint), ("@id", reply.Id)))
            cmd.ExecuteNonQuery();

        var activity = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["@context"] = "https://www.w3.org/ns/activitystreams", ["id"] = reply.Id + "/activity",
            ["type"] = "Create", ["actor"] = actor, ["to"] = new[] { Public },
            ["cc"] = new[] { badge.IssuedBy }, ["object"] = Note(reply, badge.IssuedBy)
        });
        AddDeliveries(connection, transaction, user, db, badge, activity, actor, reply.Id);
        transaction.Commit();
        signal.Signal();
        return reply;
    }

    public static SocialReply? ResolveLikeTarget(SocialStore store, LocalDbService db, string domain, string target, bool localOnly = false)
    {
        if (store.Reply(target) is not { } reply)
        {
            PublicBadge(db, target);
            return null;
        }
        if (reply.Domain != domain || reply.Deleted || (localOnly && reply.OwnerId == 0))
            throw new SocialValidationException("This reply is not available for reactions.");
        PublicBadge(db, reply.Parent);
        return reply;
    }

    public bool Like(LocalDbService db, WalletUser user, string origin, string parent, bool liked)
    {
        var target = ResolveLikeTarget(store, db, user.Domain, parent);
        var remoteAuthor = target is { OwnerId: 0 } ? target.Actor : null;
        if (remoteAuthor != null) SocialTransport.RemoteUri(remoteAuthor);
        var actor = SocialIdentity.Actor(user, origin);
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction();
        using var find = SocialStore.Command(connection, transaction,
            "SELECT ActivityId FROM SocialLikes WHERE Domain=@d AND Actor=@a AND Parent=@p",
            ("@d", user.Domain), ("@a", actor), ("@p", parent));
        var previous = find.ExecuteScalar() as string;
        if ((previous != null) == liked) return liked;
        var activityId = $"{origin}/social/activities/{Guid.NewGuid():N}";
        using var cmd = SocialStore.Command(connection, transaction,
            liked ? "INSERT INTO SocialLikes VALUES(@d,@a,@p,@id)"
                : "DELETE FROM SocialLikes WHERE Domain=@d AND Actor=@a AND Parent=@p",
            ("@d", user.Domain), ("@a", actor), ("@p", parent), ("@id", activityId));
        cmd.ExecuteNonQuery();
        if (remoteAuthor != null)
        {
            var like = new { id = liked ? activityId : previous, type = "Like", actor, @object = parent, to = new[] { remoteAuthor } };
            var activity = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["@context"] = "https://www.w3.org/ns/activitystreams", ["id"] = activityId,
                ["type"] = liked ? "Like" : "Undo", ["actor"] = actor,
                ["object"] = liked ? parent : like, ["to"] = like.to
            });
            AddDelivery(connection, transaction, user, actor, remoteAuthor, activity, parent);
        }
        transaction.Commit();
        if (remoteAuthor != null) signal.Signal();
        return liked;
    }

    public void Delete(WalletUser user, string id)
    {
        var reply = store.Reply(id) ?? throw new SocialValidationException("Reply not found.");
        if (reply.OwnerId != user.Id || reply.Domain != user.Domain)
            throw new SocialValidationException("You do not own this reply.");
        if (reply.Deleted) return;
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction();
        using var cmd = SocialStore.Command(connection, transaction,
            "UPDATE SocialReplies SET Deleted=1,Json=@json WHERE Id=@id", ("@id", id),
            ("@json", JsonSerializer.Serialize(reply with { Text = "", Name = "", Images = [] })));
        cmd.ExecuteNonQuery();
        using (var scrub = SocialStore.Command(connection, transaction, """
            UPDATE SocialOutbox SET Payload='{}' WHERE ReplyId=@id AND Domain=@d
                AND Delivered=1 AND json_extract(Payload, '$.type')='Create'
            """, ("@id", id), ("@d", user.Domain)))
            scrub.ExecuteNonQuery();
        var activity = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["@context"] = "https://www.w3.org/ns/activitystreams", ["id"] = id + "/delete",
            ["type"] = "Delete", ["actor"] = reply.Actor, ["object"] = id, ["to"] = new[] { Public }
        });
        var targets = new List<string>();
        using (var prior = SocialStore.Command(connection, transaction,
            "SELECT DISTINCT Target FROM SocialOutbox WHERE ReplyId=@r AND Domain=@d",
            ("@r", reply.Id), ("@d", user.Domain)))
        {
            using var reader = prior.ExecuteReader();
            while (reader.Read()) targets.Add(reader.GetString(0));
        }
        foreach (var target in targets)
            AddDelivery(connection, transaction, user, reply.Actor, target, activity, reply.Id);
        transaction.Commit();
        signal.Signal();
    }

    public void PrepareAccountDeletion(WalletUser user)
    {
        var ids = new List<string>();
        using (var db = store.Open())
        using (var command = SocialStore.Command(db, null,
            "SELECT Id FROM SocialReplies WHERE Domain=@d AND OwnerId=@o AND Deleted=0",
            ("@d", user.Domain), ("@o", user.Id)))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) ids.Add(reader.GetString(0));
        foreach (var id in ids) Delete(user, id);
        using var connection = store.Open();
        SocialStore.AssertAccountDeletionReady(connection, null, user.Id);
    }

    private static void AddDeliveries(SQLiteConnection connection, SQLiteTransaction transaction,
        WalletUser user, LocalDbService db, BadgeRecord badge, string activity, string actor, string replyId)
    {
        var issuer = db.GetActorByUri(badge.IssuedBy)
            ?? throw new SocialValidationException("Badge issuer is unavailable.");
        // Forward the local badge conversation to the same remote audience that received the badge.
        foreach (var target in db.GetFollowersByActorId(issuer.Id).Select(f => f.FollowerUri).Distinct())
        {
            if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.Scheme != "https"
                || uri.Host.Equals(user.Domain, StringComparison.OrdinalIgnoreCase)) continue;
            AddDelivery(connection, transaction, user, actor, target, activity, replyId);
        }
    }

    private static void AddDelivery(SQLiteConnection connection, SQLiteTransaction transaction, WalletUser user,
        string actor, string target, string activity, string replyId)
    {
        using var cmd = SocialStore.Command(connection, transaction,
            "INSERT INTO SocialOutbox(Id,OwnerId,Domain,Actor,Target,Payload,ReplyId) VALUES(@id,@o,@d,@a,@t,@p,@r)",
            ("@id", Guid.NewGuid().ToString("N")), ("@o", user.Id), ("@d", user.Domain),
            ("@a", actor), ("@t", target), ("@p", activity), ("@r", replyId));
        cmd.ExecuteNonQuery();
    }

    public static object Note(SocialReply reply, string issuer) => new Dictionary<string, object>
    {
        ["@context"] = "https://www.w3.org/ns/activitystreams", ["id"] = reply.Id, ["url"] = reply.Id,
        ["type"] = "Note", ["attributedTo"] = reply.Actor, ["inReplyTo"] = reply.Parent,
        ["published"] = reply.Published, ["to"] = new[] { Public }, ["cc"] = new[] { issuer },
        ["content"] = $"<p>{WebUtility.HtmlEncode(reply.Text).Replace("\n", "<br />")}</p>",
        ["attachment"] = reply.Images.Select(i => new
        {
            type = "Image", mediaType = "image/jpeg", url = i.Url, name = i.Description
        }).ToArray()
    };

    public static object Status(SocialReply reply) => new
    {
        id = reply.Id, uri = reply.Id, url = reply.Id, created_at = reply.Published,
        content = $"<p>{WebUtility.HtmlEncode(reply.Text).Replace("\n", "<br />")}</p>",
        account = new { display_name = reply.Name, acct = reply.Actor, avatar = (string?)null },
        media_attachments = reply.Images.Select(i => new
        {
            id = i.Id, type = "image", preview_url = i.Url, url = i.Url, description = i.Description
        })
    };
}
