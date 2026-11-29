using ColorVision.UI.Plugins;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ColorVision.Recovery
{
    public static class StartupRecoveryPluginScanner
    {
        private static readonly EnumerationOptions PluginFileEnumerationOptions = new()
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };

        public static IReadOnlyList<StartupRecoveryPluginItem> Scan(
            string pluginsDirectory,
            StartupFailureInfo? previousFailure = null)
            => Scan(pluginsDirectory, previousFailure, PluginLoaderConfig.Instance);

        internal static IReadOnlyList<StartupRecoveryPluginItem> Scan(
            string pluginsDirectory,
            StartupFailureInfo? previousFailure,
            PluginLoaderConfig config)
        {
            if (string.IsNullOrWhiteSpace(pluginsDirectory))
                return Array.Empty<StartupRecoveryPluginItem>();

            string fullPluginsDirectory;
            try
            {
                fullPluginsDirectory = Path.GetFullPath(pluginsDirectory);
            }
            catch
            {
                return Array.Empty<StartupRecoveryPluginItem>();
            }

            List<StartupRecoveryPluginItem> items = new();
            var manifestIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (Directory.Exists(fullPluginsDirectory))
            {
                var directories = Directory.EnumerateDirectories(fullPluginsDirectory)
                    .Select(directory => (Directory: directory, Manifest: ReadManifest(directory)))
                    .ToArray();
                foreach (var entry in directories)
                {
                    if (entry.Manifest.Id != null)
                        manifestIds.Add(entry.Manifest.Id);
                }
                foreach (var entry in directories)
                    items.Add(CreateItem(entry.Directory, entry.Manifest, config, manifestIds));
            }

            AddMissingPluginBackups(items, config, fullPluginsDirectory, manifestIds);
            ApplySuspectedLabels(items, previousFailure);
            return items
                .OrderByDescending(item => item.IsSuspected)
                .ThenByDescending(item => item.LastWriteTime)
                .ThenBy(item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }

        private static (PluginManifest? Manifest, string? Id, bool Invalid) ReadManifest(string directory)
        {
            string manifestPath = Path.Combine(directory, "manifest.json");
            if (!File.Exists(manifestPath))
                return (null, null, false);

            try
            {
                PluginManifest? manifest = JsonConvert.DeserializeObject<PluginManifest>(File.ReadAllText(manifestPath));
                return string.IsNullOrWhiteSpace(manifest?.Id)
                    ? (manifest, null, true)
                    : (manifest, manifest.Id.Trim(), false);
            }
            catch
            {
                return (null, null, true);
            }
        }

        private static StartupRecoveryPluginItem CreateItem(
            string directory,
            (PluginManifest? Manifest, string? Id, bool Invalid) manifestData,
            PluginLoaderConfig config,
            IReadOnlySet<string> manifestIds)
        {
            string directoryName = Path.GetFileName(directory);
            var (manifest, pluginId, invalidManifest) = manifestData;
            string pluginKey = pluginId ?? directoryName;
            string? directoryAlias = pluginId != null && manifestIds.Contains(directoryName) ? null : directoryName;
            PluginInfo? configuredPlugin = config.FindPlugin(pluginId, directoryAlias);

            return new StartupRecoveryPluginItem
            {
                PluginKey = pluginKey,
                PluginId = pluginId,
                DirectoryName = directoryName,
                DirectoryPath = Path.GetFullPath(directory),
                DisplayName = !string.IsNullOrWhiteSpace(manifest?.Name) ? manifest.Name.Trim() : directoryName,
                VersionText = !string.IsNullOrWhiteSpace(manifest?.Version)
                    ? manifest.Version.Trim()
                    : invalidManifest ? "无法读取" : "未知",
                IsEnabled = configuredPlugin?.Enabled ?? true,
                LastWriteTime = GetLatestWriteTime(directory),
                IsLegacy = pluginId == null,
                HasInvalidManifest = invalidManifest,
                IsSuspected = false,
            };
        }

        private static void AddMissingPluginBackups(
            List<StartupRecoveryPluginItem> items,
            PluginLoaderConfig config,
            string pluginsDirectory,
            IReadOnlySet<string> manifestIds)
        {
            string? programDirectory = Directory.GetParent(
                pluginsDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName;
            if (string.IsNullOrWhiteSpace(programDirectory))
                return;

            IReadOnlyList<PluginRecoveryBackupInfo> backups;
            try
            {
                backups = PluginRecoveryBackupService.Instance.GetRecoveryBackupCandidates(programDirectory);
            }
            catch
            {
                // An inaccessible backup store must not hide plugins that are still installed.
                return;
            }

            foreach (PluginRecoveryBackupInfo backup in backups)
            {
                StartupRecoveryPluginItem? existingDirectoryItem = FindPluginByDirectory(
                    items,
                    backup.PluginDirectory);
                if (existingDirectoryItem != null)
                {
                    existingDirectoryItem.SetBackup(backup);
                    continue;
                }

                if (Directory.Exists(backup.PluginDirectory) ||
                    items.Any(item => string.Equals(
                        item.PluginId,
                        backup.PluginId,
                        StringComparison.OrdinalIgnoreCase)))
                    continue;

                string directoryName = Path.GetFileName(backup.PluginDirectory.TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar));
                if (string.IsNullOrWhiteSpace(directoryName))
                    directoryName = backup.PluginId;

                string? directoryAlias = manifestIds.Contains(directoryName) ? null : directoryName;
                PluginInfo? configuredPlugin = config.FindPlugin(backup.PluginId, directoryAlias);
                StartupRecoveryPluginItem item = new()
                {
                    PluginKey = backup.PluginId,
                    PluginId = backup.PluginId,
                    DirectoryName = directoryName,
                    DirectoryPath = backup.PluginDirectory,
                    DisplayName = backup.PluginName,
                    VersionText = string.IsNullOrWhiteSpace(backup.Version) ? "未知" : backup.Version,
                    IsEnabled = configuredPlugin?.Enabled ?? true,
                    LastWriteTime = backup.CreatedUtc.LocalDateTime,
                    IsLegacy = backup.Manifest == null,
                    HasInvalidManifest = false,
                    IsBackupOnly = true,
                    IsSuspected = false,
                };
                item.SetBackup(backup);
                items.Add(item);
            }
        }

        private static StartupRecoveryPluginItem? FindPluginByDirectory(
            IEnumerable<StartupRecoveryPluginItem> items,
            string pluginDirectory)
        {
            string backupDirectory = Path.GetFullPath(pluginDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return items.FirstOrDefault(item =>
                string.Equals(
                    item.DirectoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    backupDirectory,
                    StringComparison.OrdinalIgnoreCase));
        }

        private static DateTime GetLatestWriteTime(string directory)
        {
            DateTime latestUtc;
            try
            {
                latestUtc = Directory.GetLastWriteTimeUtc(directory);
            }
            catch
            {
                return DateTime.MinValue;
            }

            try
            {
                foreach (string file in Directory.EnumerateFiles(directory, "*", PluginFileEnumerationOptions))
                {
                    try
                    {
                        DateTime writeTimeUtc = File.GetLastWriteTimeUtc(file);
                        if (writeTimeUtc > latestUtc)
                            latestUtc = writeTimeUtc;
                    }
                    catch
                    {
                        // A single inaccessible file must not hide the rest of the plugin inventory.
                    }
                }
            }
            catch
            {
                // Directory metadata is still useful when recursive enumeration is unavailable.
            }

            return latestUtc == DateTime.MinValue ? DateTime.MinValue : latestUtc.ToLocalTime();
        }

        private static void ApplySuspectedLabels(
            List<StartupRecoveryPluginItem> items,
            StartupFailureInfo? previousFailure)
        {
            if (previousFailure == null || items.Count == 0)
                return;

            if (!string.IsNullOrWhiteSpace(previousFailure.Component))
            {
                StartupRecoveryPluginItem? matchingItem = items.FirstOrDefault(item =>
                    string.Equals(item.PluginKey, previousFailure.Component, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(item.PluginId, previousFailure.Component, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(item.DirectoryName, previousFailure.Component, StringComparison.OrdinalIgnoreCase));
                if (matchingItem != null)
                {
                    matchingItem.IsSuspected = true;
                    return;
                }
            }

            if (previousFailure.Stage?.Contains("plugin", StringComparison.OrdinalIgnoreCase) != true)
                return;

            StartupRecoveryPluginItem? latestEnabledPlugin = items
                .Where(item => item.IsEnabled && item.LastWriteTime != DateTime.MinValue)
                .OrderByDescending(item => item.LastWriteTime)
                .FirstOrDefault();
            if (latestEnabledPlugin != null)
                latestEnabledPlugin.IsSuspected = true;
        }
    }
}
