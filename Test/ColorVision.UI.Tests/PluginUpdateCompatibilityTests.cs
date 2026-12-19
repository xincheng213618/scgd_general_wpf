using ColorVision.UI.Desktop.Marketplace;
using ColorVision.UI.Marketplace;

namespace ColorVision.UI.Tests;

public sealed class PluginUpdateCompatibilityTests
{
    [Fact]
    public void SelectsLatestVersionCompatibleWithCurrentHost()
    {
        MarketplacePluginDetail detail = new()
        {
            Versions =
            [
                new MarketplacePluginVersionInfo { Version = "2.0.0.0", RequiresVersion = "1.5.0.0" },
                new MarketplacePluginVersionInfo { Version = "1.9.0.0", RequiresVersion = "1.4.0.0" },
            ],
        };

        MarketplacePluginVersionInfo? selected = PluginUpdateCompatibility.SelectLatestCompatibleVersion(
            new Version(1, 8, 0, 0),
            detail,
            new Version(1, 4, 10, 90));

        Assert.NotNull(selected);
        Assert.Equal("1.9.0.0", selected.Version);
        Assert.Equal("1.4.0.0", selected.RequiresVersion);
    }

    [Fact]
    public void UsesLatestMetadataFallbackOnlyWhenNoDetailedVersionExists()
    {
        MarketplacePluginDetail detail = new()
        {
            LatestVersion = "2.0.0.0",
            RequiresVersion = "1.4.0.0",
            Changelog = "Compatible release",
        };

        MarketplacePluginVersionInfo? selected = PluginUpdateCompatibility.SelectLatestCompatibleVersion(
            installedVersion: null,
            detail,
            new Version(1, 4, 10, 90));

        Assert.NotNull(selected);
        Assert.Equal("2.0.0.0", selected.Version);
        Assert.Equal("1.4.0.0", selected.RequiresVersion);
    }
}

public sealed class PluginUpdatePlanTests
{
}
