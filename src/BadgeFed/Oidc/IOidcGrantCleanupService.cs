namespace BadgeFed.Oidc;

public interface IOidcGrantCleanupService
{
    Task DeleteBySubjectAsync(string subject, CancellationToken cancellationToken = default);
}

public sealed class NullOidcGrantCleanupService : IOidcGrantCleanupService
{
    public Task DeleteBySubjectAsync(string subject, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}