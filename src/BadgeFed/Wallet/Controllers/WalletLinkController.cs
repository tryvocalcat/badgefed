using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using BadgeFed.Wallet.Identity;
using BadgeFed.Wallet.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BadgeFed.Wallet.Controllers;

/// <summary>
/// Drives the non-destructive OAuth "verify this profile link" flow for wallet users.
/// See <see cref="WalletLinkVerificationExtensions"/> for why a separate sign-in scheme is used.
/// Mastodon is handled here directly (rather than as a pre-registered OAuth scheme) because each
/// instance is its own federated authorization server — see <see cref="WalletMastodonVerificationService"/>.
/// </summary>
[Authorize]
[Route("wallet/links")]
public class WalletLinkController : Controller
{
    private const string MastodonProvider = "mastodon";
    private const string MastodonStateCookie = "wallet-mastodon-verify";

    private readonly WalletDbService _db;
    private readonly WalletLinkService _linkService;
    private readonly WalletMastodonVerificationService _mastodonVerify;
    private readonly ILogger<WalletLinkController> _logger;

    public WalletLinkController(
        WalletDbService db,
        WalletLinkService linkService,
        WalletMastodonVerificationService mastodonVerify,
        ILogger<WalletLinkController> logger)
    {
        _db = db;
        _linkService = linkService;
        _mastodonVerify = mastodonVerify;
        _logger = logger;
    }

    /// <summary>Starts verification by challenging the provider's dedicated wallet OAuth scheme.</summary>
    [HttpGet("verify/{provider}")]
    public async Task<IActionResult> Verify(string provider, string? server)
    {
        if (string.Equals(provider, MastodonProvider, StringComparison.OrdinalIgnoreCase))
        {
            return await StartMastodonVerificationAsync(server);
        }

        if (!_linkService.IsProviderConfigured(provider))
        {
            return Redirect("/wallet");
        }

        var properties = new AuthenticationProperties
        {
            RedirectUri = $"/wallet/links/callback?provider={Uri.EscapeDataString(provider)}",
        };

        return Challenge(properties, $"wallet-{provider}");
    }

    /// <summary>
    /// Registers (or reuses) an OAuth app on the user's Mastodon instance and redirects them there
    /// to authorize. A CSRF nonce and the chosen instance are stored in a short-lived cookie so the
    /// callback can validate the round-trip and trust the instance without reading it from the
    /// redirect back.
    /// </summary>
    private async Task<IActionResult> StartMastodonVerificationAsync(string? server)
    {
        var host = NormalizeMastodonHost(server);
        if (host == null)
        {
            return Redirect("/wallet");
        }

        var scheme = Request.Scheme;
        var redirectUri = $"{scheme}://{Request.Host}/wallet/links/mastodon-callback";
        var website = $"{scheme}://{Request.Host}";

        try
        {
            var (clientId, _) = await _mastodonVerify.RegisterOrGetAppAsync(host, redirectUri, website, HttpContext.RequestAborted);

            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            Response.Cookies.Append(MastodonStateCookie, $"{nonce}|{host}", new CookieOptions
            {
                HttpOnly = true,
                Secure = Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Expires = DateTimeOffset.UtcNow.AddMinutes(10),
                Path = "/wallet/links",
            });

            var authUrl = _mastodonVerify.BuildAuthorizationUrl(host, clientId, redirectUri, nonce);
            return Redirect(authUrl);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to start Mastodon verification for {Host}", host);
            return Redirect("/wallet");
        }
    }

    /// <summary>
    /// Handles the redirect back from the user's Mastodon instance, validates the CSRF nonce, and
    /// records the verified profile URL for the still-signed-in wallet user.
    /// </summary>
    [HttpGet("mastodon-callback")]
    public async Task<IActionResult> MastodonCallback(string? code, string? state)
    {
        var cookie = Request.Cookies[MastodonStateCookie];
        Response.Cookies.Delete(MastodonStateCookie, new CookieOptions { Path = "/wallet/links" });

        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state) || string.IsNullOrWhiteSpace(cookie))
        {
            _logger.LogWarning("Mastodon verification callback missing code/state/cookie");
            return Redirect("/wallet");
        }

        var parts = cookie.Split('|', 2);
        if (parts.Length != 2 ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(parts[0])))
        {
            _logger.LogWarning("Mastodon verification callback failed CSRF nonce validation");
            return Redirect("/wallet");
        }

        var host = parts[1];
        var scheme = Request.Scheme;
        var redirectUri = $"{scheme}://{Request.Host}/wallet/links/mastodon-callback";
        var website = $"{scheme}://{Request.Host}";

        var user = ResolveCurrentWalletUser();
        if (user == null)
        {
            return Redirect("/wallet");
        }

        try
        {
            var (clientId, clientSecret) = await _mastodonVerify.RegisterOrGetAppAsync(host, redirectUri, website, HttpContext.RequestAborted);
            var profileUrl = await _mastodonVerify.ResolveProfileUrlAsync(host, clientId, clientSecret, code, redirectUri, HttpContext.RequestAborted);

            if (!string.IsNullOrWhiteSpace(profileUrl))
            {
                _db.AddLink(user.Id, profileUrl, MastodonProvider, verified: true);
                _logger.LogInformation("Wallet {Slug} verified Mastodon link {Url}", user.Slug, profileUrl);
            }
            else
            {
                _logger.LogWarning("Mastodon verification for {Host} did not yield a profile URL", host);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Mastodon verification callback failed for {Host}", host);
        }

        return Redirect("/wallet");
    }

    /// <summary>Reduces user input to a bare, valid instance hostname (e.g. <c>mastodon.social</c>).</summary>
    private static string? NormalizeMastodonHost(string? server)
    {
        if (string.IsNullOrWhiteSpace(server))
        {
            return null;
        }

        var host = server.Trim()
            .Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase);

        // Take the host portion of a full handle (@user@host) or a path (host/@user).
        host = host.Split('/')[0];
        if (host.Contains('@'))
        {
            host = host.Split('@').Last();
        }

        host = host.Trim().TrimEnd('/');

        return Uri.CheckHostName(host) == UriHostNameType.Unknown ? null : host;
    }

    /// <summary>
    /// Reads the verified profile URL from the temporary external cookie, records it against the
    /// still-signed-in wallet user, then discards the temporary cookie.
    /// </summary>
    [HttpGet("callback")]
    public async Task<IActionResult> Callback(string? provider)
    {
        var result = await HttpContext.AuthenticateAsync(WalletLinkVerificationExtensions.ExternalScheme);
        var externalPrincipal = result.Principal;

        _logger.LogInformation("Wallet link callback: provider={Provider} externalAuth={Succeeded} claims=[{Claims}]",
            provider,
            result.Succeeded,
            externalPrincipal == null ? "" : string.Join(", ", externalPrincipal.Claims.Select(c => $"{c.Type}={c.Value}")));

        var profileUrl = externalPrincipal?.FindFirst(WalletLinkVerificationExtensions.ProfileUrlClaim)?.Value;

        var user = ResolveCurrentWalletUser();
        _logger.LogInformation("Wallet link callback: resolvedUser={User} profileUrl={ProfileUrl}",
            user?.Slug ?? "<null>", profileUrl ?? "<null>");

        if (user != null && !string.IsNullOrWhiteSpace(profileUrl))
        {
            var providerKey = string.IsNullOrWhiteSpace(provider)
                ? WalletLinkService.DetectProvider(profileUrl)
                : provider;
            _db.AddLink(user.Id, profileUrl, providerKey, verified: true);
            _logger.LogInformation("Wallet {Slug} verified {Provider} link {Url}", user.Slug, providerKey, profileUrl);
        }
        else
        {
            _logger.LogWarning("Wallet link verification did not yield a profile URL (provider {Provider})", provider);
        }

        // Discard the temporary external identity.
        await HttpContext.SignOutAsync(WalletLinkVerificationExtensions.ExternalScheme);

        return Redirect("/wallet");
    }

    private Models.WalletUser? ResolveCurrentWalletUser()
    {
        var username = User.FindFirst(ClaimTypes.Name)?.Value
            ?? User.FindFirst("urn:mastodon:username")?.Value;
        var hostname = User.FindFirst("urn:mastodon:hostname")?.Value;

        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(hostname))
        {
            return null;
        }

        var domain = Request.Host.Host;
        return _db.GetOrCreateFromMastodon(domain, username, hostname, displayName: username, avatarUrl: null);
    }
}
