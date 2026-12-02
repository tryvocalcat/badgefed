using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace BadgeFed.Wallet.Services;

/// <summary>
/// Drives the non-destructive "prove I own this Mastodon profile" verification flow for wallet
/// users. Unlike the single-tenant OAuth providers (LinkedIn/GitHub/Google) registered in
/// <see cref="Identity.WalletLinkVerificationExtensions"/>, Mastodon is federated: every instance
/// is its own OAuth authorization server and needs a per-instance app registration. This service
/// registers (and caches) an app per instance, builds the authorization URL, and exchanges the
/// returned code for the account's canonical profile URL — all without touching the wallet user's
/// existing sign-in session.
/// </summary>
public class WalletMastodonVerificationService
{
    // verify_credentials only needs read access to the account.
    private const string Scopes = "read:accounts";

    // OAuth apps registered per (instance, redirect URI). Registering a new app on every verify
    // would be wasteful, so keep the credentials for the lifetime of the process.
    private static readonly ConcurrentDictionary<string, (string ClientId, string ClientSecret)> AppCache = new();

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<WalletMastodonVerificationService> _logger;

    public WalletMastodonVerificationService(
        IHttpClientFactory httpClientFactory,
        ILogger<WalletMastodonVerificationService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>
    /// Registers (or returns a cached) OAuth application for <paramref name="host"/> that redirects
    /// back to <paramref name="redirectUri"/>.
    /// </summary>
    public async Task<(string ClientId, string ClientSecret)> RegisterOrGetAppAsync(
        string host, string redirectUri, string website, CancellationToken cancellationToken = default)
    {
        var cacheKey = $"{host}|{redirectUri}";
        if (AppCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var client = _httpClientFactory.CreateClient();
        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("client_name", "BadgeFed Wallet"),
            new KeyValuePair<string, string>("redirect_uris", redirectUri),
            new KeyValuePair<string, string>("scopes", Scopes),
            new KeyValuePair<string, string>("website", website),
        });

        var response = await client.PostAsync($"https://{host}/api/v1/apps", content, cancellationToken);
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var clientId = doc.RootElement.GetProperty("client_id").GetString();
        var clientSecret = doc.RootElement.GetProperty("client_secret").GetString();

        if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
        {
            throw new InvalidOperationException($"Mastodon app registration for {host} returned no credentials.");
        }

        var credentials = (clientId, clientSecret);
        AppCache[cacheKey] = credentials;
        return credentials;
    }

    /// <summary>Builds the instance's authorization URL for the verification challenge.</summary>
    public string BuildAuthorizationUrl(string host, string clientId, string redirectUri, string state)
    {
        var query = new Dictionary<string, string?>
        {
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["response_type"] = "code",
            ["scope"] = Scopes,
            ["state"] = state,
        };

        return QueryHelpers.AddQueryString($"https://{host}/oauth/authorize", query);
    }

    /// <summary>
    /// Exchanges the authorization <paramref name="code"/> for an access token and returns the
    /// account's canonical profile URL (the <c>url</c> field of <c>verify_credentials</c>), or
    /// <c>null</c> if verification failed.
    /// </summary>
    public async Task<string?> ResolveProfileUrlAsync(
        string host, string clientId, string clientSecret, string code, string redirectUri,
        CancellationToken cancellationToken = default)
    {
        var client = _httpClientFactory.CreateClient();

        var tokenContent = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("grant_type", "authorization_code"),
            new KeyValuePair<string, string>("client_id", clientId),
            new KeyValuePair<string, string>("client_secret", clientSecret),
            new KeyValuePair<string, string>("redirect_uri", redirectUri),
            new KeyValuePair<string, string>("code", code),
            new KeyValuePair<string, string>("scope", Scopes),
        });

        var tokenResponse = await client.PostAsync($"https://{host}/oauth/token", tokenContent, cancellationToken);
        if (!tokenResponse.IsSuccessStatusCode)
        {
            _logger.LogWarning("Mastodon token exchange for {Host} failed with status {Status}", host, (int)tokenResponse.StatusCode);
            return null;
        }

        using var tokenDoc = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync(cancellationToken));
        var accessToken = tokenDoc.RootElement.TryGetProperty("access_token", out var tokenEl)
            ? tokenEl.GetString()
            : null;

        if (string.IsNullOrEmpty(accessToken))
        {
            _logger.LogWarning("Mastodon token exchange for {Host} returned no access_token", host);
            return null;
        }

        var request = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/api/v1/accounts/verify_credentials");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var accountResponse = await client.SendAsync(request, cancellationToken);
        if (!accountResponse.IsSuccessStatusCode)
        {
            _logger.LogWarning("Mastodon verify_credentials for {Host} failed with status {Status}", host, (int)accountResponse.StatusCode);
            return null;
        }

        using var accountDoc = JsonDocument.Parse(await accountResponse.Content.ReadAsStringAsync(cancellationToken));
        return accountDoc.RootElement.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : null;
    }
}
