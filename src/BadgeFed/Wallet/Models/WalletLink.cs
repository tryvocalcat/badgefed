namespace BadgeFed.Wallet.Models;

/// <summary>
/// A profile link shown on a wallet user's public profile (e.g. their LinkedIn, GitHub,
/// Mastodon or Instagram page). Links can be <see cref="Verified"/> — meaning the user proved
/// ownership by signing in with that provider — or unverified (a URL they simply typed).
/// Verified links are the identities BadgeFed issuers can target when granting badges.
/// </summary>
public class WalletLink
{
    public long Id { get; set; }

    public long WalletUserId { get; set; }

    /// <summary>
    /// Provider key used for iconography and verification, e.g. <c>mastodon</c>, <c>linkedin</c>,
    /// <c>github</c>, <c>instagram</c>. Null/empty for a generic custom link.
    /// </summary>
    public string? Provider { get; set; }

    public string Url { get; set; } = string.Empty;

    /// <summary>True when ownership was proven via OAuth sign-in with the provider.</summary>
    public bool Verified { get; set; }

    public DateTime CreatedUtc { get; set; }
}
