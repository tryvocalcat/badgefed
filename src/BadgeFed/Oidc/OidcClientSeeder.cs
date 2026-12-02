using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace BadgeFed.Oidc;

/// <summary>
/// Ensures the OpenIddict schema exists and (re)registers each configured relying-party client on
/// startup, so the GoToSocial client id / secret / redirect URIs are declared entirely from
/// <c>appsettings.json</c> — no manual database seeding required.
/// </summary>
public class OidcClientSeeder : IHostedService
{
    private readonly IServiceProvider _services;
    private readonly OidcConfig _config;
    private readonly ILogger<OidcClientSeeder> _logger;

    public OidcClientSeeder(IServiceProvider services, OidcConfig config, ILogger<OidcClientSeeder> logger)
    {
        _services = services;
        _config = config;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var scope = _services.CreateScope();

        var context = scope.ServiceProvider.GetRequiredService<OidcDbContext>();
        await context.Database.EnsureCreatedAsync(cancellationToken);

        var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();

        foreach (var client in _config.Clients)
        {
            if (string.IsNullOrWhiteSpace(client.ClientId))
            {
                continue;
            }

            var descriptor = new OpenIddictApplicationDescriptor
            {
                ClientId = client.ClientId,
                ClientSecret = client.ClientSecret,
                ClientType = ClientTypes.Confidential,
                DisplayName = client.DisplayName ?? client.ClientId,
                Permissions =
                {
                    Permissions.Endpoints.Authorization,
                    Permissions.Endpoints.Token,
                    Permissions.GrantTypes.AuthorizationCode,
                    Permissions.ResponseTypes.Code,
                    Permissions.Scopes.Email,
                    Permissions.Scopes.Profile,
                }
            };

            foreach (var uri in client.RedirectUris)
            {
                if (Uri.TryCreate(uri, UriKind.Absolute, out var redirect))
                {
                    descriptor.RedirectUris.Add(redirect);
                }
                else
                {
                    _logger.LogWarning("Ignoring invalid OIDC redirect URI '{Uri}' for client '{ClientId}'", uri, client.ClientId);
                }
            }

            foreach (var uri in client.PostLogoutRedirectUris)
            {
                if (Uri.TryCreate(uri, UriKind.Absolute, out var logout))
                {
                    descriptor.PostLogoutRedirectUris.Add(logout);
                }
            }

            var existing = await manager.FindByClientIdAsync(client.ClientId, cancellationToken);
            if (existing == null)
            {
                await manager.CreateAsync(descriptor, cancellationToken);
                _logger.LogInformation("Registered OIDC client '{ClientId}'", client.ClientId);
            }
            else
            {
                await manager.UpdateAsync(existing, descriptor, cancellationToken);
                _logger.LogInformation("Updated OIDC client '{ClientId}'", client.ClientId);
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
