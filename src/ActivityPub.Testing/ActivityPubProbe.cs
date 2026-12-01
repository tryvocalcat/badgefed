using System.Net.Http.Headers;
using System.Text.Json;

namespace ActivityPub.Testing;

/// <summary>
/// Read-only HTTP checks using an injected client. The caller owns the client and its
/// redirect, authentication, and network access policies. No inbox POSTs are sent.
/// </summary>
public sealed class ActivityPubProbe
{
    private readonly HttpClient _client;
    private readonly ProbeOptions _options;

    /// <summary>Creates a reusable probe without taking ownership of the HTTP client.</summary>
    /// <param name="client">Client or in-process test-server client.</param>
    /// <param name="options">Optional network bounds.</param>
    public ActivityPubProbe(HttpClient client, ProbeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
        _options = options ?? new ProbeOptions();
        _options.Validate();
    }

    /// <summary>Checks an actor and its advertised outbox, including bounded pagination.</summary>
    /// <param name="actorUri">Absolute HTTP(S) actor URL.</param>
    /// <param name="cancellationToken">Cancels all requests.</param>
    /// <returns>Combined transport and document diagnostics.</returns>
    public async Task<ValidationReport> CheckActorAsync(Uri actorUri, CancellationToken cancellationToken = default)
    {
        ValidateUri(actorUri);
        var state = new ProbeState();
        var actor = await FetchAsync(actorUri, DocumentKind.Actor, state, cancellationToken);
        if (actor is { } document && document.ValueKind == JsonValueKind.Object
            && document.TryGetProperty("outbox", out var outbox)
            && ActivityPubValidator.IsHttpUri(ActivityPubValidator.Reference(outbox)))
            await CheckOutboxAsync(new Uri(ActivityPubValidator.Reference(outbox)!), state, cancellationToken);
        return state.Report();
    }

    /// <summary>Checks an outbox and bounded linked pages and activities.</summary>
    /// <param name="outboxUri">Absolute HTTP(S) outbox URL.</param>
    /// <param name="cancellationToken">Cancels all requests.</param>
    /// <returns>Combined transport and document diagnostics.</returns>
    public async Task<ValidationReport> CheckOutboxAsync(Uri outboxUri, CancellationToken cancellationToken = default)
    {
        ValidateUri(outboxUri);
        var state = new ProbeState();
        await CheckOutboxAsync(outboxUri, state, cancellationToken);
        return state.Report();
    }

    private async Task CheckOutboxAsync(Uri root, ProbeState state, CancellationToken cancellationToken)
    {
        HashSet<Uri> visited = [];
        var pending = root;
        var collectionId = root.AbsoluteUri;
        var fetchedItems = 0;
        var limitReported = false;
        for (var page = 0; pending is not null; page++)
        {
            if (!visited.Add(pending))
            {
                state.Add("AP-PAGING-CYCLE", pending, "Pagination links revisit an earlier page.");
                return;
            }
            if (page == _options.MaxPages)
            {
                state.Add("AP-LIMIT-PAGES", pending, $"Stopped after {_options.MaxPages} collection documents.", IssueSeverity.Warning);
                return;
            }
            var content = await FetchAsync(pending, DocumentKind.Outbox, state, cancellationToken);
            if (content is not { ValueKind: JsonValueKind.Object } document)
                return;
            if (page == 0 && ActivityPubValidator.String(document, "type") == "OrderedCollectionPage"
                && document.TryGetProperty("partOf", out var collection)
                && ActivityPubValidator.IsHttpUri(ActivityPubValidator.Reference(collection)))
                collectionId = ActivityPubValidator.Reference(collection)!;
            if (document.TryGetProperty("partOf", out var partOf)
                && ActivityPubValidator.Reference(partOf) is { } parent && parent != collectionId)
                state.Add("AP-PAGING-PARENT", pending, $"Page partOf must identify the outbox '{collectionId}'.");
            if (document.TryGetProperty("orderedItems", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object && ActivityPubValidator.String(item, "type") != "Link")
                        continue;
                    var reference = ActivityPubValidator.Reference(item);
                    if (!ActivityPubValidator.IsHttpUri(reference))
                        continue;
                    if (fetchedItems == _options.MaxItems)
                    {
                        if (!limitReported)
                            state.Add("AP-LIMIT-ITEMS", pending, $"Stopped fetching activities after {_options.MaxItems} references.", IssueSeverity.Warning);
                        limitReported = true;
                        continue;
                    }
                    fetchedItems++;
                    await FetchAsync(new Uri(reference!), DocumentKind.Activity, state, cancellationToken);
                }
            }
            JsonElement link;
            pending = document.TryGetProperty(page == 0 ? "first" : "next", out link)
                && ActivityPubValidator.IsHttpUri(ActivityPubValidator.Reference(link))
                    ? new Uri(ActivityPubValidator.Reference(link)!) : null;
            // A directly supplied page uses next, not first.
            if (pending is null && page == 0 && document.TryGetProperty("next", out link)
                && ActivityPubValidator.IsHttpUri(ActivityPubValidator.Reference(link)))
                pending = new Uri(ActivityPubValidator.Reference(link)!);
        }
    }

    private async Task<JsonElement?> FetchAsync(Uri uri, DocumentKind kind, ProbeState state, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.RequestTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("application/activity+json");
            request.Headers.Accept.ParseAdd("application/ld+json; profile=\"https://www.w3.org/ns/activitystreams\"");
            request.Headers.UserAgent.ParseAdd("ActivityPub.Testing/1.0");
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                state.Add("AP-HTTP-STATUS", uri, $"GET returned {(int)response.StatusCode} ({response.ReasonPhrase}).");
                return null;
            }
            if (!IsActivityContentType(response.Content.Headers.ContentType))
                state.Add("AP-HTTP-CONTENT-TYPE", uri, "Return application/activity+json or application/ld+json with the ActivityStreams profile.");
            if (response.Content.Headers.ContentLength > _options.MaxResponseBytes)
            {
                state.Add("AP-HTTP-SIZE", uri, $"Response exceeds {_options.MaxResponseBytes} bytes.");
                return null;
            }
            using var body = new MemoryStream();
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
            {
                if (body.Length + read > _options.MaxResponseBytes)
                {
                    state.Add("AP-HTTP-SIZE", uri, $"Response exceeds {_options.MaxResponseBytes} bytes.");
                    return null;
                }
                body.Write(buffer, 0, read);
            }
            body.Position = 0;
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: timeout.Token);
            state.DocumentsChecked++;
            state.Issues.AddRange(ActivityPubValidator.Validate(document.RootElement, kind).Issues
                .Select(issue => issue with { Path = $"{uri} {issue.Path}" }));
            return document.RootElement.Clone();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            state.Add("AP-HTTP-TIMEOUT", uri, "Request timed out. Check connectivity or increase the timeout.");
        }
        catch (HttpRequestException exception)
        {
            state.Add("AP-HTTP-NETWORK", uri, exception.Message);
        }
        catch (IOException exception)
        {
            state.Add("AP-HTTP-IO", uri, exception.Message);
        }
        catch (JsonException exception)
        {
            state.Add("AP-JSON", uri, $"Invalid JSON: {exception.Message}");
        }
        return null;
    }

    private static bool IsActivityContentType(MediaTypeHeaderValue? type) =>
        string.Equals(type?.MediaType, "application/activity+json", StringComparison.OrdinalIgnoreCase)
        || (type is not null && string.Equals(type.MediaType, "application/ld+json", StringComparison.OrdinalIgnoreCase)
            && type.Parameters.Any(parameter => parameter.Name.Equals("profile", StringComparison.OrdinalIgnoreCase)
                && (parameter.Value ?? "").Trim('"').Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Contains("https://www.w3.org/ns/activitystreams", StringComparer.Ordinal)));

    private static void ValidateUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || !ActivityPubValidator.IsHttpUri(uri.AbsoluteUri))
            throw new ArgumentException("Use an absolute HTTP(S) URL.", nameof(uri));
    }

    private sealed class ProbeState
    {
        internal List<ValidationIssue> Issues { get; } = [];
        internal int DocumentsChecked { get; set; }
        internal ValidationReport Report() => new(Issues.AsReadOnly(), DocumentsChecked);
        internal void Add(string code, Uri uri, string message, IssueSeverity severity = IssueSeverity.Error) =>
            Issues.Add(new(code, severity, uri.ToString(), message, ActivityPubValidator.ActivityPubSpec + "#retrieving-objects"));
    }
}
