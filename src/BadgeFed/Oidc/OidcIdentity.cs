using System.Security.Cryptography;
using System.Text;
using BadgeFed.Wallet.Models;

namespace BadgeFed.Oidc;

/// <summary>
/// Maps an immutable wallet identity to the stable OpenID Connect claims handed to relying parties.
///
/// The <c>sub</c> and synthetic <c>email</c> are derived purely from the provider identity pair
/// (<see cref="WalletUser.MastodonUser"/> = external id, <see cref="WalletUser.MastodonServer"/> =
/// provider host) — never from the autoincrement <see cref="WalletUser.Id"/>. This guarantees the
/// identity survives a full rebuild of <c>wallet.db</c>: as long as the user signs in with the same
/// upstream provider, GoToSocial (which correlates on <c>sub</c>) keeps matching the same account.
/// </summary>
public static class OidcIdentity
{
    /// <summary>
    /// Canonical, DB-independent identity key: <c>{providerHost}|{externalId}</c> (host lowercased).
    /// Used verbatim as the OIDC <c>sub</c>.
    /// </summary>
    public static string CanonicalKey(string externalId, string providerHost)
        => $"{providerHost.Trim().ToLowerInvariant()}|{externalId.Trim()}";

    /// <summary>The stable OIDC subject identifier for a wallet user.</summary>
    public static string Subject(WalletUser user)
        => CanonicalKey(user.MastodonUser ?? string.Empty, user.MastodonServer ?? string.Empty);

    /// <summary>
    /// A stable, unique, email-safe synthetic address derived from the canonical key. GoToSocial
    /// requires a non-empty unique email to create a user; this never receives mail. The local
    /// part is a truncated SHA-256 hex of the canonical key, so it is reproducible after a DB
    /// rebuild and cannot collide across distinct provider identities.
    /// </summary>
    public static string SyntheticEmail(WalletUser user, string domain)
    {
        var canonical = Subject(user);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        var local = Convert.ToHexString(hash).ToLowerInvariant()[..32];
        return $"{local}@{domain}";
    }
}
