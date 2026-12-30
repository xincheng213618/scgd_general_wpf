#pragma warning disable CA1863
using ColorVision.Themes.Controls;
using ColorVision.UI;
using ColorVision.UI.Desktop.Download;
using ColorVision.UI.Desktop.Marketplace;
using ColorVision.UI.Marketplace;
using log4net;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Resources = ColorVision.Properties.Resources;

namespace ColorVision.Update
{
    internal enum CombinedIncrementalCompletionAction
    {
        ApplyCombinedUpdate,
        ApplyApplicationOnly,
        DownloadFullInstaller,
    }

    [Flags]
    internal enum ExitUpdateContent
    {
        None = 0,
        Application = 1,
        Plugins = 2,
    }

    internal sealed class UpdateCheckReuseState
    {
        private static readonly TimeSpan CompletedResultLifetime = TimeSpan.FromMinutes(10);
        private readonly object _lock = new();
        private bool _startupResultAvailable;
        private DateTimeOffset? _completedAtUtc;
        private bool _hasUpdates;

        public UpdateCheckReuseState(bool isStartupCheck)
        {
            _startupResultAvailable = isStartupCheck;
        }

        public void RecordCompleted(bool hasUpdates, DateTimeOffset completedAtUtc)
        {
            lock (_lock)
            {
                _hasUpdates = hasUpdates;
                _completedAtUtc = completedAtUtc;
            }
        }

        public bool TryReuse(bool isCompleted, bool isCompletedSuccessfully, bool isInteractiveRequest, DateTimeOffset nowUtc)
        {
            if (!isCompleted)
            {
                if (isInteractiveRequest)
                {
                    lock (_lock)
                    {
                        _startupResultAvailable = false;
                    }
                }
                return true;
            }

            if (!isCompletedSuccessfully || !isInteractiveRequest)
                return false;

            lock (_lock)
            {
                if (!_startupResultAvailable || !_hasUpdates || !_completedAtUtc.HasValue)
                    return false;

                TimeSpan age = nowUtc - _completedAtUtc.Value;
                if (age < TimeSpan.Zero || age >= CompletedResultLifetime)
                    return false;

                _startupResultAvailable = false;
                return true;
            }
        }
    }

    public static class CombinedUpdateCoordinator
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(CombinedUpdateCoordinator));
        private static readonly SemaphoreSlim _locker = new(1, 1);
        private static readonly object _updateCheckLock = new();
        private static readonly object _prefetchLock = new();
        private static readonly TimeSpan InteractiveRetryDelay = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan PrefetchDelay = TimeSpan.FromSeconds(30);
        private static SharedUpdateCheck? _sharedUpdateCheck;
        private sealed record PendingUpdate(AutoUpdatePlan? Application, PluginUpdatePlan? Plugins)
        {
            public bool IsConfirmed { get; init; } = true;
        }
        private static volatile PendingUpdate? _pendingUpdate;
        private static CancellationTokenSource? _prefetchCancellation;
        private static Task? _prefetchTask;
        private static string? _prefetchPlanKey;
        private static bool _prefetchStarted;
        private static bool _prefetchReady;
        private static AutoUpdatePlan? _prefetchApplicationPlan;
        private static PluginUpdatePlan? _prefetchPluginPlan;
        private static IReadOnlyList<OfflinePackageReceipt> _prefetchedApplicationReceipts = Array.Empty<OfflinePackageReceipt>();
        private static IReadOnlyList<OfflinePackageReceipt> _prefetchedPluginReceipts = Array.Empty<OfflinePackageReceipt>();

        public static event EventHandler? PendingStartupUpdateChanged;

        public static bool HasPendingStartupUpdate => _pendingUpdate != null;

        internal static (string Label, string ToolTip)? GetStartupUpdateNotification()
        {
            PendingUpdate pending;
            bool ready;
            lock (_prefetchLock)
            {
                if (_pendingUpdate == null) return null;
                pending = _pendingUpdate;
                ready = _prefetchReady && pending.IsConfirmed;
            }
            return UpdatePreviewContextFactory.BuildNotification(pending.Application, pending.Plugins, ready);
        }

        /// <summary>Read-only guard for cleanup; even completed prefetch packages may still be needed on exit.</summary>
        public static bool HasPackageMaintenanceProtection
        {
            get
            {
                lock (_prefetchLock)
                {
                    return HasPendingStartupUpdate || _locker.CurrentCount == 0 || _prefetchTask is { IsCompleted: false };
                }
            }
        }

        public static async Task StartInteractiveAsync(CancellationToken cancellationToken = default)
        {
            bool lockTaken = false;
            bool checkSucceeded = false;
            try
            {
                AutoUpdatePlan? applicationPlan = null;
                PluginUpdatePlan? pluginPlan = null;
                UpdatePreviewDialogContext context = UpdatePreviewContextFactory.CreateCheckingContext();
                using CancellationTokenSource previewCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

                UpdatePreviewWindow window = new(context, async currentWindow =>
                {
                    try
                    {
                        UpdatePlansResult plansResult = await GetUpdatePlansAsync(
                            includeCurrentHostPluginUpdatesWhenFullApplicationUpdate: false,
                            requestKind: UpdateCheckRequestKind.Interactive,
                            cancellationToken: previewCancellation.Token);
                        if (ShouldRetryInteractiveCheck(plansResult.ServerCheckStatus))
                        {
                            log.Info("Retrying the interactive update check after a transient update-service failure.");
                            await Task.Delay(InteractiveRetryDelay, previewCancellation.Token);
                            plansResult = await GetUpdatePlansAsync(
                                includeCurrentHostPluginUpdatesWhenFullApplicationUpdate: false,
                                requestKind: UpdateCheckRequestKind.Interactive,
                                cancellationToken: previewCancellation.Token);
                        }

                        applicationPlan = plansResult.ApplicationPlan;
                        pluginPlan = plansResult.PluginPlan;
                        await _locker.WaitAsync(previewCancellation.Token);
                        lockTaken = true;

                        if (currentWindow.IsClosed)
                            return;

                        checkSucceeded = plansResult.ServerCheckStatus == UpdateServerCheckStatus.Success;
                        if (!checkSucceeded)
                        {
                            DeferPendingUpdate();
                            applicationPlan = null;
                            pluginPlan = null;
                            context.CopyFrom(UpdatePreviewContextFactory.CreateServerUnavailableContext(plansResult.ServerCheckStatus));
                            return;
                        }

                        if (!HasUpdates(applicationPlan, pluginPlan))
                        {
                            context.CopyFrom(UpdatePreviewContextFactory.CreateNoUpdatesContext(pluginPlan));
                            return;
                        }

                        UpdatePreviewDialogContext loadedContext = UpdatePreviewContextFactory.Build(applicationPlan, pluginPlan, isStartupCheck: false);
                        if (currentWindow.IsClosed)
                            return;

                        context.CopyFrom(loadedContext);
                        Aria2cDownloadManager.GetInstance().PreloadAria2cAsync();
                    }
                    catch (OperationCanceledException)
                    {
                        if (!currentWindow.IsClosed)
                        {
                            context.IsChecking = false;
                        }
                    }
                    catch (Exception ex)
                    {
                        if (currentWindow.IsClosed)
                            return;

                        log.Warn($"Interactive update check could not reach the update service: {ex.GetBaseException().Message}");
                        checkSucceeded = false;
                        DeferPendingUpdate();
                        applicationPlan = null;
                        pluginPlan = null;
                        context.CopyFrom(UpdatePreviewContextFactory.CreateServerUnavailableContext(UpdateServerCheckStatus.ServerUnavailable));
                    }
                })
                {
                    Owner = Application.Current.GetActiveWindow(),
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                };

                window.Closed += (_, _) => previewCancellation.Cancel();
                window.ShowDialog();
                await window.InitializationTask;

                if (window.SuppressPostCheckMessage)
                    return;

                if (window.ResultAction == UpdatePreviewAction.Reinstall && window.ReinstallPlan != null)
                {
                    if (!lockTaken)
                    {
                        await _locker.WaitAsync(cancellationToken);
                        lockTaken = true;
                    }
                    // Reinstallation must not wait for or apply a pending incremental update.
                    ClearPendingStartupUpdate();
                    await StartWorkflowAsync(window.ReinstallPlan, pluginPlan: null);
                    return;
                }

                if (!checkSucceeded) return;
                if (!HasUpdates(applicationPlan, pluginPlan))
                {
                    ClearPendingStartupUpdate();
                    return;
                }

                if (window.ResultAction != UpdatePreviewAction.UpdateNow)
                {
                    return;
                }

                await FinishPendingPrefetchAsync(cancellationToken);
                ApplySelectedApplicationChoices(
                    ref applicationPlan,
                    GetSelectedApplicationUpdateMode(context));
                pluginPlan = SelectPluginUpdates(pluginPlan, context);
                ClearPendingStartupUpdate();
                await StartWorkflowAsync(applicationPlan, pluginPlan);
            }
            catch (OperationCanceledException)
            {
                log.Debug("Interactive update check canceled.");
            }
            catch (Exception ex)
            {
                log.Error(ex);
                MessageBox.Show(Application.Current.GetActiveWindow(), ex.Message, "ColorVision", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                if (lockTaken)
                    _locker.Release();
            }
        }

        public static async Task CheckForUpdatesOnStartupAsync(CancellationToken cancellationToken = default)
        {
            if (Debugger.IsAttached)
                return;

            AutoUpdateConfig config = AutoUpdateConfig.Instance;
            config.PropertyChanged -= AutoUpdateSettingChanged;
            config.PropertyChanged += AutoUpdateSettingChanged;
            if (!config.IsAutoUpdate)
            {
                foreach (string source in MarketplaceConfig.ServiceBaseUrls)
                    UpdateDownloadHistory.TryFlushForRequest(new Uri(source));
                return;
            }

            await _locker.WaitAsync(cancellationToken);
            try
            {
                if (!config.IsAutoUpdate)
                    return;

                UpdatePlansResult plansResult = await GetUpdatePlansAsync(
                    includeCurrentHostPluginUpdatesWhenFullApplicationUpdate: true,
                    requestKind: UpdateCheckRequestKind.Startup,
                    cancellationToken: cancellationToken);
                AutoUpdatePlan? applicationPlan = plansResult.ApplicationPlan;
                PluginUpdatePlan? pluginPlan = plansResult.PluginPlan;

                if (plansResult.ServerCheckStatus != UpdateServerCheckStatus.Success)
                {
                    DeferPendingUpdate();
                    return;
                }
                if (!config.IsAutoUpdate || !HasUpdates(applicationPlan, pluginPlan))
                {
                    ClearPendingStartupUpdate();
                    return;
                }

                SetPendingStartupUpdate(applicationPlan, pluginPlan);
            }
            catch (OperationCanceledException)
            {
                log.Debug("Startup update check canceled.");
            }
            catch (Exception ex)
            {
                log.Error(ex);
            }
            finally
            {
                _locker.Release();
            }
        }

        private static void AutoUpdateSettingChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AutoUpdateConfig.IsAutoUpdate) && sender is AutoUpdateConfig { IsAutoUpdate: false })
                ClearPendingStartupUpdate();
        }

        public static async Task StartPendingStartupUpdateAsync(CancellationToken cancellationToken = default)
        {
            await _locker.WaitAsync(cancellationToken);
            try
            {
                if (!AutoUpdateConfig.Instance.IsAutoUpdate)
                    return;

                UpdatePlansResult result = await GetUpdatePlansAsync(
                    includeCurrentHostPluginUpdatesWhenFullApplicationUpdate: false,
                    requestKind: UpdateCheckRequestKind.Refresh,
                    cancellationToken: cancellationToken);
                AutoUpdatePlan? applicationPlan = result.ApplicationPlan;
                PluginUpdatePlan? pluginPlan = result.PluginPlan;

                if (!AutoUpdateConfig.Instance.IsAutoUpdate)
                    return;

                if (GetRefreshFailureMessage(result.ServerCheckStatus) is string error)
                {
                    DeferPendingUpdate();
                    MessageBox.Show(Application.Current.GetActiveWindow(), error, "ColorVision", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (!HasUpdates(applicationPlan, pluginPlan))
                {
                    ClearPendingStartupUpdate();
                    ShowNoUpdatesMessage(pluginPlan);
                    return;
                }

                UpdatePreviewDialogContext defaultContext = UpdatePreviewContextFactory.Build(applicationPlan, pluginPlan, isStartupCheck: true);
                await FinishPendingPrefetchAsync(cancellationToken);
                if (!AutoUpdateConfig.Instance.IsAutoUpdate)
                    return;

                ApplySelectedApplicationChoices(
                    ref applicationPlan,
                    GetSelectedApplicationUpdateMode(defaultContext));
                pluginPlan = SelectPluginUpdates(pluginPlan, defaultContext);
                ClearPendingStartupUpdate();
                await StartWorkflowAsync(applicationPlan, pluginPlan);
            }
            catch (OperationCanceledException)
            {
                log.Debug("Pending startup update start canceled.");
            }
            catch (Exception ex)
            {
                log.Error(ex);
            }
            finally
            {
                _locker.Release();
            }
        }

        internal static string? GetRefreshFailureMessage(UpdateServerCheckStatus status) => status switch
        {
            UpdateServerCheckStatus.Success => null,
            UpdateServerCheckStatus.NoInternetConnection => Resources.UpdatePreviewNoInternetConnectionMessage,
            _ => Resources.UpdatePreviewServerUnavailableMessage
        };

        private static void DeferPendingUpdate()
        {
            // Keep the retry entry visible without handing an unconfirmed plan to the installer.
            lock (_prefetchLock)
            {
                if (_pendingUpdate is not { IsConfirmed: true }) return;
                _pendingUpdate = _pendingUpdate with { IsConfirmed = false };
            }
            PendingStartupUpdateChanged?.Invoke(null, EventArgs.Empty);
        }

        private static void SetPendingStartupUpdate(AutoUpdatePlan? applicationPlan, PluginUpdatePlan? pluginPlan)
        {
            string planKey = CreatePrefetchPlanKey(applicationPlan, pluginPlan);
            lock (_prefetchLock)
            {
                _pendingUpdate = new PendingUpdate(applicationPlan, pluginPlan);
                bool reuse = string.Equals(_prefetchPlanKey, planKey, StringComparison.Ordinal) && _prefetchTask != null
                    && (!IsOfflineSource(applicationPlan?.SourceUrl) || ReferenceEquals(_prefetchApplicationPlan, applicationPlan))
                    && (!IsOfflineSource(pluginPlan?.SourceUrl) || ReferenceEquals(_prefetchPluginPlan, pluginPlan));
                if (!reuse)
                {
                    CancelPendingPrefetchNoLock();
                    _prefetchPlanKey = planKey;
                    _prefetchCancellation = new CancellationTokenSource();
                    _prefetchApplicationPlan = applicationPlan;
                    _prefetchPluginPlan = pluginPlan;
                    _prefetchTask = RunDelayedPrefetchAsync(applicationPlan, pluginPlan, _prefetchCancellation.Token);
                }
            }
            PendingStartupUpdateChanged?.Invoke(null, EventArgs.Empty);
        }

        private static void ClearPendingStartupUpdate()
        {
            lock (_prefetchLock)
            {
                if (_pendingUpdate == null) return;
                _pendingUpdate = null;
                CancelPendingPrefetchNoLock();
            }
            PendingStartupUpdateChanged?.Invoke(null, EventArgs.Empty);
        }

        private static async Task RunDelayedPrefetchAsync(AutoUpdatePlan? applicationPlan, PluginUpdatePlan? pluginPlan, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(PrefetchDelay, cancellationToken).ConfigureAwait(false);
                lock (_prefetchLock)
                {
                    if (!CanPublishPrefetchNoLock(cancellationToken))
                        return;
                    _prefetchStarted = true;
                }

                List<Task<bool>> downloads = new();
                if (applicationPlan != null)
                    downloads.Add(PrefetchApplicationAsync(applicationPlan, cancellationToken));
                if (pluginPlan?.HasUpdates == true)
                    downloads.Add(PrefetchPluginsAsync(pluginPlan, cancellationToken));

                if (downloads.Count == 0)
                    return;

                bool[] results = await Task.WhenAll(downloads).ConfigureAwait(false);
                if (!results.All(result => result))
                {
                    log.Info("Pending update prefetch completed with one or more unavailable packages.");
                    return;
                }

                lock (_prefetchLock)
                {
                    if (!CanPublishPrefetchNoLock(cancellationToken)) return;
                    _prefetchReady = true;
                }
                log.Info("Pending update packages were prefetched successfully.");
                PendingStartupUpdateChanged?.Invoke(null, EventArgs.Empty);
            }
            catch (OperationCanceledException)
            {
                log.Debug("Pending update prefetch canceled.");
            }
            catch (Exception ex)
            {
                log.Warn("Pending update prefetch failed; the normal update path remains available.", ex);
            }
        }

        private static bool CanPublishPrefetchNoLock(CancellationToken token) =>
            !token.IsCancellationRequested && _prefetchCancellation?.Token == token;

        private static async Task<bool> PrefetchApplicationAsync(AutoUpdatePlan plan, CancellationToken cancellationToken)
        {
            AppPackagePrefetchResult result = await AutoUpdater.PrefetchUpdatePlanAsync(plan, cancellationToken).ConfigureAwait(false);
            lock (_prefetchLock)
            {
                if (CanPublishPrefetchNoLock(cancellationToken))
                    _prefetchedApplicationReceipts = result.OfflineReceipts;
            }
            return result.IsReady;
        }

        private static async Task<bool> PrefetchPluginsAsync(PluginUpdatePlan plan, CancellationToken cancellationToken)
        {
            var result = await MarketplaceManager.GetInstance().PrefetchPluginUpdatePlanAsync(plan, cancellationToken).ConfigureAwait(false);
            lock (_prefetchLock)
            {
                if (CanPublishPrefetchNoLock(cancellationToken))
                    _prefetchedPluginReceipts = result.OfflineReceipts;
            }
            return result.PackagePaths.Count == plan.Updates.Count;
        }

        private static async Task FinishPendingPrefetchAsync(CancellationToken cancellationToken)
        {
            Task? task;
            bool started;
            lock (_prefetchLock)
            {
                task = _prefetchTask;
                started = _prefetchStarted;
                if (!started)
                {
                    CancelPendingPrefetchNoLock();
                    return;
                }
            }

            if (task == null)
                return;

            if (!task.IsCompleted)
                PostToUiThread(DownloadWindow.ShowInstance);

            try
            {
                await task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        private static void CancelPendingPrefetchNoLock()
        {
            _prefetchCancellation?.Cancel();
            ResetPrefetchStateNoLock();
        }

        private static void ResetPrefetchStateNoLock()
        {
            _prefetchCancellation?.Dispose();
            _prefetchCancellation = null;
            _prefetchTask = null;
            _prefetchPlanKey = null;
            _prefetchStarted = false;
            _prefetchReady = false;
            _prefetchApplicationPlan = null;
            _prefetchPluginPlan = null;
            _prefetchedApplicationReceipts = Array.Empty<OfflinePackageReceipt>();
            _prefetchedPluginReceipts = Array.Empty<OfflinePackageReceipt>();
        }

        internal static string CreatePrefetchPlanKey(AutoUpdatePlan? applicationPlan, PluginUpdatePlan? pluginPlan)
        {
            string applicationKey = applicationPlan == null
                ? string.Empty
                : $"{applicationPlan.SourceUrl}|{applicationPlan.LatestVersion}|{applicationPlan.IsIncremental}|{string.Join(",", applicationPlan.VersionsToApply)}";
            string pluginKey = pluginPlan?.HasUpdates == true
                ? pluginPlan.SourceUrl + "|" + string.Join(",", pluginPlan.Updates.Select(item => $"{item.PluginId}:{item.TargetVersion}:{item.ExpectedHash}"))
                : string.Empty;
            return applicationKey + "#" + pluginKey;
        }

        public static bool TryApplyPrefetchedUpdateOnExit()
        {
            PendingUpdate? pending;
            IReadOnlyList<OfflinePackageReceipt> applicationReceipts, pluginReceipts;
            lock (_prefetchLock)
            {
                pending = _pendingUpdate;
                if (pending is not { IsConfirmed: true }) return false;
                applicationReceipts = ReferenceEquals(pending.Application, _prefetchApplicationPlan) ? _prefetchedApplicationReceipts : [];
                pluginReceipts = ReferenceEquals(pending.Plugins, _prefetchPluginPlan) ? _prefetchedPluginReceipts : [];
            }
            if (!AutoUpdateConfig.Instance.IsAutoUpdate) return false;
            var (applicationPlan, pluginPlan) = pending;

            bool applicationPackagesReady = false;
            IReadOnlyList<string> applicationPackagePaths = Array.Empty<string>();
            if (applicationPlan != null && !applicationPlan.IsIncremental)
            {
                log.Info("A full installer is cached or downloading; it will not be started automatically on exit.");
            }
            else if (applicationPlan != null)
            {
                if (IsOfflineSource(applicationPlan.SourceUrl))
                {
                    if (IsConfiguredSource(applicationPlan.SourceUrl!))
                    {
                        var urls = applicationPlan.VersionsToApply.Distinct()
                            .Select(version => AutoUpdater.GetPackageDownloadUrl(version, isIncremental: true, applicationPlan.SourceUrl));
                        applicationPackagesReady = TryGetVerifiedOfflinePaths(urls, applicationReceipts, out applicationPackagePaths);
                    }
                }
                else if (applicationPlan.SourceUrl != null || !MarketplaceConfig.HasFolderSource)
                    applicationPackagesReady = AutoUpdater.TryGetCachedIncrementalPackagePaths(applicationPlan, out applicationPackagePaths);
                if (!applicationPackagesReady)
                    log.Info("Skipped exit-time application update because the incremental packages are incomplete.");
            }

            Version pluginHostVersion = applicationPackagesReady && applicationPlan != null
                ? applicationPlan.LatestVersion
                : applicationPlan?.CurrentVersion ?? AutoUpdater.CurrentVersion ?? pluginPlan?.HostVersion ?? new Version();
            PluginUpdatePlan? exitPluginPlan = pluginPlan?.CreateCompatibleSubset(pluginHostVersion);
            IReadOnlyList<string> pluginPackagePaths = Array.Empty<string>();
            bool hasPluginUpdates = exitPluginPlan?.HasUpdates == true;
            bool pluginPackagesReady = hasPluginUpdates && TryGetCachedPluginPackagePaths(exitPluginPlan!, pluginReceipts, out pluginPackagePaths);
            if (hasPluginUpdates && !pluginPackagesReady)
                log.Info("Skipped exit-time plugin update because one or more plugin packages are incomplete.");
            if (pluginPlan?.HasUpdates == true && exitPluginPlan?.HasUpdates != true)
                log.Info($"Skipped exit-time plugin update because the cached plugins require a newer ColorVision host than {pluginHostVersion}.");

            ExitUpdateContent content = DetermineExitUpdateContent(
                applicationPlan != null,
                applicationPlan?.IsIncremental == true,
                applicationPackagesReady,
                hasPluginUpdates,
                pluginPackagesReady);
            if (!content.HasFlag(ExitUpdateContent.Application))
                applicationPackagePaths = Array.Empty<string>();
            if (!content.HasFlag(ExitUpdateContent.Plugins))
                pluginPackagePaths = Array.Empty<string>();

            // Verification may have overlapped with an interactive update or an opt-out.
            if (!ReferenceEquals(pending, _pendingUpdate) || !AutoUpdateConfig.Instance.IsAutoUpdate
                || (applicationPackagePaths.Count == 0 && pluginPackagePaths.Count == 0))
                return false;

            return AutoUpdater.TryStartIncrementalApplicationUpdate(
                applicationPackagePaths,
                pluginPackagePaths,
                restartApplication: false,
                allowElevationFallback: false,
                showErrors: false,
                historySource: applicationPackagePaths.Count > 0 ? applicationPlan?.SourceUrl : exitPluginPlan?.SourceUrl);
        }

        internal static ExitUpdateContent DetermineExitUpdateContent(
            bool hasApplicationUpdate,
            bool isIncrementalApplicationUpdate,
            bool applicationPackagesReady,
            bool hasPluginUpdates,
            bool pluginPackagesReady)
        {
            ExitUpdateContent content = ExitUpdateContent.None;
            if (hasApplicationUpdate && isIncrementalApplicationUpdate && applicationPackagesReady)
                content |= ExitUpdateContent.Application;
            if (hasPluginUpdates && pluginPackagesReady)
                content |= ExitUpdateContent.Plugins;
            return content;
        }

        private static bool IsOfflineSource(string? sourceUrl) => sourceUrl != null && MarketplaceConfig.IsFolderSource(sourceUrl);

        private static bool IsConfiguredSource(string sourceUrl) => MarketplaceConfig.ServiceBaseUrls.Contains(sourceUrl, StringComparer.OrdinalIgnoreCase);

        internal static bool TryGetVerifiedOfflinePaths(IEnumerable<string> packageUrls, IReadOnlyList<OfflinePackageReceipt> receipts,
            out IReadOnlyList<string> packagePaths)
        {
            List<string> paths = new();
            foreach (string url in packageUrls)
            {
                var receipt = receipts.FirstOrDefault(receipt => string.Equals(receipt.PackageUrl, url, StringComparison.OrdinalIgnoreCase));
                if (receipt?.IsCurrent() != true)
                {
                    packagePaths = Array.Empty<string>();
                    return false;
                }
                paths.Add(receipt.Path);
            }
            packagePaths = paths;
            return paths.Count > 0;
        }

        private static bool TryGetCachedPluginPackagePaths(PluginUpdatePlan plan, IReadOnlyList<OfflinePackageReceipt> offlineReceipts,
            out IReadOnlyList<string> packagePaths)
        {
            bool isOffline = IsOfflineSource(plan.SourceUrl);
            if (!plan.IsComplete || (isOffline && !IsConfiguredSource(plan.SourceUrl!)) || (plan.SourceUrl == null && MarketplaceConfig.HasFolderSource))
            {
                packagePaths = Array.Empty<string>();
                return false;
            }

            List<string> paths = new();
            List<string> offlineUrls = new();
            string downloadDirectory = Environments.DirPluginPackageCache;
            foreach (PluginUpdateTarget item in plan.Updates)
            {
                string packageName = item.PluginId;
                if (string.IsNullOrWhiteSpace(packageName) || string.IsNullOrWhiteSpace(item.TargetVersion))
                {
                    packagePaths = Array.Empty<string>();
                    return false;
                }

                if (isOffline)
                {
                    offlineUrls.Add(MarketplaceClient.BuildDownloadUrl(plan.SourceUrl!, packageName, item.TargetVersion));
                    continue;
                }

                string? existingFile = MarketplaceClient.GetVerifiedExitPackage(
                    downloadDirectory,
                    packageName,
                    item.TargetVersion,
                    item.ExpectedHash);
                if (existingFile == null)
                {
                    packagePaths = Array.Empty<string>();
                    return false;
                }

                paths.Add(existingFile);
            }

            if (offlineUrls.Count > 0)
                return TryGetVerifiedOfflinePaths(offlineUrls, offlineReceipts, out packagePaths);

            packagePaths = paths;
            return paths.Count == plan.Updates.Count;
        }

        private static async Task<UpdatePlansResult> GetUpdatePlansAsync(
            bool includeCurrentHostPluginUpdatesWhenFullApplicationUpdate,
            UpdateCheckRequestKind requestKind,
            CancellationToken cancellationToken)
        {
            SharedUpdateCheck sharedCheck;
            bool reused;
            lock (_updateCheckLock)
            {
                IReadOnlyList<string> sources = MarketplaceConfig.ServiceBaseUrls;
                reused = _sharedUpdateCheck != null
                    && ReferenceEquals(_sharedUpdateCheck.Sources, sources)
                    && CanReuseSharedUpdateCheck(
                        _sharedUpdateCheck,
                        includeCurrentHostPluginUpdatesWhenFullApplicationUpdate,
                        requestKind);
                if (reused)
                {
                    sharedCheck = _sharedUpdateCheck!;
                }
                else
                {
                    UpdateCheckReuseState reuseState = new(requestKind == UpdateCheckRequestKind.Startup);
                    sharedCheck = new SharedUpdateCheck(
                        includeCurrentHostPluginUpdatesWhenFullApplicationUpdate,
                        sources,
                        requestKind,
                        reuseState,
                        BuildSharedUpdateCheckAsync(
                            includeCurrentHostPluginUpdatesWhenFullApplicationUpdate,
                            requestKind != UpdateCheckRequestKind.Startup,
                            reuseState));
                    _sharedUpdateCheck = sharedCheck;
                }
            }

            if (reused)
                log.Info("Reusing the update check already in progress or the unconsumed recent startup result.");

            UpdatePlanCheckResult result = await sharedCheck.Task.WaitAsync(cancellationToken);
            return CopyUpdatePlansForConsumer(result, includeCurrentHostPluginUpdatesWhenFullApplicationUpdate);
        }

        private static async Task<UpdatePlanCheckResult> BuildSharedUpdateCheckAsync(
            bool includeCurrentHostPluginUpdatesWhenFullApplicationUpdate,
            bool refreshSource,
            UpdateCheckReuseState reuseState)
        {
            UpdatePlansResult plansResult = await BuildUpdatePlansAsync(
                includeCurrentHostPluginUpdatesWhenFullApplicationUpdate,
                refreshSource,
                CancellationToken.None);
            reuseState.RecordCompleted(
                plansResult.ServerCheckStatus == UpdateServerCheckStatus.Success
                    && HasUpdates(plansResult.ApplicationPlan, plansResult.PluginPlan),
                DateTimeOffset.UtcNow);
            return new UpdatePlanCheckResult(
                plansResult.ApplicationPlan,
                plansResult.PluginPlan,
                plansResult.ServerCheckStatus);
        }

        private static bool CanReuseSharedUpdateCheck(
            SharedUpdateCheck sharedCheck,
            bool includeCurrentHostPluginUpdatesWhenFullApplicationUpdate,
            UpdateCheckRequestKind requestKind)
        {
            if (!CanReusePluginCoverage(
                sharedCheck.IncludeCurrentHostPluginUpdatesWhenFullApplicationUpdate,
                includeCurrentHostPluginUpdatesWhenFullApplicationUpdate))
            {
                return false;
            }

            // A manual check must retry the preferred route even if startup already found an update on the backup.
            if (sharedCheck.Sources.Count > 1 && requestKind != UpdateCheckRequestKind.Startup)
                return !sharedCheck.Task.IsCompleted && sharedCheck.RequestKind != UpdateCheckRequestKind.Startup;

            return sharedCheck.ReuseState.TryReuse(
                sharedCheck.Task.IsCompleted,
                sharedCheck.Task.IsCompletedSuccessfully,
                requestKind == UpdateCheckRequestKind.Interactive,
                DateTimeOffset.UtcNow);
        }

        internal static bool CanReusePluginCoverage(bool existingIncludesCurrentHostPlugins, bool requestedIncludesCurrentHostPlugins)
            => !requestedIncludesCurrentHostPlugins || existingIncludesCurrentHostPlugins;

        internal static bool ShouldRetryInteractiveCheck(UpdateServerCheckStatus status)
        {
            return status == UpdateServerCheckStatus.ServerUnavailable;
        }

        private static UpdatePlansResult CopyUpdatePlansForConsumer(
            UpdatePlanCheckResult result,
            bool includeCurrentHostPluginUpdatesWhenFullApplicationUpdate)
        {
            AutoUpdatePlan? applicationPlan = result.ApplicationPlan != null
                ? new AutoUpdatePlan
                {
                    CurrentVersion = result.ApplicationPlan.CurrentVersion,
                    LatestVersion = result.ApplicationPlan.LatestVersion,
                    VersionsToApply = result.ApplicationPlan.VersionsToApply.ToArray(),
                    IsIncremental = result.ApplicationPlan.IsIncremental,
                    SourceUrl = result.ApplicationPlan.SourceUrl,
                }
                : null;
            bool canUsePluginPlan = result.PluginPlan != null
                && (applicationPlan?.IsIncremental != false || includeCurrentHostPluginUpdatesWhenFullApplicationUpdate);
            PluginUpdatePlan? pluginPlan = canUsePluginPlan ? result.PluginPlan : null;
            return new UpdatePlansResult(applicationPlan, pluginPlan, result.ServerCheckStatus);
        }

        private static async Task<UpdatePlansResult> BuildUpdatePlansAsync(
            bool includeCurrentHostPluginUpdatesWhenFullApplicationUpdate,
            bool refreshSource,
            CancellationToken cancellationToken)
        {
            if (!WindowsNetworkState.CanReachUpdateService())
            {
                log.Info("Skipped update plan check because Windows reports no internet connectivity.");
                return new UpdatePlansResult(null, null, UpdateServerCheckStatus.NoInternetConnection);
            }

            Stopwatch stopwatch = Stopwatch.StartNew();
            UpdateSourceSelection source = await UpdateSourceSelector.GetUpdateSourceAsync(cancellationToken, refreshSource);
            MarketplaceManager marketplaceManager = MarketplaceManager.GetInstance();
            Task<AutoUpdatePlanCheckResult> applicationTask = AutoUpdater.GetUpdatePlanCheckResultAsync(forceRefresh: false, cancellationToken, source);
            Task<IReadOnlyDictionary<string, string?>> pluginVersionsTask = marketplaceManager.RefreshVersionsForSourceAsync(source.Url, cancellationToken);

            bool pluginVersionsAvailable = true;
            IReadOnlyDictionary<string, string?>? pluginVersions = null;
            try
            {
                pluginVersions = await pluginVersionsTask;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                pluginVersionsAvailable = false;
                log.Warn($"Plugin update metadata is temporarily unavailable: {ex.GetBaseException().Message}");
            }

            AutoUpdatePlanCheckResult applicationResult = await applicationTask;
            AutoUpdatePlan? applicationPlan = applicationResult.Plan;

            PluginUpdatePlan? pluginPlan = null;
            if (pluginVersions != null)
            {
                Version? hostVersion = ResolvePluginPlanHostVersion(
                    applicationPlan,
                    AutoUpdater.CurrentVersion,
                    includeCurrentHostPluginUpdatesWhenFullApplicationUpdate);
                if (hostVersion != null)
                {
                    pluginPlan = (await marketplaceManager.BuildCombinedUpdatePlanFromCurrentVersionsAsync(
                        hostVersion,
                        cancellationToken,
                        source.Url,
                        pluginVersions)).Freeze();
                    if (!pluginPlan.IsComplete)
                    {
                        pluginVersionsAvailable = false;
                        log.Warn($"Plugin update metadata remains unresolved after retries: {string.Join(", ", pluginPlan.UnresolvedPlugins)}.");
                    }
                }
            }

            log.Info($"Update check completed in {stopwatch.ElapsedMilliseconds}ms. ApplicationUpdate={applicationPlan != null}, PluginUpdates={pluginPlan?.Updates.Count ?? 0}, PluginPlanComplete={pluginPlan?.IsComplete != false}.");
            UpdateServerCheckStatus serverCheckStatus = pluginVersionsAvailable
                ? applicationResult.Status
                : UpdateServerCheckStatus.ServerUnavailable;
            if (serverCheckStatus != UpdateServerCheckStatus.Success)
            {
                log.Info("The update check was incomplete; application and plugin updates will both be deferred.");
                return new UpdatePlansResult(null, null, serverCheckStatus);
            }

            return new UpdatePlansResult(applicationPlan, pluginPlan, serverCheckStatus);
        }

        private sealed record UpdatePlansResult(
            AutoUpdatePlan? ApplicationPlan,
            PluginUpdatePlan? PluginPlan,
            UpdateServerCheckStatus ServerCheckStatus);

        private sealed record UpdatePlanCheckResult(
            AutoUpdatePlan? ApplicationPlan,
            PluginUpdatePlan? PluginPlan,
            UpdateServerCheckStatus ServerCheckStatus);

        private sealed record SharedUpdateCheck(
            bool IncludeCurrentHostPluginUpdatesWhenFullApplicationUpdate,
            IReadOnlyList<string> Sources,
            UpdateCheckRequestKind RequestKind,
            UpdateCheckReuseState ReuseState,
            Task<UpdatePlanCheckResult> Task);

        private enum UpdateCheckRequestKind
        {
            Startup,
            Interactive,
            Refresh,
        }

        internal static Version? ResolvePluginPlanHostVersion(
            AutoUpdatePlan? applicationPlan,
            Version? currentVersion,
            bool includeCurrentHostPluginUpdatesWhenFullApplicationUpdate)
        {
            if (applicationPlan == null)
                return currentVersion;

            if (applicationPlan.IsIncremental)
                return applicationPlan.LatestVersion;

            return includeCurrentHostPluginUpdatesWhenFullApplicationUpdate ? currentVersion : null;
        }

        private static async Task StartWorkflowAsync(AutoUpdatePlan? applicationPlan, PluginUpdatePlan? pluginPlan)
        {
            if (applicationPlan?.IsIncremental == true && pluginPlan?.HasUpdates == true)
            {
                await StartIncrementalCombinedUpdateAsync(applicationPlan, pluginPlan);
                return;
            }

            if (applicationPlan != null)
            {
                if (await AutoUpdater.StartUpdatePlanAsync(applicationPlan) == UpdateStartResult.DownloadFailed)
                    ShowUpdateDownloadFailedMessage();
                return;
            }

            if (pluginPlan?.HasUpdates == true)
            {
                await MarketplaceManager.GetInstance().InstallPluginUpdatePlanAsync(pluginPlan, () =>
                    MessageBox.Show(Application.Current.GetActiveWindow(), Resources.UpdatePreviewPluginDownloadFailed,
                        "ColorVision", MessageBoxButton.OK, MessageBoxImage.Warning));
            }
        }

        private static bool HasUpdates(AutoUpdatePlan? applicationPlan, PluginUpdatePlan? pluginPlan)
        {
            return applicationPlan != null || pluginPlan?.HasUpdates == true;
        }

        private static void ShowUpdateDownloadFailedMessage()
        {
            MessageBox.Show(Application.Current.GetActiveWindow(), Resources.UpdatePreviewPackageDownloadFailed, "ColorVision", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private static void PostToUiThread(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                RunUiAction(action);
                return;
            }

            dispatcher.InvokeAsync(() => RunUiAction(action));
        }

        private static void RunUiAction(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                log.Error("Combined update UI action failed.", ex);
            }
        }

        private static async Task StartIncrementalCombinedUpdateAsync(AutoUpdatePlan applicationPlan, PluginUpdatePlan pluginPlan)
        {
            Task<IReadOnlyList<string>> applicationPackagesTask = AutoUpdater.EnsureUpdatePlanPackagesAsync(
                applicationPlan,
                showDownloadWindow: true,
                CancellationToken.None);
            Task<IReadOnlyList<string>> pluginPackagesTask = MarketplaceManager.GetInstance().EnsurePluginUpdatePackagesAsync(
                pluginPlan,
                showDownloadWindow: true,
                CancellationToken.None);

            await Task.WhenAll(applicationPackagesTask, pluginPackagesTask);
            IReadOnlyList<string> applicationPackagePaths = await applicationPackagesTask;
            IReadOnlyList<string> pluginPackagePaths = await pluginPackagesTask;
            CombinedIncrementalCompletionAction action = DetermineCombinedIncrementalCompletionAction(
                applicationPlan.VersionsToApply.Distinct().Count(),
                applicationPackagePaths.Count,
                pluginPlan.Updates.Count,
                pluginPackagePaths.Count);

            if (action == CombinedIncrementalCompletionAction.DownloadFullInstaller)
            {
                log.Warn($"Combined incremental application packages are incomplete; falling back to the full installer for {applicationPlan.LatestVersion}.");
                if (await AutoUpdater.StartFullUpdateAsync(applicationPlan.LatestVersion, applicationPlan.SourceUrl, pluginPackagePaths)
                    == UpdateStartResult.DownloadFailed)
                    ShowUpdateDownloadFailedMessage();
                return;
            }

            await UpdateDownloadHistory.WaitForPackageDeliveriesAsync(applicationPackagePaths.Concat(pluginPackagePaths));
            if (action == CombinedIncrementalCompletionAction.ApplyApplicationOnly)
            {
                log.Warn("Plugin packages are incomplete; applying the application update now and leaving plugins for the next update check.");
                pluginPackagePaths = Array.Empty<string>();
            }

            AutoUpdater.TryStartIncrementalApplicationUpdate(applicationPackagePaths, pluginPackagePaths,
                restartApplication: true, allowElevationFallback: true, showErrors: true, historySource: applicationPlan.SourceUrl);
        }

        internal static CombinedIncrementalCompletionAction DetermineCombinedIncrementalCompletionAction(
            int expectedApplicationPackages,
            int availableApplicationPackages,
            int expectedPluginPackages,
            int availablePluginPackages)
        {
            if (availableApplicationPackages != expectedApplicationPackages)
                return CombinedIncrementalCompletionAction.DownloadFullInstaller;

            return availablePluginPackages == expectedPluginPackages
                ? CombinedIncrementalCompletionAction.ApplyCombinedUpdate
                : CombinedIncrementalCompletionAction.ApplyApplicationOnly;
        }

        internal static PluginUpdatePlan? SelectPluginUpdates(PluginUpdatePlan? pluginPlan, UpdatePreviewDialogContext context)
        {
            if (pluginPlan?.HasUpdates != true)
                return pluginPlan;

            var selectedPluginIds = context.Items
                .Where(item => item.Kind == UpdatePreviewItemKind.Plugin && item.IsSelectable && item.IsSelected && !string.IsNullOrWhiteSpace(item.ItemId))
                .Select(item => item.ItemId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return pluginPlan.SelectPlugins(selectedPluginIds);
        }

        private static void ApplySelectedApplicationChoices(ref AutoUpdatePlan? applicationPlan, ApplicationUpdateMode selectedMode)
        {
            if (applicationPlan == null || !applicationPlan.IsIncremental)
                return;

            if (selectedMode != ApplicationUpdateMode.Full)
                return;

            applicationPlan = new AutoUpdatePlan
            {
                CurrentVersion = applicationPlan.CurrentVersion,
                LatestVersion = applicationPlan.LatestVersion,
                VersionsToApply = new[] { applicationPlan.LatestVersion },
                IsIncremental = false,
                SourceUrl = applicationPlan.SourceUrl,
            };
        }

        private static ApplicationUpdateMode GetSelectedApplicationUpdateMode(UpdatePreviewDialogContext context)
        {
            return context.Items.FirstOrDefault(item => string.Equals(item.ItemId, "application", StringComparison.OrdinalIgnoreCase))?.ApplicationUpdateMode
                ?? ApplicationUpdateMode.Incremental;
        }

        private static void ShowNoUpdatesMessage(PluginUpdatePlan? pluginPlan)
        {
            if (pluginPlan?.SkippedIncompatiblePlugins.Count > 0)
            {
                string listSeparator = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName is "zh" or "ja" ? "、" : ", ";
                string skippedPlugins = string.Join(listSeparator, pluginPlan.SkippedIncompatiblePlugins);
                string message = string.Format(CultureInfo.CurrentCulture, Resources.UpdatePreviewShowNoUpdatesSkippedMessage, skippedPlugins);
                MessageBox.Show(Application.Current.GetActiveWindow(), message, "ColorVision", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            MessageBox1.Show(Application.Current.GetActiveWindow(), Resources.UpdatePreviewShowNoUpdatesLatestMessage, "ColorVision", MessageBoxButton.OK);
        }
    }

}
