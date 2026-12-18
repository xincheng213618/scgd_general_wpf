using System.Collections.Immutable;

namespace ColorVision.UI.Desktop.Marketplace;

/// <summary>Metadata selected for one installed plugin. No live marketplace entry or mutable server DTO is retained.</summary>
public sealed record PluginUpdateTarget(
    string PluginId,
    string DisplayName,
    Version? InstalledVersion,
    string TargetVersion,
    string? RequiresVersion = null,
    string? ExpectedHash = null,
    string? Summary = null,
    string? AssemblyName = null);

/// <summary>The same identities and hashes drive preview, download, and installation on exit.</summary>
public sealed record PluginUpdatePlan
{
    public Version? HostVersion { get; init; }
    public string? SourceUrl { get; init; }
    public ImmutableList<PluginUpdateTarget> Updates { get; init; } = [];
    public ImmutableList<string> SkippedIncompatiblePlugins { get; init; } = [];
    public ImmutableList<string> UnresolvedPlugins { get; init; } = [];
    public bool HasUpdates => Updates.Count > 0;
    public bool IsComplete => UnresolvedPlugins.Count == 0;

    public PluginUpdatePlan CreateCompatibleSubset(Version hostVersion)
    {
        var compatible = ImmutableList.CreateBuilder<PluginUpdateTarget>();
        var skipped = SkippedIncompatiblePlugins.ToBuilder();
        foreach (PluginUpdateTarget target in Updates)
        {
            if (PluginUpdateCompatibility.IsCompatibleWithHostVersion(target.RequiresVersion, hostVersion))
                compatible.Add(target);
            else
                skipped.Add(target.DisplayName);
        }
        return this with { HostVersion = hostVersion, Updates = compatible.ToImmutable(), SkippedIncompatiblePlugins = skipped.ToImmutable() };
    }

    public PluginUpdatePlan SelectPlugins(IReadOnlySet<string> selectedIds) =>
        this with { Updates = Updates.RemoveAll(item => !selectedIds.Contains(item.PluginId)) };

    internal List<MarketplacePackageRequest> CreatePackageRequests()
    {
        if (!IsComplete || Updates.Any(item => string.IsNullOrWhiteSpace(item.PluginId) || string.IsNullOrWhiteSpace(item.TargetVersion)))
            return [];

        return Updates.Select(item => new MarketplacePackageRequest
        {
            PluginId = item.PluginId,
            Version = item.TargetVersion,
            InstalledVersion = item.InstalledVersion,
            ExpectedHash = item.ExpectedHash,
            SourceUrl = SourceUrl,
        }).ToList();
    }
}
