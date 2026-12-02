namespace BadgeFed.Services;

public static class HttpClientUserAgent
{
    public const string Value = "BadgeFed/1.0 (+https://badgefed.org)";

    public static void EnsurePresent(HttpClient client)
    {
        if (client.DefaultRequestHeaders.UserAgent.Count == 0)
            client.DefaultRequestHeaders.UserAgent.ParseAdd(Value);
    }
}