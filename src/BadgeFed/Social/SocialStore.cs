using System.Data.SQLite;
using System.Text.Json;
using ActivityPubDotNet.Core;
using BadgeFed.Wallet.Services;
using BadgeFed.Services;

namespace BadgeFed.Social;

public sealed class SocialStore
{
    private readonly string _connectionString;

    public SocialStore(WalletDbService wallet)
    {
        _connectionString = $"Data Source={wallet.DbPath};Version=3;Default Timeout=5;";
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS SocialConsent (
                Domain TEXT NOT NULL, OwnerId INTEGER NOT NULL, PRIMARY KEY(Domain, OwnerId));
            CREATE TABLE IF NOT EXISTS SocialReplies (
                Id TEXT PRIMARY KEY, Domain TEXT NOT NULL, OwnerId INTEGER NOT NULL,
                Parent TEXT NOT NULL, Actor TEXT NOT NULL, Json TEXT NOT NULL, Deleted INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS IX_SocialReplies_Parent ON SocialReplies(Domain, Parent);
            CREATE TABLE IF NOT EXISTS SocialLikes (
                Domain TEXT NOT NULL, Actor TEXT NOT NULL, Parent TEXT NOT NULL, ActivityId TEXT NOT NULL,
                PRIMARY KEY(Domain, Actor, Parent));
            CREATE TABLE IF NOT EXISTS SocialImages (
                Id TEXT PRIMARY KEY, Domain TEXT NOT NULL, OwnerId INTEGER NOT NULL,
                Description TEXT NOT NULL, Bytes INTEGER NOT NULL, Created TEXT NOT NULL,
                AttachedTo TEXT);
            CREATE TABLE IF NOT EXISTS SocialOutbox (
                Id TEXT PRIMARY KEY, OwnerId INTEGER NOT NULL, Domain TEXT NOT NULL, Actor TEXT NOT NULL,
                Target TEXT NOT NULL, Payload TEXT NOT NULL, ReplyId TEXT NOT NULL, Delivered INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS SocialRequests (
                Domain TEXT NOT NULL, OwnerId INTEGER NOT NULL, RequestId TEXT NOT NULL,
                Fingerprint TEXT NOT NULL, ReplyId TEXT NOT NULL, PRIMARY KEY(Domain, OwnerId, RequestId));
            CREATE TABLE IF NOT EXISTS SocialReceipts (Domain TEXT NOT NULL, Id TEXT NOT NULL, PRIMARY KEY(Domain, Id));
            """;
        cmd.ExecuteNonQuery();
    }

    public SQLiteConnection Open()
    {
        var db = new SQLiteConnection(_connectionString);
        db.Open();
        return db;
    }

    public static SQLiteCommand Command(SQLiteConnection db, SQLiteTransaction? transaction,
        string sql, params (string Name, object Value)[] parameters)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    public static void AssertAccountDeletionReady(SQLiteConnection db, SQLiteTransaction? transaction, long owner)
    {
        using var pending = Command(db, transaction, """
            SELECT (SELECT COUNT(*) FROM SocialReplies WHERE OwnerId=@id AND Deleted=0)
                 + (SELECT COUNT(*) FROM SocialOutbox WHERE OwnerId=@id AND Delivered<>1)
            """, ("@id", owner));
        if (Convert.ToInt64(pending.ExecuteScalar()) != 0)
            throw new SocialValidationException(
                "Replies are being deleted. Keep native social delivery enabled and retry after pending deliveries finish. Failed deliveries require administrator review before account keys can be removed.");
    }

    public SocialReply? Reply(string id)
    {
        using var db = Open();
        using var cmd = Command(db, null, "SELECT Json, Deleted FROM SocialReplies WHERE Id=@id", ("@id", id));
        using var reader = cmd.ExecuteReader();
        return reader.Read()
            ? JsonSerializer.Deserialize<SocialReply>(reader.GetString(0))! with { Deleted = reader.GetInt64(1) != 0 }
            : null;
    }

    public IReadOnlyList<SocialReply> Replies(string domain, string parent)
    {
        using var db = Open();
        using var cmd = Command(db, null,
            "SELECT Json FROM SocialReplies WHERE Domain=@d AND Parent=@p AND Deleted=0 ORDER BY rowid DESC LIMIT 100",
            ("@d", domain), ("@p", parent));
        using var reader = cmd.ExecuteReader();
        var replies = new List<SocialReply>();
        while (reader.Read()) replies.Add(JsonSerializer.Deserialize<SocialReply>(reader.GetString(0))!);
        return replies;
    }

    public ActivityPubNote.CollectionPage ReplyPage(string domain, string parent, long after)
    {
        const int pageSize = 20;
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT rowid, Id FROM SocialReplies WHERE Domain=@d AND Parent=@p AND Deleted=0 AND rowid>@after
            ORDER BY rowid ASC LIMIT @limit
            """, ("@d", domain), ("@p", parent), ("@after", after), ("@limit", pageSize + 1));
        using var reader = cmd.ExecuteReader();
        var items = new List<string>();
        long? next = null;
        var cursor = after;
        while (reader.Read())
        {
            if (items.Count == pageSize)
            {
                next = cursor;
                break;
            }
            cursor = reader.GetInt64(0);
            items.Add(reader.GetString(1));
        }
        var collection = parent + "/comments/";
        string PageUrl(long start) => $"{collection}?page=true&after={start}";
        return new()
        {
            Id = PageUrl(after), PartOf = collection, Items = items,
            Next = next.HasValue ? PageUrl(next.Value) : null
        };
    }

    public HashSet<string> LikedReplies(string domain, string actor, string parent)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT r.Id FROM SocialReplies r JOIN SocialLikes l ON l.Domain=r.Domain AND l.Parent=r.Id
            WHERE r.Domain=@d AND r.Parent=@p AND r.Deleted=0 AND l.Actor=@a
            """, ("@d", domain), ("@a", actor), ("@p", parent));
        using var reader = cmd.ExecuteReader();
        var liked = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) liked.Add(reader.GetString(0));
        return liked;
    }

    public IReadOnlyList<RecentBadgeComment> RecentBadgeComments(
        LocalDbService badges, string domain, int limit, string? ownerGroupId)
    {
        using var db = Open();
        using (var attach = Command(db, null, "ATTACH DATABASE @path AS badges",
            ("@path", Path.GetFullPath(badges.DbPath))))
        {
            attach.ExecuteNonQuery();
        }

        using var cmd = Command(db, null, """
            WITH comments AS (
                SELECT r.Id AS NoteId, r.Actor AS AuthorId, json_extract(r.Json, '$.Published') AS CreatedAt
                FROM SocialReplies AS r
                INNER JOIN badges.BadgeRecord AS br ON br.NoteId = r.Parent
                LEFT JOIN badges.Badge AS b ON b.Id = br.BadgeId
                WHERE r.Domain = @domain AND r.Deleted = 0
                  AND br.IsExternal = 0 AND br.Visibility = 'Public' AND br.RevokedAt IS NULL
                  AND br.AcceptedOn IS NOT NULL AND COALESCE(br.FingerPrint, '') <> ''
                  AND (@owner IS NULL OR b.OwnerId = @owner)
                UNION ALL
                SELECT c.NoteId, c.AuthorId, c.CreatedAt
                FROM badges.BadgeRecordComment AS c
                LEFT JOIN badges.BadgeRecord AS br ON br.Id = c.BadgeRecordId
                LEFT JOIN badges.Badge AS b ON b.Id = br.BadgeId
                WHERE (@owner IS NULL OR b.OwnerId = @owner)
                  AND NOT EXISTS (
                      SELECT 1 FROM SocialReplies AS r
                      WHERE r.Id = c.NoteId AND r.Domain = @domain AND r.Parent = br.NoteId
                  )
            )
            SELECT NoteId, AuthorId, CreatedAt FROM comments
            ORDER BY julianday(CreatedAt) DESC, NoteId
            LIMIT @limit
            """, ("@domain", domain), ("@owner", (object?)ownerGroupId ?? DBNull.Value), ("@limit", limit));
        using var reader = cmd.ExecuteReader();
        var comments = new List<RecentBadgeComment>();
        while (reader.Read())
        {
            comments.Add(new(reader.GetString(0), reader.GetString(1), DateTime.Parse(reader.GetString(2),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal)));
        }
        return comments;
    }

    public IReadOnlyList<(long Cursor, SocialReply Reply)> Outbox(string domain, long owner, long before)
    {
        using var db = Open();
        using var cmd = Command(db, null,
            "SELECT rowid,Json FROM SocialReplies WHERE Domain=@d AND OwnerId=@o AND Deleted=0 AND rowid<@b ORDER BY rowid DESC LIMIT 20",
            ("@d", domain), ("@o", owner), ("@b", before));
        using var reader = cmd.ExecuteReader();
        var result = new List<(long, SocialReply)>();
        while (reader.Read()) result.Add((reader.GetInt64(0), JsonSerializer.Deserialize<SocialReply>(reader.GetString(1))!));
        return result;
    }

    public bool Liked(string domain, string actor, string parent) => LikeActivityId(domain, actor, parent) != null;

    public string? LikeActivityId(string domain, string actor, string parent)
    {
        using var db = Open();
        using var cmd = Command(db, null,
            "SELECT ActivityId FROM SocialLikes WHERE Domain=@d AND Actor=@a AND Parent=@p",
            ("@d", domain), ("@a", actor), ("@p", parent));
        return cmd.ExecuteScalar() as string;
    }

    public IReadOnlyList<SocialDelivery> Pending(string domain)
    {
        using var db = Open();
        using var cmd = Command(db, null,
            "SELECT Id,OwnerId,Actor,Target,Payload,ReplyId FROM SocialOutbox WHERE Domain=@d AND Delivered=0 ORDER BY rowid LIMIT 50", ("@d", domain));
        using var reader = cmd.ExecuteReader();
        var result = new List<SocialDelivery>();
        while (reader.Read()) result.Add(new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2),
            reader.GetString(3), reader.GetString(4), reader.GetString(5)));
        return result;
    }

    public void Delivered(string id) => FinishDelivery(id, true);

    public void SkipDelivery(string id) => FinishDelivery(id, false);

    private void FinishDelivery(string id, bool sent)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            UPDATE SocialOutbox SET Delivered=1, Payload=CASE
                WHEN @sent = 0 OR (json_extract(Payload, '$.type') = 'Create' AND EXISTS (
                    SELECT 1 FROM SocialReplies WHERE Id=SocialOutbox.ReplyId AND Deleted=1
                )) THEN '{}' ELSE Payload END
            WHERE Id=@id
            """, ("@id", id), ("@sent", sent ? 1 : 0));
        cmd.ExecuteNonQuery();
    }

    public SocialDelivery? Delivery(string domain, string id) => ReadDelivery(domain, id, false);

    public SocialDelivery? InspectDelivery(LocalDbService badges, string domain, string id)
    {
        var delivery = ReadDelivery(domain, id, true);
        if (delivery == null || delivery.Payload == "{}") return delivery;
        using var document = JsonDocument.Parse(delivery.Payload);
        if (document.RootElement.GetProperty("type").GetString() is not ("Create" or "Like")) return delivery;
        var reply = Reply(delivery.ReplyId);
        if (reply == null || reply.Deleted || reply.Domain != domain)
            return delivery with { Payload = "{}" };
        try { BadgeSocialService.PublicBadge(badges, reply.Parent); }
        catch (SocialValidationException) { return delivery with { Payload = "{}" }; }
        return delivery;
    }

    private SocialDelivery? ReadDelivery(string domain, string id, bool includeCompleted)
    {
        using var db = Open();
        using var cmd = Command(db, null,
            "SELECT OwnerId,Actor,Target,Payload,ReplyId FROM SocialOutbox WHERE Id=@id AND Domain=@d AND (@completed=1 OR Delivered<>1)",
            ("@id", id), ("@d", domain), ("@completed", includeCompleted ? 1 : 0));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new(id, reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), reader.GetString(4)) : null;
    }

    public void DeadLetter(string id)
    {
        using var db = Open();
        using var cmd = Command(db, null, "UPDATE SocialOutbox SET Delivered=2 WHERE Id=@id AND Delivered=0", ("@id", id));
        cmd.ExecuteNonQuery();
    }
}
