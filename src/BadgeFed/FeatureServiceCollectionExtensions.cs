using BadgeFed.Claiming.Services;
using BadgeFed.Oidc;
using BadgeFed.Wallet.Services;
using BadgeFed.Services;
using BadgeFed.Social;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Claims;
using System.Threading.RateLimiting;

namespace BadgeFed;

/// <summary>
/// Registers optional wallet, claiming and social services.
/// </summary>
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddWalletFeatures(this IServiceCollection services)
    {
        services.AddSingleton<FeatureFlags>();
        // Wallet (badge "receiver") feature: a self-contained integration of the FediProfile
        // wallet into the fork. Backed by its own separate SQLite database (wallet.db) and
        // exposed at /wallet (management) and /@{slug} (public profile + ActivityPub actor).
        services.AddSingleton<WalletDbService>();
        services.AddSingleton<WalletProfileRenderer>();
        services.AddSingleton<WalletLinkService>();
        services.AddSingleton<WalletBadgeSyncService>();
        services.AddSingleton<WalletMastodonVerificationService>();
        services.AddScoped(sp => new WalletImportService(
            sp.GetRequiredService<WalletDbService>(), sp.GetRequiredService<IDataProtectionProvider>(),
            () => sp.GetRequiredService<MailService>()));
        services.AddScoped<IOidcGrantCleanupService, NullOidcGrantCleanupService>();

        // Claim a badge by signing in with the profile it was granted to (/claim/{badgeId}).
        services.AddScoped<BadgeClaimService>();
        services.AddSingleton<SocialStore>();
        services.AddScoped<SocialIdentity>();
        services.AddScoped<BadgeSocialService>();
        services.AddScoped<SocialImageService>();
        services.AddScoped<SocialTransport>();
        services.AddScoped<BadgeSocialInboxFilter>();
        services.AddAntiforgery(options => options.HeaderName = "X-CSRF-TOKEN");
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, token) =>
                await context.HttpContext.Response.WriteAsJsonAsync(
                    new { error = "Too many social requests. Please retry shortly." }, token);
            foreach (var (policy, limit) in new[] { ("badge-social", 60), ("badge-social-upload", 10) })
                options.AddPolicy(policy, context => RateLimitPartition.GetFixedWindowLimiter(
                    string.Join('|', context.Request.Host.Host,
                        context.User.FindFirstValue("urn:wallet:login_provider"),
                        context.User.FindFirstValue("urn:mastodon:hostname"),
                        context.User.FindFirstValue(ClaimTypes.Name) ?? context.Connection.RemoteIpAddress?.ToString()),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = limit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
                    }));
        });

        return services;
    }
}
