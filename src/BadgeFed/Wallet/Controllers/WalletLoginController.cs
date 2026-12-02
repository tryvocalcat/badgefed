using BadgeFed.Wallet.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BadgeFed.Wallet.Controllers;

/// <summary>
/// Starts the wallet's primary sign-in flow for the external providers (GitHub, LinkedIn,
/// Google). Each endpoint challenges the matching OAuth scheme registered by
/// <see cref="WalletLoginExtensions"/>, which signs the user into the main cookie and returns
/// them to <c>/wallet</c>. Mastodon login is handled by the existing dynamic-server route.
/// </summary>
[AllowAnonymous]
[Route("wallet/login")]
public class WalletLoginController : Controller
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<WalletLoginController> _logger;

    public WalletLoginController(IConfiguration configuration, ILogger<WalletLoginController> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    [HttpGet("{provider}")]
    public IActionResult Login(string provider, [FromQuery] string? returnUrl = null)
    {
        var match = WalletLoginExtensions.GetConfiguredProviders(_configuration)
            .FirstOrDefault(p => string.Equals(p.Key, provider, StringComparison.OrdinalIgnoreCase));

        if (match == null)
        {
            _logger.LogWarning("Wallet login requested for unconfigured provider '{Provider}'", provider);
            return Redirect("/wallet");
        }

        // Only honour local return URLs, so the login flow cannot be used as an open redirect.
        var redirectUri = Url.IsLocalUrl(returnUrl) ? returnUrl! : "/wallet";
        var properties = new AuthenticationProperties { RedirectUri = redirectUri };
        return Challenge(properties, match.Scheme);
    }

    [HttpGet("~/wallet/logout")]
    public async Task<IActionResult> Logout([FromQuery] string? returnUrl = null)
    {
        await HttpContext.SignOutAsync();
        return Redirect(Url.IsLocalUrl(returnUrl) ? returnUrl! : "/wallet");
    }
}
