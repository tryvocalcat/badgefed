using System.Security.Claims;
using BadgeFed.Wallet.Identity;
using BadgeFed.Wallet.Models;
using BadgeFed.Wallet.Services;

namespace BadgeFed.Social;

public sealed class SocialIdentity(WalletDbService wallet, IConfiguration configuration)
{
    public bool Enabled => new FeatureFlags(configuration).Social;

    public bool CanPublish(ClaimsPrincipal principal) => Enabled && IsWalletProvider(principal);

    private static bool IsWalletProvider(ClaimsPrincipal principal) =>
        principal.Identity?.IsAuthenticated == true
        && (principal.FindFirstValue(WalletLoginExtensions.LoginProviderClaim),
            principal.FindFirstValue("urn:mastodon:hostname")) is ("github", "github.com") or ("linkedin", "linkedin.com");

    public WalletUser? Resolve(ClaimsPrincipal principal, string domain)
        => Enabled ? ResolveOwner(principal, domain) : null;

    public WalletUser? ResolveOwner(ClaimsPrincipal principal, string domain)
    {
        if (!IsWalletProvider(principal)) return null;
        var host = principal.FindFirstValue("urn:mastodon:hostname");
        var id = principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(id)) return null;
        return wallet.GetOrCreateFromExternalLogin(domain, id, host!,
            principal.FindFirstValue(WalletLoginExtensions.SlugSeedClaim) ?? id,
            principal.FindFirstValue(WalletLoginExtensions.DisplayNameClaim) ?? id,
            principal.FindFirstValue(WalletLoginExtensions.AvatarClaim));
    }

    public static string Actor(WalletUser user, string origin) => $"{origin}/@{user.Slug}";
}
