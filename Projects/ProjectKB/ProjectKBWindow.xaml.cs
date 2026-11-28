using LocalizedText = global::ProjectKB.DisplayText;
#pragma warning disable CA1805,CS4014,CS8601,CS8602,CS8604
using ColorVision.Common.MVVM;
using ColorVision.Common.Utilities;
using ColorVision.Database;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Engine.FlowProcessing.PreProcess;
using ColorVision.Engine;
using ColorVision.Engine.MQTT;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.RC;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.Templates.Jsons.KB;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor;
using ColorVision.Themes;
using ColorVision.UI;
using ColorVision.UI.Controls;
using ColorVision.UI.LogImp;
using FlowEngineLib;
using FlowEngineLib.Base;
using log4net;
using Newtonsoft.Json;
using ProjectKB.Auth;
using ProjectKB.Modbus;
using SqlSugar;
using ST.Library.UI.NodeEditor;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ProjectKB
{
    public class ProjectKBWindowConfig : WindowConfig
    {
        public static ProjectKBWindowConfig Instance => ConfigService.Instance.GetRequiredService<ProjectKBWindowConfig>();
    }

    /// <summary>
    /// Interaction logic for _windowInstance.xaml
    /// </summary>
    public partial class ProjectKBWindow : Window, IDisposable
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ProjectKBWindow));
        private static readonly object MesCallGate = new();
        private static readonly TimeSpan RestartServicesTimeout = TimeSpan.FromMinutes(7);
        private static readonly TimeSpan RefreshAfterRestartTimeout = TimeSpan.FromSeconds(20);
        private const double DefaultRestartServicesExpectedDurationMs = 15000;
        private const int CenterDistanceLcNeighborhoodVersion = 2;
        private const double LegacyLcNeighborhoodPaddingPixels = 300;
        private static readonly Regex OutputDetailHeaderRegex = new(@"^\s*按键\s+\(PT\)\s+亮度\s+\(Lv\)\s+局部对比度\s+\(LC\)\s*$", RegexOptions.CultureInvariant);
        private static readonly Regex OutputDetailRowRegex = new(@"^\s*(?<key>\[[^\r\n]+\])\s+(?<lv>\S+)\s+(?<lc>\S+%)\s*(?<result>Fail)?\s*$", RegexOptions.CultureInvariant);
        private readonly KBFlowGraphRefresh _flowGraphRefresh = new();
        private readonly FlowNodeExecutionRecorder _flowNodeExecutionRecorder = new();
        private readonly KBMesWipState _mesWip = new();
        private readonly CancellationTokenSource _lifetimeCancellation = new();
        private readonly Dictionary<KBItem, DVRectangle> _keyVisuals = new();
        private readonly ResultImagePlaceholderCache _resultImagePlaceholderCache = new();
        private bool _isDisposed;
        private bool _isFlowStartPending;
        private bool _isFlowLifecycleActive;
        private bool _modbusStatusSubscribed;
        private int _resultImageRequestId;
        private KBItemMaster? _displayedKeyResult;
        private DVCircle? _lcNeighborhoodCircle;
        public static ViewResultManager ViewResultManager => ViewResultManager.GetInstance();
        public static ObservableCollection<KBItemMaster> ViewResluts => ViewResultManager.ViewResluts;
        public static ProjectKBWindowConfig Config => ProjectKBWindowConfig.Instance;

        public static Summary Summary => SummaryManager.GetInstance().Summary;

        public ProjectKBWindow()
        {
            InitializeComponent();
            outputText.CommandBindings.Add(new CommandBinding(
                ApplicationCommands.Copy,
                OutputText_Copy,
                (s, e) =>
                {
                    e.CanExecute = !outputText.Selection.IsEmpty;
                    e.Handled = true;
                }));
            this.ApplyCaption(false);
            Config.SetWindow(this);
            this.Title += "-" + Assembly.GetAssembly(typeof(ProjectKBWindow))?.GetName().Version?.ToString() ?? "";
        }
        public LogOutput? logOutput { get; set; }

        public static KBAuthManager AuthManager => KBAuthManager.GetInstance();

        private void Window_Initialized(object sender, EventArgs e)
        {
            // 先挂载集合，再恢复共享的选中索引，避免空列表把校正后的索引写回单例。
            listView1.ItemsSource = ViewResluts;
            this.DataContext = ProjectKBConfig.Instance;
            listView1.CommandBindings.Add(new CommandBinding(
                ApplicationCommands.Delete,
                (s, e) =>
                {
                    if (AuthManager.RequireAdmin(this))
                        ViewResultManager.Delete(listView1.SelectedIndex);
                },
                (s, e) => e.CanExecute = listView1.SelectedIndex > -1));
            listView1.CommandBindings.Add(new CommandBinding(ApplicationCommands.SelectAll, (s, e) => listView1.SelectAll(), (s, e) => e.CanExecute = true));
            listView1.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, ListViewUtils.Copy, (s, e) => e.CanExecute = true));
            BuildListViewContextMenu();
            ImageView.EditorContext.DrawEditorContext.DrawCanvas.PreviewMouseLeftButtonDown += ImageCanvas_PreviewMouseLeftButtonDown;
            InitFlow();
            EnsureTimedButtonOperations();
            logOutput = new LogOutput("%date{HH:mm:ss} [%thread] %-5level %message%newline", ProjectKBLogConfig.Instance);
            LogGrid.Children.Add(logOutput);
            if (ProjectKBConfig.Instance.AutoModbusConnect)
            {
                _ = InitializeModbusAsync();
            }

            // 初始化权限系统
            InitAuth();
            string[] configurationErrors = new[] { RecipeManager.LoadError, SummaryManager.GetInstance().LoadError, AuthManager.LoadError }
                .OfType<string>().ToArray();
            if (configurationErrors.Length != 0)
                ExecutionStatus.Status = FlowExecutionStatusInfo.Notice(string.Join(Environment.NewLine, configurationErrors), isError: true);

            this.Closed += (s, e) =>
            {
                SummaryManager.GetInstance().Save();
                AuthManager.IsAdminChanged -= AuthManager_IsAdminChanged;
                AuthManager.AutoLoggedOut -= AuthManager_AutoLoggedOut;
                AuthManager.Dispose();
                this.Dispose();
            };

        }

        private async Task InitializeModbusAsync()
        {
            bool connected = await ModbusControl.GetInstance().Connect();
            if (_isDisposed)
                return;

            if (connected)
            {
                log.Debug("初始化寄存器设置为0");
                ModbusControl.GetInstance().SetRegisterValue(0);
            }

            if (!_isDisposed)
                SubscribeModbusStatus();
        }

        private void SubscribeModbusStatus()
        {
            if (_isDisposed || _modbusStatusSubscribed)
                return;

            ModbusControl.GetInstance().StatusChanged += ProjectKBWindow_StatusChanged;
            _modbusStatusSubscribed = true;
        }

        private void UnsubscribeModbusStatus()
        {
            if (!_modbusStatusSubscribed)
                return;

            ModbusControl.GetInstance().StatusChanged -= ProjectKBWindow_StatusChanged;
            _modbusStatusSubscribed = false;
        }

        #region Auth

        private void InitAuth()
        {
            AuthManager.IsAdminChanged += AuthManager_IsAdminChanged;
            AuthManager.AutoLoggedOut += AuthManager_AutoLoggedOut;
            ApplyAuthState();
        }

        private void AuthManager_IsAdminChanged(object? sender, EventArgs e)
        {
            ApplyAuthState();
        }

        private void AuthManager_AutoLoggedOut(object? sender, EventArgs e)
        {
            CloseOwnedAdminWindows();
            ExecutionStatus.Status = FlowExecutionStatusInfo.Notice("空闲超时，已自动退出管理员模式");
            MessageBox.Show(this, LocalizedText.Format($"空闲超时（{AuthManager.IdleTimeoutMinutes}分钟），已自动退出管理员模式。\n如需编辑配置请重新登录。"), LocalizedText.Get("提示"), MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void CloseOwnedAdminWindows()
        {
            foreach (Window ownedWindow in OwnedWindows.Cast<Window>().ToList())
            {
                if (ownedWindow is KBLoginWindow)
                    continue;

                ownedWindow.Close();
            }
        }

        private void ApplyAuthState()
        {
            if (!AuthManager.IsPermissionControlEnabled)
            {
                AuthModeText.Text = LocalizedText.Get("🟡 全部权限");
                AuthModeText.Foreground = Brushes.DarkGoldenrod;
                AuthButton.Content = LocalizedText.Get("权限未启用");
                TestStatusBarItem.IsEnabled = true;
                DatabaseCleanupButton.IsEnabled = true;
                ChangePasswordButton.IsEnabled = true;
                return;
            }

            bool isAdmin = AuthManager.IsAdmin;

            if (AuthManager.LoadError != null)
            {
                AuthModeText.Text = LocalizedText.Get("权限配置不可用");
                AuthModeText.Foreground = Brushes.OrangeRed;
                AuthButton.Content = LocalizedText.Get("权限配置");
            }
            else
            {
                AuthModeText.Text = isAdmin ? LocalizedText.Get("🔧 管理员") : LocalizedText.Get("🟢 产线");
                AuthModeText.Foreground = isAdmin ? Brushes.Orange : Brushes.Green;
                AuthButton.Content = isAdmin ? LocalizedText.Get("🔓 登出") : LocalizedText.Get("🔐 登录");
            }

            TestStatusBarItem.IsEnabled = true;
            DatabaseCleanupButton.IsEnabled = true;
            ChangePasswordButton.IsEnabled = true;
        }

        private void AuthButton_Click(object sender, RoutedEventArgs e)
        {
            if (!AuthManager.IsPermissionControlEnabled)
            {
                MessageBox.Show(this, LocalizedText.Get("ProjectKB权限控制未启用。可在“设置”中开启“启用权限控制”。"), LocalizedText.Get("提示"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (AuthManager.IsAdmin)
            {
                CloseOwnedAdminWindows();
                AuthManager.Logout();
            }
            else
            {
                AuthManager.RequireAdmin(this);
            }
        }

        private void ChangePasswordButton_Click(object sender, RoutedEventArgs e)
        {
            if (!AuthManager.RequireAdmin(this)) return;

            var changePasswordWindow = new KBChangePasswordWindow
            {
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            changePasswordWindow.ShowDialog();
        }

        #endregion

        private void ProjectKBWindow_StatusChanged(object? sender, EventArgs e)
        {
            if (sender is ModbusControl controller && controller.CurrentValue == 1)
            {
                ModbusStation station = controller.CaptureStation();
                Application.Current.Dispatcher.BeginInvoke(async () =>
                {
                    if (ProjectKBConfig.Instance.IgnoreAutoRunWhenSnEmpty && string.IsNullOrWhiteSpace(SNtextBox.Text))
                    {
                        const string message = "PLC自动触发已忽略：SN为空，未执行流程。";
                        log.Warn(message);
                        ExecutionStatus.Status = FlowExecutionStatusInfo.Notice(message);
                        _ = station.WriteAsync(0);
                        return;
                    }

                    log.Info("触发拍照，执行流程");
                    await RunTemplateAsync(station);
                });
            }
        }

        private void OpenDatabaseCleanup_Click(object sender, RoutedEventArgs e)
        {
            if (!AuthManager.RequireAdmin(this)) return;

            DatabaseCleanupWindow.OpenWindow();
        }

        public static RecipeManager RecipeManager => RecipeManager.GetInstance();

        public static KBRecipeConfig RecipeConfig => RecipeManager.RecipeConfig;

        private TimedButtonOperationRegistry EnsureTimedButtonOperations()
        {
            TimedButtonOperationRegistry operations = this.GetTimedButtonOperations(actionKey => $"projectkb:{actionKey}");
            operations.Register(RestartServicesButton, "restart-cv-windows-services", options =>
            {
                options.ContentFactory = stats => TimedButtonOperationTextFormatter.BuildCompactContent(BuildRestartServicesButtonText(), stats);
                options.ToolTipFactory = stats => TimedButtonOperationTextFormatter.BuildTooltip(BuildRestartServicesButtonText(), stats);
                options.RunningText = "重启服务";
            });
            return operations;
        }

        private static string BuildRestartServicesButtonText()
        {
            string version = ServiceConfig.Instance.RegistrationCenterServiceInfo.FileVersion;
            return string.IsNullOrWhiteSpace(version) ? "重启服务" : $"重启{version}";
        }

        private double GetExpectedRestartDurationMs()
        {
            TimedButtonOperationStats? stats = EnsureTimedButtonOperations().Get(RestartServicesButton)?.CurrentStats;
            if (stats?.SuccessCount > 0 && stats.AverageElapsedMs > 0) return stats.AverageElapsedMs;
            if (stats?.WarmupCount > 0 && stats.WarmupElapsedMs > 0) return stats.WarmupElapsedMs;
            return DefaultRestartServicesExpectedDurationMs;
        }

        private async void RestartServicesButton_Click(object sender, RoutedEventArgs e)
        {
            if (!AuthManager.RequireAdmin(this)) return;

            TimedButtonOperationRegistry operations = EnsureTimedButtonOperations();
            if (operations.Get(RestartServicesButton)?.IsRunning == true) return;

            TimedButtonOperationScope? operationScope = operations.Begin(RestartServicesButton, GetExpectedRestartDurationMs(), "重启服务");
            bool success = false;
            try
            {
                ExecutionStatus.Status = FlowExecutionStatusInfo.Notice("正在重启ColorVision服务...");
                await DisplayFlow.RestartColorVisionServicesAsync().WaitAsync(RestartServicesTimeout);
                success = true;

                try
                {
                    await Refresh().WaitAsync(RefreshAfterRestartTimeout);
                    if (!_isDisposed)
                        ExecutionStatus.Status = FlowExecutionStatusInfo.Notice("服务重启完成，当前流程已刷新");
                }
                catch (TimeoutException ex)
                {
                    log.Warn("服务重启完成，但刷新当前流程超时", ex);
                    ExecutionStatus.Status = FlowExecutionStatusInfo.Notice("服务重启完成，刷新当前流程超时，可手动切换流程刷新", isError: true);
                }
            }
            catch (TimeoutException ex)
            {
                log.Error("重启ColorVision服务超时", ex);
                ExecutionStatus.Status = FlowExecutionStatusInfo.Notice("重启服务超时，已恢复按钮，可稍后重试", isError: true);
                MessageBox.Show(this, LocalizedText.Format($"重启服务超过 {RestartServicesTimeout.TotalMinutes:F0} 分钟未完成，请检查服务状态后重试。"), LocalizedText.Get("重启服务超时"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                log.Error("重启ColorVision服务失败", ex);
                ExecutionStatus.Status = FlowExecutionStatusInfo.Notice($"服务重启失败：{ex.Message}", isError: true);
                MessageBox.Show(this, ex.Message, LocalizedText.Get("重启服务失败"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                operationScope?.Complete(success);
                this.TryGetTimedButtonOperations()?.RefreshIdleState(RestartServicesButton);
            }
        }

        #region FlowRun
        public STNodeEditor STNodeEditorMain { get; set; }
        private FlowEngineControl flowEngine;
        private Timer timer;
        Stopwatch stopwatch = new Stopwatch();
        private int _pendingUiUpdate;

        public void InitFlow()
        {
            flowEngine = new FlowEngineControl(false);
            STNodeEditorMain = new STNodeEditor();
            STNodeEditorMain.LoadAssembly("FlowEngineLib.dll");
            flowEngine.AttachNodeEditor(STNodeEditorMain);
            ProjectKBConfig.Instance.SNChanged += Instance_SNChanged;

            FlowTemplate.SelectionChanged += (s, e) =>
            {
                if (FlowTemplate.SelectedItem is TemplateModel<FlowParam> template)
                {
                    RecipeManager.SetCurrentTemplate(template.Key);
                    RecipeManager.Save();

                }
                _ = Refresh();
            };
            timer = new Timer(TimeRun, null, 0, 500);
            timer.Change(Timeout.Infinite, 500); // 停止定时器

            this.Closed += (s, e) =>
            {
                timer.Change(Timeout.Infinite, 500); // 停止定时器
                timer?.Dispose();
            };
        }


        public Task Refresh()
        {
            if (!Dispatcher.CheckAccess())
                return Dispatcher.InvokeAsync(Refresh).Task.Unwrap();

            return _isDisposed ? Task.CompletedTask : _flowGraphRefresh.RequestAsync(IsFlowBusy, LoadSelectedFlowGraph);
        }

        private bool IsFlowBusy => _isFlowStartPending || _isFlowLifecycleActive || flowControl?.IsFlowRun == true;

        private void ApplyPendingFlowRefresh()
        {
            if (!_isDisposed)
                _flowGraphRefresh.ApplyPending(IsFlowBusy, LoadSelectedFlowGraph);
        }

        private void LoadSelectedFlowGraph()
        {
            if (FlowTemplate.SelectedItem is TemplateModel<FlowParam> template)
                LoadFlowGraph(template.Value.DataBase64);
        }

        private void LoadFlowGraph(string graphData)
        {
            try
            {
                if (!EnsureFlowEngineAvailable()) return;

                LoadFlowGraphCore(graphData);
            }
            catch (ObjectDisposedException ex)
            {
                log.Warn("刷新流程时流程编辑器已释放，正在重建流程编辑器", ex);
                if (!RebuildFlowEngine()) return;

                try
                {
                    LoadFlowGraphCore(graphData);
                }
                catch (Exception retryEx)
                {
                    log.Error("重建流程编辑器后刷新流程失败", retryEx);
                    ClearFlowSafely();
                }
            }
            catch (Exception ex)
            {
                log.Error("刷新流程失败", ex);
                ClearFlowSafely();
            }
        }

        private void LoadFlowGraphCore(string graphData)
        {
            if (!EnsureFlowEngineAvailable()) return;

            MqttRCService.GetInstance().QueryServices();
            foreach (CVCommonNode node in STNodeEditorMain.Nodes.OfType<CVCommonNode>())
                node.nodeRunEvent -= UpdateMsg;
            _flowNodeExecutionRecorder.DetachNodes();

            flowEngine.LoadFromBase64(graphData, MqttRCService.GetInstance().ServiceTokens);

            if (!EnsureFlowEngineAvailable()) return;
            CVCommonNode[] flowNodes = STNodeEditorMain.Nodes.OfType<CVCommonNode>().ToArray();
            foreach (CVCommonNode item in flowNodes)
            {
                item.nodeRunEvent -= UpdateMsg;
                item.nodeRunEvent += UpdateMsg;
            }
            _flowNodeExecutionRecorder.AttachNodes(flowNodes);
        }

        private bool EnsureFlowEngineAvailable()
        {
            if (_isDisposed) return false;
            return IsFlowEngineAvailable() || RebuildFlowEngine();
        }

        private bool IsFlowEngineAvailable()
        {
            return !_isDisposed
                && flowEngine != null
                && STNodeEditorMain != null;
        }

        private bool RebuildFlowEngine()
        {
            if (_isDisposed) return false;
            if (flowControl?.IsFlowRun == true)
            {
                log.Warn("流程正在运行，跳过流程编辑器重建");
                return false;
            }

            if (flowControl != null)
                flowControl.FlowCompleted -= FlowControl_FlowCompleted;
            flowControl = null;
            try
            {
                flowEngine?.Dispose();
            }
            catch (Exception ex)
            {
                log.Warn("释放旧流程控制器失败", ex);
            }
            try
            {
                STNodeEditorMain?.Dispose();
            }
            catch (Exception ex)
            {
                log.Warn("释放旧流程编辑器失败", ex);
            }

            flowEngine = new FlowEngineControl(false);
            STNodeEditorMain = new STNodeEditor();
            STNodeEditorMain.LoadAssembly("FlowEngineLib.dll");
            flowEngine.AttachNodeEditor(STNodeEditorMain);
            return true;
        }

        private void ClearFlowSafely()
        {
            if (!IsFlowEngineAvailable()) return;

            try
            {
                flowEngine.LoadFromBase64(string.Empty);
            }
            catch (ObjectDisposedException ex)
            {
                log.Warn("流程编辑器已释放，跳过清空流程", ex);
            }
            catch (Exception ex)
            {
                log.Warn("清空流程失败", ex);
            }
        }


        private void TimeRun(object? state)
        {
            UpdateMsg(state);
        }
        string Msg1;
        private long LastFlowTime;
        private int _currentFlowTemplateId;
        string FlowName;
        private void UpdateMsg(object? sender)
        {
            if (flowControl == null || !flowControl.IsFlowRun)
                return;

            if (Interlocked.CompareExchange(ref _pendingUiUpdate, 1, 0) != 0)
                return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                Interlocked.Exchange(ref _pendingUiUpdate, 0);
                return;
            }

            dispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (!_isDisposed && flowControl?.IsFlowRun == true && stopwatch.IsRunning)
                        ExecutionStatus.Status = FlowExecutionStatusInfo.Running(FlowName, Msg1, stopwatch.ElapsedMilliseconds, LastFlowTime);
                }
                catch (Exception ex)
                {
                    log.Error("刷新流程日志失败", ex);
                }
                finally
                {
                    Interlocked.Exchange(ref _pendingUiUpdate, 0);
                }
            });
        }

        private void UpdateMsg(object sender, FlowEngineNodeRunEventArgs e)
        {
            if (sender is CVCommonNode algorithmNode)
            {
                if (e != null)
                {
                    Msg1 = algorithmNode.Title;
                    UpdateMsg(sender);
                }
            }
        }
        private async void TestClick(object sender, RoutedEventArgs e)
        {
            await RunTemplate();
        }

        public Task RunTemplate() => RunTemplateAsync(triggerStation: null);

        private async Task RunTemplateAsync(ModbusStation? triggerStation)
        {
            if (_isDisposed)
                return;

            if (!Dispatcher.CheckAccess())
            {
                Task dispatchedTask = await Dispatcher.InvokeAsync(() => RunTemplateAsync(triggerStation));
                await dispatchedTask;
                return;
            }

            if (IsFlowBusy)
            {
                log.Info("当前存在流程执行或正在处理流程结果");
                return;
            }
            if (RejectConfigurationError(RecipeManager.LoadError ?? SummaryManager.GetInstance().LoadError)) return;
            if (FlowTemplate.SelectedItem is not TemplateModel<FlowParam> template)
                return;

            _isFlowStartPending = true;
            try
            {
                ModbusStation station = triggerStation ?? ModbusControl.GetInstance().CaptureStation();
                int templateId = template.Id;
                string flowName = template.Key;
                string graphData = template.Value.DataBase64;
                _currentFlowTemplateId = templateId;
                FlowName = flowName;
                KBRecipeSnapshot recipeSnapshot = KBRecipeSnapshot.Capture(flowName, RecipeManager.SetCurrentTemplate(flowName));
                PrepareExecutionStatus();
                string serialNumber = SNtextBox.Text;
                _mesWip.BeginRun(serialNumber, Summary.Stage);
                LastFlowTime = await Task.Run(
                    () => FlowNodeRecordDataBaseHelper.GetLastCompletedFlowElapsed(
                        new FlowIdentity(templateId, flowName, flowName)));
                if (_isDisposed)
                    return;

                CurrentFlowResult = new KBItemMaster
                {
                    ProductionSessionId = KBProductionDataStore.Instance.EnsureCurrentSession(Summary, flowName, DateTime.Now),
                    Model = flowName,
                    SN = serialNumber,
                    Code = DateTime.Now.ToString("yyyyMMdd'T'HHmmss.fffffff"),
                    FlowStatus = FlowStatus.Ready,
                    RecipeSnapshot = recipeSnapshot,
                    IsResultPayloadLoaded = true,
                };

                LoadFlowGraph(graphData);
                if (_isDisposed)
                    return;

                bool preprocessingSucceeded = await PreProcessingAsync(FlowName, CurrentFlowResult.SN);
                if (_isDisposed)
                    return;
                if (!preprocessingSucceeded)
                {
                    const string failureReason = "PreProcessFailed";
                    ShowExecutionResult("Failed", failureReason);
                    Exception? historyError = SavePreprocessingFailure(CurrentFlowResult, ViewResultManager, failureReason);
                    if (historyError != null && !_isDisposed)
                        ExecutionStatus.Status = ExecutionStatus.Status.WithAdditionalMessage(LocalizedText.Get("本地检测历史写入失败"), historyError.Message);
                    return;
                }

                FlowControl control = flowControl ??= new FlowControl(MQTTControl.GetInstance(), flowEngine);
                control.FlowCompleted -= FlowControl_FlowCompleted;
                control.FlowCompleted += FlowControl_FlowCompleted;
                Interlocked.Exchange(ref _pendingUiUpdate, 0);
                stopwatch.Reset();
                stopwatch.Start();
                _hasExecutionTiming = true;
                KBFlowBatchReceipt receipt = CreateCurrentFlowBatch(station);
                _isFlowLifecycleActive = true;

                CancellationToken lifetime = _lifetimeCancellation.Token;
                bool started = await StartCapturedFlowAsync(receipt, () => receipt.StartAsync(control, lifetime),
                    data => HandleOwnedFlowCompletedAsync(control, data), lifetime);
                if (_isDisposed)
                {
                    control.FlowCompleted -= FlowControl_FlowCompleted;
                    if (started && control.IsFlowRun)
                        control.Stop();
                    return;
                }
                if (!started)
                    return;
                if (ReferenceEquals(_currentFlowBatch, receipt))
                    timer.Change(0, 500); // 启动定时器
            }
            catch (Exception ex)
            {
                if (_isDisposed)
                {
                    log.Debug("窗口已关闭，忽略迟到的流程启动结果", ex);
                    return;
                }
                log.Error("运行流程失败", ex);
                flowControl?.FlowCompleted -= FlowControl_FlowCompleted;
                stopwatch.Stop();
                timer.Change(Timeout.Infinite, 500);
                if (_currentFlowBatch is { } receipt && CurrentFlowResult != null)
                {
                    await FinalizeCurrentFlowRunAsync(new FlowControlData
                    {
                        EventName = "Failed",
                        Status = StatusTypeEnum.Failed,
                        SerialNumber = CurrentFlowResult.Code,
                        Message = ex.Message,
                        Params = ex.Message,
                    }, receipt);
                }
                ShowExecutionResult("Failed", $"流程启动失败：{ex.Message}");
                _isFlowLifecycleActive = false;
            }
            finally
            {
                _isFlowStartPending = false;
                if (!_isFlowLifecycleActive)
                    _mesWip.EndRun();
                ApplyPendingFlowRefresh();
            }
        }

        internal static async Task<bool> StartCapturedFlowAsync(KBFlowBatchReceipt receipt, Func<Task<bool>> start,
            Func<FlowControlData, Task> completeFailure, CancellationToken lifetime)
        {
            string reason;
            try
            {
                if (await start()) return true;
                reason = "FlowStartRejected";
            }
            catch (Exception ex) when (!lifetime.IsCancellationRequested)
            {
                log.Error("运行流程失败", ex);
                reason = ex.Message;
            }

            if (!lifetime.IsCancellationRequested)
            {
                await completeFailure(new FlowControlData
                {
                    EventName = "Failed",
                    Status = StatusTypeEnum.Failed,
                    SerialNumber = receipt.Code,
                    Params = reason,
                });
            }
            return false;
        }

        private KBFlowBatchReceipt? _currentFlowBatch;
        private KBFlowBatchReceipt CreateCurrentFlowBatch(ModbusStation station)
        {
            var batch = new MeasureBatchModel
            {
                TId = _currentFlowTemplateId > 0 ? _currentFlowTemplateId : null,
                Name = CurrentFlowResult.SN,
                Code = CurrentFlowResult.Code,
                CreateDate = DateTime.Now,
            };
            KBFlowBatchReceipt receipt = KBFlowBatchReceipt.Insert(batch, station);
            _currentFlowBatch = receipt;
            CurrentFlowResult.BatchId = receipt.BatchId;
            _flowNodeExecutionRecorder.StartRun(receipt.BatchId, receipt.Code);
            return receipt;
        }

        private async Task<bool> PreProcessingAsync(string flowName, string serialNumber)
        {
            var serverNodes = new ObservableCollection<CVBaseServerNode>(STNodeEditorMain.Nodes.OfType<CVBaseServerNode>());
            return await PreProcessManager.GetInstance().ExecuteAsync(flowName, serialNumber, serverNodes);
        }


        private FlowControl? flowControl;
        private async void FlowControl_FlowCompleted(object? sender, FlowControlData flowControlData)
        {
            // FlowControl 会在派发到 UI 前快照订阅者；窗口关闭时的 -= 无法取消已经排队的回调。
            if (_isDisposed)
                return;

            try
            {
                if (!Dispatcher.CheckAccess())
                {
                    Task dispatchedTask = await Dispatcher.InvokeAsync(() => HandleOwnedFlowCompletedAsync(sender, flowControlData));
                    await dispatchedTask;
                    return;
                }

                await HandleOwnedFlowCompletedAsync(sender, flowControlData);
            }
            catch (Exception ex)
            {
                _isFlowLifecycleActive = false;
                log.Error("处理流程完成事件失败", ex);
            }
        }

        private Task HandleOwnedFlowCompletedAsync(object? sender, FlowControlData flowControlData)
        {
            if (_isDisposed || flowControl == null || !ReferenceEquals(sender, flowControl) || _currentFlowBatch is not { } receipt ||
                !receipt.TryClaimCompletion(flowControlData.SerialNumber))
                return Task.CompletedTask;

            flowControl.FlowCompleted -= FlowControl_FlowCompleted;
            return HandleFlowCompletedAsync(flowControlData, receipt);
        }

        private async Task FinalizeCurrentFlowRunAsync(FlowControlData flowControlData, KBFlowBatchReceipt? receipt)
        {
            if (receipt == null || !ReferenceEquals(_currentFlowBatch, receipt))
                return;

            string serialNumber = receipt.Code;
            flowControlData.SerialNumber = serialNumber;
            long elapsedMilliseconds = Math.Max(0, stopwatch.ElapsedMilliseconds);
            CurrentFlowResult.RunTime = elapsedMilliseconds;
            CurrentFlowResult.FlowStatus = flowControlData.FlowStatus;

            try
            {
                try
                {
                    receipt.WriteOutcome(flowControlData.FlowStatus, elapsedMilliseconds,
                        flowControlData.Params ?? flowControlData.Message ?? flowControlData.EventName);
                }
                catch (Exception ex)
                {
                    log.Error($"回写流程批次失败 => batchId={receipt.BatchId}, serialNumber={serialNumber}", ex);
                }

                try
                {
                    FlowNodeRecordDataBaseHelper.RecordFlowRun(_currentFlowTemplateId, FlowName, serialNumber,
                        flowControlData.FlowStatus, elapsedMilliseconds);
                }
                catch (Exception ex)
                {
                    log.Error($"写入流程运行统计失败 => batchId={receipt.BatchId}, serialNumber={serialNumber}", ex);
                }

                try
                {
                    await _flowNodeExecutionRecorder.CompleteRunAsync(serialNumber, flushTimeout: TimeSpan.FromSeconds(5));
                }
                catch (Exception ex)
                {
                    log.Error($"结束流程节点统计失败 => batchId={receipt.BatchId}, serialNumber={serialNumber}", ex);
                }
            }
            finally
            {
                if (ReferenceEquals(_currentFlowBatch, receipt))
                    _currentFlowBatch = null;
            }
        }

        internal static Exception? SavePreprocessingFailure(KBItemMaster result, ViewResultManager history, string failureReason)
        {
            result.FlowStatus = FlowStatus.Failed;
            result.Msg = failureReason;
            return TrySaveFailedFlowHistory(() => history.Save(result));
        }

        internal static async Task<Exception?> SaveFailedFlowHistoryAndFinalizeAsync(Action saveHistory, Func<Task> finalize)
        {
            Exception? historyError = TrySaveFailedFlowHistory(saveHistory);
            await finalize();
            return historyError == null ? null : TrySaveFailedFlowHistory(saveHistory);
        }

        private static Exception? TrySaveFailedFlowHistory(Action saveHistory)
        {
            try
            {
                saveHistory();
                return null;
            }
            catch (Exception ex)
            {
                log.Error("写入本地检测历史失败", ex);
                return ex;
            }
        }

        private async Task HandleFlowCompletedAsync(FlowControlData flowControlData, KBFlowBatchReceipt receipt)
        {
            var source = receipt.Source;
            IReadOnlyList<MeasureResultImgModel> ReadImages(int batchId) => source.GetImages(batchId);
            bool isCompleted = flowControlData.EventName == "Completed";
            bool isOverTime = flowControlData.EventName == "OverTime";
            try
            {
                stopwatch.Stop();
                timer.Change(Timeout.Infinite, 500); // 停止定时器
                Interlocked.Exchange(ref _pendingUiUpdate, 0);

                log.Info($"流程执行Elapsed Time: {stopwatch.ElapsedMilliseconds} ms");
                ShowExecutionResult(flowControlData.EventName, flowControlData.Params ?? flowControlData.Message);
                CurrentFlowResult.Msg = flowControlData.EventName;

                if (string.Equals(SNtextBox.Text, CurrentFlowResult.SN, StringComparison.Ordinal))
                    ProjectKBConfig.Instance.SNlocked = false;
                SNtextBox.Focus();

                if (!isCompleted)
                {
                    string failureMessage = flowControlData.Params ?? flowControlData.Message ?? flowControlData.EventName;
                    CurrentFlowResult.Msg = failureMessage;
                    CurrentFlowResult.FlowStatus = flowControlData.FlowStatus;
                    if (isOverTime)
                    {
                        log.Info("流程运行超时，正在重新尝试");
                    }
                    else
                    {
                        log.Error("流程运行失败" + flowControlData.EventName + Environment.NewLine + failureMessage);

                        if (failureMessage.Contains("SDK return failed", StringComparison.Ordinal))
                        {
                            try
                            {
                                int batchId = CurrentFlowResult.BatchId;
                                var image = await Task.Run(() => source.GetImages(batchId).FirstOrDefault());
                                if (image != null)
                                    CurrentFlowResult.ResultImagFile = image.FileUrl;
                            }
                            catch (Exception ex)
                            {
                                log.Warn($"读取失败批次的预览图失败，batchId={CurrentFlowResult.BatchId}", ex);
                            }
                        }
                    }

                    CurrentFlowResult.RunTime = Math.Max(0, stopwatch.ElapsedMilliseconds);
                    ShowExecutionResult(flowControlData.EventName, failureMessage);

                    KBItemMaster result = CurrentFlowResult;
                    Exception? historyError = await SaveFailedFlowHistoryAndFinalizeAsync(
                        () => ViewResultManager.Save(result, readMeasureResults: ReadImages),
                        async () =>
                        {
                            // 先让失败状态完成一次 UI 渲染，再等待节点统计写入和批次落库。
                            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                            await FinalizeCurrentFlowRunAsync(flowControlData, receipt);
                        });
                    if (historyError != null && !_isDisposed)
                        ExecutionStatus.Status = ExecutionStatus.Status.WithAdditionalMessage(LocalizedText.Get("本地检测历史写入失败"), historyError.Message);
                }

                if (isCompleted)
                {
                    await FinalizeCurrentFlowRunAsync(flowControlData, receipt);
                    try
                    {
                        await Dispatcher.InvokeAsync(() => ProcessResultAsync(receipt)).Task.Unwrap();
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(Application.Current.GetActiveWindow(), ex.Message);
                    }
                }
                else if (isOverTime)
                {
                    ClearFlowSafely();
                    _ = Refresh();
                }
            }
            finally
            {
                _mesWip.EndRun();
                _isFlowLifecycleActive = false;
                ApplyPendingFlowRefresh();
            }
        }

        KBItemMaster CurrentFlowResult { get; set; }

        #endregion
        private async Task ProcessResultAsync(KBFlowBatchReceipt receipt)
        {
            KBFlowResultSource source = receipt.Source;
            KBItemMaster KBItemMaster = CurrentFlowResult;
            KBRecipeConfig resultRecipe = KBItemMaster.RecipeSnapshot?.Recipe ?? RecipeConfig;
            KBItemMaster.CreateTime = DateTime.Now;
            IReadOnlyList<MeasureResultImgModel> ReadImages(int batchId) => source.GetImages(batchId);

            KBFlowMeasurements? measurements;
            try
            {
                measurements = await Task.Run(source.ReadMeasurements);
            }
            catch (InvalidDataException ex)
            {
                SaveResultProcessingFailure(KBItemMaster, ex.Message, ReadImages);
                return;
            }
            catch (Exception ex)
            {
                log.Error($"读取原始批次结果失败，batchId={KBItemMaster.BatchId}", ex);
                SaveResultProcessingFailure(KBItemMaster, LocalizedText.Get("读取原始批次结果失败，请检查该批次的数据库连接。"), ReadImages);
                return;
            }
            if (measurements == null)
            {
                SaveResultProcessingFailure(KBItemMaster, LocalizedText.Get("找不到本次流程的原始批次，请检查流程配置。"), ReadImages);
                return;
            }
            AlgResultMasterModel keyboardResult = measurements.Keyboard;
            KBItemMaster.KBTemplate = keyboardResult.TName;
            KBJson? keyboard = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(measurements.TemplateJson))
                    keyboard = JsonConvert.DeserializeObject<KBJson>(measurements.TemplateJson);
            }
            catch (JsonException ex)
            {
                log.Warn($"无法读取键位模板 {keyboardResult.TName}", ex);
            }
            if (keyboard?.KBKeyRects is not { Count: > 0 } keyRects || keyRects.Any(key => key == null))
            {
                SaveResultProcessingFailure(KBItemMaster, LocalizedText.Format($"键位模板“{keyboardResult.TName}”缺失、为空或无法读取，请检查流程配置。"), ReadImages);
                return;
            }

            foreach (var keyRect in keyRects)
                KBItemMaster.Items.Add(new KBItem { Name = keyRect.Name, KBKeyRect = keyRect });
            KBItemMaster.ResultImagFile = keyboardResult.ResultImagFile;

            var luminance = KBMeasurementResults.ApplyLuminance(KBItemMaster.Items, measurements.Points, ProjectKBConfig.Instance.KBLVSacle);
            var unmeasured = luminance.UnmeasuredKeys;
            if (unmeasured.Count > 0)
            {
                foreach (KBItem key in unmeasured)
                    key.Result = false;
                KBItemMaster.NbrFailPoints = unmeasured.Count;
                string message;
                if (luminance.ConflictingKeys.Count > 0)
                {
                    string conflicts = string.Join("、", luminance.ConflictingKeys.Take(5).Select(key => $"{key.Name} ({key.KBKeyRect.Width})"));
                    message = LocalizedText.Format($"按键亮度实测值冲突（{luminance.ConflictingKeys.Count} 个键位）。请检查本批次同名同宽的 POI 数据。冲突键位：{conflicts}");
                }
                else
                {
                    string keys = string.Join("、", unmeasured.Take(5).Select(key => key.Name));
                    message = LocalizedText.Format($"缺少有效的按键亮度数据（{unmeasured.Count}/{KBItemMaster.Items.Count}）。请检查 POI 结果与键位模板的名称及宽度。键位：{keys}");
                }
                SaveResultProcessingFailure(KBItemMaster, message, ReadImages);
                return;
            }

            KBItemMaster.FlowStatus = FlowStatus.Completed;
            double keyLcNeighborhoodRadiusMm = resultRecipe.KeyLcNeighborhoodRadiusMm;
            double keyLcPixelsPerMillimeter = resultRecipe.KeyLcPixelsPerMillimeter;
            double keyLcNeighborhoodRadiusPixels = GetLcNeighborhoodRadiusPixels(keyLcNeighborhoodRadiusMm, keyLcPixelsPerMillimeter);
            KBItemMaster.KeyLcNeighborhoodRadiusMm = keyLcNeighborhoodRadiusMm;
            KBItemMaster.KeyLcPixelsPerMillimeter = keyLcPixelsPerMillimeter;
            KBItemMaster.KeyLcNeighborhoodVersion = CenterDistanceLcNeighborhoodVersion;
            CalCulLc(KBItemMaster.Items, keyLcNeighborhoodRadiusPixels);

            foreach (var item in KBItemMaster.Items)
            {
                if (resultRecipe.EnableKeyLvLimit)
                {
                    item.Result = item.Result && item.Lv >= resultRecipe.MinKeyLv;
                    item.Result = item.Result && item.Lv <= resultRecipe.MaxKeyLv;
                }

                if (resultRecipe.EnableKeyLcLimit)
                {
                    item.Result = item.Result && item.Lc >= resultRecipe.MinKeyLc / 100;
                    item.Result = item.Result && item.Lc <= resultRecipe.MaxKeyLc / 100;
                }
            }


            var maxKeyItem = KBItemMaster.Items.OrderByDescending(item => item.Lv).FirstOrDefault();
            var minLKey = KBItemMaster.Items.OrderBy(item => item.Lv).FirstOrDefault();
            KBItemMaster.MaxLv = maxKeyItem.Lv;
            KBItemMaster.BrightestKey = maxKeyItem.Name;
            KBItemMaster.MinLv = minLKey.Lv;
            KBItemMaster.DrakestKey = minLKey.Name;
            KBItemMaster.AvgLv = KBItemMaster.Items.Any() ? KBItemMaster.Items.Average(item => item.Lv) : 0;

            KBItemMaster.LvUniformity = KBItemMaster.MaxLv == 0 ? 0 : KBItemMaster.MinLv / KBItemMaster.MaxLv;
            BacklightAutotuneService.Apply(KBItemMaster, resultRecipe);


            CalCulLc(KBItemMaster.Items, keyLcNeighborhoodRadiusPixels);

            KBItemMaster.Result = true;

            if (resultRecipe.EnableKeyLvLimit)
            {
                KBItemMaster.Result = KBItemMaster.Result && BacklightAutotuneService.GetOriginalMinLv(KBItemMaster) >= resultRecipe.MinKeyLv;
                KBItemMaster.Result = KBItemMaster.Result && KBItemMaster.MaxLv <= resultRecipe.MaxKeyLv;
            }

            if (resultRecipe.EnableAvgLvLimit)
            {
                double originalAvgLv = BacklightAutotuneService.GetOriginalAvgLv(KBItemMaster);
                KBItemMaster.Result = KBItemMaster.Result && originalAvgLv >= resultRecipe.MinAvgLv;
                KBItemMaster.Result = KBItemMaster.Result && originalAvgLv <= resultRecipe.MaxAvgLv;
            }

            if (resultRecipe.EnableUniformityLimit)
            {
                KBItemMaster.Result = KBItemMaster.Result && BacklightAutotuneService.GetOriginalLvUniformity(KBItemMaster) >= resultRecipe.MinUniformity / 100;
            }

            if (resultRecipe.EnableKeyLcLimit)
            {
                KBItemMaster.Result = KBItemMaster.Result && KBItemMaster.Items.Min(item => item.Lc) >= resultRecipe.MinKeyLc / 100;
                KBItemMaster.Result = KBItemMaster.Result && KBItemMaster.Items.Max(item => item.Lc) <= resultRecipe.MaxKeyLc / 100;
            }

            KBItemMaster.NbrFailPoints = KBItemMaster.Items.Count(item => !item.Result);

            KBItemMaster.Exposure = "50";

            KBResultHistorySaveFailure? historyFailure = ViewResultManager.SaveCompletedResult(KBItemMaster, ReadImages);
            if (historyFailure != null)
            {
                string title = LocalizedText.Get(historyFailure.RecordCommitted
                    ? "本地检测历史已保存，结果列表刷新失败"
                    : "本地检测历史写入失败");
                string verdict = KBItemMaster.Result ? "PASS" : "FAIL";
                string details = $"{LocalizedText.Get("产品判定")} {verdict}{Environment.NewLine}{historyFailure.Error.Message}";
                log.Error($"{title}，检测号 {KBItemMaster.Code}", historyFailure.Error);
                if (!_isDisposed)
                {
                    ShowExecutionResult("Failed", $"{title}{Environment.NewLine}{details}");
                    MessageBox.Show(this, details, title);
                }
                return;
            }

            var outputFailures = KBResultFileOutputs.Write(KBItemMaster, ViewResultManager.Config, BuildSummaryText, log.Info);
            if (outputFailures.Count > 0)
            {
                foreach (KBResultFileOutputFailure failure in outputFailures)
                    log.Error(failure.Details, failure.Error);

                bool blocksCompletion = outputFailures.Any(failure => failure.BlocksCompletion);
                if (!_isDisposed)
                {
                    string title = LocalizedText.Get("本地结果文件写入失败");
                    string details = string.Join(Environment.NewLine, outputFailures.Select(failure => failure.Details));
                    if (blocksCompletion)
                    {
                        ShowExecutionResult("Failed", $"{title}{Environment.NewLine}{details}");
                        MessageBox.Show(this, details, title);
                    }
                    else
                    {
                        ExecutionStatus.Status = ExecutionStatus.Status.WithAdditionalMessage(title, details);
                    }
                }

                if (blocksCompletion)
                    return;
            }

            string stage = Summary.Stage;
            KBMesWipApproval wipApproval = _mesWip.ConsumeRunApproval(KBItemMaster.SN, stage);
            bool useMes = Summary.UseMes;
            log.Info($"UseMes{useMes} CheckWIP{wipApproval.Status}");
            if (useMes && wipApproval.Status == KBMesWipApprovalStatus.Approved)
            {
                try
                {
                    string serialNumber = KBItemMaster.SN;
                    string barcodeResult = KBItemMaster.Result ? "PASS" : "NG";
                    string machine = Summary.MachineNO;
                    string line = Summary.LineNO;
                    string opno = Summary.Opno;
                    log.Info($"Collect_test{stage},Barcode_NO:{serialNumber}Barcode_Result：{barcodeResult}MachineNO:{machine}");
                    string result = await Task.Run(() =>
                    {
                        lock (MesCallGate)
                            return MesDll.PtrToString(MesDll.Collect_test(stage, serialNumber, barcodeResult, machine, line, opno, barcodeResult, string.Empty));
                    });
                    if (!_isDisposed)
                        ExecutionStatus.Status = ExecutionStatus.Status.WithAdditionalMessage("MES 返回", result);
                    log.Info("Collect_test result" + result);
                }
                catch (Exception ex)
                {
                    log.Error(ex);
                }

            }
            else if (useMes)
            {
                string reason = LocalizedText.Get(wipApproval.Status switch
                {
                    KBMesWipApprovalStatus.Pending => "匹配的 MES 审核仍在等待回执。",
                    KBMesWipApprovalStatus.Rejected => "匹配的 MES 审核未通过。",
                    KBMesWipApprovalStatus.Unavailable => "匹配的 MES 审核调用失败或未返回有效回执。",
                    _ => "本轮没有匹配的 MES 审核。",
                });
                if (!string.IsNullOrWhiteSpace(wipApproval.Detail))
                    reason += Environment.NewLine + wipApproval.Detail;

                string title = LocalizedText.Get("MES 未上报");
                log.Warn($"{title}，检测号 {KBItemMaster.Code}{Environment.NewLine}{reason}");
                if (!_isDisposed)
                    ExecutionStatus.Status = ExecutionStatus.Status.WithAdditionalMessage(title, reason);
            }
            if (receipt.Station is ModbusStation station)
            {
                Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    log.Debug($"流程执行结束，设置 {station.Target.Host}:{station.Target.Port} 寄存器 {station.Target.RegisterAddress} 为0");
                    _ = station.WriteAsync(0);
                });
            }

            if (_isDisposed)
                return;
            if (string.Equals(SNtextBox.Text, KBItemMaster.SN, StringComparison.Ordinal))
            {
                ProjectKBConfig.Instance.SNlocked = false;
                SNtextBox.Clear();
            }
            SNtextBox.Focus();
        }

        private void SaveResultProcessingFailure(KBItemMaster result, string message, Func<int, IReadOnlyList<MeasureResultImgModel>> readImages)
        {
            Exception? historyError = PublishResultProcessingFailure(result, message,
                reason => ShowExecutionResult("Failed", reason), item => ViewResultManager.Save(item, readMeasureResults: readImages));
            log.Warn(message);
            if (_isDisposed)
                return;

            if (historyError != null)
            {
                string historyMessage = LocalizedText.Get("本地检测历史写入失败");
                ExecutionStatus.Status = ExecutionStatus.Status.WithAdditionalMessage(historyMessage, historyError.Message);
                message = $"{message}{Environment.NewLine}{historyMessage}{Environment.NewLine}{historyError.Message}";
            }
            MessageBox.Show(Application.Current.GetActiveWindow(), message, "ColorVision");
        }

        internal static Exception? PublishResultProcessingFailure(KBItemMaster result, string message,
            Action<string> showFailure, Action<KBItemMaster> saveHistory)
        {
            result.FlowStatus = FlowStatus.Failed;
            result.Result = false;
            result.Msg = message;
            showFailure(message);
            return TrySaveFailedFlowHistory(() => saveHistory(result));
        }

        public static bool IsPointInCircle(double px, double py, double centerX, double centerY, double r)
        {
            return Math.Pow(px - centerX, 2) + Math.Pow(py - centerY, 2) <= Math.Pow(r, 2);
        }

        public static bool IsRectInCircle(KBItem item, double centerX, double centerY, double r)
        {
            Rect rect = new Rect(item.KBKeyRect.X, item.KBKeyRect.Y, item.KBKeyRect.Width, item.KBKeyRect.Height);
            var corners = new[]
{
            (rect.X, rect.Y),
            (rect.X + rect.Width, rect.Y),
            (rect.X, rect.Y + rect.Height),
            (rect.X + rect.Width, rect.Y + rect.Height)
        };
            foreach (var corner in corners)
            {
                if (!IsPointInCircle(corner.Item1, corner.Item2, centerX, centerY, r))
                {
                    return false;
                }
            }
            return true;
        }

        public static double GetLcNeighborhoodRadiusPixels(double neighborhoodRadiusMm, double pixelsPerMillimeter)
        {
            if (!double.IsFinite(neighborhoodRadiusMm) || neighborhoodRadiusMm <= 0)
                throw new ArgumentOutOfRangeException(nameof(neighborhoodRadiusMm), "局部对比度邻域半径必须是大于0的有限值。");
            if (!double.IsFinite(pixelsPerMillimeter) || pixelsPerMillimeter <= 0)
                throw new ArgumentOutOfRangeException(nameof(pixelsPerMillimeter), "图像标定必须是大于0的有限值。");

            double radiusPixels = neighborhoodRadiusMm * pixelsPerMillimeter;
            if (!double.IsFinite(radiusPixels) || radiusPixels <= 0)
                throw new ArgumentOutOfRangeException(nameof(pixelsPerMillimeter), "局部对比度邻域换算后的像素半径必须是大于0的有限值。");

            return radiusPixels;
        }

        public static IReadOnlyList<KBItem> GetLcNeighbors(IEnumerable<KBItem> kBItems, KBItem item, double neighborhoodRadiusPixels)
        {
            ArgumentNullException.ThrowIfNull(kBItems);
            ArgumentNullException.ThrowIfNull(item);
            if (!double.IsFinite(neighborhoodRadiusPixels) || neighborhoodRadiusPixels <= 0)
                throw new ArgumentOutOfRangeException(nameof(neighborhoodRadiusPixels), "局部对比度邻域像素半径必须是大于0的有限值。");

            double centerX = item.KBKeyRect.X + item.KBKeyRect.Width / 2d;
            double centerY = item.KBKeyRect.Y + item.KBKeyRect.Height / 2d;

            return kBItems
                .Where(candidate =>
                {
                    if (ReferenceEquals(candidate, item)) return false;
                    double candidateCenterX = candidate.KBKeyRect.X + candidate.KBKeyRect.Width / 2d;
                    double candidateCenterY = candidate.KBKeyRect.Y + candidate.KBKeyRect.Height / 2d;
                    return IsPointInCircle(candidateCenterX, candidateCenterY, centerX, centerY, neighborhoodRadiusPixels);
                })
                .ToList();
        }

        public static void CalCulLc(IEnumerable<KBItem> kBItems, double neighborhoodRadiusPixels)
        {
            ArgumentNullException.ThrowIfNull(kBItems);
            if (!double.IsFinite(neighborhoodRadiusPixels) || neighborhoodRadiusPixels <= 0)
                throw new ArgumentOutOfRangeException(nameof(neighborhoodRadiusPixels), "局部对比度邻域像素半径必须是大于0的有限值。");

            List<KBItem> items = kBItems.ToList();
            if (items.Count == 0) return;

            foreach (var item in items)
            {
                IReadOnlyList<KBItem> round = GetLcNeighbors(items, item, neighborhoodRadiusPixels);
                List<string> strings = round.Select(keys => keys.Name).ToList();
                log.Debug($"Round Key {item.Name}: {string.Join(",", strings)}");

                double averagelv = round.Count > 0 ? round.Average(item => item.Lv) : 0;
                log.Debug($"Round Key {item.Name}: averagelv{averagelv}");
                if (averagelv == 0)
                {
                    item.Lc = 0;
                }
                else
                {
                    item.Lc = (item.Lv - averagelv) / averagelv;
                }
            }
        }

        public static string BuildSummaryText(KBItemMaster kmitemmaster)
        {
            var sb = new StringBuilder();
            string modelName = string.IsNullOrWhiteSpace(kmitemmaster.Model) ? "KB" : kmitemmaster.Model;
            sb.AppendLine($"型号: {modelName}");
            sb.AppendLine($"系列号: {kmitemmaster.SN}");
            sb.AppendLine($"测量设置: {GetSummaryMeasurementSetting(kmitemmaster)}");
            sb.AppendLine($"关注点: {kmitemmaster.KBTemplate}");
            sb.AppendLine($"{kmitemmaster.CreateTime:yyyy/M/d HH:mm:ss}");
            sb.AppendLine();
            sb.AppendLine("PT\tLv\tLC");

            foreach (var item in kmitemmaster.Items)
            {
                string key = $"[{item.Name}]";
                sb.AppendLine($"{key}\t{item.Lv:F3}\t{item.Lc * 100:F2}%");
            }

            sb.AppendLine();
            sb.AppendLine($"最小亮度= {kmitemmaster.MinLv:F3} cd/m²");
            sb.AppendLine($"最大亮度= {kmitemmaster.MaxLv:F3} cd/m²");
            sb.AppendLine($"最暗的键= [{kmitemmaster.DrakestKey}]");
            sb.AppendLine($"最亮的键= [{kmitemmaster.BrightestKey}]");
            sb.AppendLine();
            sb.AppendLine("合格/不合格标准:");
            sb.AppendLine($"不合格点数= {kmitemmaster.NbrFailPoints}");
            sb.AppendLine($"平均亮度= {kmitemmaster.AvgLv:F3} cd/m²");
            sb.AppendLine($"亮度一致性= {kmitemmaster.LvUniformity * 100:F3}%");
            sb.AppendLine(kmitemmaster.Result ? "PASS" : "FAIL");
            return sb.ToString();
        }

        private static string GetSummaryMeasurementSetting(KBItemMaster kmitemmaster)
        {
            if (!string.IsNullOrWhiteSpace(kmitemmaster.Exposure))
            {
                return kmitemmaster.Exposure;
            }

            if (!string.IsNullOrWhiteSpace(kmitemmaster.MesSpecGroup))
            {
                return kmitemmaster.MesSpecGroup;
            }

            if (!string.IsNullOrWhiteSpace(kmitemmaster.MesModel))
            {
                return kmitemmaster.MesModel;
            }

            return string.Empty;
        }

        private static void AppendBacklightAutotuneSummary(StringBuilder sb, KBItemMaster kmitemmaster)
        {
            if (!kmitemmaster.BacklightAutotuneEnabled)
            {
                return;
            }

            sb.AppendLine();
            sb.AppendLine($"Backlight Autotune= {kmitemmaster.BacklightAutotuneSource} {(kmitemmaster.BacklightAutotuneApplied ? "Applied" : "Not Applied")}");
            sb.AppendLine($"Autotune Steepness= {kmitemmaster.BacklightAutotuneSteepness:F2}");
            sb.AppendLine($"Avg Lv Raw/Adjusted/Q1/Q3= {kmitemmaster.AvgLvRaw:F2}/{kmitemmaster.AvgLvAdjusted:F2}/{kmitemmaster.AvgLvQ1:F2}/{kmitemmaster.AvgLvQ3:F2}");
            sb.AppendLine($"Min Lv Raw/Adjusted/Q1/Q3= {kmitemmaster.MinLvRaw:F2}/{kmitemmaster.MinLvAdjusted:F2}/{kmitemmaster.MinLvQ1:F2}/{kmitemmaster.MinLvQ3:F2}");
            sb.AppendLine($"Lv Uniformity Raw/Adjusted/Q1/Q3= {kmitemmaster.LvUniformityRaw * 100:F2}%/{kmitemmaster.LvUniformityAdjusted * 100:F2}%/{kmitemmaster.UniformityQ1:F2}%/{kmitemmaster.UniformityQ3:F2}%");
        }

        public void GenoutputText(KBItemMaster kmitemmaster)
        {
            outputText.Background = kmitemmaster.Result ? Brushes.Lime : Brushes.Red;
            outputText.Document.Blocks.Clear(); // 清除之前的内容

            KBRecipeConfig? recipe = GetRecipeConfig(kmitemmaster);
            Brush normalTextBrush = kmitemmaster.Result ? Brushes.Black : Brushes.White;

            string outtext = string.Empty;
            outtext += $"机种 (Model):{kmitemmaster.Model}" + Environment.NewLine;
            outtext += $"SN:{kmitemmaster.SN}" + Environment.NewLine;
            outtext += GetRecipeSnapshotDescription(kmitemmaster) + Environment.NewLine;
            outtext += $"按键明细 (Points of Interest): " + Environment.NewLine;
            outtext += $"{kmitemmaster.CreateTime:yyyy/MM/dd HH:mm:ss}" + Environment.NewLine;

            Run run = new Run(outtext);
            run.Foreground = normalTextBrush;
            run.FontSize += 1;

            var paragraph = new Paragraph();
            paragraph.Inlines.Add(run);

            outputText.Document.Blocks.Add(paragraph);
            outtext = string.Empty;

            paragraph = new Paragraph();

            AppendOutputLine(paragraph, $"{"按键 (PT)",-20} {"亮度 (Lv)",-12} {"局部对比度 (LC)",12}", normalTextBrush);

            foreach (var item in kmitemmaster.Items)
            {
                string formattedString = $"[{item.Name}]";
                bool isFailureLine = IsKeyFailure(item, recipe) || !item.Result;
                string resultText = isFailureLine ? "Fail" : string.Empty;

                string line = $"{formattedString,-20} {item.Lv,-12:F2} {item.Lc * 100,12:F2}%  {resultText}";
                AppendOutputLine(paragraph, line, normalTextBrush, isFailureLine);
            }
            outputText.Document.Blocks.Add(paragraph);

            bool minLvFailure = recipe?.EnableKeyLvLimit == true && BacklightAutotuneService.GetOriginalMinLv(kmitemmaster) < recipe.MinKeyLv;
            bool maxLvFailure = recipe?.EnableKeyLvLimit == true && kmitemmaster.MaxLv > recipe.MaxKeyLv;
            Table summaryTable = CreateMetricTable(250, 16, 125, 45);
            TableRowGroup summaryRows = new();
            summaryTable.RowGroups.Add(summaryRows);
            AppendMetricRow(summaryRows, "最小亮度", "Min Lv", $"{kmitemmaster.MinLv:F2} cd/m2", minLvFailure, normalTextBrush);
            AppendMetricRow(summaryRows, "最大亮度", "Max Lv", $"{kmitemmaster.MaxLv:F2} cd/m2", maxLvFailure, normalTextBrush);
            AppendMetricRow(summaryRows, "最暗按键", "Darkest Key", $"[{kmitemmaster.DrakestKey}]", false, normalTextBrush);
            AppendMetricRow(summaryRows, "最亮按键", "Brightest Key", $"[{kmitemmaster.BrightestKey}]", false, normalTextBrush);
            outputText.Document.Blocks.Add(summaryTable);

            paragraph = new Paragraph();
            AppendOutputLine(paragraph, string.Empty, normalTextBrush);
            AppendOutputLine(paragraph, "合格/不合格标准 (Pass/Fail Criteria):", normalTextBrush);
            outputText.Document.Blocks.Add(paragraph);

            Table criteriaTable = CreateCriteriaMetricTable(285, 16, 120, 90, 45);
            TableRowGroup criteriaRows = new();
            criteriaTable.RowGroups.Add(criteriaRows);
            AppendCriteriaMetricRow(criteriaRows, "不合格点数", "Nbr Failed Points", kmitemmaster.NbrFailPoints.ToString(), string.Empty, kmitemmaster.NbrFailPoints > 0, normalTextBrush);
            double originalAvgLv = BacklightAutotuneService.GetOriginalAvgLv(kmitemmaster);
            bool avgLvFailure = recipe?.EnableAvgLvLimit == true && (originalAvgLv < recipe.MinAvgLv || originalAvgLv > recipe.MaxAvgLv);
            AppendCriteriaMetricRow(criteriaRows, "平均亮度", "Avg Lv", $"{kmitemmaster.AvgLv:F2} cd/m2", string.Empty, avgLvFailure, normalTextBrush);
            bool uniformityFailure = recipe?.EnableUniformityLimit == true && BacklightAutotuneService.GetOriginalLvUniformity(kmitemmaster) < recipe.MinUniformity / 100;
            AppendCriteriaMetricRow(criteriaRows, "亮度均匀性", "Lv Uniformity", $"{kmitemmaster.LvUniformity * 100:F2}%", string.Empty, uniformityFailure, normalTextBrush);
            AppendLocalContrastSummary(criteriaRows, kmitemmaster, recipe, normalTextBrush);
            outputText.Document.Blocks.Add(criteriaTable);

            AppendBacklightAutotuneOutput(kmitemmaster, normalTextBrush);
            SNtextBox.Focus();
        }

        private void AppendBacklightAutotuneOutput(KBItemMaster kmitemmaster, Brush normalTextBrush)
        {
            if (!kmitemmaster.BacklightAutotuneEnabled)
            {
                return;
            }

            Paragraph paragraph = new();
            AppendOutputLine(paragraph, string.Empty, normalTextBrush);
            AppendOutputLine(paragraph, $"背光自动修正 (Backlight Autotune): {kmitemmaster.BacklightAutotuneSource}, {(kmitemmaster.BacklightAutotuneApplied ? "Applied" : "Not Applied")}, Steepness={kmitemmaster.BacklightAutotuneSteepness:F2}", normalTextBrush);
            AppendOutputLine(paragraph, $"Avg Lv Raw/Adjusted/Q1/Q3 = {kmitemmaster.AvgLvRaw:F2}/{kmitemmaster.AvgLvAdjusted:F2}/{kmitemmaster.AvgLvQ1:F2}/{kmitemmaster.AvgLvQ3:F2}", normalTextBrush);
            AppendOutputLine(paragraph, $"Min Lv Raw/Adjusted/Q1/Q3 = {kmitemmaster.MinLvRaw:F2}/{kmitemmaster.MinLvAdjusted:F2}/{kmitemmaster.MinLvQ1:F2}/{kmitemmaster.MinLvQ3:F2}", normalTextBrush);
            AppendOutputLine(paragraph, $"Uniformity Raw/Adjusted/Q1/Q3 = {kmitemmaster.LvUniformityRaw * 100:F2}%/{kmitemmaster.LvUniformityAdjusted * 100:F2}%/{kmitemmaster.UniformityQ1:F2}%/{kmitemmaster.UniformityQ3:F2}%", normalTextBrush);
            outputText.Document.Blocks.Add(paragraph);
        }

        private static KBRecipeConfig? GetRecipeConfig(KBItemMaster kmitemmaster)
        {
            return kmitemmaster.RecipeSnapshot?.Recipe;
        }

        private static string GetRecipeSnapshotDescription(KBItemMaster item)
        {
            KBRecipeSnapshot? snapshot = item.RecipeSnapshot;
            if (snapshot == null)
                return "Recipe快照 (Recipe Snapshot): 未记录，仅按当时保存的结果显示";

            string name = string.IsNullOrWhiteSpace(snapshot.RecipeName) ? "未命名" : snapshot.RecipeName;
            return snapshot.Origin == KBRecipeSnapshotOrigin.RebuiltFromCurrentRecipe
                ? $"Recipe快照 (Recipe Snapshot): {name}（由当前关联Recipe重建）"
                : $"Recipe快照 (Recipe Snapshot): {name}（运行时记录）";
        }

        private static void AppendOutputLine(Paragraph paragraph, string line, Brush normalTextBrush, bool highlightFailure = false)
        {
            const string failText = "Fail";

            if (highlightFailure && line.EndsWith(failText, StringComparison.Ordinal))
            {
                string prefix = line[..^failText.Length];
                Run normalRun = new Run(prefix)
                {
                    Foreground = normalTextBrush
                };
                normalRun.FontSize += 1;
                paragraph.Inlines.Add(normalRun);

                Run failRun = new Run(failText + Environment.NewLine)
                {
                    Foreground = Brushes.Yellow,
                    FontWeight = FontWeights.Bold
                };
                failRun.FontSize += 1;
                paragraph.Inlines.Add(failRun);
                return;
            }

            Run run = new Run(line + Environment.NewLine)
            {
                Foreground = normalTextBrush
            };
            run.FontSize += 1;
            paragraph.Inlines.Add(run);
        }

        private void OutputText_Copy(object sender, ExecutedRoutedEventArgs e)
        {
            string selectedText = outputText.Selection.Text;
            if (string.IsNullOrEmpty(selectedText)) return;

            ColorVision.Common.Clipboard.SetText(FormatOutputTextForClipboard(selectedText));
            e.Handled = true;
        }

        public static string FormatOutputTextForClipboard(string selectedText)
        {
            ArgumentNullException.ThrowIfNull(selectedText);
            if (selectedText.Length == 0) return string.Empty;

            string[] lines = selectedText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (OutputDetailHeaderRegex.IsMatch(lines[i]))
                {
                    lines[i] = "按键 (PT)\t亮度 (Lv)\t局部对比度 (LC)\t结果 (Result)";
                    continue;
                }

                Match detailRow = OutputDetailRowRegex.Match(lines[i]);
                if (!detailRow.Success) continue;

                lines[i] = $"{detailRow.Groups["key"].Value}\t{detailRow.Groups["lv"].Value}\t{detailRow.Groups["lc"].Value}\t{detailRow.Groups["result"].Value}";
            }

            return string.Join(Environment.NewLine, lines);
        }

        private static bool IsKeyFailure(KBItem item, KBRecipeConfig? recipe)
        {
            if (recipe == null)
                return false;

            if (recipe.EnableKeyLvLimit)
            {
                if (item.Lv < recipe.MinKeyLv || item.Lv > recipe.MaxKeyLv)
                {
                    return true;
                }
            }

            if (recipe.EnableKeyLcLimit)
            {
                double lcPercent = item.Lc * 100;
                if (lcPercent < recipe.MinKeyLc || lcPercent > recipe.MaxKeyLc)
                {
                    return true;
                }
            }

            return false;
        }

        private static Table CreateMetricTable(double labelWidth, double equalWidth, double valueWidth, double failWidth)
        {
            Table table = new()
            {
                CellSpacing = 0,
                Margin = new Thickness(0)
            };
            table.Columns.Add(new TableColumn { Width = new GridLength(labelWidth) });
            table.Columns.Add(new TableColumn { Width = new GridLength(equalWidth) });
            table.Columns.Add(new TableColumn { Width = new GridLength(valueWidth) });
            table.Columns.Add(new TableColumn { Width = new GridLength(failWidth) });
            return table;
        }

        private static Table CreateCriteriaMetricTable(double labelWidth, double equalWidth, double valueWidth, double pointWidth, double failWidth)
        {
            Table table = new()
            {
                CellSpacing = 0,
                Margin = new Thickness(0)
            };
            table.Columns.Add(new TableColumn { Width = new GridLength(labelWidth) });
            table.Columns.Add(new TableColumn { Width = new GridLength(equalWidth) });
            table.Columns.Add(new TableColumn { Width = new GridLength(valueWidth) });
            table.Columns.Add(new TableColumn { Width = new GridLength(pointWidth) });
            table.Columns.Add(new TableColumn { Width = new GridLength(failWidth) });
            return table;
        }

        private static void AppendMetricRow(TableRowGroup rowGroup, string chineseLabel, string englishLabel, string value, bool failed, Brush normalTextBrush)
        {
            TableRow row = new();
            row.Cells.Add(CreateMetricCell($"{ExpandChineseLabel(chineseLabel)} ({englishLabel})", normalTextBrush));
            row.Cells.Add(CreateMetricCell("=", normalTextBrush));
            row.Cells.Add(CreateMetricCell(value, normalTextBrush));
            row.Cells.Add(CreateMetricCell(failed ? "Fail" : string.Empty, failed ? Brushes.Yellow : normalTextBrush, failed));
            rowGroup.Rows.Add(row);
        }

        private static void AppendCriteriaMetricRow(TableRowGroup rowGroup, string chineseLabel, string englishLabel, string value, string point, bool failed, Brush normalTextBrush)
        {
            TableRow row = new();
            row.Cells.Add(CreateMetricCell($"{ExpandChineseLabel(chineseLabel)} ({englishLabel})", normalTextBrush));
            row.Cells.Add(CreateMetricCell("=", normalTextBrush));
            row.Cells.Add(CreateMetricCell(value, normalTextBrush));
            row.Cells.Add(CreateMetricCell(point, normalTextBrush));
            row.Cells.Add(CreateMetricCell(failed ? "Fail" : string.Empty, failed ? Brushes.Yellow : normalTextBrush, failed));
            rowGroup.Rows.Add(row);
        }

        private static TableCell CreateMetricCell(string text, Brush foreground, bool bold = false)
        {
            Run run = new(text)
            {
                Foreground = foreground,
                FontWeight = bold ? FontWeights.Bold : FontWeights.Normal
            };
            run.FontSize += 1;

            Paragraph paragraph = new(run)
            {
                Margin = new Thickness(0),
                Padding = new Thickness(0)
            };

            return new TableCell(paragraph)
            {
                Padding = new Thickness(0)
            };
        }

        private static string ExpandChineseLabel(string text)
        {
            return string.Join(" ", text.Select(c => c.ToString()));
        }

        private static void AppendLocalContrastSummary(TableRowGroup rowGroup, KBItemMaster kmitemmaster, KBRecipeConfig? recipe, Brush normalTextBrush)
        {
            if (!kmitemmaster.Items.Any())
            {
                return;
            }

            KBItem minLcItem = kmitemmaster.Items.OrderBy(item => item.Lc).First();
            KBItem maxLcItem = kmitemmaster.Items.OrderByDescending(item => item.Lc).First();
            double minLcPercent = minLcItem.Lc * 100;
            double maxLcPercent = maxLcItem.Lc * 100;
            bool minLcFailure = recipe?.EnableKeyLcLimit == true && minLcPercent < recipe.MinKeyLc;
            bool maxLcFailure = recipe?.EnableKeyLcLimit == true && maxLcPercent > recipe.MaxKeyLc;

            AppendCriteriaMetricRow(rowGroup, "最小局部对比度", "Min LC", $"{minLcPercent:F2}%", $"[{minLcItem.Name}]", minLcFailure, normalTextBrush);
            AppendCriteriaMetricRow(rowGroup, "最大局部对比度", "Max LC", $"{maxLcPercent:F2}%", $"[{maxLcItem.Name}]", maxLcFailure, normalTextBrush);
        }


        private void GridSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        {
            ViewResultManager.Config.Height = row2.ActualHeight;
            row2.Height = GridLength.Auto;
        }

        private void Button_Click_Clear(object sender, RoutedEventArgs e)
        {
            if (!AuthManager.RequireAdmin(this)) return;

            Interlocked.Increment(ref _resultImageRequestId);
            ClearKeyOverlayState();
            ViewResultManager.ViewReslutsSelectedIndex = -1;
            ViewResluts.Clear();
            ImageView.Clear();
            ClearResultText(outputText);
        }

        private async void listView1_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_isDisposed) return;
            if (sender is not ListView listView) return;

            int requestId = Interlocked.Increment(ref _resultImageRequestId);
            var kBItem = listView.SelectedItem as KBItemMaster;
            if (!TryLoadSelectedResult(kBItem, outputText, result => ViewResultManager.LoadResultPayload(result), out Exception? error))
            {
                ClearResultImageSurface();
                if (error != null)
                {
                    log.Error($"读取 KB 历史结果失败，Id={kBItem!.Id}", error);
                    MessageBox.Show(this, LocalizedText.Format($"结果明细读取失败：{error.Message}"), "ProjectKB");
                }
                return;
            }
            listView.ScrollIntoView(kBItem);
            GenoutputText(kBItem);

            if (!File.Exists(kBItem.ResultImagFile)
                && ResultImageDimensions.IsValid(kBItem.ImageWidth, kBItem.ImageHeight))
            {
                ShowResultImagePlaceholder(kBItem.ImageWidth!.Value, kBItem.ImageHeight!.Value);
                RenderKeyOverlays(kBItem);
                return;
            }

            // Keep the current presentation visible while the next image is decoded to avoid a blank frame.
            (WriteableBitmap? Bitmap, int Width, int Height) presentation;
            bool isCurrentFlowResult = ReferenceEquals(kBItem, CurrentFlowResult);
            var liveSource = isCurrentFlowResult ? _currentFlowBatch?.Source : null;
            Func<int, IReadOnlyList<MeasureResultImgModel>>? readMeasureResults = isCurrentFlowResult
                ? batchId => liveSource?.GetImages(batchId) ?? []
                : null;
            try
            {
                presentation = await Task.Run(() => LoadResultImagePresentation(kBItem, readMeasureResults));
            }
            catch (Exception ex)
            {
                if (!_isDisposed && requestId == _resultImageRequestId)
                    ClearResultImageSurface();
                log.Error($"准备 KB 历史结果图像失败，Id={kBItem.Id}", ex);
                return;
            }

            if (_isDisposed || requestId != _resultImageRequestId) return;

            if (presentation.Bitmap != null)
            {
                PersistResultImageDimensions(kBItem, presentation.Width, presentation.Height);
                ImageView.Config.FilePath = kBItem.ResultImagFile;
                ImageView.OpenImage(presentation.Bitmap);
                ImageView.UpdateZoomAndScale();
                RenderKeyOverlays(kBItem);
            }
            else if (ResultImageDimensions.IsValid(presentation.Width, presentation.Height))
            {
                PersistResultImageDimensions(kBItem, presentation.Width, presentation.Height);
                ShowResultImagePlaceholder(presentation.Width, presentation.Height);
                RenderKeyOverlays(kBItem);
            }
            else
            {
                ClearResultImageSurface();
                log.Warn($"KB 结果图片不存在且没有可用尺寸，已清除旧底图：resultId={kBItem.Id}, file={kBItem.ResultImagFile}");
            }
        }

        internal static bool TryLoadSelectedResult([NotNullWhen(true)] KBItemMaster? result, RichTextBox details,
            Action<KBItemMaster> loadPayload, out Exception? error)
        {
            error = null;
            if (result != null)
            {
                try
                {
                    loadPayload(result);
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            }
            ClearResultText(details);
            return false;
        }

        private static void ClearResultText(RichTextBox details)
        {
            details.Document.Blocks.Clear();
            details.Background = Brushes.Transparent;
        }

        internal static void DetachResultListView(ListView listView, SelectionChangedEventHandler selectionChangedHandler)
        {
            listView.SelectionChanged -= selectionChangedHandler;
            BindingOperations.ClearBinding(listView, System.Windows.Controls.Primitives.Selector.SelectedIndexProperty);
            listView.ItemsSource = null;
            listView.ContextMenu = null;
            listView.CommandBindings.Clear();
        }

        internal static WriteableBitmap? TryLoadResultBitmap(string filePath)
        {
            const int maxAttempts = 51;
            const int retryDelayMilliseconds = 100;

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    // Allow other readers, but deny writers so a partially written PNG is never decoded.
                    using FileStream stream = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    if (Path.GetExtension(filePath).Equals(".png", StringComparison.OrdinalIgnoreCase)
                        && !HasCompletePngTrailer(stream))
                    {
                        stream.Dispose();
                        if (attempt < maxAttempts)
                        {
                            Thread.Sleep(retryDelayMilliseconds);
                            continue;
                        }

                        log.Warn($"结果 PNG 尚未写入完整: {filePath}");
                        return null;
                    }

                    BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    if (decoder.Frames.Count == 0) return null;

                    WriteableBitmap bitmap = new(decoder.Frames[0]);
                    bitmap.Freeze();
                    return bitmap;
                }
                catch (IOException ex) when (IsFileSharingViolation(ex) && attempt < maxAttempts)
                {
                    Thread.Sleep(retryDelayMilliseconds);
                }
                catch (FileFormatException) when (attempt < maxAttempts)
                {
                    Thread.Sleep(retryDelayMilliseconds);
                }
                catch (Exception ex)
                {
                    log.Warn($"结果图像加载失败: {filePath}", ex);
                    return null;
                }
            }

            return null;
        }

        private static bool HasCompletePngTrailer(FileStream stream)
        {
            ReadOnlySpan<byte> pngEndMarker = [0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];
            if (stream.Length < pngEndMarker.Length) return false;

            Span<byte> trailer = stackalloc byte[pngEndMarker.Length];
            stream.Position = stream.Length - trailer.Length;
            stream.ReadExactly(trailer);
            stream.Position = 0;
            return trailer.SequenceEqual(pngEndMarker);
        }

        private static bool IsFileSharingViolation(IOException exception) => (exception.HResult & 0xFFFF) is 32 or 33;

        internal static (WriteableBitmap? Bitmap, int Width, int Height) LoadResultImagePresentation(KBItemMaster result,
            Func<int, IReadOnlyList<MeasureResultImgModel>>? readMeasureResults, Func<SqlSugarClient>? openHistoricalDatabase = null)
        {
            WriteableBitmap? bitmap = File.Exists(result.ResultImagFile)
                ? TryLoadResultBitmap(result.ResultImagFile)
                : null;
            if (bitmap != null)
                return (bitmap, bitmap.PixelWidth, bitmap.PixelHeight);

            if (ResultImageDimensions.IsValid(result.ImageWidth, result.ImageHeight))
                return (null, result.ImageWidth!.Value, result.ImageHeight!.Value);

            bool found = KBResultImageDimensions.TryReadFromFile(result.ResultImagFile, out int width, out int height)
                || KBResultImageDimensions.TryReadFromMeasureResults(result, out width, out height, readMeasureResults, openHistoricalDatabase);
            return found ? (null, width, height) : (null, 0, 0);
        }

        private static void PersistResultImageDimensions(KBItemMaster result, int width, int height)
        {
            try
            {
                ViewResultManager.UpdateImageDimensions(result, width, height);
            }
            catch (Exception ex)
            {
                log.Warn($"保存 KB 历史结果图像尺寸失败：resultId={result.Id}, size={width}x{height}", ex);
            }
        }

        private void ShowResultImagePlaceholder(int width, int height)
        {
            DrawingImage placeholder = _resultImagePlaceholderCache.GetOrCreate(width, height);
            if (!_resultImagePlaceholderCache.IsCurrent(ImageView.ImageShow.Source, width, height))
            {
                ImageView.Clear();
                ImageView.Config.SetImageMetadata(ImageViewPropertyKeys.Cols, width, nameof(ProjectKBWindow), LocalizedText.Get("历史结果坐标空间宽度"));
                ImageView.Config.SetImageMetadata(ImageViewPropertyKeys.Rows, height, nameof(ProjectKBWindow), LocalizedText.Get("历史结果坐标空间高度"));
                ImageView.Config.SetImageMetadata(ImageViewPropertyKeys.ImageWidth, width, nameof(ProjectKBWindow), LocalizedText.Get("历史结果图像像素宽度"));
                ImageView.Config.SetImageMetadata(ImageViewPropertyKeys.ImageHeight, height, nameof(ProjectKBWindow), LocalizedText.Get("历史结果图像像素高度"));
                ImageView.SetImageSource(placeholder, enableEditorImageServices: false, configureDefaultLayerController: false);
                ImageView.UpdateZoomAndScale();
            }
        }

        private void ClearResultImageSurface()
        {
            ClearKeyOverlayState();
            if (ImageView.ImageShow.Source != null
                || !string.IsNullOrWhiteSpace(ImageView.Config.FilePath))
            {
                ImageView.Clear();
            }
            else
            {
                ImageView.ImageShow.Clear();
            }
        }

        private void RenderKeyOverlays(KBItemMaster result)
        {
            ImageView.ImageShow.Clear();
            ClearKeyOverlayState();
            _displayedKeyResult = result;

            KBItem? brightestKey = result.Items.Where(item => item.Result).OrderByDescending(item => item.Lv).FirstOrDefault();
            KBItem? darkestKey = result.Items.Where(item => item.Result).OrderBy(item => item.Lv).FirstOrDefault();

            foreach (KBItem item in result.Items)
            {
                RectangleProperties rectangleProperties = new()
                {
                    Rect = new Rect(item.KBKeyRect.X, item.KBKeyRect.Y, item.KBKeyRect.Width, item.KBKeyRect.Height),
                    Pen = CreateDefaultKeyPen(item, darkestKey, brightestKey),
                    Brush = Brushes.Transparent,
                    Name = item.Name,
                    Id = -1
                };

                DVRectangle rectangle = new(rectangleProperties) { Tag = item };
                rectangle.Render();
                ImageView.ImageShow.AddOverlayVisual(rectangle);
                _keyVisuals[item] = rectangle;
            }
        }

        internal static Pen CreateDefaultKeyPen(KBItem item, KBItem? darkestKey, KBItem? brightestKey)
        {
            if (!item.Result) return new Pen(Brushes.Red, 10);
            if (ReferenceEquals(item, darkestKey)) return new Pen(Brushes.Violet, 10);
            if (ReferenceEquals(item, brightestKey)) return new Pen(Brushes.White, 10);
            return new Pen(Brushes.Gray, 5);
        }

        internal static Pen CreateSelectedKeyPen() => new(Brushes.Lime, 12);

        private void ImageCanvas_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_displayedKeyResult == null) return;

            Point point = e.GetPosition(ImageView.EditorContext.DrawEditorContext.DrawCanvas);
            KBItem? selectedKey = _displayedKeyResult.Items
                .Where(item => new Rect(item.KBKeyRect.X, item.KBKeyRect.Y, item.KBKeyRect.Width, item.KBKeyRect.Height).Contains(point))
                .OrderBy(item => item.KBKeyRect.Width * item.KBKeyRect.Height)
                .FirstOrDefault();

            if (selectedKey == null)
            {
                ClearLcNeighborhoodSelection();
                return;
            }

            ShowLcNeighborhoodSelection(selectedKey);
            e.Handled = true;
        }

        private void ShowLcNeighborhoodSelection(KBItem selectedKey)
        {
            if (_displayedKeyResult == null
                || !_keyVisuals.TryGetValue(selectedKey, out DVRectangle? selectedVisual)
                || selectedVisual == null) return;

            ClearLcNeighborhoodSelection();

            IReadOnlyList<KBItem> neighbors = GetDisplayedLcNeighbors(
                _displayedKeyResult,
                selectedKey,
                out Point neighborhoodCenter,
                out double radiusPixels,
                out string neighborhoodMode);

            foreach (KBItem neighbor in neighbors)
            {
                if (_keyVisuals.TryGetValue(neighbor, out DVRectangle? neighborVisual))
                {
                    neighborVisual.Pen = new Pen(Brushes.DeepSkyBlue, 10) { DashStyle = DashStyles.Dash };
                }
            }

            selectedVisual.Pen = CreateSelectedKeyPen();

            Pen circlePen = new(Brushes.DeepSkyBlue, 5) { DashStyle = DashStyles.Dash };
            CircleProperties circleProperties = new()
            {
                Center = neighborhoodCenter,
                Radius = radiusPixels,
                Pen = circlePen,
                Brush = Brushes.Transparent,
                Name = $"LC-{selectedKey.Name}"
            };

            _lcNeighborhoodCircle = new DVCircle(circleProperties);
            _lcNeighborhoodCircle.Render();
            ImageView.ImageShow.AddOverlayVisual(_lcNeighborhoodCircle);
            ImageView.ImageShow.BatchTopVisuals(
                _keyVisuals
                    .Where(pair => !ReferenceEquals(pair.Key, selectedKey))
                    .Select(pair => pair.Value)
                    .Append(selectedVisual));
            ImageView.ImageShow.ApplyLayoutScaleToVisuals();

            log.Debug($"Selected Key {selectedKey.Name}: mode={neighborhoodMode}, radius={radiusPixels:F2}px, neighbors={string.Join(",", neighbors.Select(item => item.Name))}");
        }

        private void ClearLcNeighborhoodSelection()
        {
            if (_lcNeighborhoodCircle != null)
            {
                ImageView.ImageShow.RemoveOverlayVisual(_lcNeighborhoodCircle);
                _lcNeighborhoodCircle = null;
            }

            if (_displayedKeyResult == null) return;

            KBItem? brightestKey = _displayedKeyResult.Items.Where(item => item.Result).OrderByDescending(item => item.Lv).FirstOrDefault();
            KBItem? darkestKey = _displayedKeyResult.Items.Where(item => item.Result).OrderBy(item => item.Lv).FirstOrDefault();
            foreach ((KBItem item, DVRectangle visual) in _keyVisuals)
            {
                visual.Pen = CreateDefaultKeyPen(item, darkestKey, brightestKey);
            }
            ImageView.ImageShow.ApplyLayoutScaleToVisuals();
        }

        private static IReadOnlyList<KBItem> GetDisplayedLcNeighbors(
            KBItemMaster result,
            KBItem selectedKey,
            out Point neighborhoodCenter,
            out double radiusPixels,
            out string neighborhoodMode)
        {
            if (TryGetRecordedLcNeighborhood(result, out double radiusMm, out double pixelsPerMillimeter, out radiusPixels))
            {
                neighborhoodCenter = new Point(
                    selectedKey.KBKeyRect.X + selectedKey.KBKeyRect.Width / 2d,
                    selectedKey.KBKeyRect.Y + selectedKey.KBKeyRect.Height / 2d);
                neighborhoodMode = $"CenterDistance/{radiusMm:F2}mm/{pixelsPerMillimeter:F4}px-per-mm";
                return GetLcNeighbors(result.Items, selectedKey, radiusPixels);
            }

            double centerX = selectedKey.KBKeyRect.X + selectedKey.KBKeyRect.Width / 2;
            double centerY = selectedKey.KBKeyRect.Y + selectedKey.KBKeyRect.Height / 2;
            double legacyRadiusPixels = selectedKey.KBKeyRect.Width + LegacyLcNeighborhoodPaddingPixels;
            neighborhoodCenter = new Point(centerX, centerY);
            radiusPixels = legacyRadiusPixels;
            neighborhoodMode = "Legacy/WholeRectangle/KeyWidth+300px";
            return result.Items
                .Where(candidate => !ReferenceEquals(candidate, selectedKey) && IsRectInCircle(candidate, centerX, centerY, legacyRadiusPixels))
                .ToList();
        }

        private static string GetLcNeighborhoodDescription(KBItemMaster result)
        {
            return TryGetRecordedLcNeighborhood(result, out double radiusMm, out double pixelsPerMillimeter, out double radiusPixels)
                ? $"中心距 ≤ {radiusMm:F2} mm ({radiusPixels:F2} px，标定 {pixelsPerMillimeter:F4} px/mm)"
                : "旧版：整键位于键宽 + 300 px 圆内";
        }

        private static bool TryGetRecordedLcNeighborhood(KBItemMaster result, out double radiusMm, out double pixelsPerMillimeter, out double radiusPixels)
        {
            radiusMm = result.KeyLcNeighborhoodRadiusMm ?? 0;
            pixelsPerMillimeter = result.KeyLcPixelsPerMillimeter ?? 0;
            radiusPixels = 0;
            if (result.KeyLcNeighborhoodVersion != CenterDistanceLcNeighborhoodVersion
                || !double.IsFinite(radiusMm)
                || radiusMm <= 0
                || !double.IsFinite(pixelsPerMillimeter)
                || pixelsPerMillimeter <= 0)
            {
                return false;
            }

            radiusPixels = radiusMm * pixelsPerMillimeter;
            return double.IsFinite(radiusPixels) && radiusPixels > 0;
        }

        private void ClearKeyOverlayState()
        {
            _displayedKeyResult = null;
            _lcNeighborhoodCircle = null;
            _keyVisuals.Clear();
        }


        private void listView1_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {

        }

        private void BuildListViewContextMenu()
        {
            var openFolderCommand = new RelayCommand(
                _ => ContextMenu_OpenFolderAndSelectFile(),
                _ => listView1.SelectedItem is KBItemMaster item && File.Exists(item.ResultImagFile));
            var flowExecutionAnalysisCommand = new RelayCommand(
                _ => ContextMenu_FlowExecutionAnalysis(),
                _ => listView1.SelectedItem is KBItemMaster item && item.BatchId > 0);

            var contextMenu = new ContextMenu();
            contextMenu.Items.Add(new MenuItem() { Command = ApplicationCommands.Delete });
            contextMenu.Items.Add(new MenuItem() { Command = ApplicationCommands.Copy, Header = LocalizedText.Get("复制") });
            contextMenu.Items.Add(new MenuItem() { Command = ViewResultManager.SaveCommand, Header = LocalizedText.Get("重新导出 LV CSV...") });
            contextMenu.Items.Add(new MenuItem() { Command = ViewResultManager.SaveLcCommand, Header = LocalizedText.Get("重新导出 LC CSV...") });
            contextMenu.Items.Add(new Separator());
            contextMenu.Items.Add(new MenuItem() { Command = openFolderCommand, Header = "OpenFolderAndSelectFile" });
            contextMenu.Items.Add(new MenuItem() { Command = flowExecutionAnalysisCommand, Header = LocalizedText.Get("流程分析") });
            contextMenu.Opened += (s, e) => CommandManager.InvalidateRequerySuggested();

            listView1.PreviewMouseRightButtonDown += (s, e) =>
            {
                var element = listView1.InputHitTest(e.GetPosition(listView1)) as DependencyObject;
                while (element != null && element is not ListViewItem)
                    element = VisualTreeHelper.GetParent(element);

                if (element is ListViewItem targetItem)
                    targetItem.IsSelected = true;
            };
            listView1.ContextMenu = contextMenu;
        }

        private void ContextMenu_OpenFolderAndSelectFile()
        {
            if (listView1.SelectedItem is KBItemMaster item && !string.IsNullOrWhiteSpace(item.ResultImagFile))
                PlatformHelper.OpenFolderAndSelectFile(item.ResultImagFile);
        }

        private void ContextMenu_FlowExecutionAnalysis()
        {
            MeasureBatchModel? batch = GetSelectedMeasureBatch();
            if (batch == null)
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), LocalizedText.Get("找不到批次号，请检查流程配置"), "ColorVision");
                return;
            }

            var window = new FlowExecutionAnalysisWindow(batch)
            {
                Owner = Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            window.Show();
        }

        private MeasureBatchModel? GetSelectedMeasureBatch() => ResolveAnalysisBatch(
            listView1.SelectedItem as KBItemMaster, id => BatchResultMasterDao.Instance.GetById(id));

        internal static MeasureBatchModel? ResolveAnalysisBatch(KBItemMaster? result, Func<int, MeasureBatchModel?> readBatch)
        {
            if (result is not { BatchId: > 0 } || string.IsNullOrWhiteSpace(result.Code))
                return null;

            MeasureBatchModel? batch = readBatch(result.BatchId);
            // The local analysis store uses the full batch code as the run's serial number.
            return batch?.Id == result.BatchId && string.Equals(batch.Code, result.Code, StringComparison.Ordinal) ? batch : null;
        }

        private void ContextMenu_Opened(object sender, RoutedEventArgs e)
        {

        }

        private void GridViewColumnSort(object sender, RoutedEventArgs e)
        {

        }

        private void SNtextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {

        }

        private void SNtextBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
            }
        }

        private void Button_Click(object sender, RoutedEventArgs e)
        {
            if (!AuthManager.RequireAdmin(this)) return;

            new TestWindow().Show();
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            _lifetimeCancellation.Cancel();
            _flowGraphRefresh.Close();

            Interlocked.Increment(ref _resultImageRequestId);
            DetachResultListView(listView1, listView1_SelectionChanged);
            ImageView.EditorContext.DrawEditorContext.DrawCanvas.PreviewMouseLeftButtonDown -= ImageCanvas_PreviewMouseLeftButtonDown;
            ClearKeyOverlayState();
            ProjectKBConfig.Instance.SNChanged -= Instance_SNChanged;
            DebounceTimer.Cancel("KBUploadSN");
            UnsubscribeModbusStatus();
            ImageView.Dispose();
            if (flowControl != null)
            {
                flowControl.FlowCompleted -= FlowControl_FlowCompleted;
                flowControl.Stop();
            }
            _flowNodeExecutionRecorder.Dispose();
            flowEngine?.Dispose();
            STNodeEditorMain?.Dispose();
            timer?.Dispose();
            logOutput?.Dispose();
            logOutput = null;
            this.DisposeTimedButtonOperations();
            DataContext = null;
            GC.SuppressFinalize(this);
        }

        private void Instance_SNChanged(object? sender, string serialNumber)
        {
            _mesWip.InputChanged(serialNumber);
            if (SummaryManager.GetInstance().LoadError == null && Summary.AutoUploadSN && !string.IsNullOrWhiteSpace(serialNumber))
                DebounceTimer.AddOrResetTimerDispatcher("KBUploadSN", 500, () => _ = UploadSNAsync(serialNumber, automatic: true));
        }

        private bool RejectConfigurationError(string? error)
        {
            if (error == null) return false;
            ExecutionStatus.Status = FlowExecutionStatusInfo.Notice(error, isError: true);
            return true;
        }

        private bool _isUploadingSn;
        private string? _queuedAutomaticUploadSn;

        private async Task UploadSNAsync(string serialNumber, bool automatic)
        {
            var config = ProjectKBConfig.Instance;
            if (_isDisposed || config.SN != serialNumber || RejectConfigurationError(SummaryManager.GetInstance().LoadError)
                || (automatic && (!Summary.AutoUploadSN || config.SNlocked)))
                return;
            if (_isUploadingSn)
            {
                if (automatic)
                    _queuedAutomaticUploadSn = serialNumber;
                return;
            }

            string stage = Summary.Stage;
            var check = _mesWip.BeginCheck(serialNumber, stage);
            if (!Summary.UseMes)
            {
                check.MarkNotRequested();
                config.SNlocked = true;
                return;
            }

            _isUploadingSn = true;
            try
            {
                log.Info($"CheckWIP Stage{stage},SN:{serialNumber}");
                string result = await Task.Run(() =>
                {
                    lock (MesCallGate)
                        return MesDll.PtrToString(MesDll.CheckWIP(stage, serialNumber));
                });
                log.Info("CheckWIP Stage result" + result);
                if (_isDisposed)
                    return;

                check.Complete(result);
                if (!Summary.UseMes || !_mesWip.IsCurrentInputCheck(check, Summary.Stage))
                    return;

                if (check.IsApproved)
                    config.SNlocked = true;
                else
                {
                    MessageBox.Show(Application.Current.GetActiveWindow(), result, "CheckWIP Stage Fail");
                    SNtextBox.Focus();
                    SNtextBox.SelectAll();
                }
            }
            catch (Exception ex)
            {
                check.Fail(ex.Message);
                log.Error("CheckWIP 调用失败", ex);
            }
            finally
            {
                _isUploadingSn = false;
                if (_queuedAutomaticUploadSn is string queuedSerialNumber)
                {
                    _queuedAutomaticUploadSn = null;
                    _ = UploadSNAsync(queuedSerialNumber, automatic: true);
                }
            }
        }

        private async void UploadSN_Click(object sender, RoutedEventArgs e)
        {
            if (_isUploadingSn)
            {
                MessageBox.Show(LocalizedText.Get("上一次上传还未完成"));
                return;
            }
            await UploadSNAsync(ProjectKBConfig.Instance.SN, automatic: false);
        }

        public ObservableCollection<ISearch> Searches { get; set; } = new ObservableCollection<ISearch>();
        public List<ISearch> filteredResults { get; set; } = new List<ISearch>();

        private readonly char[] Chars = new[] { ' ' };
        private void Searchbox_GotFocus(object sender, RoutedEventArgs e)
        {
            Searches.Clear();

            foreach (var item in ProjectKBConfig.Instance.TemplateItemSource)
            {
                ISearch search = new SearchMeta
                {
                    Header = item.Key,
                    GuidId = item.Key,
                    Command = new RelayCommand(a =>
                    {
                        FlowTemplate.Text = item.Key;
                    })
                };
                Searches.Add(search);

            }
        }

        private void Searchbox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (sender is TextBox textBox)
            {
                string searchtext = textBox.Text;
                if (string.IsNullOrWhiteSpace(searchtext))
                {
                    filteredResults = new List<ISearch>();
                    ListViewSearch.ItemsSource = null;
                    ListViewSearch.SelectedIndex = -1;
                    SearchPopup.IsOpen = false;
                }
                else
                {
                    var keywords = searchtext.Split(Chars, StringSplitOptions.RemoveEmptyEntries);

                    filteredResults = Searches
                        .OfType<ISearch>()
                        .Where(template => keywords.All(keyword =>
                            (!string.IsNullOrEmpty(template.Header) && template.Header.Contains(keyword, StringComparison.OrdinalIgnoreCase)) ||
                            (template.GuidId != null && template.GuidId.ToString().Contains(keyword, StringComparison.OrdinalIgnoreCase))
                        ))
                        .ToList();

                    ListViewSearch.ItemsSource = filteredResults;
                    if (filteredResults.Count > 0)
                    {
                        ListViewSearch.SelectedIndex = 0;
                        SearchPopup.IsOpen = true;
                    }
                    else
                    {
                        ListViewSearch.SelectedIndex = -1;
                        SearchPopup.IsOpen = false;
                    }
                }
            }
        }

        private void ExecuteSelectedSearchResult()
        {
            int selectedIndex = ListViewSearch.SelectedIndex;
            if (selectedIndex < 0 || selectedIndex >= filteredResults.Count)
                return;

            ISearch selectedSearch = filteredResults[selectedIndex];
            Searchbox.Text = string.Empty;
            SearchPopup.IsOpen = false;
            selectedSearch.Command?.Execute(this);
        }

        private void Searchbox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Enter)
            {
                e.Handled = true;
                ExecuteSelectedSearchResult();
            }
            if (e.Key == System.Windows.Input.Key.Up)
            {
                e.Handled = true;
                if (ListViewSearch.SelectedIndex > 0)
                {
                    ListViewSearch.SelectedIndex -= 1;
                    ListViewSearch.ScrollIntoView(filteredResults[ListViewSearch.SelectedIndex]);
                }
            }
            if (e.Key == System.Windows.Input.Key.Down)
            {
                e.Handled = true;
                if (ListViewSearch.SelectedIndex < filteredResults.Count - 1)
                {
                    ListViewSearch.SelectedIndex += 1;
                    ListViewSearch.ScrollIntoView(filteredResults[ListViewSearch.SelectedIndex]);
                }
            }
            if (e.Key == System.Windows.Input.Key.Escape)
            {
                e.Handled = true;
                SearchPopup.IsOpen = false;
            }
        }

        private void ListViewSearch_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ExecuteSelectedSearchResult();
        }

        private void UnSNlocked_Click(object sender, RoutedEventArgs e)
        {
            ProjectKBConfig.Instance.SNlocked = false;
        }
    }
}
