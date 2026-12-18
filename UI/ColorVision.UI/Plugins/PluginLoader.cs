#pragma warning disable CA1310,CA1863,CS8601,CS8602
using log4net;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;


namespace ColorVision.UI.Plugins
{
    public static class PluginLoader
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(PluginLoader));
        private static PluginLoadReport _lastReport = PluginLoadReport.Empty;
        private static readonly HashSet<string> RetiredPluginIds = new(StringComparer.OrdinalIgnoreCase)
        {
            "EventVWR",
            "CameraTest"
        };

        public static PluginLoaderConfig Config => PluginLoaderConfig.Instance;

        /// <summary>The report of the most recent load pass; empty before the first pass.</summary>
        public static PluginLoadReport LastReport => Volatile.Read(ref _lastReport);

        public static bool LastLoadCompletedWithoutFailures => !LastReport.HasFailures;

        internal static bool IsRetiredPlugin(string? pluginId)
        {
            return !string.IsNullOrWhiteSpace(pluginId) && RetiredPluginIds.Contains(pluginId);
        }

        internal static bool ShouldSkipPlugin(IEnumerable<string>? skipOncePluginIds, string? manifestId, string? directoryName)
        {
            if (skipOncePluginIds == null)
                return false;

            foreach (string pluginId in skipOncePluginIds)
            {
                if (string.IsNullOrWhiteSpace(pluginId))
                    continue;

                if (string.Equals(pluginId, manifestId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(pluginId, directoryName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool IsPluginAssemblyAvailable([NotNullWhen(true)] string? dllPath)
        {
            return !string.IsNullOrWhiteSpace(dllPath) && File.Exists(dllPath);
        }

        public static PluginLoadReport LoadPlugins()
        {
            return LoadPlugins("Plugins");
        }

        public static PluginLoadReport LoadPlugins(ModuleCatalog moduleCatalog)
        {
            ArgumentNullException.ThrowIfNull(moduleCatalog);
            return LoadPlugins("Plugins", moduleCatalog);
        }

        public static PluginLoadReport LoadPlugins(ModuleCatalog moduleCatalog, IEnumerable<string>? skipOncePluginIds)
        {
            return LoadPlugins(moduleCatalog, skipOncePluginIds, null);
        }

        public static PluginLoadReport LoadPlugins(ModuleCatalog moduleCatalog, IEnumerable<string>? skipOncePluginIds, Action<string>? onPluginLoading)
        {
            ArgumentNullException.ThrowIfNull(moduleCatalog);
            return LoadPlugins("Plugins", moduleCatalog, skipOncePluginIds, onPluginLoading);
        }

        public static PluginLoadReport LoadPlugins(string path)
        {
            return LoadPlugins(path, null);
        }

        private static PluginLoadReport LoadPlugins(string path, ModuleCatalog? moduleCatalog)
        {
            return LoadPlugins(path, moduleCatalog, null, null);
        }

        public static Task<PluginLoadReport> LoadPluginsAsync(ModuleCatalog moduleCatalog, IEnumerable<string>? skipOncePluginIds,
            Action<string>? onPluginLoading, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return LoadPluginsCoreAsync("Plugins", moduleCatalog, skipOncePluginIds, onPluginLoading, PluginLoaderConfig.Instance,
                async () =>
                {
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                    cancellationToken.ThrowIfCancellationRequested();
                });
        }

        private static PluginLoadReport LoadPlugins(
            string path,
            ModuleCatalog? moduleCatalog,
            IEnumerable<string>? skipOncePluginIds,
            Action<string>? onPluginLoading)
        {
            return LoadPluginsCoreAsync(path, moduleCatalog, skipOncePluginIds, onPluginLoading, PluginLoaderConfig.Instance, null).GetAwaiter().GetResult();
        }

        internal static async Task<PluginLoadReport> LoadPluginsCoreAsync(string path, ModuleCatalog? moduleCatalog,
            IEnumerable<string>? skipOncePluginIds, Action<string>? onPluginLoading, PluginLoaderConfig pluginConfig, Func<Task>? yieldToUi)
        {
            var results = new List<PluginLoadResult>();
            Volatile.Write(ref _lastReport, PluginLoadReport.Empty);
            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }
            path = Path.GetFullPath(path);
            var entries = PluginInstallation.Discover(path);
            var skip = new HashSet<string>(skipOncePluginIds?.Where(id => !string.IsNullOrWhiteSpace(id)) ?? [],
                StringComparer.OrdinalIgnoreCase);
            var manifestIds = entries.Select(entry => entry.ManifestId).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var dependencies = new PluginDependencyValidator();
            pluginConfig.Reconcile(entries, manifestIds);

            foreach (var entry in entries)
            {
                if (yieldToUi != null)
                    await yieldToUi();

                try
                {
                    results.Add(LoadInstallation(entry, pluginConfig, manifestIds, skip, dependencies, moduleCatalog, onPluginLoading));
                }
                catch (Exception ex)
                {
                    log.Error($"Unable to load plugin '{entry.Id}' at '{entry.DirectoryPath}'.", ex);
                    results.Add(new PluginLoadResult(entry.Id, entry.DirectoryPath, PluginLoadStatus.Failed, ex.Message,
                        string.Format(Properties.Resources.PluginLoadError, ex.Message), ex));
                }
            }

            if (pluginConfig.IsStateAvailable)
                pluginConfig.Save();
            AssemblyHandler.GetInstance().RefreshAssemblies();
            var report = new PluginLoadReport(results.ToArray());
            Volatile.Write(ref _lastReport, report);
            return report;
        }

        private static PluginLoadResult LoadInstallation(PluginInstallation entry, PluginLoaderConfig config,
            IReadOnlySet<string> manifestIds, IReadOnlySet<string> skip, PluginDependencyValidator dependencies,
            ModuleCatalog? catalog, Action<string>? loading)
        {
            string directory = entry.DirectoryPath;
            string id = entry.Id;
            PluginLoadResult Result(PluginLoadStatus status) => new(id, directory, status);
            PluginLoadResult Failure(string message, string? userMessage = null, Exception? error = null)
            {
                log.Warn(message, error);
                return new PluginLoadResult(id, directory, PluginLoadStatus.Failed, message, userMessage, error);
            }

            if (IsRetiredPlugin(entry.DirectoryName))
                return Result(PluginLoadStatus.Retired);
            if (!config.IsStateAvailable)
                return Failure(config.LoadError!, config.LoadError);

            // A folder may itself be the ID of a different installation. Never rename its owner's key.
            string? alias = manifestIds.Contains(entry.DirectoryName) ? null : entry.DirectoryName;
            PluginInfo? saved = config.FindPlugin(entry.ManifestId, entry.ManifestId == null ? entry.DirectoryName : alias);
            if (entry.Manifest == null && saved is { Enabled: false })
                return Result(PluginLoadStatus.Disabled);
            if (skip.Contains(entry.DirectoryName))
                return Result(PluginLoadStatus.Skipped);
            if (entry.ManifestError != null)
                return Failure($"Invalid manifest at '{directory}': {entry.ManifestError.Message}", error: entry.ManifestError);
            if (entry.Conflict != null && saved is not { Enabled: false })
                return Failure(entry.Conflict);

            PluginInfo? info = null;
            if (entry.Manifest is { } manifest)
            {
                info = config.MergePluginEntries(id, alias) ?? new PluginInfo();
                config.Plugins[id] = info;
                if (entry.Conflict == null)
                {
                    info.SetInstallation(directory);
                    info.Manifest = manifest;
                    info.Name = manifest.Name;
                    info.Description = manifest.Description;
                }
                if (IsRetiredPlugin(id))
                {
                    info.Enabled = false;
                    return Result(PluginLoadStatus.Retired);
                }
                if (!info.Enabled)
                    return Result(PluginLoadStatus.Disabled);
                if (skip.Contains(id))
                    return Result(PluginLoadStatus.Skipped);
            }

            loading?.Invoke(id);
            string dllPath = PluginInstallation.GetEntryPath(directory, entry.Manifest);
            if (!IsPluginAssemblyAvailable(dllPath))
                return Failure($"Plugin assembly was not found: '{dllPath}'.");

            if (info != null)
            {
                Version? host = Assembly.GetEntryAssembly()?.GetName().Version;
                if (!PluginInstallation.SupportsHost(info.Manifest.Requires, host))
                    return Failure($"Plugin '{id}' requires host {info.Manifest.Requires}, installed host: {host}.");
                info.DepsJson = dependencies.ReadAndValidate(directory, dllPath);
            }
            else
            {
                dependencies.ReadAndValidate(directory, dllPath, legacy: true);
            }

            Assembly assembly = Assembly.LoadFrom(dllPath);
            if (!string.Equals(Path.GetFullPath(assembly.Location), dllPath, StringComparison.OrdinalIgnoreCase))
                return Failure($"Requested plugin entry '{dllPath}' resolved to an already loaded assembly at '{assembly.Location}'.");
            catalog?.AddPlugin(id, assembly);
            if (info != null)
            {
                AssemblyName name = assembly.GetName();
                info.Assembly = assembly;
                info.AssemblyName = name.Name;
                info.AssemblyVersion = name.Version;
                info.AssemblyBuildDate = File.GetLastWriteTime(assembly.Location);
                info.AssemblyPath = assembly.Location;
                info.AssemblyCulture = name.CultureInfo?.Name ?? "neutral";
                info.AssemblyPublicKeyToken = BitConverter.ToString(name.GetPublicKeyToken() ?? []);
            }
            log.Info($"Loaded plugin '{id}': {dllPath}");
            return Result(PluginLoadStatus.Loaded) with
            {
                Entry = entry.ManifestSha256 == null ? null
                    : new LoadedPluginEntry(entry.ManifestSha256, dllPath, assembly.ManifestModule.ModuleVersionId)
            };
        }
    }
}
