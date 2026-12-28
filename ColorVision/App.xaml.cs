using LocalizedText = global::ColorVision.DisplayText;
using ColorVision.Common.MVVM;
using ColorVision.Copilot.Mcp;
using ColorVision.Core;
using ColorVision.Engine.Impl.SolutionImpl;
using ColorVision.Engine.Media;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Operations;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.Recovery;
using ColorVision.Themes;
using ColorVision.UI;
using ColorVision.UI.Desktop.LanRemote;
using ColorVision.UI.Desktop.Operations;
using ColorVision.UI.Desktop.Wizards;
using ColorVision.UI.Languages;
using ColorVision.UI.Plugins;
using ColorVision.UI.Shell;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace ColorVision
{

    public class APPConfig : ViewModelBase,IConfig
    {
        [ConfigSetting]
        [DisplayName("AllowMultipleInstances")]
        [Description("AllowMultipleInstancesDescription")]
        public bool AllowMultipleInstances
        {
            get => _allowMultipleInstances;
            set
            {
                if (_allowMultipleInstances == value)
                    return;

                _allowMultipleInstances = value;
                OnPropertyChanged();
            }
        }
        private bool _allowMultipleInstances;
    }

    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        private static readonly TimeSpan SocketShutdownTimeout = TimeSpan.FromSeconds(2);
        private bool _isSessionEnding;
        private bool _isSingleInstanceReplacement;
        private bool _startupWizardWasShown;
        private ModuleCatalog? _moduleCatalog;
        private bool _ownsSingleInstanceMutex;
        private SingleInstanceRuntimeCoordinator? _singleInstanceRuntimeCoordinator;

        internal bool CanCreateAutomaticSnapshotAfterHealthyStartup { get; private set; }
        internal PluginLoadReport StartupPluginReport { get; private set; } = PluginLoadReport.Empty;
        internal Update.InterruptedApplicationUpdate? InterruptedUpdate { get; private set; }
        internal Startup.StartupSession StartupSession { get; } = new();
        internal StartupRenderingMode Rendering { get; private init; }
        private Task? ViewerLog { get; init; }

        public App()
        {
            Startup += Application_Startup;
            Exit += Application_Exit;
            SessionEnding += (_, _) => _isSessionEnding = true;
            #if(DEBUG == false)
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
            Application.Current.DispatcherUnhandledException += Application_DispatcherUnhandledException;
            TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
            StartupFailureGuard.Begin();
            #endif

        }
        private void Application_DispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            try
            {
                log.Fatal("捕获到 UI Dispatcher 未处理异常，已静默记录。", e.Exception);
            }
            catch
            {
                // The startup guard must remain usable when logging dependencies are unavailable.
            }
            //使用这一行代码告诉运行时，该异常被处理了，不再作为UnhandledException抛出了。
            e.Handled = true;
            StartupFailureGuard.TryHandleStartupFailure(e.Exception);
        }

        void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            WindowsApplicationRestartRegistration.MarkFatalFailureObserved();
            OperationsApplicationFailureWatchdog.MarkFatalFailureObserved();
            if (e.ExceptionObject is Exception exception)
            {
                log.Fatal("捕获到 AppDomain 未处理异常，已静默记录。", exception);
            }
            else
            {
                log.Fatal($"捕获到 AppDomain 未处理异常，已静默记录。ExceptionObject: {e.ExceptionObject}");
            }
        }

        private void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            log.Fatal(e.Exception);
            e.SetObserved();
        }

        private void Application_Startup(object sender, StartupEventArgs e)
        {
            Stopwatch startupPhaseStopwatch = Stopwatch.StartNew();
            bool IsDebug = Debugger.IsAttached;
            var parser = ArgumentParser.GetInstance();

            parser.AddArgument("debug", true, "d");
            parser.AddArgument("restart", true, "r");
            parser.AddArgument(StartupMaintenanceController.ArgumentName);
            parser.AddArgument(StartupMaintenanceController.SkipPluginsArgumentName);
            parser.AddArgument("export", false, "e");
            parser.AddArgument("quiet", true, "q");
            parser.AddArgument("silent", true);
            parser.Parse();
            string exportFile = parser.GetValue("export");
            string inputFile = parser.GetValue("input");
            bool packageLaunch = exportFile == null && Update.StartupUpdatePackageHandler.Classify(inputFile) != Update.StartupUpdatePackageKind.None;
            if (Update.ExitUpdateHandoff.TryDeferLaunchForActiveUpdate(AppDomain.CurrentDomain.BaseDirectory,
                requestReopen: exportFile == null && !packageLaunch))
            {
                if (exportFile != null) log.Warn("Export could not run while this ColorVision installation is updating.");
                if (packageLaunch) log.Warn("Package installation could not run while this ColorVision installation is updating.");
                Environment.Exit(exportFile == null && !packageLaunch ? 0 : 1);
                return;
            }
            StartupMaintenanceMode? maintenanceMode = StartupMaintenanceController.ParseMode(parser.GetValue(StartupMaintenanceController.ArgumentName));
            if (e.Args.Length == 0 && Keyboard.Modifiers == ModifierKeys.Shift)
                maintenanceMode = StartupMaintenanceMode.Recovery;
            IReadOnlyList<string> requestedSkipPluginKeys = StartupMaintenanceController.ParseSkippedPluginKeys(parser.GetValue(StartupMaintenanceController.SkipPluginsArgumentName));
            if (maintenanceMode == StartupMaintenanceMode.SkipSelectedPlugins && requestedSkipPluginKeys.Count == 0)
                maintenanceMode = StartupMaintenanceMode.Recovery; // Invalid selection asks again instead of silently loading every plugin.

            IsDebug = Debugger.IsAttached || parser.GetFlag("debug");

            string launchDirectory = Environment.CurrentDirectory;
            Directory.SetCurrentDirectory(AppDomain.CurrentDomain.BaseDirectory);

            // Unlike update packages, backups need the installed project providers. Route to an
            // existing workspace before the normal single-instance replacement policy can close it.
            if (exportFile == null && inputFile != null && string.Equals(Path.GetExtension(inputFile), ".xbak", StringComparison.OrdinalIgnoreCase)
                && Update.ApplicationUpdateProcessCoordinator.GetPackageRecipientWindow() is IntPtr recipient)
            {
                bool forwarded = SingleInstanceCommandLineTransport.TrySend(recipient, ["-i", Path.GetFullPath(inputFile, launchDirectory)], requireAcknowledgement: true);
                if (!forwarded)
                    MessageBox.Show("无法将备份交给已运行的 ColorVision。请在目标窗口中打开备份。", "ColorVision");
                Exit -= Application_Exit;
                Shutdown(forwarded ? 0 : 1);
                return;
            }

            if (packageLaunch)
            {
                var outcome = Update.StartupUpdatePackageHandler.HandleIfUpdatePackage(inputFile, launchDirectory,
                    silent: parser.GetFlag("silent") || parser.GetFlag("quiet"));
                if (outcome != Update.StartupUpdateOutcome.NotHandled)
                {
                    // No application services or recovery session have been started. WPF shutdown
                    // can still be pending after a successful handoff returns to this dispatcher.
                    Exit -= Application_Exit;
                    if (outcome != Update.StartupUpdateOutcome.HandedOff)
                        Shutdown(outcome == Update.StartupUpdateOutcome.Failed ? -1 : 0);
                    return;
                }
            }

            // Record the attempt before configuration and built-in modules initialize. The recovery
            // UI is shown later, after the minimum theme/language services are available.
            bool startupWasHealthy = StartupRegistryChecker.CheckAndSet();
            long entryMs = startupPhaseStopwatch.ElapsedMilliseconds;

            ConfigHandler.ConfigureMaintenanceResetSections(Settings.Maintenance.ConfigurationMaintenanceControl.ResetSectionNames, Settings.Maintenance.MaintenanceStartupGuard.CanApplyReset);
            _moduleCatalog = AssemblyHandler.Instance.CreateHostCatalog(BuiltInModules.Register);
            long modulesMs = startupPhaseStopwatch.ElapsedMilliseconds;
            ConfigHandler configHandler = ConfigHandler.GetInstance();
            configHandler.IsAutoSave = false;
            // The file viewer can overlap log setup with startup checks and loading the configuration.
            ViewerLog?.GetAwaiter().GetResult();
            LogConfig.Instance.SetLog();
            long configurationMs = startupPhaseStopwatch.ElapsedMilliseconds;
            if (exportFile == null && StartupFileOpenPolicy.ShouldOpenBeforeMainWindow(inputFile))
            {
                Thread.CurrentThread.CurrentUICulture = new System.Globalization.CultureInfo(LanguageConfig.Instance.UICulture);
                _ = OpenStartupImageAsync(inputFile, configHandler);
                return;
            }
            ThemeConfig.Instance.Apply(this);
            Thread.CurrentThread.CurrentUICulture = new System.Globalization.CultureInfo(LanguageConfig.Instance.UICulture);
            long coreMs = startupPhaseStopwatch.ElapsedMilliseconds;
            bool traceStartup = Environment.GetEnvironmentVariable("COLORVISION_STARTUP_TRACE") == "1";
            string coreBreakdown = coreMs < 1000 && !traceStartup ? string.Empty :
                $" EntryAndRecovery={entryMs}ms, Modules={modulesMs - entryMs}ms, ConfigAndLog={configurationMs - modulesMs}ms, ThemeAndLanguage={coreMs - configurationMs}ms.";
            log.Info($"Startup core setup completed in {coreMs} ms. Version={typeof(App).Assembly.GetName().Version}, WPF={Rendering.Mode}.{coreBreakdown}");
            startupPhaseStopwatch.Restart();
            //Thread.CurrentThread.CurrentUICulture = new System.Globalization.CultureInfo("en");
            //Thread.CurrentThread.CurrentUICulture = new System.Globalization.CultureInfo("ja");

            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); // 确保 .NET Core 及以上支持 GBK

            if (exportFile != null)
            {
                bool quiet = parser.GetFlag("quiet");
                FileExportResult exportResult = FileProcessorFactory.GetInstance().TryExportFile(exportFile);
                ProgramTimer.StopAndReport();
                StartupRegistryChecker.CompleteForRecoveryRestart();
                if (!exportResult.Succeeded)
                {
                    string message = string.IsNullOrWhiteSpace(exportResult.ErrorMessage)
                        ? ColorVision.Properties.Resources.UnsupportedFileFormat
                        : exportResult.ErrorMessage;
                    if (quiet) log.Error(message);
                    else MessageBox.Show(message);
                }
                if (quiet || !exportResult.Succeeded)
                    Environment.Exit(exportResult.Succeeded ? 0 : 1);
                return;
            }

            string executablePath = Environment.ProcessPath
                ?? throw new InvalidOperationException("Unable to resolve the current ColorVision executable path.");
            mutex = new Mutex(true, SingleInstanceMutexName.Create(executablePath), out bool ownsMutex);
            _ownsSingleInstanceMutex = ownsMutex;
            APPConfig appConfig = configHandler.GetRequiredService<APPConfig>();
            _ = new SingleInstanceReplacementListener(
                Environment.ProcessId,
                TryCloseSingleInstanceReplacement,
                FinalizeSingleInstanceReplacementShutdown);
            bool enableAutoSave = true;
            bool allowMultipleInstances = appConfig.AllowMultipleInstances;
            if (SingleInstanceStartupPolicy.Decide(
                Debugger.IsAttached,
                allowMultipleInstances) == SingleInstanceStartupAction.ReplaceEarlierInstances)
            {
                int closedInstanceCount;
                bool openAdditionalInstance;
                try
                {
                    SingleInstanceStartupResult result = ReplaceEarlierInstancesForStartup(out closedInstanceCount);
                    if (result == SingleInstanceStartupResult.Cancel)
                    {
                        StartupRegistryChecker.CompleteForRecoveryRestart();
                        Environment.Exit(0);
                        return;
                    }
                    openAdditionalInstance = result == SingleInstanceStartupResult.OpenAdditional;
                }
                catch (Exception ex)
                {
                    log.Error("Unable to replace the earlier ColorVision instance.", ex);
                    MessageBox.Show(
                        LocalizedText.Get("无法完成旧 ColorVision 实例的关闭，本次启动已停止。\n\n") +
                        LocalizedText.Get("请在任务管理器中检查 ColorVision 进程。详细原因已写入日志。"),
                        LocalizedText.Get("ColorVision 无法启动"), MessageBoxButton.OK, MessageBoxImage.Warning);
                    StartupRegistryChecker.CompleteForRecoveryRestart();
                    Environment.Exit(-1);
                    return;
                }

                if (Update.ExitUpdateHandoff.TryDeferLaunchForActiveUpdate(AppDomain.CurrentDomain.BaseDirectory))
                {
                    StartupRegistryChecker.CompleteForRecoveryRestart();
                    Environment.Exit(0);
                    return;
                }

                if (!openAdditionalInstance && (closedInstanceCount > 0 || !ownsMutex))
                {
                    try
                    {
                        configHandler.ReloadFromDisk();
                        appConfig = configHandler.GetRequiredService<APPConfig>();
                        appConfig.AllowMultipleInstances = false;
                        configHandler.Save<APPConfig>();
                        ((log4net.Repository.Hierarchy.Hierarchy)log4net.LogManager.GetRepository()).Root.Level = LogConfig.Instance.LogLevel;
                        ThemeConfig.Instance.Apply(this);
                        Thread.CurrentThread.CurrentUICulture = new System.Globalization.CultureInfo(LanguageConfig.Instance.UICulture);
                    }
                    catch (Exception ex)
                    {
                        enableAutoSave = false;
                        log.Error(
                            "The earlier ColorVision instance exited, but its final configuration could not be fully reloaded. " +
                            "Automatic configuration saving remains disabled.",
                            ex);
                        try
                        {
                            appConfig = configHandler.GetRequiredService<APPConfig>();
                            appConfig.AllowMultipleInstances = false;
                        }
                        catch (Exception recoveryException)
                        {
                            log.Error("Unable to restore the single-instance configuration after the replacement handoff.", recoveryException);
                        }
                    }
                }

                log.Info(openAdditionalInstance
                    ? "User chose to open an additional ColorVision instance for this launch only."
                    : $"Multiple-instance mode is disabled. Closed {closedInstanceCount} earlier ColorVision instance(s) from the current installation.");
            }

            configHandler.IsAutoSave = enableAutoSave;

            _singleInstanceRuntimeCoordinator = new SingleInstanceRuntimeCoordinator(
                () => Task.Run(Update.ApplicationUpdateProcessCoordinator.CloseOtherApplicationProcesses),
                TryAcquireSingleInstanceMutex,
                () => ConfigHandler.GetInstance().Save<APPConfig>());
            appConfig.PropertyChanged += AppConfig_PropertyChanged;
            bool shouldLoadPlugins = maintenanceMode != StartupMaintenanceMode.SafeStart;
            bool shouldShowSetupWizard = maintenanceMode == StartupMaintenanceMode.SetupWizard;
            IReadOnlyList<string> skipOncePluginKeys = maintenanceMode == StartupMaintenanceMode.SkipSelectedPlugins
                ? requestedSkipPluginKeys : Array.Empty<string>();

            // Only an interactive instance that will actually start may acknowledge an interrupted update.
            InterruptedUpdate = Update.ApplicationUpdateJournal.Read(AppContext.BaseDirectory);
            if (InterruptedUpdate is { } pending)
                log.Warn($"Interrupted update {pending.Intent.OperationId:N}: {pending.Phase}, host {pending.Intent.FromVersion} -> {pending.Intent.TargetVersion}, plugins={pending.Intent.Plugins.Count}.");
            if (StartupMaintenanceController.ShouldShowRecovery(maintenanceMode, startupWasHealthy, InterruptedUpdate != null))
            {
                var previousMode = Rendering.Mode;
                StartupRecoveryResult recoveryResult = ShowStartupRecoveryWindow(maintenanceMode == StartupMaintenanceMode.Recovery);
                if (Dispatcher.HasShutdownStarted
                    || Dispatcher.HasShutdownFinished
                    || recoveryResult.Action == StartupRecoveryAction.Exit)
                {
                    if (StartupMaintenanceController.ShouldCompleteCancelledRecovery(maintenanceMode, startupWasHealthy, InterruptedUpdate != null))
                        StartupRegistryChecker.CompleteForRecoveryRestart();
                    if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                        Shutdown();
                    return;
                }

                if (Rendering.Mode != previousMode)
                    Rendering.Apply();
                shouldLoadPlugins = recoveryResult.Action != StartupRecoveryAction.SkipAllOnce;
                shouldShowSetupWizard |= recoveryResult.Action == StartupRecoveryAction.RunSetupWizard;
                skipOncePluginKeys = recoveryResult.SelectedPluginKeys;
            }

            long instanceMs = startupPhaseStopwatch.ElapsedMilliseconds;
            var startWindow = new StartWindow();
            startWindow.ShowSetupWizardAfterPreparation = shouldShowSetupWizard || !WizardWindowConfig.Instance.WizardCompletionKey;
            _startupWizardWasShown = startWindow.ShowSetupWizardAfterPreparation;
            long windowMs = startupPhaseStopwatch.ElapsedMilliseconds;
            var cancellationToken = startWindow.StartupCancellationToken;
            Task preload = startupWasHealthy && InterruptedUpdate == null && maintenanceMode == null && !_startupWizardWasShown
                ? AssemblyHandler.Instance.PreloadBuiltInTypesAsync(_moduleCatalog, cancellationToken)
                : Task.CompletedTask;
            startWindow.PrepareStartupAsync = async () =>
            {
                long presentationMs = startupPhaseStopwatch.ElapsedMilliseconds;
                await preload;
                cancellationToken.ThrowIfCancellationRequested();
                long preparationMs = startupPhaseStopwatch.ElapsedMilliseconds;
                if (preparationMs >= 1000 || traceStartup)
                    log.Info($"Startup before host setup took {preparationMs} ms. InstanceAndRecovery={instanceMs}ms, " +
                        $"WindowConstruction={windowMs - instanceMs}ms, Presentation={presentationMs - windowMs}ms, PreloadWait={preparationMs - presentationMs}ms.");
                await PrepareStartupModulesAsync(shouldLoadPlugins, skipOncePluginKeys, startWindow.ShowPreparationStageAsync, cancellationToken);
            };
            startWindow.Show();
        }

        private async Task OpenStartupImageAsync(string path, ConfigHandler configHandler)
        {
            try
            {
                // This route never runs the main window's initializers.
                configHandler.IsAutoSave = true;
                StartupRegistryChecker.CompleteForRecoveryRestart();
                if (!File.Exists(path)) throw new FileNotFoundException($"文件不存在：{path}");
                CvRawFileCacheConfig.Current.Apply();
                // The two CPU-only catalogs can run alongside the file read and creation of the first window.
                var types = AssemblyHandler.Instance.PreloadBuiltInTypesAsync(_moduleCatalog!, CancellationToken.None);
                var algorithms = ImageAlgorithmPlatform.PrepareAsync();
                bool imagePresented = false;
                bool renderingRestored = false;
                await CVRawStandaloneFileProcessor.OpenAtStartupAsync(path, PrepareEditorAsync, () =>
                {
                    imagePresented = true;
                    ProgramTimer.StopAndReport();
                });
                // Also restore the preference if the first decode failed and the window can open another file.
                RestoreRendering();

                async Task PrepareEditorAsync()
                {
                    ThemeConfig.Instance.Apply(this);
                    // Process zoom, pan or close input queued during theme loading before constructing the editor.
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    await Task.WhenAll(types, algorithms);
                    // With a visible preview, graphics startup can overlap editor construction.
                    if (imagePresented) RestoreRendering();
                }

                void RestoreRendering()
                {
                    if (renderingRestored || MainWindow?.IsVisible != true || Dispatcher.HasShutdownStarted) return;
                    Rendering.Apply();
                    renderingRestored = true;
                }
            }
            catch (Exception error)
            {
                log.Error("Standalone image viewer failed to start.", error);
                MessageBox.Show(error.Message);
                Environment.Exit(-1);
            }
        }

        private async Task PrepareStartupModulesAsync(bool shouldLoadPlugins, IReadOnlyList<string> skipOncePluginKeys,
            Func<string, Task> showStage, CancellationToken cancellationToken)
        {
            ModuleCatalog moduleCatalog = _moduleCatalog ?? throw new InvalidOperationException("Built-in modules have not been registered.");
            Stopwatch startupPhaseStopwatch = Stopwatch.StartNew();
            await showStage(global::ColorVision.Startup.StartupText.ConnectingServices);

            Stopwatch? startupHostTrace = Environment.GetEnvironmentVariable("COLORVISION_STARTUP_TRACE") == "1"
                ? Stopwatch.StartNew()
                : null;
            Rbac.RbacManager.InitializeDeviceModeIfSignedOut();
            Rbac.ApplicationUsageTracker.StartSession();
            TraceStartupHostPhase(startupHostTrace, "RBAC usage tracking");
            long usageDone = startupPhaseStopwatch.ElapsedMilliseconds;

            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            cancellationToken.ThrowIfCancellationRequested();
            TraceStartupHostPhase(startupHostTrace, "UI checkpoint");
            long mcpStarted = startupPhaseStopwatch.ElapsedMilliseconds;
            CopilotMcpServer mcpServer = CopilotMcpServer.Instance;
            TraceStartupHostPhase(startupHostTrace, "MCP singleton construction");
            mcpServer.ApplyConfig();
            TraceStartupHostPhase(startupHostTrace, "MCP configuration");
            FlowOperationsRuntimeStatusProvider flowOperations = new();
            OperationsApplicationRestartHandoff applicationRestartHandoff = new();
            long mcpDone = startupPhaseStopwatch.ElapsedMilliseconds;
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            cancellationToken.ThrowIfCancellationRequested();
            TraceStartupHostPhase(startupHostTrace, "UI checkpoint");
            long lanStarted = startupPhaseStopwatch.ElapsedMilliseconds;
            LanRemoteControlService lanRemoteControl = LanRemoteControlService.Instance;
            TraceStartupHostPhase(startupHostTrace, "LAN singleton construction");
            long lanCreated = startupPhaseStopwatch.ElapsedMilliseconds;
            OperationsWorkStore operationsWorkStore = lanRemoteControl.OperationsHost.WorkStore;
            applicationRestartHandoff.CompletePending(
                operationsWorkStore, OperationsApplicationRestartController.RestartJobId);
            TraceStartupHostPhase(startupHostTrace, "LAN pending restart handoff");
            lanRemoteControl.ConfigureOperationsServiceHealthProvider(new WindowsOperationsServiceHealthProvider());
            lanRemoteControl.ConfigureOperationsFlowRuntimeStatusProvider(flowOperations);
            lanRemoteControl.ConfigureOperationsDeviceHealthProvider(new EngineOperationsDeviceHealthProvider());
            EngineOperationsMessageChannelHealthProvider messageChannelOperations = new();
            lanRemoteControl.ConfigureOperationsMessageChannelHealthProvider(messageChannelOperations);
            lanRemoteControl.ConfigureOperationsMessageChannelRecoveryController(messageChannelOperations);
            lanRemoteControl.ConfigureOperationsFailureEvidenceProvider(new WindowsOperationsFailureEvidenceService());
            lanRemoteControl.ConfigureOperationsMqttRestartController(new ServiceHostOperationsMqttRestartController());
            lanRemoteControl.ConfigureOperationsApplicationRestartController(
                new OperationsApplicationRestartController(
                    this,
                    flowOperations,
                    operationsWorkStore,
                    applicationRestartHandoff,
                    () => _isSingleInstanceReplacement = true));
            TraceStartupHostPhase(startupHostTrace, "LAN provider configuration");
            long providersDone = startupPhaseStopwatch.ElapsedMilliseconds;
            lanRemoteControl.ApplyConfig();
            TraceStartupHostPhase(startupHostTrace, "LAN listener configuration");
            long hostMs = startupPhaseStopwatch.ElapsedMilliseconds;
            string breakdown = hostMs < 1000 ? string.Empty :
                $" StageAndUsage={usageDone}ms, UiWait={mcpStarted - usageDone + lanStarted - mcpDone}ms, " +
                $"McpAndSetup={mcpDone - mcpStarted}ms, LanCreate={lanCreated - lanStarted}ms, " +
                $"HandoffAndProviders={providersDone - lanCreated}ms, LanApply={hostMs - providersDone}ms.";
            log.Info($"Startup RBAC, MCP and LAN host setup took {hostMs} ms.{breakdown}");

            log.Info($"ColorVision startup context. Version={Assembly.GetExecutingAssembly().GetName().Version}; " +
                $"Architecture={(Environment.Is64BitProcess ? "x64" : "x86")}; Runtime=.NET {Environment.Version}; " +
                $"Build={File.GetLastWriteTime(System.Windows.Forms.Application.ExecutablePath):yyyy-MM-dd}.");

            if (shouldLoadPlugins)
            {
                startupPhaseStopwatch.Restart();
                StartupRegistryChecker.MarkStage("LoadingPlugins");
                await showStage(global::ColorVision.Startup.StartupText.LoadingExtensions);
                PluginLoadReport pluginReport = await PluginLoader.LoadPluginsAsync(
                    moduleCatalog,
                    skipOncePluginKeys,
                    pluginKey => StartupRegistryChecker.MarkStage("LoadingPlugin", pluginKey), cancellationToken);
                StartupPluginReport = pluginReport;
                StartupRegistryChecker.MarkStage("PluginsLoaded");
                log.Info($"Startup plugin loading took {startupPhaseStopwatch.ElapsedMilliseconds} ms.");
                if (pluginReport.UserMessages.Count > 0)
                    MessageBox.Show(string.Join(Environment.NewLine + Environment.NewLine, pluginReport.UserMessages), "ColorVision");
            }
            else
            {
                StartupRegistryChecker.MarkStage("PluginsSkipped");
            }

            CanCreateAutomaticSnapshotAfterHealthyStartup = InterruptedUpdate == null && shouldLoadPlugins
                && skipOncePluginKeys.Count == 0
                && !StartupPluginReport.HasFailures;

            moduleCatalog.Seal();

            System.Windows.Forms.Application.EnableVisualStyles();
            System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
        }

        private static void TraceStartupHostPhase(Stopwatch? stopwatch, string phase)
        {
            if (stopwatch == null)
                return;

            stopwatch.Stop();
            log.Info($"Startup trace host {phase} took {stopwatch.Elapsed.TotalMilliseconds:0.###} ms.");
            stopwatch.Restart();
        }

        private StartupRecoveryResult ShowStartupRecoveryWindow(bool manualRequest)
        {
            System.Windows.ShutdownMode previousShutdownMode = ShutdownMode;
            Window? previousMainWindow = MainWindow;
            ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;

            try
            {
                using StartupRecoveryWindow recoveryWindow = new(StartupRegistryChecker.PreviousFailure, manualRequest, interruptedUpdate: InterruptedUpdate);
                recoveryWindow.ShowDialog();
                return recoveryWindow.Result;
            }
            finally
            {
                if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                {
                    MainWindow = previousMainWindow;
                    ShutdownMode = previousShutdownMode;
                }
            }
        }

        private async void AppConfig_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(APPConfig.AllowMultipleInstances)
                || sender is not APPConfig appConfig
                || appConfig.AllowMultipleInstances
                || _isSingleInstanceReplacement
                || _singleInstanceRuntimeCoordinator == null)
            {
                return;
            }

            try
            {
                int? closedInstanceCount = await _singleInstanceRuntimeCoordinator.EnforceSingleInstanceAsync();
                if (closedInstanceCount.HasValue)
                {
                    log.Info(
                        $"Multiple-instance mode disabled. Closed {closedInstanceCount.Value} other " +
                        "ColorVision instance(s) from the current installation.");
                }
            }
            catch (Exception ex)
            {
                log.Error("Unable to disable multiple-instance mode. Restoring the previous setting.", ex);
                if (!appConfig.AllowMultipleInstances)
                {
                    appConfig.AllowMultipleInstances = true;
                    ConfigHandler.GetInstance().Save<APPConfig>();
                }
            }
        }

        private SingleInstanceStartupResult ReplaceEarlierInstancesForStartup(out int closedInstanceCount)
        {
            if (TryAcquireSingleInstanceMutex())
            {
                closedInstanceCount = 0;
                return SingleInstanceStartupResult.ClosedEarlierInstances;
            }

            Update.ApplicationUpdateProcessCoordinator.StartupReplacement? replacement = null;
            int targetCount = 0;
            try
            {
                try { replacement = Update.ApplicationUpdateProcessCoordinator.PrepareStartupReplacement(); }
                catch (Exception ex) { log.Warn("Unable to inspect earlier instances; opening startup recovery.", ex); }

                if ((replacement?.ProcessIds.Count ?? 0) == 0 && TryAcquireSingleInstanceMutex())
                    return SingleInstanceStartupResult.ClosedEarlierInstances;

                ShutdownMode previousShutdownMode = ShutdownMode;
                Window previousMainWindow = MainWindow;
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                try
                {
                    var window = new SingleInstanceStartupWindow(async (progress, cancellationToken) =>
                    {
                        if (replacement == null)
                        {
                            targetCount = await ColorVision.UI.ServiceHost.ColorVisionServiceHostClient.Default
                                .TerminateEarlierApplicationProcessesAsync(progress, cancellationToken);
                        }
                        else
                        {
                            targetCount = replacement.ProcessIds.Count;
                            await Task.Run(() => replacement.ForceCloseAsync(progress, cancellationToken), cancellationToken);
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        // Mutex ownership must stay on the startup UI thread.
                        if (!TryAcquireSingleInstanceMutex())
                            throw new InvalidOperationException(LocalizedText.Get("StartupInstanceLockBusy"));
                    }, replacement == null ? string.Empty : string.Join("、", replacement.ProcessIds));
                    window.ShowDialog();
                    return window.Result;
                }
                finally
                {
                    MainWindow = previousMainWindow;
                    ShutdownMode = previousShutdownMode;
                }
            }
            finally
            {
                closedInstanceCount = targetCount;
                replacement?.Dispose();
            }
        }

        private bool TryCloseSingleInstanceReplacement()
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                return true;

            try
            {
                return Dispatcher.Invoke(() =>
                {
                    if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                        return true;
                    if (_isSingleInstanceReplacement)
                        return true;

                    System.Windows.ShutdownMode previousShutdownMode = ShutdownMode;
                    ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
                    try
                    {
                        _isSingleInstanceReplacement = true;
                        Window? primaryWindow = Windows.Cast<Window>()
                            .FirstOrDefault(window => ReferenceEquals(window, MainWindow))
                            ?? Windows.Cast<Window>().FirstOrDefault(window => window.IsVisible)
                            ?? Windows.Cast<Window>().FirstOrDefault();
                        if (primaryWindow != null)
                        {
                            bool windowClosed = false;
                            void OnWindowClosed(object? sender, EventArgs e) => windowClosed = true;
                            primaryWindow.Closed += OnWindowClosed;
                            try
                            {
                                primaryWindow.Close();
                            }
                            catch (Exception ex) when (windowClosed)
                            {
                                log.Warn("The earlier ColorVision window closed with a replacement cleanup error.", ex);
                            }
                            finally
                            {
                                primaryWindow.Closed -= OnWindowClosed;
                            }

                            if (!windowClosed)
                            {
                                _isSingleInstanceReplacement = false;
                                ShutdownMode = previousShutdownMode;
                                log.Info("The earlier ColorVision instance declined the replacement shutdown request.");
                                return false;
                            }
                        }

                        try
                        {
                            APPConfig appConfig = ConfigHandler.GetInstance().GetRequiredService<APPConfig>();
                            appConfig.AllowMultipleInstances = false;
                            ConfigHandler.GetInstance().Save<APPConfig>();
                        }
                        catch (Exception ex)
                        {
                            log.Error("The earlier ColorVision instance accepted replacement, but its configuration could not be saved.", ex);
                        }

                        return true;
                    }
                    catch
                    {
                        _isSingleInstanceReplacement = false;
                        ShutdownMode = previousShutdownMode;
                        throw;
                    }
                });
            }
            catch (Exception) when (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return true;
            }
            catch (InvalidOperationException ex)
            {
                _isSingleInstanceReplacement = false;
                log.Warn("Unable to close the earlier ColorVision instance for replacement.", ex);
                return false;
            }
        }

        private void FinalizeSingleInstanceReplacementShutdown()
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                return;

            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!Dispatcher.HasShutdownStarted)
                    Shutdown();
            });
        }

        private bool TryAcquireSingleInstanceMutex()
        {
            if (_ownsSingleInstanceMutex)
                return true;

            try
            {
                _ownsSingleInstanceMutex = mutex?.WaitOne(0) == true;
            }
            catch (AbandonedMutexException)
            {
                _ownsSingleInstanceMutex = true;
            }

            return _ownsSingleInstanceMutex;
        }

        /// <summary>
        /// Application DelayClose
        /// </summary>
        private void Application_Exit(object sender, ExitEventArgs e)
        {
            Stopwatch exitStopwatch = Stopwatch.StartNew();
            ApplicationExitHandoffState? handoffState = null;
            Action<string, Exception> reportCleanupFailure =
                (step, exception) => log.Error($"Application exit cleanup step '{step}' failed.", exception);
            ApplicationExitCleanup.Run(
                [
                    new("calibration cache snapshot", LocalCalibrationWarmupConfig.SaveAtApplicationExit),
                    new("local application failure watchdog", OperationsApplicationFailureWatchdog.SignalCleanExit),
                    new("Windows application restart registration", () =>
                    {
                        if (!WindowsApplicationRestartRegistration.TryUnregisterForCleanExit())
                            log.Warn("Preserved Windows application restart registration because a fatal failure was observed or unregistering failed.");
                    }),
                    new("application exit cleanup start log", () => log.Info("Application exit cleanup started.")),
                    new("application usage session", Rbac.ApplicationUsageTracker.StopSession),
                    new("application exit log", () => log.Info(ColorVision.Properties.Resources.ApplicationExit)),
                    new("update, socket, and prefetched update handoff", () =>
                    {
                        handoffState = ApplicationExitCleanup.RunSocketBeforePrefetchedUpdate(
                            _isSessionEnding,
                            () => new ApplicationExitHandoffState(
                                Update.ApplicationUpdateOperation.IsCommitted || Update.ApplicationUpdateOperation.IsPreparing
                                    || Update.ExitUpdateHandoff.IsUpdateActive(AppDomain.CurrentDomain.BaseDirectory),
                                _isSingleInstanceReplacement
                                    || Update.ApplicationUpdateProcessCoordinator.IsSingleInstanceReplacementRequested(Environment.ProcessId)),
                            () =>
                            {
                                bool completed = SocketProtocol.SocketManager.ShutdownExisting(SocketShutdownTimeout);
                                if (!completed)
                                    log.Warn("Socket shutdown did not fully complete within the application exit budget.");
                                return completed;
                            },
                            () =>
                            {
                                if (ShouldApplyPrefetchedUpdateOnExit(_maintenanceExitRequested))
                                    _ = Update.CombinedUpdateCoordinator.TryApplyPrefetchedUpdateOnExit();
                            },
                            reportCleanupFailure);

                        if (handoffState == null)
                        {
                            log.Warn("Skipped exit-time prefetched update because the exit handoff state could not be resolved.");
                        }
                        else if (handoffState.Value.ReplacementIsActive)
                        {
                            log.Info("Skipped exit-time prefetched update because a newer ColorVision instance is taking over.");
                        }
                        else if (handoffState.Value.UpdateIsActive)
                        {
                            log.Info("Skipped exit-time prefetched update because an external update is already active.");
                        }
                    }),
                    new("Copilot MCP server", () => CopilotMcpServer.Instance.Stop()),
                    new("LAN remote control", () => LanRemoteControlService.Instance.Stop()),
                    new("startup recovery registry", () =>
                    {
                        if (handoffState == null)
                        {
                            log.Warn("Preserved startup recovery state because the exit handoff state could not be resolved.");
                            return;
                        }

                        // 外部更新或恢复已经完成交接时，不应在重启后再次进入恢复窗口。
                        // 其他启动阶段退出则保留现场，供下次启动继续恢复。
                        if (_isSessionEnding
                            || handoffState.Value.ReplacementIsActive
                            || handoffState.Value.UpdateIsActive
                            || (_startupWizardWasShown && WizardWindowConfig.Instance.WizardCompletionKey))
                            StartupRegistryChecker.CompleteForRecoveryRestart();
                        else
                            StartupRegistryChecker.OnApplicationExit();
                    }),
                    new("native log bridge", NativeLogBridge.Shutdown),
                    new("application exit cleanup completion log", () =>
                        log.Info($"Application exit cleanup completed in {exitStopwatch.ElapsedMilliseconds} ms."))
                ],
                reportCleanupFailure);
            //Environment.Exit(0);
        }
    }
}
