using Microsoft.Extensions.Configuration;
using Xunit;

namespace BadgeFed.Tests;

public class FeatureFlagsTests
{
    [Fact]
    public void DefaultsLeaveExistingBadgeRoutesAvailable()
    {
        var flags = new FeatureFlags(new ConfigurationBuilder().Build());
        Assert.False(flags.Wallet);
        Assert.False(flags.WalletImports);
        Assert.False(flags.Claiming);
        Assert.False(flags.Social);
        Assert.False(flags.AllowsRequest("/wallet", "GET"));
        Assert.False(flags.AllowsRequest("/admin/wallets", "GET"));
        Assert.False(flags.AllowsRequest("/signin-wallet-login-github", "GET"));
        Assert.False(flags.AllowsRequest("/@alice/inbox", "POST"));
        Assert.False(flags.AllowsRequest("/claim/1", "GET"));
        Assert.False(flags.AllowsRequest("/api/social/reply", "POST"));
        Assert.False(flags.AllowsRequest("/api/social/favourite", "POST"));
        Assert.False(flags.AllowsRequest("/api/social/upload", "POST"));
        Assert.True(flags.AllowsRequest("/view/grant/123", "GET"));
        Assert.True(flags.AllowsRequest("/api/social/reply", "DELETE"));
    }

    [Fact]
    public void DependenciesAndIndependentSwitchesAreEnforced()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:WalletImports"] = "true", ["Features:Claiming"] = "true",
            ["Features:WalletSync"] = "true", ["NativeSocial:Enabled"] = "true",
            ["Features:SocialReplies"] = "true", ["Features:SocialLikes"] = "false",
            ["Features:SocialImages"] = "true"
        }).Build();
        var flags = new FeatureFlags(config);
        Assert.False(flags.WalletImports);
        Assert.False(flags.Claiming);
        Assert.False(flags.SocialReplies);
        config["Features:Wallet"] = "true";
        Assert.True(flags.WalletImports);
        Assert.True(flags.WalletSync);
        Assert.True(flags.Claiming);
        Assert.True(flags.AllowsRequest("/wallet", "GET"));
        Assert.True(flags.AllowsRequest("/claim/1", "GET"));
        Assert.True(flags.AllowsRequest("/api/social/reply", "POST"));
        Assert.False(flags.AllowsRequest("/api/social/favourite", "POST"));
        Assert.True(flags.AllowsRequest("/api/social/upload", "POST"));
        config["Features:SocialReplies"] = "false";
        Assert.False(flags.SocialImages);
        Assert.False(flags.AllowsRequest("/api/social/upload", "POST"));
    }
}
