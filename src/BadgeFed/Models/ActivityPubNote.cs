using System.Text.Json;
using System.Text.Json.Serialization;
using BadgeFed.Models;

namespace ActivityPubDotNet.Core;

public class ActivityPubNote
{
    [JsonPropertyName("@context")]
    public object Context { get; set; } = new object[]
    {
        "https://www.w3.org/ns/activitystreams",
        new
        {
            gts = "https://gotosocial.org/ns#",
            interactionPolicy = new Dictionary<string, object>
            {
               { "@id", "gts:interactionPolicy" },
               { "@type", "@id" }
            },
            canQuote = new Dictionary<string, object>
            {
               { "@id", "gts:canQuote" },
               { "@type", "@id" }
            },
            automaticApproval = new Dictionary<string, object>
            {
                { "@id", "gts:automaticApproval" },
                { "@type", "@id" }
            }
        }
    };

    [JsonPropertyName("id")]
    public string Id { get; set; }

    [JsonPropertyName("type")]
    public string Type { get; set; } = "Note";

    [JsonPropertyName("content")]
    public string Content { get; set; }

    [JsonPropertyName("url")]
    public string Url { get; set; }

    [JsonPropertyName("attributedTo")]
    public string AttributedTo { get; set; }

    [JsonPropertyName("attachment")]
    [JsonConverter(typeof(SingleOrArrayConverter<object>))]
    public List<object> Attachment { get; set; } = new List<object>();

    [JsonPropertyName("vocalcat:badgeAssertion")]
    public BadgeRecord? BadgeMetadata { get; set; }

    [JsonPropertyName("openbadges:assertion")]
    public object OpenBadge { get; set; }

    [JsonPropertyName("to")]
    [JsonConverter(typeof(SingleOrArrayConverter<string>))]
    public List<string> To { get; set; } = new List<string> { "https://www.w3.org/ns/activitystreams#Public" };

    [JsonPropertyName("cc")]
    [JsonConverter(typeof(SingleOrArrayConverter<string>))]
    public List<string> Cc { get; set; } = new List<string>();

    [JsonPropertyName("published")]
    public DateTime Published { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("tag")]
    [JsonConverter(typeof(SingleOrArrayConverter<Tag>))]
    public List<Tag> Tags { get; set; } = [];

    [JsonPropertyName("replies")]
    public Collection Replies { get; set; } = new Collection();

    [JsonPropertyName("inReplyTo")]
    public string InReplyTo { get; set; } = default!;

    [JsonPropertyName("interactionPolicy")]
    public InteractionPolicyDefinition InteractionPolicy { get; set; } = new InteractionPolicyDefinition();

    public class InteractionPolicyDefinition
    {
        [JsonPropertyName("canQuote")]
        public CanQuoteDefinition CanQuote { get; set; } = new CanQuoteDefinition();
    }

    public class CanQuoteDefinition
    {
        [JsonPropertyName("automaticApproval")]
        public object AutomaticApproval { get; set; } = "https://www.w3.org/ns/activitystreams#Public";
    }

    public class Tag
    {
        [JsonPropertyName("type")]
        public string Type { get; set; }
        [JsonPropertyName("href")]
        public string Href { get; set; }
        [JsonPropertyName("name")]
        public string Name { get; set; }
    }

    public class Collection
    {
        [JsonPropertyName("id")]
        public string Id { get; set; }

        [JsonPropertyName("type")]
        public string Type { get; set; } = "Collection";

        [JsonPropertyName("first")]
        public CollectionPage First { get; set; } = new CollectionPage();
    }

    public class CollectionPage
    {
        [JsonPropertyName("id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Id { get; set; }

        [JsonPropertyName("type")]
        public string Type { get; set; } = "CollectionPage";

        [JsonPropertyName("next")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Next { get; set; }

        [JsonPropertyName("partOf")]
        public string PartOf { get; set; }

        [JsonPropertyName("items")]
        public List<string> Items { get; set; } = new List<string>();
    }
}

public sealed class SingleOrArrayConverter<T> : JsonConverter<List<T>>
{
    public override List<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return [];
        }

        if (reader.TokenType == JsonTokenType.StartArray)
        {
            return JsonSerializer.Deserialize<List<T>>(ref reader, options) ?? [];
        }

        var item = JsonSerializer.Deserialize<T>(ref reader, options);
        return item is null ? [] : [item];
    }

    public override void Write(Utf8JsonWriter writer, List<T> value, JsonSerializerOptions options)
    {
        JsonSerializer.Serialize(writer, value, options);
    }
}
