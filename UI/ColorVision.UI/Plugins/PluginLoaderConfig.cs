using ColorVision.Common.MVVM;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace ColorVision.UI.Plugins
{
    public class PluginLoaderConfig : ViewModelBase
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(PluginLoaderConfig));
        private static readonly object locker = new();
        private static PluginLoaderConfig? _instance;
        private static bool _processExitRegistered;
        private Dictionary<string, bool> _savedStates = new(StringComparer.Ordinal);

        [JsonIgnore]
        public bool IsStateAvailable { get; private set; } = true;

        [JsonIgnore]
        public string? LoadError { get; private set; }

        public static PluginLoaderConfig Instance
        {
            get
            {
                lock (locker)
                {
                    _instance ??= Load(GetCurrentConfigFilePath());
                    RegisterProcessExitSave();
                    return _instance;
                }
            }
        }

        [JsonIgnore]
        public string ConfigFilePath { get; private set; } = GetCurrentConfigFilePath();

        // 用插件Id作为Key，保证唯一性
        public Dictionary<string, PluginInfo> Plugins { get; set; } = new Dictionary<string, PluginInfo>();

        public PluginInfo? FindPlugin(string? manifestId, string? directoryAlias)
        {
            PluginInfo? preferred = null;
            string? key = manifestId ?? directoryAlias;
            foreach (var pair in FindMatchingPlugins(manifestId, directoryAlias))
            {
                if (!pair.Value.Enabled)
                    return pair.Value;
                if (preferred == null || string.Equals(pair.Key, key, StringComparison.Ordinal))
                    preferred = pair.Value;
            }
            if (preferred == null && manifestId == null && directoryAlias != null)
            {
                // A damaged or temporarily absent manifest cannot supply its ID. Only reuse the
                // disabled flag, never infer an entry DLL from the previous scan.
                return Plugins.Values.FirstOrDefault(plugin => !plugin.Enabled &&
                    string.Equals(plugin.DirectoryName, directoryAlias, StringComparison.OrdinalIgnoreCase));
            }
            return preferred;
        }

        internal void Reconcile(IReadOnlyList<PluginInstallation> entries, IReadOnlySet<string> manifestIds)
        {
            var folders = entries.Select(entry => entry.DirectoryName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool unresolved = entries.Any(entry => entry.Manifest == null);
            foreach (var (key, plugin) in Plugins.ToArray())
            {
                plugin.SetInstallation(null);
                if (manifestIds.Contains(key.Trim()) || folders.Contains(key)
                    || (plugin.DirectoryName != null && folders.Contains(plugin.DirectoryName)))
                    continue;
                // Old caches may have no saved folder. Keep their disable decision until all
                // manifests are readable; never present these historical rows as live installs.
                if (!plugin.Enabled && unresolved) continue;
                Plugins.Remove(key);
            }
        }

        internal PluginInfo? MergePluginEntries(string? manifestId, string? directoryAlias)
        {
            string? key = manifestId ?? directoryAlias;
            if (key == null)
                return null;

            var matches = FindMatchingPlugins(manifestId, directoryAlias).ToArray();
            if (matches.Length == 0)
                return null;

            PluginInfo info = Plugins.GetValueOrDefault(key) ?? matches[0].Value;
            info.Enabled = matches.All(pair => pair.Value.Enabled);
            foreach (var pair in matches)
            {
                if (!string.Equals(pair.Key, key, StringComparison.Ordinal))
                    Plugins.Remove(pair.Key);
            }
            Plugins[key] = info;
            return info;
        }

        private IEnumerable<KeyValuePair<string, PluginInfo>> FindMatchingPlugins(string? manifestId, string? directoryAlias)
        {
            return Plugins.Where(pair => pair.Value != null &&
                ((manifestId != null && string.Equals(pair.Key.Trim(), manifestId, StringComparison.OrdinalIgnoreCase)) ||
                 string.Equals(pair.Key, directoryAlias, StringComparison.OrdinalIgnoreCase)));
        }

        public void Save()
        {
            try { SaveOrThrow(); }
            catch (Exception ex) { log.Warn($"Save plugin config failed: {ConfigFilePath}", ex); }
        }

        public void SaveOrThrow()
        {
            if (!IsStateAvailable)
                throw new InvalidDataException(LoadError);

            using var lease = ConfigFileStore.AcquireLock(ConfigFilePath);
            PluginLoaderConfig latest = ReadState(ConfigFilePath, out bool recovered);
            // ProcessExit must not replay the enabled flags captured when this instance started.
            // Only an explicit change since our last read/save takes priority over a newer disk value.
            foreach (var (key, disk) in latest.Plugins)
            {
                if (Plugins.TryGetValue(key, out var current))
                {
                    if (_savedStates.TryGetValue(key, out bool original))
                    {
                        if (current.Enabled == original)
                            current.Enabled = disk.Enabled;
                    }
                    else if (!disk.Enabled)
                        current.Enabled = false;
                }
                else if (!_savedStates.ContainsKey(key))
                {
                    Plugins[key] = disk;
                }
            }

            if (recovered && File.Exists(ConfigFilePath))
                File.Copy(ConfigFilePath, $"{ConfigFilePath}.invalid-{Guid.NewGuid():N}");

            JObject snapshot = JObject.FromObject(this);
            if (recovered || !File.Exists(ConfigFilePath) || !JToken.DeepEquals(snapshot, JObject.FromObject(latest)))
                ConfigFileStore.Write(ConfigFilePath, snapshot);
            RememberStates();

            // Mirror the latest durable state, including the first disable. A previous-generation
            // backup could silently turn a plugin back on if the current file became unreadable.
            string backupPath = ConfigFilePath + ".bak";
            if (!ConfigFileStore.TryRead(backupPath, out JObject backup, ex => log.Warn("Invalid plugin state backup.", ex))
                || !JToken.DeepEquals(backup, snapshot))
                ConfigFileStore.Write(backupPath, snapshot);
        }

        private void RememberStates() =>
            _savedStates = Plugins.ToDictionary(pair => pair.Key, pair => pair.Value.Enabled, StringComparer.Ordinal);

        internal static PluginLoaderConfig Load(string configFilePath)
        {
            try
            {
                using var lease = ConfigFileStore.AcquireLock(configFilePath);
                PluginLoaderConfig config = ReadState(configFilePath, out _);
                config.RememberStates();
                return config;
            }
            catch (Exception ex)
            {
                log.Warn($"Cannot determine plugin enablement: {configFilePath}", ex);
                return new PluginLoaderConfig
                {
                    ConfigFilePath = configFilePath,
                    IsStateAvailable = false,
                    LoadError = $"无法读取插件启用状态，请检查配置文件及备份。{configFilePath} ({ex.GetBaseException().Message})"
                };
            }
        }

        private static PluginLoaderConfig ReadState(string path, out bool recovered)
        {
            recovered = false;
            if (!Exists(path) && !Exists(path + ".bak"))
                return new PluginLoaderConfig { ConfigFilePath = path };
            try { return Read(path, path); }
            catch (Exception ex)
            {
                log.Warn($"Reading backup of plugin state after load failed: {path}", ex);
                recovered = true;
                return Read(path + ".bak", path);
            }
        }

        private static bool Exists(string path)
        {
            try { _ = File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private static PluginLoaderConfig Read(string file, string primary)
        {
            Exception? failure = null;
            if (!ConfigFileStore.TryRead(file, out JObject data, ex => failure = ex)
                || data.GetValue(nameof(Plugins), StringComparison.OrdinalIgnoreCase) is not JObject)
                throw new InvalidDataException($"Invalid plugin configuration: {file}", failure);
            var config = data.ToObject<PluginLoaderConfig>();
            if (config?.Plugins == null || config.Plugins.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value == null))
                throw new InvalidDataException($"Invalid plugin state entry: {file}");
            config.ConfigFilePath = primary;
            return config;
        }

        private static void RegisterProcessExitSave()
        {
            if (_processExitRegistered)
                return;

            AppDomain.CurrentDomain.ProcessExit += (s, e) => _instance?.Save();
            _processExitRegistered = true;
        }

        private static string GetCurrentConfigFilePath()
        {
            string configDirectory = GetConfigDirectory();
            string installHash = GetInstallHash(AppDomain.CurrentDomain.BaseDirectory);
            return Path.Combine(configDirectory, "Plugins", $"{installHash}.json");
        }

        private static string GetConfigDirectory()
        {
            if (Directory.Exists("Config"))
            {
                return Path.GetFullPath("Config");
            }

            Assembly? entryAssembly = Assembly.GetEntryAssembly();
            string company = entryAssembly?.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company
                ?? entryAssembly?.GetName().Name
                ?? "ColorVision";

            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), company, "Config");
        }

        [SuppressMessage("Security", "CA5351:不要使用损坏的加密算法", Justification = "MD5 is only used as a stable cache file name for the install path.")]
        private static string GetInstallHash(string baseDirectory)
        {
            string normalizedPath = Path.GetFullPath(baseDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToUpperInvariant();

            byte[] hashBytes = MD5.HashData(Encoding.UTF8.GetBytes(normalizedPath));
            return Convert.ToHexString(hashBytes).ToLowerInvariant();
        }
    }
}
