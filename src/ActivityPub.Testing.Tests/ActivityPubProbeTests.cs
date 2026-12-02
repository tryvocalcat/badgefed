using System.Net;
using System.Text;
using Xunit;

namespace ActivityPub.Testing.Tests;

public sealed class ActivityPubProbeTests
{
    [Fact]
    public async Task GivenActorWithPagedOutbox_WhenChecked_NegotiatesAndChecksAllDocuments()
    {
        using var handler = new DocumentHandler();
        handler.Documents["/alice"] = ActivityPubValidatorTests.Actor;
        handler.Documents["/outbox"] = """
            {"@context":"https://www.w3.org/ns/activitystreams","id":"https://example.test/outbox",
             "type":"OrderedCollection","totalItems":1,"first":"https://example.test/page"}
            """;
        handler.Documents["/page"] = """
            {"@context":"https://www.w3.org/ns/activitystreams","id":"https://example.test/page",
             "type":"OrderedCollectionPage","partOf":"https://example.test/outbox",
             "orderedItems":["https://example.test/activities/1"]}
            """;
        handler.Documents["/activities/1"] = ActivityPubValidatorTests.Activity;
        using var client = new HttpClient(handler);

        var report = await new ActivityPubProbe(client).CheckActorAsync(new Uri("https://example.test/alice"));

        Assert.Empty(report.Issues);
        Assert.Equal(4, report.DocumentsChecked);
        Assert.All(handler.Requests, request => Assert.Contains("application/activity+json", request.Accept));
        Assert.All(handler.Requests, request => Assert.Equal("GET", request.Method));
    }

    [Theory]
    [InlineData("text/html", "{}", 200, "AP-HTTP-CONTENT-TYPE")]
    [InlineData("application/activity+json", "{", 200, "AP-JSON")]
    [InlineData("application/activity+json", "{}", 404, "AP-HTTP-STATUS")]
    [InlineData("application/ld+json", "{}", 200, "AP-HTTP-CONTENT-TYPE")]
    public async Task GivenBadHttpResponse_WhenChecked_ReportsFailure(string contentType, string json, int status, string code)
    {
        using var handler = new DocumentHandler { ContentType = contentType, Status = (HttpStatusCode)status };
        handler.Documents["/outbox"] = json;
        using var client = new HttpClient(handler);
        var report = await new ActivityPubProbe(client).CheckOutboxAsync(new Uri("https://example.test/outbox"));
        Assert.False(report.IsValid);
        Assert.Contains(report.Issues, issue => issue.Code == code);
    }

    [Fact]
    public async Task GivenProfiledJsonLd_WhenChecked_AcceptsContentType()
    {
        using var handler = new DocumentHandler
        {
            ContentType = "application/ld+json; profile=\"https://www.w3.org/ns/activitystreams\""
        };
        handler.Documents["/outbox"] = ActivityPubValidatorTests.EmptyOutbox;
        using var client = new HttpClient(handler);
        Assert.Empty((await new ActivityPubProbe(client).CheckOutboxAsync(new Uri("https://example.test/outbox"))).Issues);
    }

    [Fact]
    public async Task GivenPageAsActivityLink_WhenChecked_ExposesInvalidOutboxMember()
    {
        using var handler = new DocumentHandler();
        handler.Documents["/outbox"] = """
            {"@context":"https://www.w3.org/ns/activitystreams","id":"https://example.test/outbox",
             "type":"OrderedCollection","totalItems":1,"orderedItems":["https://example.test/page"]}
            """;
        handler.Documents["/page"] = """
            {"@context":"https://www.w3.org/ns/activitystreams","id":"https://example.test/page",
             "type":"OrderedCollectionPage","partOf":"https://example.test/outbox","orderedItems":[]}
            """;
        using var client = new HttpClient(handler);
        var report = await new ActivityPubProbe(client).CheckOutboxAsync(new Uri("https://example.test/outbox"));
        Assert.Contains(report.Issues, issue => issue.Code == "AP-ACTIVITY-TYPE");
    }

    [Theory]
    [InlineData(1, 20, "AP-LIMIT-PAGES", 1)]
    [InlineData(3, 0, "AP-LIMIT-ITEMS", 2)]
    [InlineData(3, 20, "AP-PAGING-CYCLE", 3)]
    public async Task GivenBoundedOrCyclicPagination_WhenChecked_StopsPredictably(int pages, int items, string code, int requests)
    {
        using var handler = new DocumentHandler();
        handler.Documents["/outbox"] = """
            {"@context":"https://www.w3.org/ns/activitystreams","id":"https://example.test/outbox",
             "type":"OrderedCollection","first":"https://example.test/page"}
            """;
        handler.Documents["/page"] = """
            {"@context":"https://www.w3.org/ns/activitystreams","id":"https://example.test/page",
             "type":"OrderedCollectionPage","partOf":"https://example.test/outbox",
             "next":"https://example.test/page","orderedItems":["https://example.test/activities/1"]}
            """;
        handler.Documents["/activities/1"] = ActivityPubValidatorTests.Activity;
        using var client = new HttpClient(handler);
        var probe = new ActivityPubProbe(client, new ProbeOptions { MaxPages = pages, MaxItems = items });
        var report = await probe.CheckOutboxAsync(new Uri("https://example.test/outbox"));
        Assert.Contains(report.Issues, issue => issue.Code == code);
        Assert.Equal(requests, handler.Requests.Count);
    }

    [Fact]
    public async Task GivenOversizedResponse_WhenChecked_ReportsSizeLimit()
    {
        using var handler = new DocumentHandler();
        handler.Documents["/outbox"] = ActivityPubValidatorTests.EmptyOutbox;
        using var client = new HttpClient(handler);
        var report = await new ActivityPubProbe(client, new ProbeOptions { MaxResponseBytes = 10 })
            .CheckOutboxAsync(new Uri("https://example.test/outbox"));
        Assert.Contains(report.Issues, issue => issue.Code == "AP-HTTP-SIZE");
    }

    [Fact]
    public async Task GivenCallerCancellation_WhenChecked_PropagatesCancellation()
    {
        using var handler = new DocumentHandler();
        using var client = new HttpClient(handler);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ActivityPubProbe(client).CheckActorAsync(new Uri("https://example.test/alice"), cancellation.Token));
    }

    [Fact]
    public async Task GivenStalledRequest_WhenChecked_ReportsTimeout()
    {
        using var handler = new ResponseHandler(async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var client = new HttpClient(handler);

        var report = await new ActivityPubProbe(client, new ProbeOptions { RequestTimeout = TimeSpan.FromMilliseconds(20) })
            .CheckActorAsync(new Uri("https://example.test/alice"));

        Assert.False(report.IsValid);
        Assert.Contains(report.Issues, issue => issue.Code == "AP-HTTP-TIMEOUT");
    }

    [Fact]
    public async Task GivenNetworkFailure_WhenChecked_ReportsTransportError()
    {
        using var handler = new ResponseHandler(_ => throw new HttpRequestException("Connection refused"));
        using var client = new HttpClient(handler);
        var report = await new ActivityPubProbe(client).CheckActorAsync(new Uri("https://example.test/alice"));
        Assert.Contains(report.Issues, issue => issue.Code == "AP-HTTP-NETWORK" && issue.Message.Contains("Connection refused"));
    }

    [Fact]
    public async Task GivenUnadvertisedOversizedBody_WhenChecked_EnforcesStreamingLimit()
    {
        using var handler = new ResponseHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new UnknownLengthContent(ActivityPubValidatorTests.EmptyOutbox)
            };
            response.Content.Headers.ContentType = new("application/activity+json");
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);
        var report = await new ActivityPubProbe(client, new ProbeOptions { MaxResponseBytes = 10 })
            .CheckOutboxAsync(new Uri("https://example.test/outbox"));
        Assert.Contains(report.Issues, issue => issue.Code == "AP-HTTP-SIZE");
        Assert.Equal(0, report.DocumentsChecked);
    }

    private sealed class ResponseHandler(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(cancellationToken);
    }

    private sealed class UnknownLengthContent(string json) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(Encoding.UTF8.GetBytes(json)).AsTask();
    }

    internal sealed class DocumentHandler : HttpMessageHandler
    {
        internal Dictionary<string, string> Documents { get; } = [];
        internal List<(string Method, string Accept)> Requests { get; } = [];
        internal string ContentType { get; init; } = "application/activity+json";
        internal HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add((request.Method.Method, request.Headers.Accept.ToString()));
            var found = Documents.TryGetValue(request.RequestUri!.PathAndQuery, out var json);
            var response = new HttpResponseMessage(found ? Status : HttpStatusCode.NotFound)
            {
                Content = new StringContent(json ?? "{}", Encoding.UTF8)
            };
            response.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(ContentType);
            return Task.FromResult(response);
        }
    }
}
