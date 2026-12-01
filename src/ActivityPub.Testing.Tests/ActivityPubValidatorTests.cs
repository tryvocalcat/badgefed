using System.Text.Json.Nodes;
using Xunit;

namespace ActivityPub.Testing.Tests;

public sealed class ActivityPubValidatorTests
{
    internal const string Actor = """
        {"@context":["https://www.w3.org/ns/activitystreams",{"example":"https://example.test/extension"}],
         "id":"https://example.test/alice","type":["Person"],"preferredUsername":"alice",
         "inbox":"https://example.test/inbox","outbox":"https://example.test/outbox"}
        """;
    internal const string EmptyOutbox = """
        {"@context":"https://www.w3.org/ns/activitystreams","id":"https://example.test/outbox",
         "type":"OrderedCollection","totalItems":0,"orderedItems":[]}
        """;
    internal const string Activity = """
        {"@context":"https://www.w3.org/ns/activitystreams","id":"https://example.test/activities/1",
         "type":"Create","actor":"https://example.test/alice",
         "object":{"id":"https://example.test/notes/1","type":"Note","content":"Hello"}}
        """;

    [Theory]
    [InlineData(Actor, DocumentKind.Actor)]
    [InlineData(EmptyOutbox, DocumentKind.Outbox)]
    [InlineData(Activity, DocumentKind.Activity)]
    public void GivenValidCompactDocument_WhenValidated_ReturnsNoFindings(string json, DocumentKind kind)
    {
        Assert.Empty(ActivityPubValidator.Validate(json, kind).Issues);
    }

    [Theory]
    [InlineData("null", "AP-OBJECT")]
    [InlineData("[]", "AP-OBJECT")]
    [InlineData("{", "AP-JSON")]
    [InlineData("""{"id":42,"type":"Person","inbox":false,"outbox":null}""", "AP-REFERENCE")]
    public void GivenMalformedDocument_WhenValidated_ReturnsDiagnosticsInsteadOfThrowing(string json, string code)
    {
        var report = ActivityPubValidator.Validate(json, DocumentKind.Actor);
        Assert.False(report.IsValid);
        Assert.Contains(report.Issues, issue => issue.Code == code);
    }

    [Theory]
    [InlineData("id", "relative", "AP-ID")]
    [InlineData("inbox", "ftp://example.test/inbox", "AP-REFERENCE")]
    [InlineData("type", "Note", "AP-TYPE")]
    [InlineData("@context", "https://example.test/context", "AP-CONTEXT")]
    public void GivenInvalidActorProperty_WhenValidated_IdentifiesPath(string property, string value, string code)
    {
        var actor = JsonNode.Parse(Actor)!;
        actor[property] = value;
        var report = ActivityPubValidator.Validate(actor.ToJsonString(), DocumentKind.Actor);
        Assert.Contains(report.Issues, issue => issue.Code == code && issue.Path == "$." + property);
    }

    [Fact]
    public void GivenEmbeddedPageInsteadOfActivity_WhenValidated_RejectsOutboxItem()
    {
        var outbox = JsonNode.Parse(EmptyOutbox)!;
        outbox["totalItems"] = 1;
        outbox["orderedItems"] = new JsonArray(JsonNode.Parse("""
            {"id":"https://example.test/outbox?page=true","type":"OrderedCollectionPage"}
            """));
        Assert.Contains(ActivityPubValidator.Validate(outbox.ToJsonString(), DocumentKind.Outbox).Issues,
            issue => issue.Code == "AP-ACTIVITY-TYPE" && issue.Path == "$.orderedItems[0].type");
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("\"2\"")]
    public void GivenInvalidTotal_WhenValidated_RejectsCount(string count)
    {
        var outbox = JsonNode.Parse(EmptyOutbox)!;
        outbox["totalItems"] = JsonNode.Parse(count);
        Assert.Contains(ActivityPubValidator.Validate(outbox.ToJsonString(), DocumentKind.Outbox).Issues,
            issue => issue.Code == "AP-COLLECTION-TOTAL");
    }

    [Theory]
    [InlineData("Arrive")]
    [InlineData("Travel")]
    [InlineData("Question")]
    public void GivenIntransitiveActivity_WhenValidated_DoesNotRequireObject(string type)
    {
        var activity = JsonNode.Parse(Activity)!;
        activity["type"] = type;
        activity.AsObject().Remove("object");
        Assert.Empty(ActivityPubValidator.Validate(activity.ToJsonString(), DocumentKind.Activity).Issues);
    }

    [Fact]
    public void GivenIncompleteInlineCollection_WhenValidated_WarnsAboutDiscoverability()
    {
        var outbox = JsonNode.Parse(EmptyOutbox)!;
        outbox["totalItems"] = 2;
        var report = ActivityPubValidator.Validate(outbox.ToJsonString(), DocumentKind.Outbox);
        Assert.True(report.IsValid);
        Assert.Contains(report.Issues, issue => issue.Code == "AP-COLLECTION-PAGING" && issue.Severity == IssueSeverity.Warning);
    }
}
