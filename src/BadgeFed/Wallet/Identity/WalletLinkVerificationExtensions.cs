using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BadgeFed.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;

namespace BadgeFed.Wallet.Identity;

/// <summary>
/// Registers a dedicated, non-destructive OAuth "link verification" flow for the wallet.
///
/// The problem: BadgeFed's normal OAuth handlers sign the user into the main cookie and
/// provision a BadgeFed account. Reusing them to "prove I own this LinkedIn/GitHub profile"
/// would clobber the wallet user's existing Mastodon session.
///
/// The fix: these handlers sign in to a throwaway <c>WalletExternal</c> cookie scheme instead of
/// the main scheme, and only extract the provider's public profile URL (claim
/// <c>urn:wallet:profile_url</c>). <see cref="Controllers.WalletLinkController"/> reads that,
/// records a verified link for the still-signed-in wallet user, then discards the temp cookie.
///
/// Only providers with credentials in <c>appsettings.json</c> are registered.
/// </summary>
public static class WalletLinkVerificationExtensions
{
    public const string ExternalScheme = "WalletExternal";
    public const string ProfileUrlClaim = "urn:wallet:profile_url";

    public static AuthenticationBuilder AddWalletLinkVerification(
        this AuthenticationBuilder builder, IConfiguration configuration)
    {
        // Temporary cookie that holds the external provider's identity during verification only.
        builder.AddCookie(ExternalScheme, o =>
        {
            o.Cookie.Name = ".Wallet.External";
            o.ExpireTimeSpan = TimeSpan.FromMinutes(10);
        });

        var githubClientId = configuration.GetSection("GitHubConfig")["ClientId"];
        var githubClientSecret = configuration.GetSection("GitHubConfig")["ClientSecret"];
        if (!string.IsNullOrWhiteSpace(githubClientId) && !string.IsNullOrWhiteSpace(githubClientSecret))
        {
            builder.AddOAuth("wallet-github", o =>
            {
                o.SignInScheme = ExternalScheme;
                o.ClientId = githubClientId;
                o.ClientSecret = githubClientSecret;
                o.AuthorizationEndpoint = "https://github.com/login/oauth/authorize";
                o.TokenEndpoint = "https://github.com/login/oauth/access_token";
                o.UserInformationEndpoint = "https://api.github.com/user";
                o.CallbackPath = "/signin-wallet-github";
                o.SaveTokens = true;
                o.Scope.Add("read:user");

                o.Events = new OAuthEvents
                {
                    OnCreatingTicket = async context =>
                    {
                        var request = new HttpRequestMessage(HttpMethod.Get, context.Options.UserInformationEndpoint);
                        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", context.AccessToken);
                        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
                        request.Headers.UserAgent.ParseAdd("BadgeFed-Wallet");

                        var response = await context.Backchannel.SendAsync(request, context.HttpContext.RequestAborted);
                        var body = await response.Content.ReadAsStringAsync();
                        Console.WriteLine($"[WalletVerify][GitHub] user status={(int)response.StatusCode} body={body}");

                        if (!response.IsSuccessStatusCode)
                        {
                            Console.WriteLine("[WalletVerify][GitHub] user request failed — nothing will be added");
                            return;
                        }

                        using var doc = JsonDocument.Parse(body);
                        var root = doc.RootElement;

                        string? profileUrl = root.TryGetProperty("html_url", out var htmlUrlEl)
                            ? htmlUrlEl.GetString()
                            : null;

                        if (string.IsNullOrWhiteSpace(profileUrl) &&
                            root.TryGetProperty("login", out var loginEl) &&
                            loginEl.GetString() is { Length: > 0 } login)
                        {
                            profileUrl = $"https://github.com/{login}";
                        }

                        if (!string.IsNullOrWhiteSpace(profileUrl))
                        {
                            Console.WriteLine($"[WalletVerify][GitHub] captured profileUrl={profileUrl}");
                            context.Identity?.AddClaim(new Claim(ProfileUrlClaim, profileUrl));
                        }
                        else
                        {
                            Console.WriteLine("[WalletVerify][GitHub] no profileUrl resolved — nothing will be added");
                        }
                    }
                };
            });
        }

        var linkedInClientId = configuration.GetSection("LinkedInConfig")["ClientId"];
        var linkedInClientSecret = configuration.GetSection("LinkedInConfig")["ClientSecret"];
        if (!string.IsNullOrWhiteSpace(linkedInClientId) && !string.IsNullOrWhiteSpace(linkedInClientSecret))
        {
            builder.AddOAuth("wallet-linkedin", o =>
            {
                o.SignInScheme = ExternalScheme;
                o.ClientId = linkedInClientId;
                o.ClientSecret = linkedInClientSecret;
                o.AuthorizationEndpoint = "https://www.linkedin.com/oauth/v2/authorization";
                o.TokenEndpoint = "https://www.linkedin.com/oauth/v2/accessToken";
                o.UserInformationEndpoint = "https://api.linkedin.com/rest/identityMe";
                o.CallbackPath = "/signin-wallet-linkedin";
                o.UsePkce = false;
                o.SaveTokens = true;
                o.Scope.Add("openid");
                o.Scope.Add("profile");

                o.Events = new OAuthEvents
                {
                    OnCreatingTicket = async context =>
                    {
                        string? profileUrl = null;

                        var idToken = context.TokenResponse.Response?.RootElement
                            .TryGetProperty("id_token", out var idTokenEl) == true
                            ? idTokenEl.GetString()
                            : null;

                        // LinkedIn's identityMe response carries the vanity profile URL.
                        try
                        {
                            var req = new HttpRequestMessage(HttpMethod.Get, context.Options.UserInformationEndpoint);
                            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", context.AccessToken);
                            req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
                            req.Headers.Add("LinkedIn-Version", "202510");

                            var resp = await context.Backchannel.SendAsync(req, context.HttpContext.RequestAborted);
                            var body = await resp.Content.ReadAsStringAsync();
                            Console.WriteLine($"[WalletVerify][LinkedIn] identityMe status={(int)resp.StatusCode} body={body}");
                            if (resp.IsSuccessStatusCode)
                            {
                                using var doc = JsonDocument.Parse(body);
                                if (doc.RootElement.TryGetProperty("basicInfo", out var basicInfo) &&
                                    basicInfo.TryGetProperty("profileUrl", out var urlEl))
                                {
                                    profileUrl = urlEl.GetString();
                                }
                                else
                                {
                                    Console.WriteLine("[WalletVerify][LinkedIn] identityMe response had no basicInfo.profileUrl");
                                }
                            }
                            else
                            {
                                Console.WriteLine("[WalletVerify][LinkedIn] identityMe failed — the LinkedIn app likely lacks the 'r_profile_basicinfo' product/scope.");
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[WalletVerify][LinkedIn] identityMe threw: {ex.Message}");
                            // best-effort; falls through to null
                        }

                        // Resolve LinkedIn's third-party redirect wrapper to the real vanity URL.
                        if (!string.IsNullOrWhiteSpace(profileUrl) &&
                            profileUrl.Contains("/profile-thirdparty-redirect/", StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                using var handler = new HttpClientHandler { AllowAutoRedirect = false };
                                using var client = new HttpClient(handler);
                                HttpClientUserAgent.EnsurePresent(client);
                                var redirectResp = await client.GetAsync(profileUrl, context.HttpContext.RequestAborted);
                                if ((int)redirectResp.StatusCode is >= 300 and < 400 && redirectResp.Headers.Location is { } location)
                                {
                                    var resolved = location.IsAbsoluteUri ? location.AbsoluteUri : new Uri(new Uri(profileUrl), location).AbsoluteUri;
                                    profileUrl = new UriBuilder(resolved) { Query = "", Fragment = "" }.Uri.AbsoluteUri.TrimEnd('/') + "/";
                                }
                            }
                            catch
                            {
                                // keep the unresolved URL
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(profileUrl))
                        {
                            Console.WriteLine($"[WalletVerify][LinkedIn] captured profileUrl={profileUrl}");
                            context.Identity?.AddClaim(new Claim(ProfileUrlClaim, profileUrl));
                        }
                        else
                        {
                            Console.WriteLine("[WalletVerify][LinkedIn] no profileUrl resolved — nothing will be added");
                        }
                    }
                };
            });
        }

        return builder;
    }
}
