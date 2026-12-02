namespace BadgeFed.Wallet.Models;

public sealed record ImportedWalletBadge(
    long Id, string CredentialId, string Version, string Title, string? Description,
    string? Image, string? IssuerName, string? IssuedOn, bool Hidden);
