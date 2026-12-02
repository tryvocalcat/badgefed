using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BadgeFed.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace BadgeFed.Oidc;

/// <summary>
/// Wires the CommunityCredentials OpenID Connect broker (fork feature) into the app. Registers an
/// OpenIddict authorization server that lets external relying parties (GoToSocial) authenticate
/// users via their existing wallet login. No-op unless <c>OidcConfig:Enabled</c> is true.
///
/// Storage note: OpenIddict's EF Core stores live in their own <c>oidc.db</c> rather than sharing
/// <c>wallet.db</c>. EF Core's <c>EnsureCreated()</c> only builds a schema when the file does not
/// yet exist, so co-locating with the pre-existing wallet database would silently skip table
/// creation. A dedicated file also avoids running two different SQLite providers over one file.
/// </summary>
public static class OidcServiceCollectionExtensions
{
    public static IServiceCollection AddCommunityCredentialsOidc(
        this IServiceCollection services, IConfiguration configuration)
    {
        var config = configuration.GetSection("OidcConfig").Get<OidcConfig>() ?? new OidcConfig();
        if (!config.Enabled)
        {
            return services;
        }

        services.AddSingleton(config);
        services.AddScoped<IOidcGrantCleanupService, OpenIddictGrantCleanupService>();

        var oidcDbPath = LocalDbService.GetDbPath("oidc.db");
        services.AddDbContext<OidcDbContext>(options =>
        {
            options.UseSqlite($"Data Source={oidcDbPath}");
            options.UseOpenIddict();
        });

        var builder = services.AddOpenIddict()
            .AddCore(options =>
            {
                options.UseEntityFrameworkCore().UseDbContext<OidcDbContext>();
            });

        builder.AddServer(options =>
        {
            options.SetAuthorizationEndpointUris("connect/authorize")
                   .SetTokenEndpointUris("connect/token")
                   .SetUserInfoEndpointUris("connect/userinfo");

            options.RegisterScopes(Scopes.OpenId, Scopes.Email, Scopes.Profile);

            // Confidential relying parties (GoToSocial) authenticate with a client secret, so the
            // authorization-code flow is safe without mandating PKCE (GoToSocial may not send it).
            options.AllowAuthorizationCodeFlow();

            if (!string.IsNullOrWhiteSpace(config.Issuer) &&
                Uri.TryCreate(config.Issuer, UriKind.Absolute, out var issuer))
            {
                options.SetIssuer(issuer);
            }

            ConfigureCredentials(options, config, oidcDbPath);

            options.UseAspNetCore()
                   .EnableAuthorizationEndpointPassthrough()
                   .EnableTokenEndpointPassthrough()
                   .EnableUserInfoEndpointPassthrough()
                   // Tokens are protected end-to-end by the broker; TLS is terminated at the
                   // reverse proxy, so requests reach the app over plain HTTP.
                   .DisableTransportSecurityRequirement();
        });

        builder.AddValidation(options =>
        {
            options.UseLocalServer();
            options.UseAspNetCore();
        });

        services.AddHostedService<OidcClientSeeder>();

        return services;
    }

    private static void ConfigureCredentials(
        Microsoft.Extensions.DependencyInjection.OpenIddictServerBuilder options, OidcConfig config, string oidcDbPath)
    {
        if (!string.IsNullOrWhiteSpace(config.CertificatePath) && File.Exists(config.CertificatePath))
        {
            var certBytes = File.ReadAllBytes(config.CertificatePath);
            var certificate = X509CertificateLoader.LoadPkcs12(certBytes, config.CertificatePassword);
            options.AddSigningCertificate(certificate)
                   .AddEncryptionCertificate(certificate);
            return;
        }

        // Persistent RSA keys stored next to the OIDC database so the JWKS (and therefore existing
        // GoToSocial sessions) survive restarts.
        var dir = Path.GetDirectoryName(Path.GetFullPath(oidcDbPath))!;
        var signingKey = LoadOrCreateRsaKey(Path.Combine(dir, "oidc-signing.pem"));
        var encryptionKey = LoadOrCreateRsaKey(Path.Combine(dir, "oidc-encryption.pem"));
        options.AddSigningKey(new RsaSecurityKey(signingKey));
        options.AddEncryptionKey(new RsaSecurityKey(encryptionKey));
    }

    private static RSA LoadOrCreateRsaKey(string path)
    {
        var rsa = RSA.Create(2048);
        if (File.Exists(path))
        {
            rsa.ImportFromPem(File.ReadAllText(path));
        }
        else
        {
            File.WriteAllText(path, rsa.ExportPkcs8PrivateKeyPem());
        }
        return rsa;
    }
}
