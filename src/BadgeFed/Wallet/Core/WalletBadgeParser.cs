using System.Text.Json;
using System.Text.RegularExpressions;

namespace BadgeFed.Wallet.Core;

/// <summary>
/// Extracts badge information from an incoming ActivityPub <c>Create(Note)</c> activity delivered
/// to a wallet user's inbox. BadgeFed notes can carry badge data in several shapes, so this parser
/// tries them in order of richness:
/// <list type="number">
///   <item><description><c>vocalcat:badgeAssertion</c> — a full BadgeFed BadgeRecord.</description></item>
///   <item><description><c>openbadges:assertion</c> — an OpenBadges v2 Assertion object.</description></item>
///   <item><description><c>attachment[]</c> entries of type <c>Assertion</c> (FediProfile shape).</description></item>
///   <item><description>Fallback: parse the human-readable note content (title + accept link).</description></item>
/// </list>
/// </summary>
public static class WalletBadgeParser
{
    public record ParsedBadge(
        string NoteId,
        string Title,
        string? Image,
        string? Description,
        string? IssuedOn,
        string? IssuerName,
        string? IssuerUrl,
        string? RecipientUri,
        string? AcceptUrl);

    /// <summary>
    /// Parses a badge out of the activity. Accepts either the outer activity (with an
    /// <c>object</c> Note) or a bare Note. Returns <c>null</c> if no badge could be found.
    /// </summary>
    public static ParsedBadge? Parse(JsonElement activity)
    {
        var note = activity;
        if (activity.ValueKind == JsonValueKind.Object &&
            activity.TryGetProperty("object", out var objEl) &&
            objEl.ValueKind == JsonValueKind.Object)
        {
            note = objEl;
        }

        if (note.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var noteId = GetString(note, "id") ?? GetString(activity, "id");
        var attributedTo = GetString(note, "attributedTo") ?? GetString(activity, "actor");
        var content = GetString(note, "content");
        var acceptUrl = ExtractAcceptUrl(content);

        // 1. vocalcat:badgeAssertion (full BadgeRecord)
        if (TryGetObject(note, "vocalcat:badgeAssertion", out var vocalcat))
        {
            var title = GetString(vocalcat, "name") ?? "Badge";
            return new ParsedBadge(
                NoteId: GetString(vocalcat, "id") ?? noteId ?? Guid.NewGuid().ToString(),
                Title: title,
                Image: GetString(vocalcat, "image"),
                Description: GetString(vocalcat, "description"),
                IssuedOn: GetString(vocalcat, "issuedOn"),
                IssuerName: GetString(vocalcat, "issuedBy"),
                IssuerUrl: GetString(vocalcat, "issuedBy") ?? attributedTo,
                RecipientUri: GetString(vocalcat, "issuedToSubjectUri"),
                AcceptUrl: acceptUrl);
        }

        // 2. openbadges:assertion (OpenBadges v2)
        if (TryGetObject(note, "openbadges:assertion", out var assertion))
        {
            var parsed = ParseAssertion(assertion, noteId, attributedTo, acceptUrl);
            if (parsed != null)
            {
                return parsed;
            }
        }

        // 3. attachment[] Assertion entries (FediProfile shape)
        if (note.TryGetProperty("attachment", out var attachments) &&
            attachments.ValueKind == JsonValueKind.Array)
        {
            foreach (var attachment in attachments.EnumerateArray())
            {
                if (attachment.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var type = GetString(attachment, "type");
                if (!string.Equals(type, "Assertion", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var parsed = ParseAssertion(attachment, noteId, attributedTo, acceptUrl);
                if (parsed != null)
                {
                    return parsed;
                }
            }
        }

        // 4. Fallback: content-only grant notification.
        var titleFromContent = ExtractTitleFromContent(content);
        if (titleFromContent != null && noteId != null)
        {
            return new ParsedBadge(
                NoteId: noteId,
                Title: titleFromContent,
                Image: null,
                Description: null,
                IssuedOn: null,
                IssuerName: null,
                IssuerUrl: attributedTo,
                RecipientUri: null,
                AcceptUrl: acceptUrl);
        }

        return null;
    }

    private static ParsedBadge? ParseAssertion(JsonElement assertion, string? noteId, string? attributedTo, string? acceptUrl)
    {
        var title = "Badge";
        string? image = null;
        string? description = null;
        string? issuerName = null;

        if (TryGetObject(assertion, "badge", out var badge))
        {
            title = GetString(badge, "name") ?? title;
            image = GetString(badge, "image");
            description = GetString(badge, "description");

            if (TryGetObject(badge, "issuer", out var issuer))
            {
                issuerName = GetString(issuer, "name");
            }
        }

        string? recipientUri = null;
        if (TryGetObject(assertion, "recipient", out var recipient))
        {
            recipientUri = GetString(recipient, "identity");
        }

        var id = GetString(assertion, "id") ?? noteId;
        if (id == null)
        {
            return null;
        }

        return new ParsedBadge(
            NoteId: id,
            Title: title,
            Image: image,
            Description: description,
            IssuedOn: GetString(assertion, "issuedOn"),
            IssuerName: issuerName,
            IssuerUrl: attributedTo,
            RecipientUri: recipientUri,
            AcceptUrl: acceptUrl);
    }

    private static string? ExtractTitleFromContent(string? content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return null;
        }

        // Matches BadgeFed's notification wording: "awarded the {Title} badge".
        var match = Regex.Match(content, @"awarded the\s+(?<title>.+?)\s+badge", RegexOptions.IgnoreCase);
        return match.Success ? StripHtml(match.Groups["title"].Value).Trim() : null;
    }

    private static string? ExtractAcceptUrl(string? content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return null;
        }

        var match = Regex.Match(content, @"href=[""'](?<url>https?://[^""']*/accept/grant/[^""']+)[""']",
            RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["url"].Value : null;
    }

    private static string StripHtml(string value) => Regex.Replace(value, "<.*?>", string.Empty);

    /// <summary>Reads a string property, tolerant of PascalCase/camelCase differences.</summary>
    private static string? GetString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.String)
            {
                var value = prop.Value.GetString();
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }
        return null;
    }

    private static bool TryGetObject(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.Object)
                {
                    value = prop.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }
}
