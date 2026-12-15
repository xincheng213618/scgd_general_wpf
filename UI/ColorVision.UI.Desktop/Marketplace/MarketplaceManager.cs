#pragma warning disable CA1001,CA1822,CA1863,CS8604
using ColorVision.Common.MVVM;
using ColorVision.UI.Desktop.Properties;
using ColorVision.UI.Marketplace;
using ColorVision.UI.Plugins;
using ColorVision.Update;
using log4net;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;

namespace ColorVision.UI.Desktop.Marketplace
{
  
    public class MarketplaceWindowConfig : WindowConfig
    {
        public static MarketplaceWindowConfig Instance => ConfigService.Instance.GetRequiredService<MarketplaceWindowConfig>();
    }


    public class MarketplaceManager:ViewModelBase
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(MarketplaceManager));
        private static MarketplaceManager _instance;
        private static readonly object _locker = new();
        private readonly MarketplacePackageDownloadService _packageDownloadService = MarketplacePackageDownloadService.GetInstance();
        private object? _currentDetailContext;
        private PluginInfoVM? _selectedInstalledPlugin;
        private bool _isMarketplaceTabActive;
        private CancellationTokenSource? _activeOperationCancellation;
        public static MarketplaceManager GetInstance() { lock (_locker) { _instance ??= new MarketplaceManager(); return _instance; } }
        public ObservableCollection<PluginInfoVM> Plugins { get; private set; } = new ObservableCollection<PluginInfoVM>();
        public MarketplaceCatalogViewModel Catalog { get; }
        public static MarketplaceWindowConfig Config => MarketplaceWindowConfig.Instance;
        public RelayCommand EditConfigCommand { get; set; }
        public RelayCommand InstallPackageCommand { get; set; }
        public ICommand DownloadPackageCommand { get; set; }
        public RelayCommand RestartCommand { get; set; }
        public ICommand RefreshVersionsCommand { get; set; }

        // 在 PluginLoader 类中添加
        public ICommand UpdateAllCommand { get; set; }

        public int UpdateAvailableCount { get => _UpdateAvailableCount; set { _UpdateAvailableCount = value; OnPropertyChanged(); } }
        private int _UpdateAvailableCount;
        public bool IsBusy { get => _isBusy; private set { _isBusy = value; OnPropertyChanged(); } }
        private bool _isBusy;
        private readonly SemaphoreSlim _refreshVersionsLock = new(1, 1);

        public PluginInfoVM? SelectedInstalledPlugin
        {
            get => _selectedInstalledPlugin;
            set
            {
                if (ReferenceEquals(_selectedInstalledPlugin, value))
                    return;

                _selectedInstalledPlugin = value;
                OnPropertyChanged();
                UpdateCurrentDetailContext();
                OnPropertyChanged(nameof(HasCurrentSelection));
            }
        }

        public bool HasCurrentSelection => IsMarketplaceTabActive ? Catalog.SelectedPlugin != null : SelectedInstalledPlugin != null;

        public object? CurrentDetailContext
        {
            get => _currentDetailContext;
            private set
            {
                if (ReferenceEquals(_currentDetailContext, value))
                    return;

                _currentDetailContext = value;
                OnPropertyChanged();
            }
        }

        public bool IsMarketplaceTabActive
        {
            get => _isMarketplaceTabActive;
            set
            {
                if (_isMarketplaceTabActive == value)
                    return;

                _isMarketplaceTabActive = value;
                OnPropertyChanged();
                UpdateCurrentDetailContext();
                OnPropertyChanged(nameof(HasCurrentSelection));
            }
        }

        public MarketplaceManager()
        {
            Catalog = new MarketplaceCatalogViewModel(FindInstalledPlugin, SetMarketplaceDetailContext);
            Catalog.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MarketplaceCatalogViewModel.SelectedPlugin))
                    OnPropertyChanged(nameof(HasCurrentSelection));
            };

            foreach (var item in UI.Plugins.PluginLoader.Config.Plugins)
            {
                if (item.Value.IsInstalled && item.Value.Manifest != null)
                {
                    // Version state is populated by the batch update check.
                    PluginInfoVM info = new PluginInfoVM(item.Value, skipIndividualCheck: true);
                    info.PropertyChanged += (s, e) =>
                    {
                        if (e.PropertyName == nameof(PluginInfoVM.HasUpdate))
                        {
                            UpdateAvailableCount = Plugins.Count(p => p.HasUpdate);
                        }
                    };
                    Plugins.Add(info);
                }
            }

            InstallPackageCommand = new RelayCommand(a => InstallPackage());
            DownloadPackageCommand = new AsyncRelayCommand(_ => RunUserOperationAsync(DownloadPackageAsync), logger: log);
            EditConfigCommand = new RelayCommand(a => new PropertyEditorWindow(Config) { Owner = Application.Current.GetActiveWindow(), WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog());
            RestartCommand = new RelayCommand(a => Restart());
            RefreshVersionsCommand = new AsyncRelayCommand(_ => RunUserOperationAsync(token => RefreshVersionsAsync(token, forceRefresh: true)), logger: log);
            UpdateAllCommand = new AsyncRelayCommand(_ => RunUserOperationAsync(UpdateAllAsync), logger: log);

        }

        private async Task RunUserOperationAsync(Func<CancellationToken, Task> operation)
        {
            CancellationTokenSource operationCancellation = BeginUserOperation();
            try
            {
                IsBusy = true;
                await operation(operationCancellation.Token);
            }
            catch (OperationCanceledException)
            {
                log.Debug("Marketplace operation canceled.");
            }
            catch (Exception ex)
            {
                log.Error("Marketplace operation failed.", ex);
            }
            finally
            {
                IsBusy = false;
                if (ReferenceEquals(_activeOperationCancellation, operationCancellation))
                {
                    _activeOperationCancellation = null;
                }

                operationCancellation.Dispose();
            }
        }

        private CancellationTokenSource BeginUserOperation()
        {
            CancelActiveOperations();
            _activeOperationCancellation = new CancellationTokenSource();
            return _activeOperationCancellation;
        }

        public void CancelActiveOperations()
        {
            CancelAndDispose(ref _activeOperationCancellation);
        }

        public Task EnsureMarketplaceCatalogLoadedAsync(CancellationToken cancellationToken = default)
        {
            return Catalog.InitializeAsync(cancellationToken);
        }

        public Task RefreshMarketplaceCatalogAsync(CancellationToken cancellationToken = default)
        {
            return Catalog.RefreshAsync(forceReload: true, cancellationToken);
        }

        private PluginInfoVM? FindInstalledPlugin(string pluginId)
        {
            return Plugins.FirstOrDefault(plugin => string.Equals(plugin.PackageName, pluginId, StringComparison.OrdinalIgnoreCase));
        }

        private void SetMarketplaceDetailContext(MarketplaceDetailContext? detailContext)
        {
            if (IsMarketplaceTabActive)
            {
                CurrentDetailContext = detailContext;
            }
        }

        private void UpdateCurrentDetailContext()
        {
            CurrentDetailContext = IsMarketplaceTabActive
                ? Catalog.SelectedDetailContext
                : SelectedInstalledPlugin;
        }

        public async Task RefreshVersionsAsync(CancellationToken cancellationToken = default, bool forceRefresh = false)
        {
            string sourceUrl = await UpdateSourceSelector.GetUpdateSourceUrlAsync(cancellationToken, forceRefresh);
            await RefreshVersionsForSourceAsync(sourceUrl, cancellationToken);
        }

        public async Task<IReadOnlyDictionary<string, string?>> RefreshVersionsForSourceAsync(string sourceUrl, CancellationToken cancellationToken)
        {
            bool lockTaken = false;
            try
            {
                await _refreshVersionsLock.WaitAsync(cancellationToken);
                lockTaken = true;

                List<PluginInfoVM> enabledPlugins = GetEnabledVersionedPlugins();
                if (enabledPlugins.Count == 0)
                {
                    UpdateAvailableCount = 0;
                    return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                }

                Dictionary<string, string?> versions = await MarketplaceClient.GetInstance().BatchVersionCheckAsync(
                    enabledPlugins.Select(plugin => plugin.PackageName!),
                    cancellationToken: cancellationToken,
                    sourceUrl: sourceUrl);
                foreach (PluginInfoVM plugin in enabledPlugins)
                {
                    versions.TryGetValue(plugin.PackageName!, out string? version);
                    plugin.SetVersionFromBatchCheck(version);
                }

                cancellationToken.ThrowIfCancellationRequested();
                UpdateAvailableCount = Plugins.Count(p => p.HasUpdate);
                return versions;
            }
            catch (OperationCanceledException)
            {
                log.Debug("RefreshVersionsAsync canceled.");
                throw;
            }
            catch (Exception ex)
            {
                log.Warn($"RefreshVersionsAsync failed: {ex.Message}");
                throw;
            }
            finally
            {
                if (lockTaken)
                {
                    _refreshVersionsLock.Release();
                }
            }
        }

        public async Task<CombinedPluginUpdatePlan> BuildCombinedUpdatePlanAsync(
            Version hostVersion,
            CancellationToken cancellationToken = default,
            bool forceRefresh = false)
        {
            string sourceUrl = await UpdateSourceSelector.GetUpdateSourceUrlAsync(cancellationToken, forceRefresh);
            IReadOnlyDictionary<string, string?> versions = await RefreshVersionsForSourceAsync(sourceUrl, cancellationToken);
            return await BuildCombinedUpdatePlanFromCurrentVersionsAsync(hostVersion, cancellationToken, sourceUrl, versions);
        }

        public async Task<CombinedPluginUpdatePlan> BuildCombinedUpdatePlanFromCurrentVersionsAsync(
            Version hostVersion,
            CancellationToken cancellationToken,
            string sourceUrl,
            IReadOnlyDictionary<string, string?> versions)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            List<PluginInfoVM> pluginsToCheck = GetEnabledVersionedPlugins()
                .Where(plugin => versions.TryGetValue(plugin.PackageName!, out string? latest)
                    && Version.TryParse(latest, out Version? version) && version > plugin.AssemblyVersion)
                .ToList();
            CombinedPluginUpdatePlan plan = new() { HostVersion = hostVersion, SourceUrl = sourceUrl };
            if (pluginsToCheck.Count == 0)
                return plan;

            MarketplaceClient client = MarketplaceClient.GetInstance();
            using SemaphoreSlim detailConcurrency = new(4, 4);
            Task<PluginPlanCandidate>[] detailTasks = pluginsToCheck.Select(async plugin =>
            {
                string pluginId = plugin.PackageName!;
                Version installedVersion = plugin.AssemblyVersion!;
                await detailConcurrency.WaitAsync(cancellationToken);
                try
                {
                    MarketplacePluginDetail? detail = await client.GetPluginUpdateMetadataAsync(
                        pluginId, cancellationToken: cancellationToken, sourceUrl: sourceUrl);
                    MarketplacePluginVersionInfo? candidate = PluginUpdateCompatibility.SelectLatestCompatibleVersion(installedVersion, detail, hostVersion);
                    return new PluginPlanCandidate(plugin, pluginId, installedVersion, candidate, detail != null);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    log.Warn($"Plugin detail check failed for {pluginId}: {ex.Message}");
                    return new PluginPlanCandidate(plugin, pluginId, installedVersion, null, false);
                }
                finally
                {
                    detailConcurrency.Release();
                }
            }).ToArray();

            PluginPlanCandidate[] candidates = await Task.WhenAll(detailTasks);
            foreach (PluginPlanCandidate result in candidates)
            {
                // A refresh during the metadata request must never pair one id with another package's hash.
                if (!result.IsCurrent)
                {
                    plan.UnresolvedPlugins.Add(result.PluginId);
                }
                else if (result.Candidate != null)
                {
                    plan.Updates.Add(new CombinedPluginUpdateItem
                    {
                        Plugin = result.Plugin,
                        VersionInfo = result.Candidate,
                    });
                }
                else if (result.HasDetail)
                {
                    plan.SkippedIncompatiblePlugins.Add(result.Plugin.Name ?? result.Plugin.PackageName ?? "Unknown");
                }
                else
                {
                    plan.UnresolvedPlugins.Add(result.Plugin.Name ?? result.Plugin.PackageName ?? "Unknown");
                }
            }

            log.Info($"Plugin update plan completed. Candidates={pluginsToCheck.Count}, Updates={plan.Updates.Count}, Skipped={plan.SkippedIncompatiblePlugins.Count}, Unresolved={plan.UnresolvedPlugins.Count}, Took={stopwatch.ElapsedMilliseconds}ms.");
            return plan;
        }

        private List<PluginInfoVM> GetEnabledVersionedPlugins()
        {
            return Plugins
                .Where(plugin => plugin.PluginInfo.Enabled
                    && !string.IsNullOrWhiteSpace(plugin.PackageName)
                    && plugin.AssemblyVersion != null)
                .ToList();
        }

        private sealed record PluginPlanCandidate(PluginInfoVM Plugin, string PluginId, Version InstalledVersion,
            MarketplacePluginVersionInfo? Candidate, bool HasDetail)
        {
            public bool IsCurrent => Plugin.PluginInfo.Enabled && Plugin.PackageName == PluginId && Plugin.AssemblyVersion == InstalledVersion;
        }

        public bool StartCombinedUpdate(CombinedPluginUpdatePlan plan, string? restartArguments = null, Action? noRestartAction = null, CancellationToken cancellationToken = default)
        {
            if (!plan.IsComplete || plan.Updates.Count == 0)
            {
                if (!plan.IsComplete)
                    log.Warn($"Plugin update was deferred because metadata is unresolved for: {string.Join(", ", plan.UnresolvedPlugins)}.");
                noRestartAction?.Invoke();
                return false;
            }

            List<MarketplacePackageRequest> requests = plan.Freeze().CreatePackageRequests();
            if (requests.Count == 0)
            {
                noRestartAction?.Invoke();
                return false;
            }

            _packageDownloadService.StartBackgroundBatchInstall(requests, restartArguments, noRestartAction, cancellationToken);

            return true;
        }

        public Task<bool> InstallCombinedUpdateAsync(CombinedPluginUpdatePlan plan, Action? onDownloadFailed = null,
            CancellationToken cancellationToken = default) => InstallPluginUpdatePlanAsync(plan.Freeze(), onDownloadFailed, cancellationToken);

        public Task<bool> InstallPluginUpdatePlanAsync(PluginUpdatePlan plan, Action? onDownloadFailed = null,
            CancellationToken cancellationToken = default)
        {
            var requests = plan.CreatePackageRequests();
            if (requests.Count == 0)
            {
                onDownloadFailed?.Invoke();
                return Task.FromResult(false);
            }
            return _packageDownloadService.InstallBatchAsync(requests, null, onDownloadFailed, cancellationToken);
        }

        public async Task<bool> PrefetchCombinedUpdateAsync(CombinedPluginUpdatePlan plan, CancellationToken cancellationToken = default)
        {
            var frozen = plan.Freeze();
            var prepared = await PrefetchPluginUpdatePlanAsync(frozen, cancellationToken).ConfigureAwait(false);
            return frozen.IsComplete && frozen.HasUpdates && prepared.PackagePaths.Count == frozen.Updates.Count;
        }

        public Task<(IReadOnlyList<string> PackagePaths, IReadOnlyList<OfflinePackageReceipt> OfflineReceipts)> PrefetchCombinedUpdateWithProofAsync(
            CombinedPluginUpdatePlan plan, CancellationToken cancellationToken = default) =>
            PrefetchPluginUpdatePlanAsync(plan.Freeze(), cancellationToken);

        public async Task<(IReadOnlyList<string> PackagePaths, IReadOnlyList<OfflinePackageReceipt> OfflineReceipts)> PrefetchPluginUpdatePlanAsync(
            PluginUpdatePlan plan, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<MarketplacePreparedPackage> packages = await PrepareCombinedUpdatePackagesAsync(plan, showDownloadWindow: false, cancellationToken).ConfigureAwait(false);
            return (packages.Select(package => package.Path).ToArray(), packages.Select(package => package.OfflineReceipt).OfType<OfflinePackageReceipt>().ToArray());
        }

        public Task<IReadOnlyList<string>> EnsureCombinedUpdatePackagesAsync(CombinedPluginUpdatePlan plan, bool showDownloadWindow, CancellationToken cancellationToken = default) =>
            EnsurePluginUpdatePackagesAsync(plan.Freeze(), showDownloadWindow, cancellationToken);

        public async Task<IReadOnlyList<string>> EnsurePluginUpdatePackagesAsync(PluginUpdatePlan plan, bool showDownloadWindow, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<MarketplacePreparedPackage> packages = await PrepareCombinedUpdatePackagesAsync(plan, showDownloadWindow, cancellationToken).ConfigureAwait(false);
            return packages.Select(package => package.Path).ToArray();
        }

        private async Task<IReadOnlyList<MarketplacePreparedPackage>> PrepareCombinedUpdatePackagesAsync(PluginUpdatePlan plan, bool showDownloadWindow,
            CancellationToken cancellationToken)
        {
            if (!plan.IsComplete || !plan.HasUpdates)
                return Array.Empty<MarketplacePreparedPackage>();

            List<MarketplacePackageRequest> requests = plan.CreatePackageRequests();
            if (requests.Count != plan.Updates.Count)
                return Array.Empty<MarketplacePreparedPackage>();

            var packages = await _packageDownloadService.PreparePackagesAsync(
                requests,
                showFailureDialog: false,
                showDownloadWindow: showDownloadWindow,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return _packageDownloadService.ValidatePreparedPackages(packages, showError: showDownloadWindow)
                ? packages : Array.Empty<MarketplacePreparedPackage>();
        }

        public async Task UpdateAllAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Version? hostVersion = PluginUpdateCompatibility.GetCurrentHostVersion();
            if (hostVersion == null)
            {
                log.Warn("UpdateAllAsync aborted because the current ColorVision version could not be resolved.");
                MessageBox.Show(Application.Current.GetActiveWindow(), Resources.MarketplaceBulkUpdatePackageDownloadFailed, Resources.MarketplaceBulkUpdateTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            PluginUpdatePlan plan = (await BuildCombinedUpdatePlanAsync(hostVersion, cancellationToken)).Freeze();
            if (!plan.IsComplete)
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), Resources.MarketplaceLoadFailed, Resources.PluginManagerWindow, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!plan.HasUpdates)
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), Resources.MarketplaceNoUpdates, Resources.PluginManagerWindow, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (MessageBox.Show(Application.Current.GetActiveWindow(), 
                string.Format(Resources.MarketplaceBulkUpdateConfirm, plan.Updates.Count),
                Resources.MarketplaceBulkUpdateTitle, 
                MessageBoxButton.YesNo, 
                MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            IReadOnlyList<string> packagePaths = await EnsurePluginUpdatePackagesAsync(plan, showDownloadWindow: true, cancellationToken);
            if (packagePaths.Count == 0)
            {
                log.Warn("UpdateAllAsync: no plugin packages were downloaded successfully.");
                MessageBox.Show(Application.Current.GetActiveWindow(), Resources.MarketplaceBulkUpdatePackageDownloadFailed, Resources.MarketplaceBulkUpdateTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (packagePaths.Count != plan.Updates.Count)
            {
                log.Warn($"UpdateAllAsync aborted: expected {plan.Updates.Count} plugin packages, got {packagePaths.Count}.");
                MessageBox.Show(Application.Current.GetActiveWindow(), Resources.MarketplaceBulkUpdatePackageDownloadFailed, Resources.MarketplaceBulkUpdateTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await UpdateDownloadHistory.WaitForPackageDeliveriesAsync(packagePaths, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            Uri? endpoint = UpdateHistoryDeviceIdentity.TryGetConfiguredHistoryEndpoint(plan.SourceUrl);
            await Application.Current!.Dispatcher.InvokeAsync(() =>
                PluginUpdater.UpdatePluginFromSource("-c MenuPluginManager", endpoint, packagePaths.ToArray()));
        }

        public void Restart()
        {
            ConfigService.Instance.SaveConfigs();
            PluginLoaderConfig.Instance.Save();

            Process.Start(Application.ResourceAssembly.Location.Replace(".dll", ".exe"), "-c MenuPluginManager");

            Application.Current.Shutdown();
        }

        public string SearchName { get => _SearchName; set { _SearchName = value; OnPropertyChanged(); }}
        private string _SearchName;
        public async Task DownloadPackageAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Version? hostVersion = PluginUpdateCompatibility.GetCurrentHostVersion();
            MarketplacePluginDetail? detail = hostVersion == null
                ? null
                : await MarketplaceClient.GetInstance().GetPluginUpdateMetadataAsync(SearchName, cancellationToken: cancellationToken);
            MarketplacePluginVersionInfo? candidate = hostVersion == null
                ? null
                : PluginUpdateCompatibility.SelectLatestCompatibleVersion(installedVersion: null, detail, hostVersion);
            if (candidate == null)
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), Resources.MarketplaceNoUpdates, Resources.PluginManagerWindow, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            MessageBoxResult confirmResult = await Application.Current.Dispatcher.InvokeAsync(() =>
                MessageBox.Show(
                    Application.Current.GetActiveWindow(),
                    string.Format(UI.Properties.Resources.FoundProjectDownloadConfirm, SearchName, $"{ColorVision.UI.Properties.Resources.Version}{candidate.Version}"),
                    "ColorVision",
                    MessageBoxButton.YesNo));

            if (confirmResult == MessageBoxResult.Yes)
            {
                await _packageDownloadService.InstallPackageAsync(new MarketplacePackageRequest
                {
                    PluginId = SearchName,
                    Version = candidate.Version,
                    InstalledVersion = FindInstalledPlugin(SearchName)?.AssemblyVersion,
                    SourceUrl = detail?.UpdateSourceUrl,
                    ExpectedHash = candidate.FileHash,
                }, cancellationToken: cancellationToken);
            }
        }

        private static void CancelAndDispose(ref CancellationTokenSource? cancellationTokenSource)
        {
            if (cancellationTokenSource == null)
                return;

            try
            {
                cancellationTokenSource.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            cancellationTokenSource.Dispose();
            cancellationTokenSource = null;
        }


        public static void InstallPackage()
        {
            // 打开文件选择对话框
            OpenFileDialog openFileDialog = new OpenFileDialog
            {
                Filter = "Plugin Packages (*.cvxp;*.zip)|*.cvxp;*.zip|Plugin Package (*.cvxp)|*.cvxp|Zip Archive (*.zip)|*.zip|All Files (*.*)|*.*",
                FilterIndex = 1,
                Title = Resources.MarketplaceSelectUpdateFile
            };

            if (openFileDialog.ShowDialog() == true)
            {
                string selectedZipPath = openFileDialog.FileName;
                PluginUpdater.UpdatePlugin(selectedZipPath);
            }
        }
    }
}
