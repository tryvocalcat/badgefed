namespace BadgeFed.Wallet.Models;

/// <summary>
/// A wallet user (badge "receiver"). This is intentionally separate from BadgeFed's core
/// issuer/admin <c>Actor</c>/user system: wallet users live in their own SQLite database
/// (see <see cref="Services.WalletDbService"/>) and only ever receive and display badges.
/// Each wallet user is a first-class ActivityPub actor at <c>/@{slug}</c> so issuers can
/// deliver badges to their inbox.
/// </summary>
public class WalletUser
{
    public long Id { get; set; }

    /// <summary>Host the wallet user belongs to (supports multi-domain deployments).</summary>
    public string Domain { get; set; } = string.Empty;

    /// <summary>URL/handle slug, e.g. the <c>alice</c> in <c>/@alice</c>.</summary>
    public string Slug { get; set; } = string.Empty;

    public string? DisplayName { get; set; }
    public string? Bio { get; set; }
    public string? AvatarUrl { get; set; }

    /// <summary>Mastodon username used to sign in (unified auth with the rest of BadgeFed).</summary>
    public string? MastodonUser { get; set; }

    /// <summary>Mastodon server/host used to sign in.</summary>
    public string? MastodonServer { get; set; }

    /// <summary>RSA public key (PEM) published in the actor document for ActivityPub.</summary>
    public string PublicKeyPem { get; set; } = string.Empty;

    /// <summary>RSA private key (PEM) used to sign outbound ActivityPub requests.</summary>
    public string PrivateKeyPem { get; set; } = string.Empty;

    /// <summary>
    /// Whether the user has opted in to using this login as a single sign-on identity for the
    /// federated GoToSocial instance via the OIDC broker (see
    /// <c>BadgeFed.Oidc</c>). Off by default; the user activates it explicitly.
    /// </summary>
    public bool SocialActivated { get; set; }

    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }

    /// <summary>The fediverse address, e.g. <c>@alice@example.com</c>.</summary>
    public string FediverseHandle => $"@{Slug}@{Domain}";
}
