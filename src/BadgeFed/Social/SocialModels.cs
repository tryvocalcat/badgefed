namespace BadgeFed.Social;

public sealed record RecentBadgeComment(string NoteId, string AuthorId, DateTime CreatedAt);

public sealed record SocialImage(string Id, string Url, string Description);

public sealed record SocialReply(
    string Id, string Domain, long OwnerId, string Parent, string Actor, string Name,
    string Text, DateTime Published, IReadOnlyList<SocialImage> Images, bool Deleted = false);

public sealed record SocialDelivery(string Id, long OwnerId, string Actor, string Target, string Payload, string ReplyId);

public sealed class SocialValidationException(string message) : Exception(message);
