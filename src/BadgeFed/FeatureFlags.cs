namespace BadgeFed;

public sealed class FeatureFlags(IConfiguration configuration)
{
    private bool Enabled(string name) => configuration.GetValue<bool>($"Features:{name}");
    public bool Wallet => Enabled("Wallet");
    public bool WalletImports => Wallet && Enabled("WalletImports");
    public bool WalletSync => Wallet && Enabled("WalletSync");
    public bool Claiming => Wallet && Enabled("Claiming");
    public bool Social => Wallet && configuration.GetValue<bool>("NativeSocial:Enabled");
    public bool SocialReplies => Social && Enabled("SocialReplies");
    public bool SocialLikes => Social && Enabled("SocialLikes");
    public bool SocialImages => SocialReplies && Enabled("SocialImages");

    public bool AllowsRequest(PathString path, string method)
    {
        var text = path.Value ?? "";
        var walletPath = path.StartsWithSegments("/wallet") || path.StartsWithSegments("/admin/wallets")
            || text.StartsWith("/signin-wallet-", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("/@", StringComparison.OrdinalIgnoreCase);
        if (walletPath && !Wallet || path.StartsWithSegments("/claim") && !Claiming) return false;
        if (path.Equals("/api/social/reply", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsPost(method))
            return SocialReplies;
        if (path.Equals("/api/social/favourite", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/api/social/unfavourite", StringComparison.OrdinalIgnoreCase))
            return SocialLikes;
        if (path.Equals("/api/social/upload", StringComparison.OrdinalIgnoreCase))
            return SocialImages;
        return true;
    }
}
