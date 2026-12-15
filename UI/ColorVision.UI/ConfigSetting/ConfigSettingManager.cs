using log4net;
using System.Reflection;

#pragma warning disable CS8619, CS8625

namespace ColorVision.UI
{
    public class ConfigSettingManager
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ConfigSettingManager));
        private static ConfigSettingManager _instance;
        private static readonly object _locker = new();
        public static ConfigSettingManager GetInstance() { lock (_locker) { return _instance ??= new ConfigSettingManager(); } }

        private readonly AssemblyHandler _assemblies;
        private long _invalidation;
        private volatile SettingsSnapshot? _snapshot;
        private readonly record struct VersionKey(long Modules, long Configuration, long Invalidation);
        private sealed record SettingsSnapshot(VersionKey Version, List<ConfigSettingMetadata> Items);

        public ConfigSettingManager() : this(AssemblyHandler.Instance) { }
        internal ConfigSettingManager(AssemblyHandler assemblies) => _assemblies = assemblies;

        private VersionKey CurrentVersion => new(_assemblies.DiscoveryVersion, ConfigService.Revision, Volatile.Read(ref _invalidation));

        public List<ConfigSettingMetadata> GetAllSettings()
        {
            VersionKey version = CurrentVersion;
            if (_snapshot is { } cached && cached.Version == version) return cached.Items;

            // Never hold a lock across plugin constructors or config resolution. A reload while a
            // provider is enumerating must not publish the old Source as the current configuration.
            var items = BuildSettings();
            if (version != CurrentVersion)
            {
                version = CurrentVersion;
                items = BuildSettings();
            }
            if (version == CurrentVersion)
                _snapshot = new SettingsSnapshot(version, items);
            return items;
        }

        private List<ConfigSettingMetadata> BuildSettings()
        {
            var allSettings = new List<ConfigSettingMetadata>();

            // 1. 接口方式：IConfigSettingProvider（复杂场景）
            foreach (var t in _assemblies.GetImplementationTypes(typeof(IConfigSettingProvider)))
            {
                try
                {
                    if (Activator.CreateInstance(t) is IConfigSettingProvider provider)
                    {
                        allSettings.AddRange(provider.GetConfigSettings().Where(item => item != null).ToArray());
                    }
                }
                catch (Exception ex)
                {
                    log.Warn($"Create IConfigSettingProvider failed: {t.FullName}: {ex.Message}");
                }
            }

            // 2. 属性标注方式：[ConfigSetting] on IConfig properties（简单场景）
            foreach (var configType in _assemblies.GetImplementationTypes(typeof(IConfig)))
            {
                try
                {
                    object instance = null;
                    foreach (var prop in configType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                    {
                        var attr = prop.GetCustomAttribute<ConfigSettingAttribute>();
                        if (attr == null) continue;

                        // 延迟获取单例：仅在发现属性标注时才去 ConfigService 取实例
                        if (instance == null)
                        {
                            if (ConfigService.Instance == null)
                            {
                                log.Warn($"[ConfigSetting] skipped: ConfigService not initialized for {configType.Name}");
                                break;
                            }
                            try
                            {
                                instance = ConfigService.Instance.GetRequiredService(configType);
                            }
                            catch
                            {
                                log.Warn($"[ConfigSetting] skipped: GetRequiredService failed for {configType.Name}");
                                break;
                            }
                        }

                        allSettings.Add(new ConfigSettingMetadata
                        {
                            Order = attr.Order,
                            Group = attr.Group,
                            Name = attr.Name,
                            Description = attr.Description,
                            Section = attr.Section,
                            Layout = attr.Layout,
                            Type = ConfigSettingType.Property,
                            BindingName = prop.Name,
                            Source = instance,
                        });
                    }
                }
                catch (Exception ex)
                {
                    log.Warn($"[ConfigSetting] scan failed for {configType.FullName}: {ex.Message}");
                }
            }

            return allSettings.GroupBy(s => s.Type)
                .SelectMany(g => g.OrderBy(s => s.Order)).ToList();
        }

        public void InvalidateCache()
        {
            Interlocked.Increment(ref _invalidation);
            _snapshot = null;
        }
    }
}

#pragma warning restore CS8619, CS8625
