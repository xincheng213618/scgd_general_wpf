using System.IO;

namespace ColorVision.UI.Plugins;

/// <summary>
/// Package and transaction stages are keyed by logical ID. Only the installation may have a legacy
/// directory alias. Resolve it from live manifests, never from names supplied by a package or cache.
/// </summary>
internal sealed class InstalledPluginTargets
{
    private readonly string _root;
    private readonly IReadOnlyList<PluginInstallation> _entries;

    internal InstalledPluginTargets(string pluginsDirectory)
    {
        _root = Path.GetFullPath(pluginsDirectory);
        _entries = Directory.Exists(_root) ? PluginInstallation.Discover(_root) : [];
    }

    internal string Resolve(string pluginId)
    {
        if (!PluginUpdater.TryGetPluginTargetDirectory(_root, pluginId, out string canonical))
            throw new InvalidDataException($"Invalid plugin ID '{pluginId}'.");

        var match = _entries.FirstOrDefault(entry => Same(entry.ManifestId, pluginId));
        if (match?.Conflict != null)
            throw new InvalidDataException(match.Conflict);
        if (match != null)
        {
            if (!PluginUpdater.TryGetPluginTargetDirectory(_root, match.DirectoryName, out string target)
                || !Same(target, match.DirectoryPath))
                throw new InvalidDataException($"Invalid installation directory for '{pluginId}'.");
            return target;
        }

        var occupant = _entries.FirstOrDefault(entry => Same(entry.DirectoryPath, canonical));
        if (occupant is { ManifestId: not null } or { ManifestError: not null })
            throw new InvalidDataException($"Cannot confirm that '{canonical}' belongs to '{pluginId}'.");
        return canonical;
    }

    internal void CheckRestore(string pluginId, string recordedDirectory)
    {
        if (!PluginUpdater.TryGetPluginTargetDirectory(_root, Path.GetFileName(recordedDirectory), out string expected)
            || !Same(recordedDirectory, expected))
            throw new InvalidDataException("Plugin restore must stay inside the installation Plugins directory.");

        // A missing or damaged installation is a legitimate reason to restore a backup. Never
        // restore over a folder reassigned to a different plugin or alongside a second copy.
        var occupant = _entries.FirstOrDefault(entry => Same(entry.DirectoryPath, recordedDirectory));
        if ((occupant?.ManifestId != null && !Same(occupant.ManifestId, pluginId))
            || (occupant is { Manifest: null, ManifestError: null } && !Same(occupant.DirectoryName, pluginId))
            || _entries.Any(entry => Same(entry.Id, pluginId) && !Same(entry.DirectoryPath, recordedDirectory)))
            throw new InvalidDataException($"Plugin '{pluginId}' no longer owns the recorded installation path '{recordedDirectory}'.");
    }

    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
