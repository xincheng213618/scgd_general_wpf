using ColorVision.Common.MVVM;
using log4net;
using Newtonsoft.Json;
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
            return preferred;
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
            try
            {
                string? directory = Path.GetDirectoryName(ConfigFilePath);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                string json = JsonConvert.SerializeObject(this, Formatting.Indented);
                File.WriteAllText(ConfigFilePath, json);
            }
            catch (Exception ex)
            {
                log.Warn($"Save plugin config failed: {ConfigFilePath}", ex);
            }
        }

        internal static PluginLoaderConfig Load(string configFilePath)
        {
            try
            {
                if (File.Exists(configFilePath))
                {
                    string json = File.ReadAllText(configFilePath);
                    PluginLoaderConfig? config = JsonConvert.DeserializeObject<PluginLoaderConfig>(json);
                    if (config != null)
                    {
                        config.ConfigFilePath = configFilePath;
                        config.Plugins ??= new Dictionary<string, PluginInfo>();
                        return config;
                    }
                }
            }
            catch (Exception ex)
            {
                log.Warn($"Load plugin config failed: {configFilePath}", ex);
            }

            return new PluginLoaderConfig { ConfigFilePath = configFilePath };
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
