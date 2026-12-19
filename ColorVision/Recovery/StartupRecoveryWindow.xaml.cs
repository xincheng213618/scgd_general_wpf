using LocalizedText = global::ColorVision.DisplayText;
using ColorVision.Common.Utilities;
using ColorVision.Themes;
using ColorVision.UI;
using ColorVision.UI.Desktop.Feedback;
using ColorVision.UI.Plugins;
using ColorVision.Update;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace ColorVision.Recovery
{
    public partial class StartupRecoveryWindow : Window, INotifyPropertyChanged, IDisposable
    {
        private readonly StartupFailureInfo? _previousFailure;
        private readonly InterruptedApplicationUpdate? _interruptedUpdate;
        private readonly bool _manualRequest;
        private readonly bool _isRunningApplication;
        private readonly StartupRenderingMode? _rendering;
        private readonly Action? _validateRuntimeOperation;
        private readonly Action<Window>? _prepareRuntimeOperation;
        private readonly CancellationTokenSource _windowCancellation = new();
        private AutoUpdatePlan? _applicationUpdatePlan;
        private bool _isCheckingUpdates;
        private bool _isRecoveryBusy;
        private bool _isRefreshingPlugins;
        private bool _resultWasChosen;
        private bool _isDisposed;
        private string _updateStatusTitle = LocalizedText.Get("正在检查主程序更新");
        private string _updateStatusDetail = LocalizedText.Get("正在连接更新服务，请稍候。");
        private string _updateActionText = LocalizedText.Get("检查中...");
        private string _operationStatusText = string.Empty;

        public event PropertyChangedEventHandler? PropertyChanged;

        public ObservableCollection<StartupRecoveryPluginItem> Plugins { get; } = new();

        public StartupRecoveryResult Result { get; private set; } = StartupRecoveryResult.Exit;

        public string PluginsDirectory { get; } = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Plugins");

        public string CurrentApplicationVersionText { get; }

        public bool HasInterruptedUpdate => _interruptedUpdate != null;

        public string RecoverySubtitle => _interruptedUpdate != null
            ? StartupMaintenanceText.Get("InterruptedUpdate")
            : _isRunningApplication
            ? StartupMaintenanceText.Get("RuntimeRecoverySubtitle")
            : _manualRequest ? StartupMaintenanceText.Get("ManualRecoveryHeadline") : LocalizedText.Get("ColorVision 上次未能正常启动");

        public string NormalActionText => _isRunningApplication ? StartupMaintenanceText.Get("RuntimeNormalAction") : LocalizedText.Get("正常启动");

        public string ExitActionText => _isRunningApplication ? StartupMaintenanceText.Get("RuntimeExitAction") : LocalizedText.Get("退出 ColorVision");

        public Visibility ExitActionVisibility => _isRunningApplication ? Visibility.Collapsed : Visibility.Visible;

        public string SkipAllActionText => _isRunningApplication ? StartupMaintenanceText.Get("RuntimeSkipAllAction") : LocalizedText.Get("不加载全部插件");

        public string SkipSelectedActionText => _isRunningApplication ? StartupMaintenanceText.Get("RuntimeSkipSelectedAction") : LocalizedText.Get("本次跳过所选");

        public string DisableSelectedActionText => _isRunningApplication ? StartupMaintenanceText.Get("RuntimeDisableSelectedAction") : LocalizedText.Get("永久禁用所选");

        public string PluginSelectionHint => _isRunningApplication
            ? StartupMaintenanceText.Get("RuntimePluginSelectionHint")
            : LocalizedText.Get("选择插件后，可临时跳过、永久禁用或恢复备份。");

        public Visibility FailureVisibility => _previousFailure == null
            ? Visibility.Collapsed
            : Visibility.Visible;

        public string FailureSummary => BuildFailureSummary(_previousFailure);

        public string RecoveryHeadline
        {
            get
            {
                if (_interruptedUpdate?.Intent is { } intent)
                {
                    if (intent.Plugins.Count == 0)
                        return intent.IncludesApplication ? $"ColorVision {intent.FromVersion} → {intent.TargetVersion}" : StartupMaintenanceText.Get("PluginUpdateTitle");
                    return intent.IncludesApplication
                        ? string.Format(StartupMaintenanceText.Get("UpdateTargets"), intent.FromVersion, intent.TargetVersion, intent.Plugins.Count)
                        : string.Format(StartupMaintenanceText.Get("UpdatePluginTargets"), intent.Plugins.Count);
                }
                if (_manualRequest && _previousFailure == null)
                    return StartupMaintenanceText.Get("ManualRecoveryHeadline");
                string? component = RecordedComponent;
                return _previousFailure?.Stage switch
                {
                    "LoadingPlugin" when component != null => LocalizedText.Format($"上次启动在加载“{component}”时未完成"),
                    "LoadingPlugins" => LocalizedText.Get("上次启动在准备插件时未完成"),
                    "PluginsLoaded" => LocalizedText.Get("上次启动在插件加载完成后未结束"),
                    "DependencyFailure" when component != null => LocalizedText.Format($"检测到启动组件“{component}”缺失或损坏"),
                    "DependencyFailure" => LocalizedText.Get("检测到 ColorVision 启动组件缺失或损坏"),
                    "MainWindowInitializer" when component != null => LocalizedText.Format($"上次启动在初始化“{component}”时未完成"),
                    "StartupInitializer" when component != null => LocalizedText.Format($"上次启动在初始化“{component}”时未完成"),
                    "FeatureLauncher" when component != null => LocalizedText.Format($"上次启动在打开“{component}”时未完成"),
                    "CoreInitialized" => LocalizedText.Get("上次启动在初始化主程序时未完成"),
                    _ => LocalizedText.Get("上次启动没有正常完成"),
                };
            }
        }

        public string RecoveryExplanation
        {
            get
            {
                if (_isRunningApplication) return StartupMaintenanceText.Get("RuntimeRecoveryExplanation");
                if (IsDependencyFailure) return LocalizedText.Get("建议使用完整安装包修复；现有配置和用户数据会保留。");
                if (_interruptedUpdate is { } update)
                    return StartupMaintenanceText.Get(update.Phase switch
                    {
                        ApplicationUpdatePhase.CopyingFiles => update.Intent.IncludesApplication ? "InterruptedFileCopy" : "InterruptedPluginCopy",
                        ApplicationUpdatePhase.PluginsReverted => "UpdatePluginsReverted",
                        ApplicationUpdatePhase.PluginRollbackFailed => "UpdatePluginRollbackFailed",
                        _ => "InterruptedPluginSwitch"
                    });
                if (_manualRequest && _previousFailure == null)
                    return StartupMaintenanceText.Get("ManualRecoveryExplanation");
                if (_previousFailure?.Stage is "PluginsLoaded" or "CoreInitialized" or "PluginsSkipped")
                    return StartupMaintenanceText.Get("RenderingRecoveryAdvice");
                return _previousFailure?.WasLoadingPlugins == true
                    ? LocalizedText.Get("建议使用安全启动，本次不加载任何插件。")
                    : LocalizedText.Get("可先使用安全启动排除插件影响，或从右下角正常启动。");
            }
        }

        private bool RecommendFullRepair => IsDependencyFailure ||
            _interruptedUpdate is { Phase: ApplicationUpdatePhase.CopyingFiles, Intent.IncludesApplication: true };

        public string RecommendedRecoveryActionText => RecommendFullRepair
            ? LocalizedText.Get("完整安装包修复")
            : _isRunningApplication ? StartupMaintenanceText.Get("RuntimeSafeStartAction") : LocalizedText.Get("安全启动");

        private string? RecordedComponent => _previousFailure?.Component is { } component &&
            !string.IsNullOrWhiteSpace(component)
            ? component.Trim()
            : null;

        private bool IsDependencyFailure =>
            string.Equals(_previousFailure?.Stage, "DependencyFailure", StringComparison.OrdinalIgnoreCase);

        public string UpdateStatusGlyph { get; private set; } = "\uE895"; // Sync

        public string UpdateStatusTitle
        {
            get => _updateStatusTitle;
            private set => SetProperty(ref _updateStatusTitle, value);
        }

        public string UpdateStatusDetail
        {
            get => _updateStatusDetail;
            private set => SetProperty(ref _updateStatusDetail, value);
        }

        public string UpdateActionText
        {
            get => _updateActionText;
            private set => SetProperty(ref _updateActionText, value);
        }

        public string OperationStatusText
        {
            get => _operationStatusText;
            private set => SetProperty(ref _operationStatusText, value);
        }

        public Visibility UpdateProgressVisibility => _isCheckingUpdates
            ? Visibility.Visible
            : Visibility.Collapsed;

        public bool CanRunApplicationUpdate =>
            !_isCheckingUpdates &&
            !_isRecoveryBusy &&
            _applicationUpdatePlan != null;

        public bool CanRunFullApplicationRepair =>
            !_isRecoveryBusy && AutoUpdater.CurrentVersion != null;

        public bool CanRunRecommendedRecovery => RecommendFullRepair
            ? CanRunFullApplicationRepair
            : CanContinueStartup;

        public Visibility ApplicationUpdateActionVisibility => _applicationUpdatePlan == null
            ? Visibility.Collapsed
            : Visibility.Visible;

        public bool CanRefreshPlugins => !_isRefreshingPlugins && !_isRecoveryBusy;

        public bool CanUseSelection =>
            !_isRecoveryBusy &&
            !_isRefreshingPlugins &&
            Plugins.Any(item => item.IsSelected && !item.IsBackupOnly);

        public bool CanContinueStartup => !_isRecoveryBusy;

        public bool CanOpenOtherRecovery => !_isRecoveryBusy;

        public string PluginSummaryText
        {
            get
            {
                int selectedCount = Plugins.Count(item => item.IsSelected);
                int backupOnlyCount = Plugins.Count(item => item.IsBackupOnly);
                string backupOnlyText = backupOnlyCount == 0
                    ? string.Empty
                    : LocalizedText.Format($"，其中 {backupOnlyCount} 个仅备份可恢复");
                return selectedCount == 0
                    ? LocalizedText.Format($"已发现 {Plugins.Count} 个插件项{backupOnlyText}")
                    : LocalizedText.Format($"已发现 {Plugins.Count} 个，已选 {selectedCount} 个{backupOnlyText}");
            }
        }

        public StartupRecoveryWindow()
            : this(StartupRegistryChecker.PreviousFailure)
        {
        }

        public StartupRecoveryWindow(StartupFailureInfo? previousFailure)
            : this(previousFailure, false)
        {
        }

        internal StartupRecoveryWindow(StartupFailureInfo? previousFailure, bool manualRequest,
            bool isRunningApplication = false, Action? validateRuntimeOperation = null,
            Action<Window>? prepareRuntimeOperation = null, InterruptedApplicationUpdate? interruptedUpdate = null,
            StartupRenderingMode? rendering = null)
        {
            _previousFailure = previousFailure;
            _interruptedUpdate = interruptedUpdate;
            _manualRequest = manualRequest;
            _isRunningApplication = isRunningApplication;
            _rendering = rendering ?? (Application.Current as App)?.Rendering;
            _validateRuntimeOperation = validateRuntimeOperation;
            _prepareRuntimeOperation = prepareRuntimeOperation;
            CurrentApplicationVersionText =
                LocalizedText.Format($"当前版本 {AutoUpdater.CurrentVersion?.ToString() ?? LocalizedText.Get("未知")}");
            DataContext = this;
            InitializeComponent();
            this.ApplyCaption();
            SoftwareRenderingCheckBox.Content = StartupMaintenanceText.Get("SoftwareRendering");
            SoftwareRenderingCheckBox.IsChecked = _rendering?.AlwaysUseSoftware == true;
            if (_rendering == null)
                SoftwareRenderingCheckBox.IsEnabled = false;
            RenderingHint.Text = RenderingHintText;

            Loaded += StartupRecoveryWindow_Loaded;
            Closing += StartupRecoveryWindow_Closing;
            Closed += StartupRecoveryWindow_Closed;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            // Recovery must be readable even if the normal GPU surface cannot be captured.
            if (HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.CompositionTarget is { } target)
                target.RenderMode = RenderMode.SoftwareOnly;
            base.OnSourceInitialized(e);
        }

        private string RenderingHintText => StartupMaintenanceText.Get(_rendering?.RequestedByArgument == true
            ? "SoftwareRenderingForced" : _isRunningApplication ? "SoftwareRenderingRuntime" : "SoftwareRenderingStartup");

        private void SoftwareRendering_Click(object sender, RoutedEventArgs e)
        {
            if (_rendering == null || _isRecoveryBusy || !TryValidateRuntimeOperation())
            {
                SoftwareRenderingCheckBox.IsChecked = _rendering?.AlwaysUseSoftware == true;
                return;
            }

            try
            {
                _rendering.SavePreference(SoftwareRenderingCheckBox.IsChecked == true);
                RenderingHint.Text = RenderingHintText;
            }
            catch (Exception ex)
            {
                SoftwareRenderingCheckBox.IsChecked = _rendering.AlwaysUseSoftware;
                RenderingHint.Text = string.Format(StartupMaintenanceText.Get("SoftwareRenderingSaveFailed"), ex.GetBaseException().Message);
            }
        }

        private async void StartupRecoveryWindow_Loaded(object sender, RoutedEventArgs e)
        {
            Loaded -= StartupRecoveryWindow_Loaded;
            CancellationToken cancellationToken = _windowCancellation.Token;
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (cancellationToken.IsCancellationRequested)
                return;
            await Task.WhenAll(
                RefreshPluginsAsync(cancellationToken),
                CheckForApplicationUpdateAsync(cancellationToken));
        }

        private void StartupRecoveryWindow_Closed(object? sender, EventArgs e)
        {
            Dispose();
        }

        private void StartupRecoveryWindow_Closing(object? sender, CancelEventArgs e)
        {
            if (!_isRecoveryBusy || _resultWasChosen)
                return;

            // Closing the recovery window is an explicit exit/cancel choice. Keep Result=Exit so
            // the startup caller never continues plugin loading while an operation is in flight.
            Result = StartupRecoveryResult.Exit;
            _windowCancellation.Cancel();
        }

        public void Dispose()
        {
            if (_isDisposed)
                return;

            _isDisposed = true;
            _windowCancellation.Cancel();
            _windowCancellation.Dispose();
            GC.SuppressFinalize(this);
        }

        private async Task RefreshPluginsAsync(CancellationToken cancellationToken)
        {
            if (_isRefreshingPlugins)
                return;

            _isRefreshingPlugins = true;
            OnPropertyChanged(nameof(CanRefreshPlugins));
            OnPropertyChanged(nameof(CanUseSelection));
            OnPropertyChanged(nameof(CanContinueStartup));
            OnPropertyChanged(nameof(CanRunApplicationUpdate));
            OnPropertyChanged(nameof(CanOpenOtherRecovery));
            OperationStatusText = LocalizedText.Get("正在扫描插件...");

            try
            {
                StartupRecoveryPluginItem[] scannedPlugins = await Task.Run(() =>
                    StartupRecoveryPluginScanner
                        .Scan(PluginsDirectory, _previousFailure)
                        .ToArray(),
                    cancellationToken).ConfigureAwait(true);

                foreach (StartupRecoveryPluginItem existingItem in Plugins)
                    existingItem.PropertyChanged -= PluginItem_PropertyChanged;

                Plugins.Clear();
                foreach (StartupRecoveryPluginItem item in scannedPlugins)
                {
                    item.PropertyChanged += PluginItem_PropertyChanged;
                    Plugins.Add(item);
                }

                OperationStatusText = Plugins.Count == 0
                    ? LocalizedText.Get("正在读取备份记录...")
                    : LocalizedText.Get("插件清单已加载，正在读取备份记录...");
                await LoadAvailableBackupsAsync(scannedPlugins, cancellationToken).ConfigureAwait(true);
                OperationStatusText = Plugins.Count == 0
                    ? LocalizedText.Get("未发现插件或可恢复备份")
                    : LocalizedText.Get("插件和备份记录已加载");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                OperationStatusText = LocalizedText.Format($"插件扫描失败：{ex.GetBaseException().Message}");
            }
            finally
            {
                _isRefreshingPlugins = false;
                OnPropertyChanged(nameof(CanRefreshPlugins));
                OnPropertyChanged(nameof(CanUseSelection));
                OnPropertyChanged(nameof(CanContinueStartup));
                OnPropertyChanged(nameof(CanRunApplicationUpdate));
                OnPropertyChanged(nameof(CanOpenOtherRecovery));
                OnPropertyChanged(nameof(PluginSummaryText));
            }
        }

        private static async Task LoadAvailableBackupsAsync(
            StartupRecoveryPluginItem[] plugins,
            CancellationToken cancellationToken)
        {
            var backups = await Task.Run(() =>
            {
                var choices = new List<(StartupRecoveryPluginItem Item, IReadOnlyList<PluginRecoveryBackupInfo> Backups)>();
                foreach (StartupRecoveryPluginItem item in plugins)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var available = PluginRecoveryBackupService.Instance.GetRecoveryBackupChoices(
                            item.PluginId ?? item.Backup?.PluginId ?? item.DirectoryName, item.DirectoryPath);
                        choices.Add((item, available));
                    }
                    catch (Exception ex)
                    {
                        // A damaged or inaccessible backup must not hide the plugin from recovery.
                        System.Diagnostics.Trace.TraceWarning($"Cannot list backups for {item.PluginKey}: {ex.Message}");
                    }
                }
                return choices;
            }, cancellationToken).ConfigureAwait(true);

            foreach (var (item, available) in backups)
                item.SetBackups(available);
        }

        private async Task CheckForApplicationUpdateAsync(CancellationToken cancellationToken)
        {
            _isCheckingUpdates = true;
            OnUpdateStateChanged();

            try
            {
                if (!WindowsNetworkState.CanReachUpdateService())
                {
                    SetRepairState(
                        LocalizedText.Get("未连接到 Internet"),
                        LocalizedText.Get("暂时无法检查更新；修复当前版本需要连接更新服务。"));
                    return;
                }

                AutoUpdatePlanCheckResult checkResult = await AutoUpdater
                    .GetUpdatePlanCheckResultAsync(forceRefresh: true, cancellationToken)
                    .ConfigureAwait(true);
                _applicationUpdatePlan = checkResult.Plan;

                if (checkResult.Status == UpdateServerCheckStatus.NoInternetConnection)
                {
                    SetRepairState(
                        LocalizedText.Get("未连接到 Internet"),
                        LocalizedText.Get("暂时无法检查更新；修复当前版本需要连接更新服务。"));
                    return;
                }

                if (checkResult.Status == UpdateServerCheckStatus.ServerUnavailable)
                {
                    SetRepairState(
                        LocalizedText.Get("无法连接更新服务"),
                        LocalizedText.Get("未能确认是否存在新版本。可稍后重试，或尝试修复当前版本。"));
                    return;
                }

                if (_applicationUpdatePlan != null)
                {
                    Version targetVersion = _applicationUpdatePlan.TargetVersion;
                    UpdateStatusGlyph = "\uE896"; // Download
                    UpdateStatusTitle = LocalizedText.Format($"发现可用版本 {targetVersion}");
                    UpdateStatusDetail =
                        LocalizedText.Format($"当前版本 {_applicationUpdatePlan.CurrentVersion}。更新完成后 ColorVision 将自动重启。");
                    UpdateActionText = LocalizedText.Format($"更新到 {targetVersion} 并重启");
                }
                else
                {
                    string currentVersion = AutoUpdater.CurrentVersion?.ToString() ?? LocalizedText.Get("未知");
                    SetRepairState(
                        LocalizedText.Get("主程序已是最新版本"),
                        LocalizedText.Format($"检查完成，当前版本为 {currentVersion}。如果程序文件可能损坏，可重新安装当前版本。"),
                        isCurrent: true);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                SetRepairState(
                    LocalizedText.Get("更新检查失败"),
                    LocalizedText.Format($"{ex.GetBaseException().Message} 可稍后重试，或尝试修复当前版本。"));
            }
            finally
            {
                _isCheckingUpdates = false;
                OnUpdateStateChanged();
            }
        }

        private void SetRepairState(string title, string detail, bool isCurrent = false)
        {
            _applicationUpdatePlan = null;
            UpdateStatusGlyph = isCurrent ? "\uE73E" : "\uE7BA"; // Accept / Warning
            UpdateStatusTitle = title;
            UpdateStatusDetail = detail;
            UpdateActionText = LocalizedText.Get("修复当前版本");
        }

        private void OnUpdateStateChanged()
        {
            OnPropertyChanged(nameof(UpdateStatusGlyph));
            OnPropertyChanged(nameof(UpdateProgressVisibility));
            OnPropertyChanged(nameof(CanRunApplicationUpdate));
            OnPropertyChanged(nameof(CanRunFullApplicationRepair));
            OnPropertyChanged(nameof(CanRunRecommendedRecovery));
            OnPropertyChanged(nameof(ApplicationUpdateActionVisibility));
        }

        private void PluginItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(StartupRecoveryPluginItem.IsSelected))
                return;

            OnPropertyChanged(nameof(CanUseSelection));
            OnPropertyChanged(nameof(PluginSummaryText));
        }

        private async void RefreshPlugins_Click(object sender, RoutedEventArgs e)
        {
            if (!CanRefreshPlugins)
                return;

            await RefreshPluginsAsync(_windowCancellation.Token);
        }

        private void ApplicationUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (!CanRunApplicationUpdate || _applicationUpdatePlan == null)
                return;

            AutoUpdatePlan plan = _applicationUpdatePlan;
            StartApplicationUpdate(() => AutoUpdater.StartUpdatePlan(plan, OnApplicationUpdateDownloadFailed));
        }

        private void FullApplicationRepair_Click(object sender, RoutedEventArgs e)
        {
            Version? currentVersion = AutoUpdater.CurrentVersion;
            if (!CanRunFullApplicationRepair || currentVersion == null || !TryValidateRuntimeOperation())
                return;

            string message =
                LocalizedText.Format($"将下载并运行 ColorVision {currentVersion} 的完整安装程序，用于修复当前版本。确定继续？");
            if (MessageBox.Show(this, message, "ColorVision", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            StartApplicationUpdate(() => AutoUpdater.StartFullUpdate(currentVersion, OnApplicationUpdateDownloadFailed));
        }

        private void RecommendedRecovery_Click(object sender, RoutedEventArgs e)
        {
            if (RecommendFullRepair)
            {
                FullApplicationRepair_Click(sender, e);
                return;
            }

            SkipAll_Click(sender, e);
        }

        internal void StartApplicationUpdate(Action startUpdate)
        {
            if (!TryPrepareRuntimeOperation())
                return;

            SetRecoveryBusy(true);
            UpdateStatusDetail = LocalizedText.Get("正在准备下载安装包；完成后将退出并重启 ColorVision。");

            try
            {
                startUpdate();
            }
            catch (Exception ex)
            {
                SetRecoveryBusy(false);
                UpdateStatusDetail = LocalizedText.Format($"无法启动更新：{ex.GetBaseException().Message}");
            }
        }

        private void OnApplicationUpdateDownloadFailed()
        {
            SetRecoveryBusy(false);
            UpdateStatusDetail = LocalizedText.Get("下载安装包失败。请检查网络后重试，或打开更新日志目录查看原因。");
        }

        private async void RestorePluginBackup_Click(object sender, RoutedEventArgs e)
        {
            if (_isRecoveryBusy || _isRefreshingPlugins || sender is not Button { CommandParameter: StartupRecoveryPluginItem item } button
                || item.Backup == null) return;

            if (item.Backups.Count == 1)
            {
                await RestorePluginBackupAsync(item, item.Backup);
                return;
            }

            var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            foreach (var backup in item.Backups)
            {
                var option = new MenuItem { Header = StartupRecoveryPluginItem.DescribeBackup(backup) };
                option.Click += async (_, _) => await RestorePluginBackupAsync(item, backup);
                menu.Items.Add(option);
            }
            menu.IsOpen = true;
        }

        private async Task RestorePluginBackupAsync(StartupRecoveryPluginItem item, PluginRecoveryBackupInfo backup)
        {
            if (_isRecoveryBusy || _isRefreshingPlugins || !Plugins.Contains(item)
                || !item.Backups.Contains(backup) || !TryValidateRuntimeOperation()) return;
            string message = LocalizedText.Format($"将先校验所选备份，再退出 ColorVision 并回退插件“{item.DisplayName}”。")
                + Environment.NewLine + StartupRecoveryPluginItem.DescribeBackup(backup)
                + Environment.NewLine + LocalizedText.Get("确定继续？");
            if (MessageBox.Show(this, message, "ColorVision", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            if (!TryPrepareRuntimeOperation())
                return;

            SetRecoveryBusy(true);
            OperationStatusText = LocalizedText.Format($"正在准备回退 {item.DisplayName}...");

            try
            {
                await PluginRecoveryBackupService.Instance
                    .RestoreAsync(backup, _windowCancellation.Token)
                    .ConfigureAwait(true);
                OperationStatusText = LocalizedText.Get("插件回退已启动，ColorVision 即将退出。");
            }
            catch (OperationCanceledException) when (_windowCancellation.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                SetRecoveryBusy(false);
                OperationStatusText = LocalizedText.Format($"插件回退失败：{ex.GetBaseException().Message}");
                MessageBox.Show(this, OperationStatusText, "ColorVision", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void OpenApplicationSnapshots_Click(object sender, RoutedEventArgs e)
        {
            if (!CanOpenOtherRecovery)
                return;

            new ApplicationSnapshotsWindow
            {
                ShowDownloadedVersions = true,
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                IsRunningApplication = _isRunningApplication,
                ValidateRuntimeOperation = _validateRuntimeOperation,
                PrepareRuntimeOperation = _prepareRuntimeOperation,
            }.ShowDialog();
        }

        private void RunSetupWizard_Click(object sender, RoutedEventArgs e)
        {
            CloseWithResult(StartupRecoveryAction.RunSetupWizard, Array.Empty<StartupRecoveryPluginSelection>());
        }

        private void SendFeedback_Click(object sender, RoutedEventArgs e)
        {
            if (!CanOpenOtherRecovery)
                return;

            new FeedbackWindow(BuildFeedbackDraft(), null)
            {
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            }.Show();
        }

        private void OpenApplicationLog_Click(object sender, RoutedEventArgs e)
        {
            if (!CanOpenOtherRecovery)
                return;

            OpenDirectory(ResolveApplicationLogDirectory(), LocalizedText.Get("主日志目录"));
        }

        private void OpenUpdateLog_Click(object sender, RoutedEventArgs e)
        {
            if (!CanOpenOtherRecovery)
                return;

            OpenDirectory(GetUpdateLogDirectory(), LocalizedText.Get("更新日志目录"));
        }

        private void OpenDirectory(string directory, string displayName)
        {
            try
            {
                Directory.CreateDirectory(directory);
                PlatformHelper.OpenFolder(directory);
            }
            catch (Exception ex)
            {
                OperationStatusText = LocalizedText.Format($"无法打开{displayName}：{ex.GetBaseException().Message}");
            }
        }

        private void NormalStart_Click(object sender, RoutedEventArgs e)
        {
            CloseWithResult(StartupRecoveryAction.NormalStart, Array.Empty<StartupRecoveryPluginSelection>());
        }

        private void SkipSelected_Click(object sender, RoutedEventArgs e)
        {
            StartupRecoveryPluginItem[] selected = GetSelectedPlugins();
            if (selected.Length == 0)
                return;

            CloseWithResult(
                StartupRecoveryAction.SkipSelectedOnce,
                selected.Select(item => item.ToSelection()).ToArray());
        }

        private void SkipAll_Click(object sender, RoutedEventArgs e)
        {
            CloseWithResult(
                StartupRecoveryAction.SkipAllOnce,
                Array.Empty<StartupRecoveryPluginSelection>());
        }

        private async void DisableSelected_Click(object sender, RoutedEventArgs e)
        {
            if (!DisableSelectedPlugins(PersistDisabledPlugins) || !_isRunningApplication)
                return;

            await RefreshPluginsAsync(_windowCancellation.Token);
            if (!_isDisposed)
                OperationStatusText = StartupMaintenanceText.Get("RuntimePluginsDisabled");
        }

        internal bool DisableSelectedPlugins(Action<IReadOnlyList<StartupRecoveryPluginItem>> persistDisabledPlugins)
        {
            if (!CanUseSelection || _resultWasChosen || !TryValidateRuntimeOperation())
                return false;

            StartupRecoveryPluginItem[] selected = GetSelectedPlugins();
            if (selected.Length == 0)
                return false;

            try
            {
                persistDisabledPlugins(selected);
                if (_isRunningApplication)
                    OperationStatusText = StartupMaintenanceText.Get("RuntimePluginsDisabled");
                else
                    CloseWithResult(StartupRecoveryAction.DisableSelectedAndStart, selected.Select(item => item.ToSelection()).ToArray());
                return true;
            }
            catch (Exception ex)
            {
                OperationStatusText = LocalizedText.Format($"保存插件禁用状态失败：{ex.GetBaseException().Message}");
                return false;
            }
        }

        internal bool TryValidateRuntimeOperation()
        {
            if (!_isRunningApplication)
                return true;

            try
            {
                if (_validateRuntimeOperation == null)
                    throw new InvalidOperationException(StartupMaintenanceText.Get("ApplicationUnavailable"));
                _validateRuntimeOperation();
                return true;
            }
            catch (Exception ex)
            {
                OperationStatusText = ex.GetBaseException().Message;
                return false;
            }
        }

        internal bool TryPrepareRuntimeOperation()
        {
            if (!TryValidateRuntimeOperation())
                return false;
            if (!_isRunningApplication)
                return true;

            try
            {
                if (_prepareRuntimeOperation == null)
                    throw new InvalidOperationException(StartupMaintenanceText.Get("ApplicationUnavailable"));
                _prepareRuntimeOperation(this);
                return TryValidateRuntimeOperation();
            }
            catch (Exception ex)
            {
                OperationStatusText = ex.GetBaseException().Message;
                return false;
            }
        }

        private void Exit_Click(object sender, RoutedEventArgs e)
        {
            CloseWithResult(StartupRecoveryAction.Exit, Array.Empty<StartupRecoveryPluginSelection>());
        }

        private StartupRecoveryPluginItem[] GetSelectedPlugins() =>
            Plugins.Where(item => item.IsSelected && !item.IsBackupOnly).ToArray();

        private void PersistDisabledPlugins(IEnumerable<StartupRecoveryPluginItem> selectedPlugins)
        {
            PluginLoaderConfig config = PluginLoaderConfig.Instance;
            var manifestIds = Plugins.Where(item => !item.IsBackupOnly)
                .Select(item => item.PluginId)
                .OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (StartupRecoveryPluginItem item in selectedPlugins)
            {
                string? directoryAlias = item.PluginId != null && manifestIds.Contains(item.DirectoryName) ? null : item.DirectoryName;
                PluginInfo? pluginInfo = config.FindPlugin(item.PluginId, directoryAlias);
                if (pluginInfo == null)
                {
                    pluginInfo = new PluginInfo
                    {
                        Manifest = new PluginManifest
                        {
                            Id = item.PluginId ?? item.DirectoryName,
                            Name = item.DisplayName,
                            Version = item.VersionText,
                        },
                    };
                    config.Plugins[item.PluginKey] = pluginInfo;
                }

                pluginInfo.Enabled = false;
            }

            config.SaveOrThrow();
        }

        private void CloseWithResult(
            StartupRecoveryAction action,
            IReadOnlyCollection<StartupRecoveryPluginSelection> selectedPlugins)
        {
            if (_resultWasChosen || _isRecoveryBusy)
                return;

            _resultWasChosen = true;
            Result = new StartupRecoveryResult(
                action,
                selectedPlugins.ToArray());

            try
            {
                DialogResult = action != StartupRecoveryAction.Exit;
            }
            catch (InvalidOperationException)
            {
                Close();
            }
        }

        private void SetRecoveryBusy(bool isBusy)
        {
            if (_isRecoveryBusy == isBusy)
                return;

            _isRecoveryBusy = isBusy;
            foreach (StartupRecoveryPluginItem item in Plugins)
                item.SetRecoveryBusy(isBusy);

            OnPropertyChanged(nameof(CanRunApplicationUpdate));
            OnPropertyChanged(nameof(CanRunFullApplicationRepair));
            OnPropertyChanged(nameof(CanRunRecommendedRecovery));
            OnPropertyChanged(nameof(CanRefreshPlugins));
            OnPropertyChanged(nameof(CanUseSelection));
            OnPropertyChanged(nameof(CanContinueStartup));
            OnPropertyChanged(nameof(CanOpenOtherRecovery));
        }

        private static string BuildFailureSummary(StartupFailureInfo? failure)
        {
            if (failure == null)
                return string.Empty;

            List<string> details = new();
            if (!string.IsNullOrWhiteSpace(failure.Stage))
                details.Add(LocalizedText.Format($"阶段：{failure.Stage}"));
            if (!string.IsNullOrWhiteSpace(failure.Component))
                details.Add(LocalizedText.Format($"组件：{failure.Component}"));
            if (!string.IsNullOrWhiteSpace(failure.Version))
                details.Add(LocalizedText.Format($"版本：{failure.Version}"));
            if (failure.StartedAt.HasValue)
                details.Add(LocalizedText.Format($"时间：{failure.StartedAt.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss}"));

            return details.Count == 0
                ? LocalizedText.Get("上次启动未完成；没有记录到可确认的故障组件。")
                : LocalizedText.Format($"上次启动未完成（{string.Join("；", details)}）。“疑似”仅表示与记录匹配，不代表已确认插件有问题。");
        }

        private string BuildFeedbackDraft()
        {
            List<string> details = new() { LocalizedText.Get("启动恢复反馈") };
            if (_interruptedUpdate is { } update)
            {
                details.Add(RecoveryHeadline);
                details.Add($"Update {update.Intent.OperationId:N} / {update.Phase}");
            }
            if (!string.IsNullOrWhiteSpace(_previousFailure?.Stage))
                details.Add(LocalizedText.Format($"阶段：{_previousFailure.Stage}"));
            if (!string.IsNullOrWhiteSpace(_previousFailure?.Component))
                details.Add(LocalizedText.Format($"组件：{_previousFailure.Component}"));
            if (!string.IsNullOrWhiteSpace(_previousFailure?.Version))
                details.Add(LocalizedText.Format($"版本：{_previousFailure.Version}"));
            if (_previousFailure?.StartedAt is { } startedAt)
                details.Add(LocalizedText.Format($"时间：{startedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}"));
            details.Add(string.Empty);
            details.Add(LocalizedText.Get("问题描述："));
            return string.Join(Environment.NewLine, details);
        }

        private static string ResolveApplicationLogDirectory()
        {
            string? configuredPath = Environments.DirLog;
            if (string.IsNullOrWhiteSpace(configuredPath))
                return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "log");

            string fullPath = Path.GetFullPath(configuredPath);
            if (Directory.Exists(fullPath) || configuredPath.EndsWith(Path.DirectorySeparatorChar))
                return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            return Path.GetDirectoryName(fullPath) ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "log");
        }

        private static string GetUpdateLogDirectory()
        {
            string installationKey = ExitUpdateHandoff.GetInstallationKey(AppDomain.CurrentDomain.BaseDirectory);
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ColorVision",
                "UpdateState",
                installationKey);
        }

        private void SetProperty<T>(ref T field, T value, [CallerMemberName] string propertyName = "")
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return;

            field = value;
            OnPropertyChanged(propertyName);
        }

        private void OnPropertyChanged([CallerMemberName] string propertyName = "")
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
