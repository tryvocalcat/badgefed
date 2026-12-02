using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using BadgeFed.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;

namespace BadgeFed.Wallet.Identity;

/// <summary>
/// Registers the wallet's primary sign-in providers — GitHub, LinkedIn and Google — each as a
/// dedicated OAuth scheme that signs the user into the <em>main</em> cookie so the wallet
/// dashboard treats them as authenticated. This is deliberately separate from
/// <see cref="WalletLinkVerificationExtensions"/> (which signs into a throwaway cookie only to
/// prove ownership of a profile link) and from BadgeFed's admin OAuth handlers (which provision
/// issuer/admin accounts).
///
/// Each provider is only added when its credentials are present in <c>appsettings.json</c>:
/// <c>GitHubConfig</c>, <c>LinkedInConfig</c> and <c>GoogleConfig</c> (each with
/// <c>ClientId</c> / <c>ClientSecret</c>). Mastodon login is handled elsewhere and always
/// available.
///
/// The handlers emit a small, provider-agnostic identity that
/// <see cref="Services.WalletDbService.GetOrCreateFromExternalLogin"/> understands:
/// <list type="bullet">
/// <item><c>ClaimTypes.Name</c> / <c>urn:mastodon:username</c> — the stable identity key.</item>
/// <item><c>urn:mastodon:hostname</c> — the provider host, used as the identity's second key.</item>
/// <item><c>urn:wallet:slug_seed</c> — a human-friendly seed for the public handle.</item>
/// <item><c>urn:wallet:display_name</c> / <c>urn:wallet:avatar</c> — profile presentation.</item>
/// <item><c>urn:wallet:login_provider</c> / <c>urn:wallet:login_url</c> — so the login identity
/// becomes an automatically-verified profile link.</item>
/// </list>
/// </summary>
public static class WalletLoginExtensions
{
    public const string SlugSeedClaim = "urn:wallet:slug_seed";
    public const string DisplayNameClaim = "urn:wallet:display_name";
    public const string AvatarClaim = "urn:wallet:avatar";
    public const string LoginProviderClaim = "urn:wallet:login_provider";
    public const string LoginUrlClaim = "urn:wallet:login_url";

    public const string GitHubScheme = "wallet-login-github";
    public const string LinkedInScheme = "wallet-login-linkedin";
    public const string GoogleScheme = "wallet-login-google";

    public record LoginProvider(string Key, string DisplayName, string Scheme);

    /// <summary>Returns the login providers whose credentials are configured in appsettings.</summary>
    public static IReadOnlyList<LoginProvider> GetConfiguredProviders(IConfiguration configuration)
    {
        var providers = new List<LoginProvider>();

        if (IsConfigured(configuration, "GitHubConfig"))
        {
            providers.Add(new LoginProvider("github", "GitHub", GitHubScheme));
        }
        if (IsConfigured(configuration, "LinkedInConfig"))
        {
            providers.Add(new LoginProvider("linkedin", "LinkedIn", LinkedInScheme));
        }
        if (IsConfigured(configuration, "GoogleConfig"))
        {
            providers.Add(new LoginProvider("google", "Google", GoogleScheme));
        }

        return providers;
    }

    private static bool IsConfigured(IConfiguration configuration, string section)
    {
        var s = configuration.GetSection(section);
        return !string.IsNullOrWhiteSpace(s["ClientId"]) && !string.IsNullOrWhiteSpace(s["ClientSecret"]);
    }

    public static AuthenticationBuilder AddWalletLogin(
        this AuthenticationBuilder builder, IConfiguration configuration)
    {
        var github = configuration.GetSection("GitHubConfig");
        if (!string.IsNullOrWhiteSpace(github["ClientId"]) && !string.IsNullOrWhiteSpace(github["ClientSecret"]))
        {
            AddGitHub(builder, github["ClientId"]!, github["ClientSecret"]!);
        }

        var linkedIn = configuration.GetSection("LinkedInConfig");
        if (!string.IsNullOrWhiteSpace(linkedIn["ClientId"]) && !string.IsNullOrWhiteSpace(linkedIn["ClientSecret"]))
        {
            var useBasicInfo = configuration.GetValue("LinkedInConfig:UseProfileBasicInfo", false);
            AddLinkedIn(builder, linkedIn["ClientId"]!, linkedIn["ClientSecret"]!, useBasicInfo);
        }

        var google = configuration.GetSection("GoogleConfig");
        if (!string.IsNullOrWhiteSpace(google["ClientId"]) && !string.IsNullOrWhiteSpace(google["ClientSecret"]))
        {
            AddGoogle(builder, google["ClientId"]!, google["ClientSecret"]!);
        }

        return builder;
    }

    private static void AddGitHub(AuthenticationBuilder builder, string clientId, string clientSecret)
    {
        builder.AddOAuth(GitHubScheme, o =>
        {
            o.ClientId = clientId;
            o.ClientSecret = clientSecret;
            o.AuthorizationEndpoint = "https://github.com/login/oauth/authorize";
            o.TokenEndpoint = "https://github.com/login/oauth/access_token";
            o.UserInformationEndpoint = "https://api.github.com/user";
            o.CallbackPath = "/signin-wallet-login-github";
            o.SaveTokens = true;
            o.Scope.Add("read:user");

            o.Events = new OAuthEvents
            {
                OnCreatingTicket = async context =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, context.Options.UserInformationEndpoint);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    request.Headers.UserAgent.ParseAdd("BadgeFed-Wallet");

                    var response = await context.Backchannel.SendAsync(request, context.HttpContext.RequestAborted);
                    response.EnsureSuccessStatusCode();

                    using var user = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    var root = user.RootElement;

                    var login = GetString(root, "login") ?? GetString(root, "id") ?? "github-user";
                    var name = GetString(root, "name");
                    var avatar = GetString(root, "avatar_url");
                    var htmlUrl = GetString(root, "html_url") ?? $"https://github.com/{login}";

                    Console.WriteLine($"[WalletLogin][GitHub] login={login} name={name} htmlUrl={htmlUrl}");

                    AddWalletIdentity(context.Identity!, "github", "github.com",
                        externalId: login,
                        slugSeed: login,
                        displayName: name ?? login,
                        avatarUrl: avatar,
                        profileUrl: htmlUrl);
                },
                OnRemoteFailure = RedirectToWalletOnFailure
            };
        });
    }

    private static void AddLinkedIn(AuthenticationBuilder builder, string clientId, string clientSecret, bool useBasicInfo)
    {
        builder.AddOAuth(LinkedInScheme, o =>
        {
            o.ClientId = clientId;
            o.ClientSecret = clientSecret;
            o.AuthorizationEndpoint = "https://www.linkedin.com/oauth/v2/authorization";
            o.TokenEndpoint = "https://www.linkedin.com/oauth/v2/accessToken";
            o.UserInformationEndpoint = "https://api.linkedin.com/v2/userinfo";
            o.CallbackPath = "/signin-wallet-login-linkedin";
            o.UsePkce = false;
            o.SaveTokens = true;
            o.Scope.Add("openid");
            o.Scope.Add("profile");
            o.Scope.Add("email");
            if (useBasicInfo)
            {
                // Grants access to the vanity profile URL via the identityMe endpoint.
                o.Scope.Add("r_profile_basicinfo");
            }

            o.Events = new OAuthEvents
            {
                OnCreatingTicket = async context =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, context.Options.UserInformationEndpoint);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                    var response = await context.Backchannel.SendAsync(request, context.HttpContext.RequestAborted);
                    var userInfoBody = await response.Content.ReadAsStringAsync();
                    Console.WriteLine($"[WalletLogin][LinkedIn] userinfo status={(int)response.StatusCode} body={userInfoBody}");
                    response.EnsureSuccessStatusCode();

                    using var user = JsonDocument.Parse(userInfoBody);
                    var root = user.RootElement;

                    var id = GetString(root, "sub") ?? GetString(root, "email") ?? Guid.NewGuid().ToString("N");
                    var name = GetString(root, "name");
                    var email = GetString(root, "email");
                    var picture = GetString(root, "picture");

                    var slugSeed = !string.IsNullOrWhiteSpace(name)
                        ? name!
                        : (email?.Split('@').FirstOrDefault() ?? "linkedin-user");

                    // The OIDC userinfo endpoint does not expose the vanity URL, so ask the
                    // identityMe endpoint for it (same approach as the link-verification flow).
                    var profileUrl = await ResolveLinkedInProfileUrlAsync(context);

                    Console.WriteLine($"[WalletLogin][LinkedIn] id={id} name={name} email={email} scopes=[{string.Join(",", o.Scope)}] profileUrl={profileUrl ?? "<null>"}");

                    AddWalletIdentity(context.Identity!, "linkedin", "linkedin.com",
                        externalId: id,
                        slugSeed: slugSeed,
                        displayName: name ?? slugSeed,
                        avatarUrl: picture,
                        profileUrl: profileUrl);
                },
                OnRemoteFailure = RedirectToWalletOnFailure
            };
        });
    }

    /// <summary>
    /// Best-effort resolution of a LinkedIn member's public vanity profile URL via the
    /// <c>identityMe</c> endpoint, following LinkedIn's third-party redirect wrapper to the real
    /// <c>/in/{handle}/</c> URL. Returns <c>null</c> when unavailable.
    /// </summary>
    private static async Task<string?> ResolveLinkedInProfileUrlAsync(OAuthCreatingTicketContext context)
    {
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "https://api.linkedin.com/rest/identityMe");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.Add("LinkedIn-Version", "202510");

            var resp = await context.Backchannel.SendAsync(req, context.HttpContext.RequestAborted);
            var body = await resp.Content.ReadAsStringAsync();
            Console.WriteLine($"[WalletLogin][LinkedIn] identityMe status={(int)resp.StatusCode} body={body}");
            if (!resp.IsSuccessStatusCode)
            {
                Console.WriteLine("[WalletLogin][LinkedIn] identityMe failed — the LinkedIn app likely lacks the 'r_profile_basicinfo' product/scope. Set LinkedInConfig:UseProfileBasicInfo=true and enable the product.");
                return null;
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("basicInfo", out var basicInfo) ||
                !basicInfo.TryGetProperty("profileUrl", out var urlEl))
            {
                Console.WriteLine("[WalletLogin][LinkedIn] identityMe response had no basicInfo.profileUrl");
                return null;
            }

            var profileUrl = urlEl.GetString();
            if (string.IsNullOrWhiteSpace(profileUrl))
            {
                Console.WriteLine("[WalletLogin][LinkedIn] basicInfo.profileUrl was empty");
                return null;
            }

            Console.WriteLine($"[WalletLogin][LinkedIn] raw profileUrl={profileUrl}");

            if (profileUrl.Contains("/profile-thirdparty-redirect/", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var handler = new HttpClientHandler { AllowAutoRedirect = false };
                    using var client = new HttpClient(handler);
                    HttpClientUserAgent.EnsurePresent(client);
                    var redirectResp = await client.GetAsync(profileUrl, context.HttpContext.RequestAborted);
                    if ((int)redirectResp.StatusCode is >= 300 and < 400 && redirectResp.Headers.Location is { } location)
                    {
                        var resolved = location.IsAbsoluteUri
                            ? location.AbsoluteUri
                            : new Uri(new Uri(profileUrl), location).AbsoluteUri;
                        profileUrl = new UriBuilder(resolved) { Query = "", Fragment = "" }.Uri.AbsoluteUri.TrimEnd('/') + "/";
                        Console.WriteLine($"[WalletLogin][LinkedIn] resolved redirect to {profileUrl}");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[WalletLogin][LinkedIn] failed to resolve redirect: {ex.Message}");
                    // keep the unresolved URL
                }
            }

            return profileUrl;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[WalletLogin][LinkedIn] identityMe threw: {ex.Message}");
            return null;
        }
    }

    private static void AddGoogle(AuthenticationBuilder builder, string clientId, string clientSecret)
    {
        builder.AddOAuth(GoogleScheme, o =>
        {
            o.ClientId = clientId;
            o.ClientSecret = clientSecret;
            o.AuthorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
            o.TokenEndpoint = "https://oauth2.googleapis.com/token";
            o.UserInformationEndpoint = "https://www.googleapis.com/oauth2/v2/userinfo";
            o.CallbackPath = "/signin-wallet-login-google";
            o.SaveTokens = true;
            o.Scope.Add("openid");
            o.Scope.Add("email");
            o.Scope.Add("profile");

            o.Events = new OAuthEvents
            {
                OnCreatingTicket = async context =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, context.Options.UserInformationEndpoint);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                    var response = await context.Backchannel.SendAsync(request, context.HttpContext.RequestAborted);
                    response.EnsureSuccessStatusCode();

                    using var user = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    var root = user.RootElement;

                    var id = GetString(root, "id") ?? GetString(root, "email") ?? Guid.NewGuid().ToString("N");
                    var email = GetString(root, "email");
                    var name = GetString(root, "name");
                    var picture = GetString(root, "picture");
                    var link = GetString(root, "link");

                    var slugSeed = !string.IsNullOrWhiteSpace(name)
                        ? name!
                        : (email?.Split('@').FirstOrDefault() ?? "google-user");

                    Console.WriteLine($"[WalletLogin][Google] id={id} name={name} email={email} profileUrl={link ?? "<null>"}");

                    AddWalletIdentity(context.Identity!, "google", "google.com",
                        externalId: id,
                        slugSeed: slugSeed,
                        displayName: name ?? slugSeed,
                        avatarUrl: picture,
                        profileUrl: link);
                },
                OnRemoteFailure = RedirectToWalletOnFailure
            };
        });
    }

    private static void AddWalletIdentity(ClaimsIdentity identity, string provider, string providerHost,
        string externalId, string slugSeed, string? displayName, string? avatarUrl, string? profileUrl)
    {
        AddOrReplace(identity, ClaimTypes.NameIdentifier, externalId);
        AddOrReplace(identity, ClaimTypes.Name, externalId);
        AddOrReplace(identity, "urn:mastodon:username", externalId);
        AddOrReplace(identity, "urn:mastodon:hostname", providerHost);
        AddOrReplace(identity, LoginProviderClaim, provider);
        AddOrReplace(identity, SlugSeedClaim, slugSeed);

        if (!string.IsNullOrWhiteSpace(displayName))
        {
            AddOrReplace(identity, DisplayNameClaim, displayName!);
        }
        if (!string.IsNullOrWhiteSpace(avatarUrl))
        {
            AddOrReplace(identity, AvatarClaim, avatarUrl!);
        }
        if (!string.IsNullOrWhiteSpace(profileUrl))
        {
            AddOrReplace(identity, LoginUrlClaim, profileUrl!);
        }

        Console.WriteLine($"[WalletLogin][{provider}] identity set: externalId={externalId} host={providerHost} slugSeed={slugSeed} loginUrl={profileUrl ?? "<none>"}");
    }

    private static void AddOrReplace(ClaimsIdentity identity, string type, string value)
    {
        foreach (var existing in identity.FindAll(type).ToList())
        {
            identity.RemoveClaim(existing);
        }
        identity.AddClaim(new Claim(type, value));
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static Task RedirectToWalletOnFailure(RemoteFailureContext context)
    {
        Console.WriteLine($"Wallet login OAuth failure: {context.Failure?.Message}");
        context.HandleResponse();

        // Send the user back to where the sign-in started (e.g. a badge claim page) so a
        // cancelled login doesn't strand them on the wallet.
        var returnUrl = context.Properties?.RedirectUri;
        var isLocal = !string.IsNullOrEmpty(returnUrl) && returnUrl.StartsWith('/') &&
                      !returnUrl.StartsWith("//") && !returnUrl.StartsWith("/\\");
        context.Response.Redirect(isLocal ? returnUrl! : "/wallet");
        return Task.CompletedTask;
    }
}
