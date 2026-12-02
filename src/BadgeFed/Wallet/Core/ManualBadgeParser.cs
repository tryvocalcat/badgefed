using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BadgeFed.Wallet.Models;

namespace BadgeFed.Wallet.Core;

public static class ManualBadgeParser
{
    public const int MaxBytes = 1024 * 1024;

    public static ImportedWalletBadge Parse(string input, string email)
    {
        if (Encoding.UTF8.GetByteCount(input) > MaxBytes)
            throw new ArgumentException("The credential exceeds the 1 MiB limit.");

        var json = input.Trim();
        if (!json.StartsWith('{'))
        {
            var parts = json.Split('.');
            if (parts.Length != 3 || parts.Any(string.IsNullOrWhiteSpace))
                throw new ArgumentException("Expected a JSON credential or a compact VC-JWT.");
            try
            {
                var payload = parts[1].Replace('-', '+').Replace('_', '/');
                payload += new string('=', (4 - payload.Length % 4) % 4);
                json = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
            }
            catch (FormatException)
            {
                throw new ArgumentException("The VC-JWT payload is not valid base64url.");
            }
        }
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("The credential must be a JSON object.");
        if (root.TryGetProperty("vc", out var vc) && vc.ValueKind == JsonValueKind.Object)
            root = vc;

        if (HasType(root, "Assertion"))
        {
            var recipient = Object(root, "recipient");
            if (!string.Equals(Text(recipient, "type"), "email", StringComparison.OrdinalIgnoreCase) ||
                !Matches(email, Text(recipient, "identity"), Bool(recipient, "hashed"), Text(recipient, "salt")))
                throw new ArgumentException("The assertion recipient does not match your verified email.");
            var badge = Object(root, "badge");
            var issuer = Object(badge, "issuer");
            return Create(root, badge, issuer, "2.0", "issuedOn");
        }

        if (HasType(root, "OpenBadgeCredential") || HasType(root, "AchievementCredential"))
        {
            var subject = Object(root, "credentialSubject");
            var subjectId = Text(subject, "id");
            var matched = subjectId != null && subjectId.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(subjectId[7..], email, StringComparison.OrdinalIgnoreCase);
            if (subject.ValueKind == JsonValueKind.Object && subject.TryGetProperty("identifier", out var identifiers))
            {
                if (identifiers.ValueKind == JsonValueKind.Object)
                    matched |= MatchIdentifier(identifiers, email);
                else if (identifiers.ValueKind == JsonValueKind.Array)
                    matched |= identifiers.EnumerateArray().Any(item => MatchIdentifier(item, email));
            }
            if (!matched)
                throw new ArgumentException("The credential has no email identifier matching your verified email.");
            return Create(root, Object(subject, "achievement"), Object(root, "issuer"), "3.0", "validFrom");
        }

        throw new ArgumentException("Expected an Open Badges 2.0 Assertion or 3.0 credential.");
    }

    private static bool MatchIdentifier(JsonElement value, string email) =>
        string.Equals(Text(value, "identityType"), "emailAddress", StringComparison.OrdinalIgnoreCase) &&
        Matches(email, Text(value, "identityHash"), Bool(value, "hashed"), Text(value, "salt"));

    private static bool Matches(string email, string? identity, bool hashed, string? salt)
    {
        if (string.IsNullOrEmpty(identity)) return false;
        if (!hashed) return string.Equals(email, identity, StringComparison.OrdinalIgnoreCase);
        if (!identity.StartsWith("sha256$", StringComparison.OrdinalIgnoreCase)) return false;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email + (salt ?? ""))));
        return string.Equals(identity[7..], hash, StringComparison.OrdinalIgnoreCase);
    }

    private static ImportedWalletBadge Create(JsonElement root, JsonElement badge, JsonElement issuer, string version, string dateField)
    {
        var id = Text(root, "id");
        var title = Text(badge, "name");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title))
            throw new ArgumentException("An embedded badge or achievement with an id and name is required.");
        var image = Text(badge, "image") ?? Text(Object(badge, "image"), "id");
        if (!Uri.TryCreate(image, UriKind.Absolute, out var imageUri) ||
            (imageUri.Scheme != Uri.UriSchemeHttps && imageUri.Scheme != Uri.UriSchemeHttp))
            image = null;
        return new ImportedWalletBadge(0, id, version, title, Text(badge, "description"), image,
            Text(issuer, "name"), Text(root, dateField) ?? Text(root, "issuanceDate"), true);
    }

    private static JsonElement Object(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var result) &&
        result.ValueKind == JsonValueKind.Object ? result : default;

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var result) &&
        result.ValueKind == JsonValueKind.String ? result.GetString() : null;

    private static bool Bool(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var result) &&
        result.ValueKind == JsonValueKind.True;

    private static bool HasType(JsonElement element, string type)
    {
        if (!element.TryGetProperty("type", out var value)) return false;
        return value.ValueKind == JsonValueKind.String && value.GetString() == type ||
            value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any(item =>
                item.ValueKind == JsonValueKind.String && item.GetString() == type);
    }
}
