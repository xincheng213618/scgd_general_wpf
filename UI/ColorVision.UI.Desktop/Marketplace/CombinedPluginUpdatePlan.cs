using ColorVision.UI.Marketplace;

namespace ColorVision.UI.Desktop.Marketplace
{
    // Retain the original marketplace API for callers displaying PluginInfoVMs.
    // The host and downloads keep only the immutable plan produced at this boundary.
    public class CombinedPluginUpdatePlan
    {
        public Version? HostVersion { get; init; }
        public string? SourceUrl { get; init; }
        public List<CombinedPluginUpdateItem> Updates { get; } = new();
        public List<string> SkippedIncompatiblePlugins { get; } = new();
        public List<string> UnresolvedPlugins { get; } = new();
        public bool HasUpdates => Updates.Count > 0;
        public bool IsComplete => UnresolvedPlugins.Count == 0;

        public PluginUpdatePlan Freeze() => new()
        {
            HostVersion = HostVersion,
            SourceUrl = SourceUrl,
            Updates = [.. Updates.Select(item => item.Freeze())],
            SkippedIncompatiblePlugins = [.. SkippedIncompatiblePlugins],
            UnresolvedPlugins = [.. UnresolvedPlugins],
        };

        public CombinedPluginUpdatePlan CreateCompatibleSubset(Version hostVersion)
        {
            CombinedPluginUpdatePlan subset = new() { HostVersion = hostVersion, SourceUrl = SourceUrl };
            subset.Updates.AddRange(Updates.Where(item => PluginUpdateCompatibility.IsCompatibleWithHostVersion(item.VersionInfo.RequiresVersion, hostVersion)));
            subset.SkippedIncompatiblePlugins.AddRange(SkippedIncompatiblePlugins);
            subset.UnresolvedPlugins.AddRange(UnresolvedPlugins);
            subset.SkippedIncompatiblePlugins.AddRange(Updates
                .Where(item => !PluginUpdateCompatibility.IsCompatibleWithHostVersion(item.VersionInfo.RequiresVersion, hostVersion))
                .Select(item => item.Plugin.Name ?? item.Plugin.PackageName ?? "Unknown"));
            return subset;
        }
    }

    public class CombinedPluginUpdateItem
    {
        public required PluginInfoVM Plugin { get; init; }
        public required MarketplacePluginVersionInfo VersionInfo { get; init; }

        internal PluginUpdateTarget Freeze()
        {
            string id = Plugin.PackageName ?? string.Empty;
            string? note = string.IsNullOrWhiteSpace(VersionInfo.ChangeLog) ? Plugin.PluginInfo?.ChangeLog : VersionInfo.ChangeLog;
            return new PluginUpdateTarget(id, Plugin.Name ?? Plugin.PluginInfo?.Name ?? id, Plugin.AssemblyVersion,
                VersionInfo.Version, VersionInfo.RequiresVersion, VersionInfo.FileHash,
                string.IsNullOrWhiteSpace(note) ? Plugin.Description : note, Plugin.AssemblyName);
        }
    }
}
