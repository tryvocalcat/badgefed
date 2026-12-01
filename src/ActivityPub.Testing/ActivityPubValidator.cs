using System.Text.Json;

namespace ActivityPub.Testing;

/// <summary>
/// Checks compact ActivityStreams JSON without network access or JSON-LD expansion.
/// Unknown extension properties are preserved and ignored.
/// </summary>
public static class ActivityPubValidator
{
    internal const string ActivityPubSpec = "https://www.w3.org/TR/activitypub/";
    internal const string StreamsSpec = "https://www.w3.org/TR/activitystreams-core/#collections";
    private const string Context = "https://www.w3.org/ns/activitystreams";
    private static readonly string[] ActorTypes = ["Application", "Group", "Organization", "Person", "Service"];
    private static readonly string[] ActivityTypes =
    [
        "Accept", "Activity", "Add", "Announce", "Arrive", "Block", "Create", "Delete", "Dislike",
        "Flag", "Follow", "Ignore", "Invite", "Join", "Leave", "Like", "Listen", "Move", "Offer",
        "Question", "Read", "Reject", "Remove", "TentativeAccept", "TentativeReject", "Travel",
        "Undo", "Update", "View"
    ];

    /// <summary>Validates JSON text and returns syntax errors as diagnostics.</summary>
    /// <param name="json">Compact ActivityStreams JSON.</param>
    /// <param name="kind">Document profile.</param>
    /// <returns>A framework-independent report.</returns>
    public static ValidationReport Validate(string json, DocumentKind kind)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using var document = JsonDocument.Parse(json);
            return Validate(document.RootElement, kind);
        }
        catch (JsonException exception)
        {
            return new ValidationReport([new("AP-JSON", IssueSeverity.Error, "$",
                $"Invalid JSON: {exception.Message}", ActivityPubSpec + "#obj")]);
        }
    }

    /// <summary>Validates an already parsed document, including embedded outbox activities.</summary>
    /// <param name="document">The JSON value to inspect.</param>
    /// <param name="kind">Document profile.</param>
    /// <returns>A framework-independent report.</returns>
    public static ValidationReport Validate(JsonElement document, DocumentKind kind)
    {
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        List<ValidationIssue> issues = [];
        Check(document, kind, "$", issues, requireContext: true);
        return new ValidationReport(issues.AsReadOnly());
    }

    internal static string? String(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    internal static bool IsHttpUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    internal static string? Reference(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString()
        : String(value, "id") ?? String(value, "href");

    private static void Check(JsonElement value, DocumentKind kind, string path,
        List<ValidationIssue> issues, bool requireContext)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            Error("AP-OBJECT", path, "Expected a JSON object.");
            return;
        }
        if (requireContext && (!value.TryGetProperty("@context", out var context) || !HasContext(context)))
            Error("AP-CONTEXT", path + ".@context", $"Include the ActivityStreams context '{Context}'.");
        RequireUri("id");
        if (kind == DocumentKind.Actor)
        {
            RequireType(ActorTypes, "an ActivityStreams actor type");
            RequireReference("inbox");
            RequireReference("outbox");
            if (string.IsNullOrWhiteSpace(String(value, "preferredUsername")))
                Warn("AP-ACTOR-USERNAME", path + ".preferredUsername", "Provide a preferredUsername for discovery interoperability.");
            if (value.TryGetProperty("publicKey", out var key) && key.ValueKind != JsonValueKind.Null)
            {
                if (!IsHttpUri(String(key, "id")) || String(key, "owner") != String(value, "id")
                    || string.IsNullOrWhiteSpace(String(key, "publicKeyPem")))
                    Error("AP-ACTOR-KEY", path + ".publicKey", "A supplied publicKey needs an absolute HTTP(S) id, matching owner, and publicKeyPem. Cryptography is not checked.");
            }
        }
        else if (kind == DocumentKind.Outbox)
        {
            RequireType(["OrderedCollection", "OrderedCollectionPage"], "OrderedCollection or OrderedCollectionPage");
            var isPage = HasType(value, "OrderedCollectionPage");
            if (isPage)
                RequireReference("partOf");
            foreach (var name in new[] { "first", "last", "next", "prev" })
            {
                if (value.TryGetProperty(name, out var link) && link.ValueKind != JsonValueKind.Null
                    && !IsHttpUri(Reference(link)))
                    Error("AP-COLLECTION-LINK", path + "." + name, "Use an absolute HTTP(S) URI or an object with id/href.");
            }
            long? total = null;
            if (value.TryGetProperty("totalItems", out var count))
            {
                if (count.ValueKind != JsonValueKind.Number || !count.TryGetInt64(out var number) || number < 0)
                    Error("AP-COLLECTION-TOTAL", path + ".totalItems", "totalItems must be a non-negative integer.");
                else
                    total = number;
            }
            var itemCount = 0;
            if (value.TryGetProperty("orderedItems", out var items))
            {
                if (items.ValueKind != JsonValueKind.Array)
                    Error("AP-COLLECTION-ITEMS", path + ".orderedItems", "orderedItems must be an array.");
                else
                {
                    itemCount = items.GetArrayLength();
                    var index = 0;
                    foreach (var item in items.EnumerateArray())
                    {
                        var itemPath = $"{path}.orderedItems[{index++}]";
                        if (item.ValueKind == JsonValueKind.Object && String(item, "type") != "Link")
                            Check(item, DocumentKind.Activity, itemPath, issues, requireContext: false);
                        else if (!IsHttpUri(Reference(item)))
                            Error("AP-COLLECTION-ITEM", itemPath, "An outbox item must be an activity or an absolute HTTP(S) activity reference.");
                    }
                }
            }
            if (total < itemCount)
                Error("AP-COLLECTION-COUNT", path + ".totalItems", "totalItems cannot be smaller than the number of inline items.");
            if (!isPage && total > itemCount && !value.TryGetProperty("first", out _))
                Warn("AP-COLLECTION-PAGING", path + ".first", "Not all items are inline. Supply first to make the remaining activities discoverable.");
        }
        else
        {
            if (!ActivityTypes.Any(type => HasType(value, type)))
            {
                var type = String(value, "type");
                if (IsHttpUri(type))
                    Warn("AP-ACTIVITY-EXTENSION", path + ".type", "Extension activity type is not checked by this profile.");
                else
                    Error("AP-ACTIVITY-TYPE", path + ".type", "Expected an activity type, not a Note, actor, or collection page.");
            }
            RequireReference("actor");
            if (!HasType(value, "Arrive") && !HasType(value, "Travel") && !HasType(value, "Question"))
                RequireReference("object");
        }
        return;

        void Error(string code, string location, string message) =>
            issues.Add(new(code, IssueSeverity.Error, location, message, ReferenceSpec(code)));
        void Warn(string code, string location, string message) =>
            issues.Add(new(code, IssueSeverity.Warning, location, message, ReferenceSpec(code)));
        void RequireUri(string name)
        {
            if (!IsHttpUri(String(value, name)))
                Error("AP-ID", path + "." + name, "Provide an absolute HTTP(S) id.");
        }
        void RequireReference(string name)
        {
            if (!value.TryGetProperty(name, out var property) || !ValidReference(property))
                Error("AP-REFERENCE", path + "." + name, $"Provide '{name}' as an absolute HTTP(S) URI or an object with an absolute id/href.");
        }
        void RequireType(string[] types, string description)
        {
            if (!types.Any(type => HasType(value, type)))
                Error("AP-TYPE", path + ".type", $"Expected {description}.");
        }
    }

    private static bool ValidReference(JsonElement value) =>
        IsHttpUri(Reference(value))
        || (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0
            && value.EnumerateArray().All(item => IsHttpUri(Reference(item))));

    private static bool HasContext(JsonElement value) =>
        (value.ValueKind == JsonValueKind.String && value.GetString() == Context)
        || (value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any(HasContext));

    private static bool HasType(JsonElement value, string type) =>
        value.TryGetProperty("type", out var property)
        && ((property.ValueKind == JsonValueKind.String && property.GetString() == type)
            || (property.ValueKind == JsonValueKind.Array
                && property.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.GetString() == type)));

    private static string ReferenceSpec(string code) =>
        code.StartsWith("AP-COLLECTION", StringComparison.Ordinal) ? StreamsSpec : ActivityPubSpec + "#obj";
}
