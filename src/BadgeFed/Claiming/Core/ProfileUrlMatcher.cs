namespace BadgeFed.Claiming.Core;

/// <summary>
/// Compares profile URLs loosely enough that the many ways people write the same profile
/// (<c>http</c> vs <c>https</c>, <c>www.</c> or country subdomains on LinkedIn, trailing slashes,
/// query strings, letter case) all resolve to the same key.
/// </summary>
public static class ProfileUrlMatcher
{
    /// <summary>
    /// Returns a canonical <c>host/path</c> key for <paramref name="url"/>, or <c>null</c> when
    /// it isn't an absolute http(s) URL.
    /// </summary>
    public static string? Normalize(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var value = url.Trim();
        if (!value.Contains("://", StringComparison.Ordinal))
        {
            value = "https://" + value;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            string.IsNullOrEmpty(uri.Host))
        {
            return null;
        }

        var host = NormalizeHost(uri.Host);
        var path = Uri.UnescapeDataString(uri.AbsolutePath).TrimEnd('/').ToLowerInvariant();

        return host + path;
    }

    /// <summary>The canonical host used by <see cref="Normalize"/>.</summary>
    public static string NormalizeHost(string host)
    {
        host = host.Trim().ToLowerInvariant();

        // LinkedIn serves the same profile from www. and country subdomains (uk., ca., ...).
        if (host == "linkedin.com" || host.EndsWith(".linkedin.com", StringComparison.Ordinal))
        {
            return "linkedin.com";
        }

        return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }

    public static bool IsMatch(string? a, string? b)
    {
        var left = Normalize(a);
        var right = Normalize(b);
        return left != null && right != null && string.Equals(left, right, StringComparison.Ordinal);
    }
}
