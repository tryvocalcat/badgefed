namespace BadgeFed.Oidc;

/// <summary>
/// Configuration for the CommunityCredentials OpenID Connect broker (fork feature). Bound from
/// the <c>OidcConfig</c> section of <c>appsettings.json</c>. When the section is absent or
/// <see cref="Enabled"/> is <c>false</c>, the OIDC provider is not registered and the app behaves
/// exactly as upstream.
///
/// The broker lets external relying parties (currently our GoToSocial instance) sign users in with
/// their existing wallet login (GitHub / LinkedIn / Google / Mastodon). CommunityCredentials holds
/// no local passwords — it re-issues a signed OIDC identity derived from the immutable wallet
/// identity pair (external id + provider host).
/// </summary>
public class OidcConfig
{
    /// <summary>Master switch. When false, the OIDC broker is not wired up at all.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Public issuer URL advertised in the discovery document, e.g.
    /// <c>https://communitycredentials.org</c>. Must exactly match the relying party's
    /// <c>oidc-issuer</c> setting. When empty, OpenIddict infers it from the incoming request.
    /// </summary>
    public string? Issuer { get; set; }

    /// <summary>
    /// Domain used to mint stable synthetic emails (<c>{hash}@{SyntheticEmailDomain}</c>) for
    /// relying parties (like GoToSocial) that require a unique, non-empty email. Should be a
    /// domain we control / a mail sink, since these addresses never receive mail.
    /// </summary>
    public string SyntheticEmailDomain { get; set; } = "wallet.communitycredentials.org";

    /// <summary>The registered relying-party clients (currently just GoToSocial).</summary>
    public List<OidcClientConfig> Clients { get; set; } = new();

    /// <summary>
    /// Optional path to a PKCS#12 (.pfx) certificate used to sign and encrypt tokens. When unset,
    /// persistent RSA keys are generated once and stored next to the wallet database, which is
    /// sufficient for a single-node deployment.
    /// </summary>
    public string? CertificatePath { get; set; }

    /// <summary>Password for <see cref="CertificatePath"/>, if the .pfx is protected.</summary>
    public string? CertificatePassword { get; set; }
}

/// <summary>A single OIDC relying-party (client) registration.</summary>
public class OidcClientConfig
{
    /// <summary>The <c>client_id</c> the relying party authenticates with (e.g. <c>gotosocial</c>).</summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>The <c>client_secret</c> shared with the relying party. Required (confidential client).</summary>
    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>Human-friendly name shown in logs / consent.</summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// The exact allowed redirect URI(s), e.g. <c>https://social.vocalcat.com/auth/callback</c>.
    /// Only these are accepted at the authorization endpoint.
    /// </summary>
    public List<string> RedirectUris { get; set; } = new();

    /// <summary>Optional allowed post-logout redirect URIs.</summary>
    public List<string> PostLogoutRedirectUris { get; set; } = new();
}
