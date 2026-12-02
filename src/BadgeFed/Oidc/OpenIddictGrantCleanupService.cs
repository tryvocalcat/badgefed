using OpenIddict.Abstractions;

namespace BadgeFed.Oidc;

public sealed class OpenIddictGrantCleanupService : IOidcGrantCleanupService
{
    private readonly IOpenIddictAuthorizationManager _authorizationManager;
    private readonly IOpenIddictTokenManager _tokenManager;

    public OpenIddictGrantCleanupService(
        IOpenIddictAuthorizationManager authorizationManager,
        IOpenIddictTokenManager tokenManager)
    {
        _authorizationManager = authorizationManager;
        _tokenManager = tokenManager;
    }

    public async Task DeleteBySubjectAsync(string subject, CancellationToken cancellationToken = default)
    {
        var tokens = new List<object>();
        await foreach (var token in _tokenManager.FindBySubjectAsync(subject, cancellationToken))
        {
            tokens.Add(token);
        }
        foreach (var token in tokens)
        {
            await _tokenManager.DeleteAsync(token, cancellationToken);
        }

        var authorizations = new List<object>();
        await foreach (var authorization in _authorizationManager.FindBySubjectAsync(subject, cancellationToken))
        {
            authorizations.Add(authorization);
        }
        foreach (var authorization in authorizations)
        {
            await _authorizationManager.DeleteAsync(authorization, cancellationToken);
        }
    }
}