using ColorVision.UI.Desktop.Marketplace;
using ColorVision.UI.Marketplace;
using ColorVision.UI.Plugins;
using ColorVision.Update;
using System.Reflection;
using System.Reflection.Emit;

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
    public void DetailLevelHostRequirementIsPreservedOnSelectedVersion()
    {
        MarketplacePluginDetail detail = new()
        {
            RequiresVersion = "1.4.10.80",
            Versions = [new MarketplacePluginVersionInfo { Version = "2.0.0.0" }],
        };

        MarketplacePluginVersionInfo? selected = PluginUpdateCompatibility.SelectLatestCompatibleVersion(
            new Version(1, 0, 0, 0),
            detail,
            new Version(1, 4, 10, 90));

        Assert.NotNull(selected);
        Assert.Equal("1.4.10.80", selected.RequiresVersion);
    }

    [Fact]
    public void DetailLevelChangelogIsPreservedWhenCompactVersionOmitsDuplicateDocument()
    {
        MarketplacePluginDetail detail = new()
        {
            Changelog = "Compact update notes",
            Versions = [new MarketplacePluginVersionInfo { Version = "2.0.0.0" }],
        };

        MarketplacePluginVersionInfo? selected = PluginUpdateCompatibility.SelectLatestCompatibleVersion(
            new Version(1, 0, 0, 0),
            detail,
            new Version(1, 4, 12, 27));

        Assert.NotNull(selected);
        Assert.Equal("Compact update notes", selected.ChangeLog);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("1.5.0.0")]
    public void RejectsInvalidOrNewerHostRequirements(string requiresVersion)
    {
        Assert.False(PluginUpdateCompatibility.IsCompatibleWithHostVersion(requiresVersion, new Version(1, 4, 10, 90)));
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

    [Fact]
    public void DoesNotUseDetailFallbackToBypassAnIncompatibleDetailedVersion()
    {
        MarketplacePluginDetail detail = new()
        {
            LatestVersion = "2.0.0.0",
            Versions = [new MarketplacePluginVersionInfo { Version = "2.0.0.0", RequiresVersion = "1.5.0.0" }],
        };

        MarketplacePluginVersionInfo? selected = PluginUpdateCompatibility.SelectLatestCompatibleVersion(
            installedVersion: null,
            detail,
            new Version(1, 4, 10, 90));

        Assert.Null(selected);
    }

    [Fact]
    public void CompatibleSubsetExcludesPluginsThatRequireTargetApplicationVersion()
    {
        PluginUpdatePlan plan = new()
        {
            HostVersion = new Version(1, 4, 10, 90),
            Updates = [CreateUpdate("CurrentCompatible", null), CreateUpdate("TargetOnly", "1.4.10.90")],
        };

        PluginUpdatePlan subset = plan.CreateCompatibleSubset(new Version(1, 4, 10, 85));

        Assert.Single(subset.Updates);
        Assert.Equal("CurrentCompatible", subset.Updates[0].PluginId);
        Assert.Contains("TargetOnly", subset.SkippedIncompatiblePlugins);
    }

    [Fact]
    public void CompatibleSubsetPreservesUnresolvedPluginMetadata()
    {
        PluginUpdatePlan plan = new() { HostVersion = new Version(1, 4, 10, 90), UnresolvedPlugins = ["UnavailablePlugin"] };

        PluginUpdatePlan subset = plan.CreateCompatibleSubset(new Version(1, 4, 10, 85));

        Assert.False(subset.IsComplete);
        Assert.Contains("UnavailablePlugin", subset.UnresolvedPlugins);
    }

    private static PluginUpdateTarget CreateUpdate(string pluginId, string? requiresVersion) =>
        new(pluginId, pluginId, new Version(1, 0), "2.0.0.0", requiresVersion);

    [Fact]
    public void PreviewSelectionCannotMutateAnotherConsumerOrSelectTheApplicationAsAPlugin()
    {
        PluginUpdatePlan plan = new()
        {
            Updates = [CreateUpdate("application", null), CreateUpdate("other", null)],
        };
        UpdatePreviewDialogContext context = new();
        context.Items.Add(new UpdatePreviewItem { Kind = UpdatePreviewItemKind.Application, ItemId = "application", IsSelectable = true, IsSelected = true });
        context.Items.Add(new UpdatePreviewItem { Kind = UpdatePreviewItemKind.Plugin, ItemId = "OTHER", IsSelectable = true, IsSelected = true });
        var selected = CombinedUpdateCoordinator.SelectPluginUpdates(plan, context)!;
        Assert.Equal("other", Assert.Single(selected.Updates).PluginId);
        Assert.Equal(2, plan.Updates.Count);
        Assert.Equal(2, plan.CreateCompatibleSubset(new Version(2, 0)).Updates.Count);
    }

    [Fact]
    public void SamePublishedVersionWithDifferentHashRequiresNewPrefetch()
    {
        var target = CreateUpdate("example", null);
        PluginUpdatePlan plan = new() { SourceUrl = "https://example.invalid", Updates = [target] };
        var revised = plan with { Updates = [target with { ExpectedHash = new string('a', 64) }] };
        Assert.NotEqual(CombinedUpdateCoordinator.CreatePrefetchPlanKey(null, plan),
            CombinedUpdateCoordinator.CreatePrefetchPlanKey(null, revised));
        Assert.Empty((plan with { UnresolvedPlugins = ["other"] }).CreatePackageRequests());
        Assert.Empty((plan with { Updates = [target, target with { PluginId = "" }] }).CreatePackageRequests());
    }
}

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class PluginUpdatePlanTests
{
    [Fact]
    public void LoadedEntryFileVersionPreventsRepeatedUpdatesWhenManifestAndAssemblyVersionsAreStale()
    {
        WpfTestHost.Invoke(() =>
        {
            var assembly = AssemblyBuilder.DefineDynamicAssembly(
                new AssemblyName("plugin-" + Guid.NewGuid().ToString("N")) { Version = new Version(1, 0, 0, 0) },
                AssemblyBuilderAccess.RunAndCollect);
            assembly.SetCustomAttribute(new CustomAttributeBuilder(
                typeof(AssemblyFileVersionAttribute).GetConstructor([typeof(string)])!, ["1.0.4.0"]));
            var plugin = new PluginInfoVM(new PluginInfo
            {
                Manifest = new PluginManifest { Id = "fixture", Version = "1.0" },
                Assembly = assembly,
            }, skipIndividualCheck: true);

            plugin.SetVersionFromBatchCheck("1.0.4.0");
            Assert.Equal(new Version(1, 0, 4, 0), plugin.AssemblyVersion);
            Assert.False(plugin.HasUpdate);
            plugin.SetVersionFromBatchCheck("1.0.4.1");
            Assert.True(plugin.HasUpdate);
        });
    }

    [Fact]
    public void MarketplaceRefreshCannotRetargetPreviewAndDownloadAfterFreeze()
    {
        WpfTestHost.Invoke(() =>
        {
            var plugin = new PluginInfoVM(new PluginInfo
            {
                Manifest = new PluginManifest { Id = "fixture", Version = "1.0" },
                AssemblyVersion = new Version(9, 0), // Saved metadata from a previous load.
                Name = "Original",
                Description = "offline",
            }, skipIndividualCheck: true);
            string hash = new string('f', 64);
            var server = new MarketplacePluginVersionInfo { Version = "2.0", RequiresVersion = "1.2", ChangeLog = "Selected", FileHash = hash };
            CombinedPluginUpdatePlan mutable = new() { SourceUrl = "https://example.invalid", HostVersion = new Version(2, 0) };
            mutable.Updates.Add(new CombinedPluginUpdateItem { Plugin = plugin, VersionInfo = server });
            var plan = mutable.Freeze();

            plugin.Name = plugin.PackageName = "different";
            plugin.AssemblyVersion = new Version(3, 0);
            server.Version = "4.0";
            server.RequiresVersion = "9.9";
            server.ChangeLog = "Unrelated";
            server.FileHash = null;
            mutable.Updates.Clear();
            mutable.UnresolvedPlugins.Add("another");
            var target = Assert.Single(plan.CreateCompatibleSubset(new Version(2, 0)).Updates);
            Assert.Equal("Original", target.DisplayName);
            Assert.Equal("Selected", target.Summary);
            var request = Assert.Single(plan.CreatePackageRequests());
            Assert.Equal("fixture", request.PluginId);
            Assert.Equal("2.0", request.Version);
            Assert.Equal(new Version(1, 0), request.InstalledVersion);
            Assert.Equal(hash, request.ExpectedHash);
            Assert.Equal("https://example.invalid", request.SourceUrl);
        });
    }
}
