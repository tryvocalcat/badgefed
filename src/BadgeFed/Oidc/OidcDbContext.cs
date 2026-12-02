using Microsoft.EntityFrameworkCore;

namespace BadgeFed.Oidc;

/// <summary>
/// EF Core context that hosts the OpenIddict application/authorization/scope/token tables. It is
/// deliberately backed by the same SQLite file as the wallet (<c>wallet.db</c>) — the OpenIddict
/// tables are additive and namespaced, so they coexist with the hand-rolled
/// <c>System.Data.SQLite</c> wallet tables. This is the only place EF Core is used in the app.
/// </summary>
public class OidcDbContext : DbContext
{
    public OidcDbContext(DbContextOptions<OidcDbContext> options) : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.UseOpenIddict();
    }
}
