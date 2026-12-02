using System.Security.Claims;
using BadgeFed.Wallet.Identity;

namespace BadgeFed.Wallet.Services;

/// <summary>
/// Knows which identity providers are usable for verifying wallet profile links (driven by
/// what is configured in <c>appsettings.json</c>), how to derive a public profile URL from a
/// signed-in user's claims, and how to classify an arbitrary URL for iconography.
/// </summary>
public class WalletLinkService
{
    private readonly IConfiguration _configuration;

    public WalletLinkService(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public record ProviderInfo(string Key, string DisplayName);

    /// <summary>
    /// Providers that can be linked via the separate (non-destructive) OAuth verify flow.
    /// LinkedIn is only offered when its credentials are configured; Mastodon is always available
    /// because it registers an app per-instance on demand (no static credentials needed). The
    /// Mastodon profile a user signs in with is still captured automatically at login — this entry
    /// lets them additionally verify Mastodon accounts on other instances.
    /// </summary>
    public IReadOnlyList<ProviderInfo> GetVerifiableProviders()
    {
        var providers = new List<ProviderInfo>();

        var githubClientId = _configuration.GetSection("GitHubConfig")["ClientId"];
        if (!string.IsNullOrWhiteSpace(githubClientId))
        {
            providers.Add(new ProviderInfo("github", "GitHub"));
        }

        var linkedInClientId = _configuration.GetSection("LinkedInConfig")["ClientId"];
        if (!string.IsNullOrWhiteSpace(linkedInClientId))
        {
            providers.Add(new ProviderInfo("linkedin", "LinkedIn"));
        }

        providers.Add(new ProviderInfo("mastodon", "Mastodon"));

        return providers;
    }

    public bool IsProviderConfigured(string provider) =>
        GetVerifiableProviders().Any(p => string.Equals(p.Key, provider, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The external sign-in providers usable to log in to the wallet, driven by which
    /// credentials are present in <c>appsettings.json</c> (<c>GitHubConfig</c>,
    /// <c>LinkedInConfig</c>, <c>GoogleConfig</c>). Mastodon is offered separately and always
    /// available, so it is not included here.
    /// </summary>
    public IReadOnlyList<ProviderInfo> GetLoginProviders() =>
        WalletLoginExtensions.GetConfiguredProviders(_configuration)
            .Select(p => new ProviderInfo(p.Key, p.DisplayName))
            .ToList();

    /// <summary>
    /// Derives the public profile URL (and provider key) from the claims of the account the
    /// user signed in with, so their login identity becomes an automatically-verified link.
    /// </summary>
    public (string Provider, string Url)? CaptureLoginLink(ClaimsPrincipal principal)
    {
        // Wallet external login (GitHub/Google/LinkedIn). If the provider exposed a public
        // profile URL, turn it into an auto-verified link. If it didn't (e.g. LinkedIn without
        // the vanity URL, or Google without a public profile), skip rather than fall through to
        // the Mastodon heuristic below — which would mis-tag it and build a bogus URL.
        var loginProvider = principal.FindFirst(WalletLoginExtensions.LoginProviderClaim)?.Value;
        if (!string.IsNullOrEmpty(loginProvider))
        {
            var loginUrl = principal.FindFirst(WalletLoginExtensions.LoginUrlClaim)?.Value;
            return string.IsNullOrEmpty(loginUrl) ? null : (loginProvider, loginUrl);
        }

        // Mastodon (dynamic) — the default wallet login.
        var mastodonHost = principal.FindFirst("urn:mastodon:hostname")?.Value;
        var mastodonUser = principal.FindFirst("urn:mastodon:username")?.Value
            ?? principal.FindFirst(ClaimTypes.Name)?.Value;
        if (!string.IsNullOrEmpty(mastodonHost) && !string.IsNullOrEmpty(mastodonUser))
        {
            return ("mastodon", $"https://{mastodonHost}/@{mastodonUser}");
        }

        // LinkedIn (if BadgeFed's LinkedIn handler exposed a profile URL claim).
        var linkedInUrl = principal.FindFirst("urn:linkedin:profile_url")?.Value;
        if (!string.IsNullOrEmpty(linkedInUrl))
        {
            return ("linkedin", linkedInUrl);
        }

        return null;
    }

    /// <summary>Classifies a URL by host so the UI can show the right brand icon.</summary>
    public static string DetectProvider(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "link";
        }

        var host = uri.Host.ToLowerInvariant();
        return host switch
        {
            _ when host.Contains("linkedin.") => "linkedin",
            _ when host.Contains("github.") => "github",
            _ when host.Contains("instagram.") => "instagram",
            _ when host.Contains("twitter.") || host == "x.com" || host.EndsWith(".x.com") => "twitter",
            _ when host.Contains("facebook.") => "facebook",
            _ when host.Contains("youtube.") || host.Contains("youtu.be") => "youtube",
            // Fediverse profiles typically look like https://host/@user
            _ when uri.AbsolutePath.StartsWith("/@") => "mastodon",
            _ => "link",
        };
    }
}
