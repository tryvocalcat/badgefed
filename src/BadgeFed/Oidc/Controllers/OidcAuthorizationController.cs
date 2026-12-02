using System.Security.Claims;
using BadgeFed.Wallet.Identity;
using BadgeFed.Wallet.Models;
using BadgeFed.Wallet.Services;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace BadgeFed.Oidc.Controllers;

/// <summary>
/// Implements the OpenID Connect authorization, token and userinfo endpoints for the broker. The
/// broker never authenticates the user directly: it reuses the wallet's main cookie (populated by
/// GitHub / LinkedIn / Google / Mastodon login) and re-issues a signed OIDC identity whose
/// <c>sub</c> and synthetic <c>email</c> are derived from the immutable wallet identity pair. See
/// <see cref="OidcIdentity"/>.
/// </summary>
// Retained broker code is not an active endpoint after retiring the GoToSocial bridge.
[NonController]
public class OidcAuthorizationController : Controller
{
    private readonly WalletDbService _db;
    private readonly OidcConfig _config;
    private readonly ILogger<OidcAuthorizationController> _logger;

    public OidcAuthorizationController(WalletDbService db, OidcConfig config, ILogger<OidcAuthorizationController> logger)
    {
        _db = db;
        _config = config;
        _logger = logger;
    }

    [AllowAnonymous]
    [HttpGet("~/connect/authorize")]
    [HttpPost("~/connect/authorize")]
    public async Task<IActionResult> Authorize()
    {
        var request = HttpContext.GetOpenIddictServerRequest()
            ?? throw new InvalidOperationException("The OpenID Connect request cannot be retrieved.");

        // Reuse the wallet's main cookie. If the user has not signed in yet, bounce them through
        // the existing wallet login and come straight back to this authorize URL.
        var result = await HttpContext.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        if (result?.Succeeded != true || result.Principal?.Identity?.IsAuthenticated != true)
        {
            return Redirect($"/wallet?returnUrl={Uri.EscapeDataString(CurrentUrl())}");
        }

        var user = ResolveWalletUser(result.Principal);
        if (user == null)
        {
            _logger.LogWarning("OIDC authorize: authenticated principal did not resolve to a wallet user.");
            return Redirect($"/wallet?returnUrl={Uri.EscapeDataString(CurrentUrl())}");
        }

        // Opt-in gate: the user must have activated federated social sign-on.
        if (!user.SocialActivated)
        {
            return Redirect($"/wallet/social?returnUrl={Uri.EscapeDataString(CurrentUrl())}");
        }

        // The user is completing the flow for a real relying party, so their account is being
        // provisioned there now — record its profile URL as a verified wallet link (idempotent).
        RecordSocialProfileLink(user, request);

        var principal = BuildPrincipal(user, request.GetScopes());
        return SignIn(principal, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    // Derives the relying party's public profile URL from the request's own redirect URI host
    // (e.g. https://social.example/@slug) and stores it as a verified link on the wallet user.
    private void RecordSocialProfileLink(WalletUser user, OpenIddictRequest request)
    {
        if (string.IsNullOrEmpty(request.RedirectUri) ||
            !Uri.TryCreate(request.RedirectUri, UriKind.Absolute, out var redirect))
        {
            return;
        }

        var profileUrl = $"https://{redirect.Host}/@{user.Slug}";
        _db.AddLink(user.Id, profileUrl, "mastodon", verified: true);
    }

    [AllowAnonymous]
    [HttpPost("~/connect/token")]
    public async Task<IActionResult> Exchange()
    {
        var request = HttpContext.GetOpenIddictServerRequest()
            ?? throw new InvalidOperationException("The OpenID Connect request cannot be retrieved.");

        if (!request.IsAuthorizationCodeGrantType())
        {
            return Forbid(
                authenticationSchemes: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme,
                properties: new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.UnsupportedGrantType,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] =
                        "Only the authorization code grant type is supported."
                }));
        }

        // Recover the identity established at the authorization endpoint and stored in the code.
        var result = await HttpContext.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        var principal = result?.Principal;
        if (principal == null)
        {
            return Forbid(
                authenticationSchemes: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme,
                properties: new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidGrant,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] =
                        "The authorization code is no longer valid."
                }));
        }

        // Re-apply claim destinations so they flow into the freshly issued tokens.
        foreach (var claim in principal.Claims)
        {
            claim.SetDestinations(GetDestinations(claim, principal));
        }

        return SignIn(principal, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    [HttpGet("~/connect/userinfo")]
    [HttpPost("~/connect/userinfo")]
    [Authorize(AuthenticationSchemes = OpenIddictServerAspNetCoreDefaults.AuthenticationScheme)]
    public IActionResult UserInfo()
    {
        var claims = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            [Claims.Subject] = User.GetClaim(Claims.Subject) ?? string.Empty
        };

        if (User.HasScope(Scopes.Email))
        {
            var email = User.GetClaim(Claims.Email);
            if (!string.IsNullOrEmpty(email))
            {
                claims[Claims.Email] = email;
                claims[Claims.EmailVerified] = true;
            }
        }

        if (User.HasScope(Scopes.Profile))
        {
            var name = User.GetClaim(Claims.Name);
            if (!string.IsNullOrEmpty(name))
            {
                claims[Claims.Name] = name;
            }

            var preferredUsername = User.GetClaim(Claims.PreferredUsername);
            if (!string.IsNullOrEmpty(preferredUsername))
            {
                claims[Claims.PreferredUsername] = preferredUsername;
            }

            var picture = User.GetClaim(Claims.Picture);
            if (!string.IsNullOrEmpty(picture))
            {
                claims[Claims.Picture] = picture;
            }
        }

        return Ok(claims);
    }

    private ClaimsPrincipal BuildPrincipal(WalletUser user, IEnumerable<string> requestedScopes)
    {
        var identity = new ClaimsIdentity(
            authenticationType: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme,
            nameType: Claims.Name,
            roleType: Claims.Role);

        identity.SetClaim(Claims.Subject, OidcIdentity.Subject(user));
        identity.SetClaim(Claims.Email, OidcIdentity.SyntheticEmail(user, _config.SyntheticEmailDomain));
        identity.SetClaim(Claims.EmailVerified, true);
        identity.SetClaim(Claims.Name, user.DisplayName ?? user.Slug);
        identity.SetClaim(Claims.PreferredUsername, user.Slug);

        if (!string.IsNullOrWhiteSpace(user.AvatarUrl))
        {
            identity.SetClaim(Claims.Picture, user.AvatarUrl);
        }

        var principal = new ClaimsPrincipal(identity);

        // Only grant the scopes the client asked for, intersected with what we support.
        var granted = requestedScopes
            .Where(s => s is Scopes.OpenId or Scopes.Email or Scopes.Profile)
            .ToArray();
        principal.SetScopes(granted);

        foreach (var claim in principal.Claims)
        {
            claim.SetDestinations(GetDestinations(claim, principal));
        }

        return principal;
    }

    private WalletUser? ResolveWalletUser(ClaimsPrincipal principal)
    {
        var username = principal.FindFirst(ClaimTypes.Name)?.Value
            ?? principal.FindFirst("urn:mastodon:username")?.Value;
        var hostname = principal.FindFirst("urn:mastodon:hostname")?.Value;

        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(hostname))
        {
            return null;
        }

        var domain = HttpContext.Request.Host.Host;
        var slugSeed = principal.FindFirst(WalletLoginExtensions.SlugSeedClaim)?.Value ?? username;
        var displayName = principal.FindFirst(WalletLoginExtensions.DisplayNameClaim)?.Value ?? username;
        var avatar = principal.FindFirst(WalletLoginExtensions.AvatarClaim)?.Value;

        return _db.GetOrCreateFromExternalLogin(domain, username, hostname, slugSeed, displayName, avatar);
    }

    private string CurrentUrl()
        => Request.PathBase + Request.Path + Request.QueryString;

    private static IEnumerable<string> GetDestinations(Claim claim, ClaimsPrincipal principal)
    {
        switch (claim.Type)
        {
            case Claims.Name:
            case Claims.PreferredUsername:
            case Claims.Picture:
                yield return Destinations.AccessToken;
                if (principal.HasScope(Scopes.Profile))
                {
                    yield return Destinations.IdentityToken;
                }
                yield break;

            case Claims.Email:
            case Claims.EmailVerified:
                yield return Destinations.AccessToken;
                if (principal.HasScope(Scopes.Email))
                {
                    yield return Destinations.IdentityToken;
                }
                yield break;

            case Claims.Subject:
                yield return Destinations.AccessToken;
                yield return Destinations.IdentityToken;
                yield break;

            default:
                yield return Destinations.AccessToken;
                yield break;
        }
    }
}
