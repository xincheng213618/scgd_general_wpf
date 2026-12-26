using LocalizedText = global::ColorVision.Engine.EngineLocalization;
using ColorVision.Database;
using ColorVision.Themes;
using FlowEngineLib;
using log4net;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.Engine.FlowProcessing.Diagnostics
{
    internal readonly record struct FlowRunNavigationItem(
        int BatchId,
        string SerialNumber,
        DateTime ExecutedTime,
        int? RunRecordId = null);

    public partial class FlowExecutionAnalysisWindow : Window
    {
        private const long SlowNodeThresholdMs = 30000;
        private static readonly ILog log = LogManager.GetLogger(typeof(FlowExecutionAnalysisWindow));
        private readonly FlowAnalysisDataSource _dataSource;
        private readonly MeasureBatchModel? _initialBatch;
        private readonly int? _initialBatchId;
        private readonly int? _initialRunRecordId;
        private readonly int? _initialRecordId;
        private readonly string? _initialSerialNumber;
        private readonly string? _initialNodeId;
        private readonly string? _initialNodeName;
        private readonly FlowIdentity? _initialFlowIdentity;
        private readonly Func<FlowNodeRecord, bool>? _focusFlowNode;
        internal Func<FlowIncidentDetail, bool>? FocusIncidentNode { get; set; }
        private IReadOnlyList<FlowRunNavigationItem> _allRuns = Array.Empty<FlowRunNavigationItem>();
        private IReadOnlyList<FlowRunNavigationItem> _sameFlowRuns = Array.Empty<FlowRunNavigationItem>();
        private FlowExecutionAnalysisSession? _session;
        private FlowAnalysisNavigationState? _currentState;
        private int _currentAllRunIndex = -1;
        private int _currentSameFlowRunIndex = -1;
        private int _loadVersion;
        private bool _isClearingAnalysisRecords;
        private bool _isLoading;
        private bool _isNavigationLoading;
        private CancellationTokenSource? _loadCancellation;

        public FlowExecutionAnalysisWindow()
            : this(null, null, null, null, null, null, null)
        {
        }

        public FlowExecutionAnalysisWindow(MeasureBatchModel batch)
            : this(batch, null, null, null, null, null, null)
        {
        }

        public FlowExecutionAnalysisWindow(string databasePath, string sourceLabel, int batchId, string serialNumber)
            : this(null, batchId, serialNumber, null, null, null, null, new FlowAnalysisDataSource(databasePath ?? throw new ArgumentNullException(nameof(databasePath)), sourceLabel))
        {
        }

        internal FlowExecutionAnalysisWindow(Func<FlowNodeRecord, bool> focusFlowNode, FlowAnalysisDataSource? dataSource = null)
            : this(null, null, null, null, null, null, focusFlowNode, dataSource)
        {
        }

        internal FlowExecutionAnalysisWindow(MeasureBatchModel batch, Func<FlowNodeRecord, bool> focusFlowNode)
            : this(batch, null, null, null, null, null, focusFlowNode)
        {
        }

        internal FlowExecutionAnalysisWindow(
            FlowIdentity flowIdentity,
            Func<FlowNodeRecord, bool> focusFlowNode,
            FlowAnalysisDataSource? dataSource = null)
            : this(null, null, null, null, null, flowIdentity, focusFlowNode, dataSource)
        {
        }

        internal FlowExecutionAnalysisWindow(
            string nodeId,
            string? nodeName,
            Func<FlowNodeRecord, bool>? focusFlowNode,
            FlowAnalysisDataSource? dataSource = null)
            : this(null, null, null, nodeId, nodeName, null, focusFlowNode, dataSource)
        {
        }

        internal FlowExecutionAnalysisWindow(
            int batchId,
            string? serialNumber,
            string? nodeId,
            FlowAnalysisDataSource? dataSource = null,
            int? runRecordId = null,
            int? nodeRecordId = null)
            : this(
                null,
                batchId,
                serialNumber,
                nodeId,
                null,
                null,
                null,
                dataSource,
                runRecordId,
                nodeRecordId)
        {
        }

        private FlowExecutionAnalysisWindow(
            MeasureBatchModel? batch,
            int? batchId,
            string? serialNumber,
            string? initialNodeId,
            string? initialNodeName,
            FlowIdentity? initialFlowIdentity,
            Func<FlowNodeRecord, bool>? focusFlowNode,
            FlowAnalysisDataSource? dataSource = null,
            int? runRecordId = null,
            int? nodeRecordId = null)
        {
            _dataSource = dataSource ?? new FlowAnalysisDataSource();
            _initialBatch = batch;
            _initialBatchId = batchId;
            _initialRunRecordId = runRecordId;
            _initialRecordId = nodeRecordId;
            _initialSerialNumber = serialNumber;
            _initialNodeId = initialNodeId;
            _initialNodeName = initialNodeName;
            _initialFlowIdentity = initialFlowIdentity;
            _focusFlowNode = focusFlowNode;
            InitializeComponent();
            Visibility maintenanceVisibility = _dataSource.IsReadOnly ? Visibility.Collapsed : Visibility.Visible;
            IncidentRecordsButton.Visibility = maintenanceVisibility;
            MaintenanceButton.Visibility = maintenanceVisibility;
            DatabaseCleanupMenuItem.Visibility = maintenanceVisibility;
            ClearAllRecordsMenuItem.Visibility = maintenanceVisibility;
            this.ApplyCaption();
        }

        private async void Window_Initialized(object sender, EventArgs e)
        {
            var (loadVersion, cancellationToken) = BeginLoad();
            SetLoading(true);
            try
            {
                var initial = await Task.Run(() =>
                {
                    WriteFlushResult flush = FlushWrites();
                    cancellationToken.ThrowIfCancellationRequested();
                    return (Selection: ResolveInitialRun(cancellationToken), Flush: flush);
                }, cancellationToken);
                if (loadVersion != _loadVersion)
                    return;

                InitialRunSelection selection = initial.Selection;
                if (!selection.BatchId.HasValue)
                {
                    ShowEmptyPage(
                        EngineLocalization.Get("还没有流程执行记录"),
                        EngineLocalization.Get("执行一次流程后，这里会显示节点耗时、执行时序和消息追踪。"));
                    return;
                }

                await LoadRunAsync(
                    selection.BatchId.Value,
                    selection.SerialNumber,
                    selection.InitialRecordId,
                    useInitialNodeFallback: true,
                    initialFlush: initial.Flush,
                    runRecordId: selection.RunRecordId);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (loadVersion == _loadVersion)
                    ShowLoadError(ex);
            }
            finally
            {
                if (loadVersion == _loadVersion)
                    SetLoading(false);
            }
        }

        private InitialRunSelection ResolveInitialRun(CancellationToken cancellationToken)
        {
            if (_initialBatchId is > 0 || (_initialBatchId == 0 && _initialRunRecordId is > 0))
            {
                return new InitialRunSelection(_initialBatchId, _initialSerialNumber ?? string.Empty, _initialRecordId, _initialRunRecordId);
            }

            FlowNodeRecord? requestedNodeRecord = null;
            if (!string.IsNullOrWhiteSpace(_initialNodeId))
                requestedNodeRecord = _dataSource.GetLastByNodeId(_initialNodeId);

            if (_initialBatch?.Id > 0)
            {
                string serialNumber = ResolveBatchSerialNumber(_initialBatch, requestedNodeRecord);
                return new InitialRunSelection(
                    _initialBatch.Id,
                    serialNumber,
                    requestedNodeRecord?.Id);
            }

            if (_initialFlowIdentity is FlowIdentity flowIdentity)
            {
                IReadOnlyList<FlowRunNavigationItem> runs = LoadFlowRunOrder(
                    _dataSource.GetFlowRuns(flowIdentity), cancellationToken);
                if (runs.Count == 0)
                    return new InitialRunSelection(null, string.Empty, null);

                FlowRunNavigationItem latestRun = runs[^1];
                return new InitialRunSelection(latestRun.BatchId, latestRun.SerialNumber, null, latestRun.RunRecordId);
            }

            FlowNodeRecord? runRecord =
                requestedNodeRecord ?? _dataSource.GetLatestRecord();
            if (string.IsNullOrWhiteSpace(_initialNodeId))
            {
                FlowRunRecord? latestJournal = _dataSource.GetRecentJournalRuns(1).FirstOrDefault();
                if (latestJournal?.NodeBatchId is int batchId
                    && (runRecord == null || latestJournal.CompletedTime >= runRecord.StartTime))
                {
                    return new InitialRunSelection(batchId, NormalizeRunSerialNumber(latestJournal.SerialNumber),
                        null, latestJournal.Id);
                }
            }
            return runRecord == null
                ? new InitialRunSelection(null, string.Empty, null)
                : new InitialRunSelection(
                    runRecord.BatchId,
                    runRecord.SerialNumber ?? string.Empty,
                    requestedNodeRecord?.Id);
        }

        internal static string ResolveBatchSerialNumber(
            MeasureBatchModel batch,
            FlowNodeRecord? fallbackRecord = null)
        {
            return batch.Code
                ?? batch.Name
                ?? fallbackRecord?.SerialNumber
                ?? string.Empty;
        }

        private async Task LoadRunAsync(
            int batchId,
            string? serialNumber,
            int? preferredRecordId,
            bool useInitialNodeFallback = false,
            WriteFlushResult? initialFlush = null,
            int? runRecordId = null)
        {
            var (loadVersion, cancellationToken) = BeginLoad();
            var loadTimer = Stopwatch.StartNew();
            _isNavigationLoading = true;
            _allRuns = Array.Empty<FlowRunNavigationItem>();
            _sameFlowRuns = Array.Empty<FlowRunNavigationItem>();
            _currentAllRunIndex = -1;
            _currentSameFlowRunIndex = -1;
            AnalysisFrame.Content = null; // Unload deferred work belonging to the previous page.
            SetLoading(true);
            try
            {
                var result = await Task.Run(() =>
                {
                    WriteFlushResult flush = initialFlush ?? FlushWrites();
                    cancellationToken.ThrowIfCancellationRequested();
                    var queryTimer = Stopwatch.StartNew();
                    var (records, messages, run, events) = _dataSource.GetRunDetails(batchId, serialNumber, runRecordId, preferredRecordId);
                    return (
                        Flush: flush,
                        QueryMs: queryTimer.Elapsed.TotalMilliseconds,
                        Records: records,
                        Messages: messages,
                        Run: run,
                        Events: events);
                }, cancellationToken);

                if (loadVersion != _loadVersion)
                    return;

                string effectiveSerial = NormalizeRunSerialNumber(serialNumber);
                MeasureBatchModel? batch = _initialBatch?.Id == batchId
                    && (string.IsNullOrWhiteSpace(effectiveSerial)
                        || string.Equals(_initialBatch.Name, effectiveSerial, StringComparison.Ordinal)
                        || string.Equals(_initialBatch.Code, effectiveSerial, StringComparison.Ordinal))
                    ? _initialBatch
                    : null;

                var pageTimer = Stopwatch.StartNew();
                var session = new FlowExecutionAnalysisSession(
                    batchId,
                    effectiveSerial,
                    batch,
                    result.Run,
                    result.Records,
                    result.Messages,
                    result.Events,
                    _dataSource.IsReadOnly ? result.Records.Select(record => record.EndTime ?? record.StartTime).DefaultIfEmpty(DateTime.MinValue).Max() : DateTime.Now,
                    SlowNodeThresholdMs,
                    _dataSource);

                _session = session;
                _currentState = null;
                UpdateNavigationButtons();

                if (session.Records.Count == 0)
                {
                    string? recordedFailure = GetRecordedRunFailure(result.Run, result.Events);
                    bool keepCurrentRun = result.Run != null;
                    ShowEmptyPage(
                        EngineLocalization.Format($"Batch {batchId} 没有节点记录"),
                        recordedFailure ?? (result.Flush.Completed
                            ? EngineLocalization.Get("该批次可能来自旧版本，或没有执行到可记录节点。")
                            : EngineLocalization.Get("节点记录仍在写入，请稍后点击刷新。")),
                        keepCurrentRun: keepCurrentRun);
                    if (!keepCurrentRun)
                        return;
                }
                else
                {
                    FlowAnalysisNavigationState overviewState = new FlowAnalysisNavigationState(
                        FlowAnalysisPageKind.Overview,
                        session.BatchId,
                        session.SerialNumber);
                    FlowNodeRecord? preferredRecord = session.FindRecord(preferredRecordId)
                        ?? (useInitialNodeFallback ? FindInitialNodeRecord() : null);
                    NavigateTo(preferredRecord != null ? CreateNodeState(preferredRecord) : overviewState);
                }

                double pageMs = pageTimer.Elapsed.TotalMilliseconds;
                double currentMs = loadTimer.Elapsed.TotalMilliseconds;
                SetLoading(false);
                // The current page is usable before any history query starts.
                _ = LoadNavigationAsync(loadVersion, cancellationToken, session,
                    result.Flush, result.QueryMs, pageMs, currentMs);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (loadVersion == _loadVersion)
                    ShowLoadError(ex);
            }
            finally
            {
                if (loadVersion == _loadVersion)
                    SetLoading(false);
            }
        }

        private async Task LoadNavigationAsync(int loadVersion, CancellationToken cancellationToken,
            FlowExecutionAnalysisSession session, WriteFlushResult flush, double queryMs, double pageMs, double currentMs)
        {
            try
            {
                await Dispatcher.Yield(DispatcherPriority.Background);
                cancellationToken.ThrowIfCancellationRequested();
                var result = await Task.Run(() =>
                {
                    // One summary per opened/refreshed run; logging cannot delay the current page.
                    log.Info($"[FlowAnalysisLoad] batch={session.BatchId} source={(_dataSource.IsReadOnly ? "offline" : "live")} nodes={session.Records.Count} messages={session.Messages.Count} flushCompleted={flush.Completed} flushMs={flush.ElapsedMs:F1} queryMs={queryMs:F1} pageMs={pageMs:F1} currentLoadMs={currentMs:F1}");
                    var historyTimer = Stopwatch.StartNew();
                    List<FlowRunNavigationSummary> recentRuns = _dataSource.GetRecentRunSummaries(500, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    List<FlowRunRecord> journalRuns = _dataSource.GetRecentJournalRuns(500);
                    if (session.Run != null)
                        journalRuns.Add(session.Run);
                    cancellationToken.ThrowIfCancellationRequested();
                    IReadOnlyList<FlowRunNavigationItem> allRuns = BuildAllFlowRunOrder(journalRuns,
                        recentRuns.Concat(session.Records.Select(record => new FlowRunNavigationSummary(
                            record.BatchId, record.SerialNumber, record.StartTime, record.Id))));
                    IReadOnlyList<FlowRunNavigationItem> sameFlowRuns = LoadFlowRunOrder(
                        _dataSource.GetSameFlowRuns(session), cancellationToken);
                    log.Debug($"[FlowAnalysisNavigation] batch={session.BatchId} historyMs={historyTimer.Elapsed.TotalMilliseconds:F1} allRuns={allRuns.Count} sameFlowRuns={sameFlowRuns.Count}");
                    return (AllRuns: allRuns, SameFlowRuns: sameFlowRuns);
                }, cancellationToken);
                if (loadVersion != _loadVersion)
                    return;

                _allRuns = result.AllRuns;
                _sameFlowRuns = result.SameFlowRuns;
                _currentAllRunIndex = FindCurrentRunIndex(_allRuns, session.BatchId, session.SerialNumber, session.Run?.Id);
                _currentSameFlowRunIndex = FindCurrentRunIndex(_sameFlowRuns, session.BatchId, session.SerialNumber, session.Run?.Id);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                log.Warn($"加载流程分析历史导航失败，Batch {session.BatchId} 的当前页面仍可查看。", ex);
            }
            finally
            {
                if (loadVersion == _loadVersion)
                {
                    _isNavigationLoading = false;
                    UpdateNavigationButtons();
                }
            }
        }

        private (int Version, CancellationToken Token) BeginLoad()
        {
            _loadCancellation?.Cancel();
            _loadCancellation?.Dispose();
            _loadCancellation = new CancellationTokenSource();
            _isNavigationLoading = false;
            return (++_loadVersion, _loadCancellation.Token);
        }

        private WriteFlushResult FlushWrites()
        {
            var timer = Stopwatch.StartNew();
            bool completed = _dataSource.FlushPendingWrites(TimeSpan.FromSeconds(5));
            return new WriteFlushResult(completed, timer.Elapsed.TotalMilliseconds);
        }

        private void ShowLoadError(Exception exception)
        {
            log.Warn("加载流程执行分析失败。", exception);
            ShowEmptyPage(EngineLocalization.Get("流程分析"), exception.Message);
        }

        private static string? GetRecordedRunFailure(FlowRunRecord? run, IReadOnlyList<FlowExecutionEvent> events)
        {
            string? statusKey = GetTerminalFailureStatusKey(run?.Status);
            if (statusKey == null)
                return null;

            string status = EngineLocalization.Get(statusKey);
            string? reason = events.LastOrDefault(item =>
                (item.EventType is "RunEndedBeforeFinalization" or "RunRecovered")
                && !string.IsNullOrWhiteSpace(item.Message))?.Message;
            return reason == null ? status : $"{status} · {reason}";
        }

        private static string? GetTerminalFailureStatusKey(FlowStatus? status) => status switch
        {
            FlowStatus.Failed => "失败",
            FlowStatus.Canceled => "已取消",
            FlowStatus.OverTime => "已超时",
            _ => null,
        };

        private readonly record struct WriteFlushResult(bool Completed, double ElapsedMs);

        private FlowNodeRecord? FindInitialNodeRecord()
        {
            if (_session == null)
                return null;

            if (!string.IsNullOrWhiteSpace(_initialNodeId))
            {
                FlowNodeRecord? byId = _session.Records
                    .OrderByDescending(item => item.StartTime)
                    .FirstOrDefault(item =>
                        string.Equals(item.NodeId, _initialNodeId, StringComparison.Ordinal));
                if (byId != null)
                    return byId;
            }

            if (string.IsNullOrWhiteSpace(_initialNodeName))
                return null;

            return _session.Records
                .OrderByDescending(item => item.StartTime)
                .FirstOrDefault(item =>
                    string.Equals(item.NodeName, _initialNodeName, StringComparison.Ordinal));
        }

        private void NavigateTo(FlowAnalysisNavigationState target)
        {
            if (_session == null
                || target.BatchId != _session.BatchId
                || !string.Equals(target.SerialNumber, _session.SerialNumber, StringComparison.Ordinal))
            {
                return;
            }

            _currentState = target;
            ExportButton.IsEnabled = target.PageKind != FlowAnalysisPageKind.Comparison;
            RenderCurrentPage();
            UpdateNavigationButtons();
        }

        private void RenderCurrentPage()
        {
            if (_session == null || !_currentState.HasValue)
                return;

            FlowAnalysisNavigationState state = _currentState.Value;
            switch (state.PageKind)
            {
                case FlowAnalysisPageKind.Overview:
                    AnalysisFrame.Content = new FlowExecutionOverviewPage(
                        _session,
                        record => NavigateTo(CreateNodeState(record)),
                        OpenNodeComparison,
                        LocateFlowNode,
                        messageId => NavigateTo(CreateMessageState(null, messageId)),
                        _focusFlowNode != null);
                    UpdateHeader("流程概览", BuildRunSubtitle(_session));
                    break;

                case FlowAnalysisPageKind.Node:
                    FlowNodeRecord? record = _session.FindRecord(state.RecordId);
                    if (record == null)
                    {
                        NavigateTo(
                            new FlowAnalysisNavigationState(
                                FlowAnalysisPageKind.Overview,
                                _session.BatchId,
                                _session.SerialNumber));
                        return;
                    }

                    AnalysisFrame.Content = new FlowNodeAnalysisPage(
                        _session,
                        record,
                        _focusFlowNode != null,
                        adjacent => NavigateTo(CreateNodeState(adjacent)),
                        NavigateToHistoryRecord,
                        OpenNodeComparison,
                        LocateFlowNode,
                        (scope, messageId) => NavigateTo(CreateMessageState(scope, messageId)),
                        () => NavigateTo(
                            new FlowAnalysisNavigationState(
                                FlowAnalysisPageKind.Overview,
                                _session.BatchId,
                                _session.SerialNumber)));
                    UpdateHeader("节点分析", BuildRunSubtitle(_session));
                    break;

                case FlowAnalysisPageKind.Comparison:
                    FlowNodeRecord? comparisonRecord = _session.FindRecord(state.RecordId);
                    if (comparisonRecord == null) return;
                    AnalysisFrame.Content = new FlowNodeComparisonPage(_session, comparisonRecord,
                        () => NavigateTo(CreateNodeState(comparisonRecord)));
                    UpdateHeader("跨批次比对", BuildRunSubtitle(_session));
                    break;

                case FlowAnalysisPageKind.Messages:
                    FlowNodeRecord? scopeRecord = _session.FindRecord(state.RecordId);
                    AnalysisFrame.Content = new FlowMessageAnalysisPage(
                        _session,
                        scopeRecord,
                        state.MessageId,
                        linkedRecord => NavigateTo(CreateNodeState(linkedRecord)),
                        () => NavigateTo(
                            new FlowAnalysisNavigationState(
                                FlowAnalysisPageKind.Overview,
                                _session.BatchId,
                                _session.SerialNumber)));
                    UpdateHeader("消息追踪", BuildRunSubtitle(_session));
                    break;
            }
        }

        private async void NavigateToHistoryRecord(FlowNodeRecord historyRecord)
        {
            try
            {
                await LoadRunAsync(
                    historyRecord.BatchId,
                    historyRecord.SerialNumber,
                    historyRecord.Id);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    EngineLocalization.Format($"切换到该次执行失败：{ex.Message}"),
                    "ColorVision",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        private FlowAnalysisNavigationState CreateNodeState(FlowNodeRecord record)
        {
            if (_session == null)
                return default;

            return new FlowAnalysisNavigationState(
                FlowAnalysisPageKind.Node,
                _session.BatchId,
                _session.SerialNumber,
                record.Id);
        }

        private void OpenNodeComparison(FlowNodeRecord record)
        {
            if (_session == null) return;
            NavigateTo(new FlowAnalysisNavigationState(FlowAnalysisPageKind.Comparison,
                _session.BatchId, _session.SerialNumber, record.Id));
        }

        private FlowAnalysisNavigationState CreateMessageState(
            FlowNodeRecord? scopeRecord,
            int? messageId)
        {
            if (_session == null)
                return default;

            return new FlowAnalysisNavigationState(
                FlowAnalysisPageKind.Messages,
                _session.BatchId,
                _session.SerialNumber,
                scopeRecord?.Id,
                messageId);
        }

        private void LocateFlowNode(FlowNodeRecord record)
        {
            if (_focusFlowNode == null)
                return;

            if (!_focusFlowNode(record))
            {
                MessageBox.Show(
                    this,
                    EngineLocalization.Get("当前流程图中没有找到这个节点。历史记录可能来自另一个流程模板。"),
                    "ColorVision",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }

        private async void PreviousSameFlowRunButton_Click(object sender, RoutedEventArgs e)
        {
            await SwitchSameFlowRunAsync(-1);
        }

        private async void NextSameFlowRunButton_Click(object sender, RoutedEventArgs e)
        {
            await SwitchSameFlowRunAsync(1);
        }

        private async Task SwitchSameFlowRunAsync(int direction)
        {
            if (_session == null || _isLoading)
                return;

            int targetIndex = FindAdjacentRunIndex(
                _sameFlowRuns,
                _session.BatchId,
                _session.SerialNumber,
                direction,
                _session.Run?.Id);
            if (targetIndex < 0)
                return;

            FlowRunNavigationItem targetRun = _sameFlowRuns[targetIndex];
            try
            {
                await LoadRunAsync(targetRun.BatchId, targetRun.SerialNumber, null, runRecordId: targetRun.RunRecordId);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    EngineLocalization.Format($"切换相同流程执行记录失败：{ex.Message}"),
                    "ColorVision",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        private async void PreviousRunButton_Click(object sender, RoutedEventArgs e)
        {
            await SwitchFlowRunAsync(-1);
        }

        private async void NextRunButton_Click(object sender, RoutedEventArgs e)
        {
            await SwitchFlowRunAsync(1);
        }

        private async Task SwitchFlowRunAsync(int direction)
        {
            if (_session == null || _isLoading)
                return;

            int targetIndex = FindAdjacentRunIndex(
                _allRuns,
                _session.BatchId,
                _session.SerialNumber,
                direction,
                _session.Run?.Id);
            if (targetIndex < 0)
                return;

            FlowRunNavigationItem targetRun = _allRuns[targetIndex];
            try
            {
                await LoadRunAsync(targetRun.BatchId, targetRun.SerialNumber, null, runRecordId: targetRun.RunRecordId);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    EngineLocalization.Format($"切换流程执行记录失败：{ex.Message}"),
                    "ColorVision",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        private async void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || _isClearingAnalysisRecords)
                return;
            if (_session == null)
            {
                Window_Initialized(sender, EventArgs.Empty);
                return;
            }

            FlowAnalysisNavigationState? previousState = _currentState;
            int? preferredRecordId = previousState?.PageKind == FlowAnalysisPageKind.Node
                ? previousState.Value.RecordId
                : null;
            int refreshVersion = _loadVersion + 1;
            await LoadRunAsync(_session.BatchId, _session.SerialNumber, preferredRecordId, runRecordId: _session.Run?.Id);

            if (refreshVersion != _loadVersion || _session == null || !previousState.HasValue)
                return;

            if (previousState.Value.PageKind == FlowAnalysisPageKind.Messages)
            {
                FlowNodeRecord? scope = _session.FindRecord(previousState.Value.RecordId);
                NavigateTo(
                    CreateMessageState(scope, previousState.Value.MessageId));
            }
            else if (previousState.Value.PageKind == FlowAnalysisPageKind.Comparison
                && _session.FindRecord(previousState.Value.RecordId) is FlowNodeRecord record)
            {
                OpenNodeComparison(record);
            }
        }

        private async void ClearCurrentFlowRecords(object sender, RoutedEventArgs e)
        {
            if (_dataSource.IsReadOnly || _isLoading || _isClearingAnalysisRecords
                || _session == null || _currentState?.PageKind != FlowAnalysisPageKind.Overview)
                return;

            string[] nodeIds = _session.Records
                .Select(record => record.NodeId)
                .Where(nodeId => !string.IsNullOrWhiteSpace(nodeId))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (nodeIds.Length == 0)
            {
                MessageBox.Show(
                    this,
                    EngineLocalization.Get("当前流程没有可识别的节点标识，未执行清理。"),
                    "ColorVision",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            MessageBoxResult confirmation = MessageBox.Show(
                this,
                EngineLocalization.Format($"将清空当前流程中 {nodeIds.Length} 个节点的全部本地分析历史和消息记录。\n\n该操作不会删除测量结果或流程配置，但分析记录无法恢复。是否继续？"),
                EngineLocalization.Get("确认清理当前流程分析记录"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirmation != MessageBoxResult.Yes)
                return;

            int batchId = _session.BatchId;
            string serialNumber = _session.SerialNumber;
            int? runRecordId = _session.Run?.Id;
            await ExecuteClearAsync(
                () => FlowNodeRecordDataBaseHelper.DeleteAnalysisForNodeIds(nodeIds),
                EngineLocalization.Get("当前流程"),
                async () => await LoadRunAsync(batchId, serialNumber, null, runRecordId: runRecordId));
        }

        private async void ClearCurrentNodeRecords(object sender, RoutedEventArgs e)
        {
            if (_dataSource.IsReadOnly || _isLoading || _isClearingAnalysisRecords
                || _currentState is not { PageKind: FlowAnalysisPageKind.Node } state
                || _session?.FindRecord(state.RecordId) is not FlowNodeRecord record)
                return;
            if (string.IsNullOrWhiteSpace(record.NodeId))
            {
                MessageBox.Show(
                    this,
                    EngineLocalization.Get("当前记录没有节点标识，为避免误删其他同名节点，未执行清理。"),
                    "ColorVision",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            string nodeName = string.IsNullOrWhiteSpace(record.NodeName)
                ? record.NodeId
                : record.NodeName;
            MessageBoxResult confirmation = MessageBox.Show(
                this,
                EngineLocalization.Format($"将清空节点“{nodeName}”的全部本地分析历史和消息记录。\n\n该操作不会删除测量结果或流程配置，但分析记录无法恢复。是否继续？"),
                EngineLocalization.Get("确认清理当前节点分析记录"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirmation != MessageBoxResult.Yes)
                return;

            int batchId = _session?.BatchId ?? record.BatchId;
            string serialNumber = _session?.SerialNumber ?? record.SerialNumber ?? string.Empty;
            int? runRecordId = _session?.Run?.Id;
            string nodeId = record.NodeId;
            await ExecuteClearAsync(
                () => FlowNodeRecordDataBaseHelper.DeleteAnalysisForNodeId(nodeId),
                EngineLocalization.Format($"节点“{nodeName}”"),
                async () => await LoadRunAsync(batchId, serialNumber, null, runRecordId: runRecordId));
        }

        private async void ClearAllRecordsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_dataSource.IsReadOnly) return;
            if (_isClearingAnalysisRecords)
                return;

            MessageBoxResult confirmation = MessageBox.Show(
                this,
                EngineLocalization.Get("将清空本机流程分析数据库中的全部节点记录和消息记录，包含所有流程。\n\n该操作不会删除测量结果或流程配置，但分析记录无法恢复。是否继续？"),
                EngineLocalization.Get("确认清空全部流程分析记录"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirmation != MessageBoxResult.Yes)
                return;

            await ExecuteClearAsync(
                FlowNodeRecordDataBaseHelper.DeleteAllAnalysis,
                EngineLocalization.Get("全部流程"),
                () =>
                {
                    ShowEmptyPage(
                        EngineLocalization.Get("流程分析记录已清空"),
                        EngineLocalization.Get("执行新的流程后，这里会重新开始记录节点耗时与消息。"));
                    return Task.CompletedTask;
                });
        }

        private async Task ExecuteClearAsync(
            Func<FlowAnalysisDeleteResult> clearAction,
            string scopeName,
            Func<Task> refreshAction)
        {
            BeginLoad(); // Invalidate history reads started before the deletion.
            _isClearingAnalysisRecords = true;
            SetLoading(true);
            try
            {
                FlowAnalysisDeleteResult result = await Task.Run(clearAction);
                await refreshAction();
                MessageBox.Show(
                    this,
                    EngineLocalization.Format($"{scopeName}分析记录已清理：节点记录 {result.RecordCount} 条，消息记录 {result.MessageCount} 条。"),
                    "ColorVision",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    EngineLocalization.Format($"清理分析记录失败：{ex.Message}"),
                    "ColorVision",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                _isClearingAnalysisRecords = false;
                SetLoading(false);
            }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var area = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle).WorkingArea;
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            // Fit once on the opening monitor. A permanent maximum would constrain later moves to a larger screen.
            double width = area.Width / dpi.DpiScaleX;
            double height = area.Height / dpi.DpiScaleY;
            MinWidth = Math.Min(MinWidth, width);
            MinHeight = Math.Min(MinHeight, height);
            Width = Math.Min(Width, width);
            Height = Math.Min(Height, height);

            // A run opened from the incident list already has that list as its owner.
            if (Owner is FlowIncidentManagementWindow)
                IncidentRecordsButton.Visibility = Visibility.Collapsed;
        }

        private void Header_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // Reserve one line for the batch / SN, accounting for localized labels and read-only mode.
            double toolsWidth = RunNavigation.DesiredSize.Width + RunActions.DesiredSize.Width - ToolSeparator.DesiredSize.Width;
            bool narrow = Toolbar.ActualWidth < toolsWidth + HeaderTitleText.DesiredSize.Width + (_dataSource.IsReadOnly ? 335 : 255);
            Grid.SetColumnSpan(RunHeader, narrow ? 3 : 1);
            Grid.SetColumn(RunNavigation, narrow ? 0 : 1);
            Grid.SetRow(RunNavigation, narrow ? 1 : 0);
            Grid.SetRow(RunActions, narrow ? 1 : 0);
            ToolSeparator.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        }

        private void MaintenanceButton_Click(object sender, RoutedEventArgs e)
        {
            MaintenanceButton.ContextMenu.PlacementTarget = MaintenanceButton;
            MaintenanceButton.ContextMenu.IsOpen = true;
        }

        private void IncidentRecordsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_dataSource.IsReadOnly || Owner is FlowIncidentManagementWindow) return;

            var existing = OwnedWindows.OfType<FlowIncidentManagementWindow>().FirstOrDefault();
            if (existing != null)
            {
                if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
                existing.Activate();
                return;
            }

            new FlowIncidentManagementWindow(FocusIncidentNode)
            {
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            }.Show();
        }

        private void OpenDatabaseCleanupButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_dataSource.IsReadOnly)
                DatabaseCleanupWindow.OpenWindow(this);
        }

        private void ExportButton_Click(object sender, RoutedEventArgs e)
        {
            FlowExecutionAnalysisSession? session = _session;
            if (session == null || session.Records.Count == 0)
            {
                MessageBox.Show(
                    Properties.Resources.Flow_NodeAnalysis_NoDataToExport,
                    "ColorVision",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            using var dialog = new System.Windows.Forms.SaveFileDialog
            {
                Filter = "CSV files (*.csv)|*.csv",
                FileName = EngineLocalization.Format($"流程执行分析_Batch{session.BatchId}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}"),
                RestoreDirectory = true
            };
            if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
                return;

            var csvBuilder = new StringBuilder();
            csvBuilder.AppendLine(Properties.Resources.Flow_NodeAnalysis_CsvHeader);
            foreach (var (record, isTimedOut) in session.EnumerateExportRecords())
            {
                csvBuilder.Append(record.BatchId).Append(',');
                csvBuilder.Append(CsvEscape(record.NodeName)).Append(',');
                csvBuilder.Append(CsvEscape(record.NodeType)).Append(',');
                csvBuilder.Append(record.StartTime.ToString("yyyy/MM/dd HH:mm:ss.fff")).Append(',');
                csvBuilder.Append(record.EndTime?.ToString("yyyy/MM/dd HH:mm:ss.fff") ?? string.Empty).Append(',');
                csvBuilder.Append(isTimedOut
                    ? string.Empty
                    : record.ElapsedMs.ToString()).Append(',');
                csvBuilder.Append(CsvEscape(record.SerialNumber));
                csvBuilder.AppendLine();
            }

            if (session.Messages.Count > 0)
            {
                csvBuilder.AppendLine();
                csvBuilder.AppendLine(Properties.Resources.Flow_NodeAnalysis_MqttMessageTrace);
                csvBuilder.AppendLine(Properties.Resources.Flow_NodeAnalysis_MqttCsvHeader);
                foreach (FlowNodeMessage message in session.Messages)
                {
                    csvBuilder.Append(message.BatchId).Append(',');
                    csvBuilder.Append(CsvEscape(message.NodeName)).Append(',');
                    csvBuilder.Append(CsvEscape(message.NodeId)).Append(',');
                    csvBuilder.Append(CsvEscape(message.EventName)).Append(',');
                    csvBuilder.Append(CsvEscape(message.MsgId)).Append(',');
                    csvBuilder.Append(CsvEscape(message.SendTopic)).Append(',');
                    csvBuilder.Append(message.SendTime.ToString("yyyy/MM/dd HH:mm:ss.fff")).Append(',');
                    csvBuilder.Append(CsvEscape(message.RecvTopic)).Append(',');
                    csvBuilder.Append(message.RecvTime?.ToString("yyyy/MM/dd HH:mm:ss.fff") ?? string.Empty).Append(',');
                    csvBuilder.Append(message.ElapsedMs).Append(',');
                    csvBuilder.Append(message.StatusCode?.ToString() ?? string.Empty).Append(',');
                    csvBuilder.Append(CsvEscape(message.StatusMessage)).Append(',');
                    csvBuilder.Append(message.State);
                    csvBuilder.AppendLine();
                }
            }

            File.WriteAllText(dialog.FileName, csvBuilder.ToString(), new UTF8Encoding(true));
            MessageBox.Show(
                Properties.Resources.ExportSucceeded,
                "ColorVision",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        protected override void OnClosed(EventArgs e)
        {
            ++_loadVersion;
            _loadCancellation?.Cancel();
            _loadCancellation?.Dispose();
            _loadCancellation = null;
            AnalysisFrame.Content = null;
            base.OnClosed(e);
        }

        private void ShowEmptyPage(string title, string description, bool keepCurrentRun = false)
        {
            if (!keepCurrentRun)
            {
                _isNavigationLoading = false;
                _session = null;
                _currentState = null;
                _allRuns = Array.Empty<FlowRunNavigationItem>();
                _sameFlowRuns = Array.Empty<FlowRunNavigationItem>();
                _currentAllRunIndex = -1;
                _currentSameFlowRunIndex = -1;
                UpdateNavigationButtons();
            }
            UpdateHeader("流程分析", description);

            var titleText = new TextBlock
            {
                Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center
            };
            titleText.SetResourceReference(TextBlock.ForegroundProperty, "GlobalTextBrush");
            var descriptionText = new TextBlock
            {
                Text = description, Margin = new Thickness(0, 10, 0, 0),
                TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 720
            };
            descriptionText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
            var details = new ScrollViewer
            {
                Padding = new Thickness(24), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Children = { titleText, descriptionText }
                }
            };
            AnalysisFrame.Content = new Page { Background = Brushes.Transparent, Content = details };
        }

        private void SetLoading(bool isLoading)
        {
            _isLoading = isLoading;
            MaintenanceButton.IsEnabled = !isLoading && !_isClearingAnalysisRecords;
            if (isLoading) MaintenanceButton.ContextMenu.IsOpen = false;
            LoadingOverlay.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
            Cursor = isLoading ? Cursors.Wait : null;
            UpdateNavigationButtons();
        }

        private void UpdateNavigationButtons()
        {
            bool canNavigateAllRuns = !_isLoading && !_isNavigationLoading && _session != null && _currentAllRunIndex >= 0;
            PreviousRunButton.IsEnabled = canNavigateAllRuns && _currentAllRunIndex > 0;
            NextRunButton.IsEnabled = canNavigateAllRuns && _currentAllRunIndex + 1 < _allRuns.Count;
            PreviousRunButton.ToolTip = PreviousRunButton.IsEnabled
                ? EngineLocalization.Format($"上一次流程执行：{FormatRunLabel(_allRuns[_currentAllRunIndex - 1])}")
                : EngineLocalization.Get("没有上一次流程执行");
            NextRunButton.ToolTip = NextRunButton.IsEnabled
                ? EngineLocalization.Format($"下一次流程执行：{FormatRunLabel(_allRuns[_currentAllRunIndex + 1])}")
                : EngineLocalization.Get("没有下一次流程执行");

            bool canNavigateSameFlow =
                !_isLoading && !_isNavigationLoading && _session != null && _currentSameFlowRunIndex >= 0;
            PreviousSameFlowRunButton.IsEnabled =
                canNavigateSameFlow && _currentSameFlowRunIndex > 0;
            NextSameFlowRunButton.IsEnabled =
                canNavigateSameFlow && _currentSameFlowRunIndex + 1 < _sameFlowRuns.Count;
            PreviousSameFlowRunButton.ToolTip = PreviousSameFlowRunButton.IsEnabled
                ? EngineLocalization.Format($"上次相同流程执行：{FormatRunLabel(_sameFlowRuns[_currentSameFlowRunIndex - 1])}")
                : EngineLocalization.Get("没有上次相同流程执行");
            NextSameFlowRunButton.ToolTip = NextSameFlowRunButton.IsEnabled
                ? EngineLocalization.Format($"下次相同流程执行：{FormatRunLabel(_sameFlowRuns[_currentSameFlowRunIndex + 1])}")
                : EngineLocalization.Get("没有下次相同流程执行");
            if (_isNavigationLoading)
            {
                string loadingText = EngineLocalization.Get("正在加载流程执行记录…");
                PreviousRunButton.ToolTip = NextRunButton.ToolTip = loadingText;
                PreviousSameFlowRunButton.ToolTip = NextSameFlowRunButton.ToolTip = loadingText;
            }
        }

        private IReadOnlyList<FlowRunNavigationItem> LoadFlowRunOrder(
            List<FlowRunRecord> flowRuns, CancellationToken cancellationToken)
        {
            if (flowRuns.Count == 0)
                return Array.Empty<FlowRunNavigationItem>();

            FlowRunRecord[] runsNeedingNodeMatch = flowRuns.Where(run => !run.NodeBatchId.HasValue || run.Id <= 0).ToArray();
            List<FlowRunNavigationSummary> runs = _dataSource.GetRunSummariesForFlowRuns(runsNeedingNodeMatch, cancellationToken);
            return BuildSameFlowRunOrder(flowRuns, runs);
        }

        internal static IReadOnlyList<FlowRunNavigationItem> BuildSameFlowRunOrder(
            IEnumerable<FlowRunRecord> flowRuns,
            IEnumerable<FlowRunNavigationSummary> nodeRuns)
        {
            if (flowRuns == null || nodeRuns == null)
                return Array.Empty<FlowRunNavigationItem>();

            IReadOnlyList<FlowRunNavigationItem> nodeItems = BuildFlowRunOrder(nodeRuns);
            var nodeRunsByKey = nodeItems.ToDictionary(run => (run.BatchId, run.SerialNumber));
            var nodeRunsBySerial = nodeItems.GroupBy(run => run.SerialNumber, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.MaxBy(run => run.ExecutedTime), StringComparer.Ordinal);
            var matched = new List<FlowRunNavigationItem>();
            var matchedRunIds = new HashSet<int>();
            var matchedPairs = new HashSet<(int BatchId, string SerialNumber)>();
            // An identified journal run takes precedence over a legacy match to the same node group.
            foreach (FlowRunRecord run in flowRuns.OrderByDescending(run => run.NodeBatchId.HasValue)
                .ThenByDescending(run => run.Id > 0)
                .ThenByDescending(run => run.CompletedTime).ThenByDescending(run => run.Id))
            {
                string serialNumber = NormalizeRunSerialNumber(run.SerialNumber);
                if (run.NodeBatchId is int batchId)
                {
                    if (batchId < 0 || (run.Id <= 0 && !nodeRunsByKey.ContainsKey((batchId, serialNumber))))
                        continue;

                    bool firstMatch = matchedPairs.Add((batchId, serialNumber));
                    if (run.Id > 0 ? matchedRunIds.Add(run.Id) : firstMatch)
                        matched.Add(new(batchId, serialNumber, run.CompletedTime, run.Id > 0 ? run.Id : null));
                }
                else if (serialNumber.Length > 0 && nodeRunsBySerial.TryGetValue(serialNumber, out FlowRunNavigationItem nodeRun)
                    && matchedPairs.Add((nodeRun.BatchId, nodeRun.SerialNumber)))
                {
                    matched.Add(nodeRun with { ExecutedTime = run.CompletedTime });
                }
            }

            return matched
                .OrderBy(run => run.ExecutedTime)
                .ThenBy(run => run.BatchId)
                .ThenBy(run => run.SerialNumber, StringComparer.Ordinal)
                .ThenBy(run => run.RunRecordId)
                .ToArray();
        }

        internal static IReadOnlyList<FlowRunNavigationItem> BuildFlowRunOrder(
            IEnumerable<FlowRunNavigationSummary> runs)
        {
            if (runs == null)
                return Array.Empty<FlowRunNavigationItem>();

            return runs
                .GroupBy(run => new
                {
                    run.BatchId,
                    SerialNumber = NormalizeRunSerialNumber(run.SerialNumber)
                })
                .Select(group => new
                {
                    group.Key.BatchId,
                    group.Key.SerialNumber,
                    FirstStartTime = group.Min(run => run.FirstStartTime),
                    FirstRecordId = group.Min(run => run.FirstRecordId)
                })
                .OrderBy(run => run.FirstStartTime)
                .ThenBy(run => run.FirstRecordId)
                .ThenBy(run => run.BatchId)
                .ThenBy(run => run.SerialNumber, StringComparer.Ordinal)
                .Select(run => new FlowRunNavigationItem(
                    run.BatchId,
                    run.SerialNumber,
                    run.FirstStartTime))
                .ToArray();
        }

        private static IReadOnlyList<FlowRunNavigationItem> BuildAllFlowRunOrder(
            IEnumerable<FlowRunRecord> journalRuns, IEnumerable<FlowRunNavigationSummary> nodeRuns)
        {
            IReadOnlyList<FlowRunNavigationItem> nodeItems = BuildFlowRunOrder(nodeRuns);
            var nodeItemsByPair = nodeItems.ToDictionary(item => (item.BatchId, item.SerialNumber));
            var journalPairs = new HashSet<(int BatchId, string SerialNumber)>();
            var journalItems = new List<FlowRunNavigationItem>();
            foreach (FlowRunRecord run in journalRuns.Where(run => run.Id > 0 && run.NodeBatchId >= 0)
                .DistinctBy(run => run.Id).OrderBy(run => run.Id))
            {
                int batchId = run.NodeBatchId!.Value;
                string serialNumber = NormalizeRunSerialNumber(run.SerialNumber);
                journalPairs.Add((batchId, serialNumber));
                DateTime executedTime = run.StartedTimeUtc?.ToLocalTime()
                    ?? (nodeItemsByPair.TryGetValue((batchId, serialNumber), out FlowRunNavigationItem nodeItem)
                        ? nodeItem.ExecutedTime : run.CompletedTime);
                journalItems.Add(new(batchId, serialNumber, executedTime, run.Id));
            }

            return nodeItems.Where(item => !journalPairs.Contains((item.BatchId, item.SerialNumber)))
                .Concat(journalItems).OrderBy(item => item.ExecutedTime).ToArray();
        }

        internal static int FindAdjacentRunIndex(
            IReadOnlyList<FlowRunNavigationItem> orderedRuns,
            int currentBatchId,
            string? currentSerialNumber,
            int direction,
            int? currentRunRecordId = null)
        {
            if (orderedRuns == null || (direction != -1 && direction != 1))
                return -1;

            int currentIndex = FindCurrentRunIndex(
                orderedRuns,
                currentBatchId,
                NormalizeRunSerialNumber(currentSerialNumber),
                currentRunRecordId);
            int targetIndex = currentIndex + direction;
            return currentIndex >= 0 && targetIndex >= 0 && targetIndex < orderedRuns.Count
                ? targetIndex
                : -1;
        }

        private static int FindCurrentRunIndex(
            IReadOnlyList<FlowRunNavigationItem> orderedRuns,
            int currentBatchId,
            string currentSerialNumber,
            int? currentRunRecordId = null)
        {
            for (int index = 0; index < orderedRuns.Count; index++)
            {
                FlowRunNavigationItem run = orderedRuns[index];
                if (run.BatchId == currentBatchId
                    && string.Equals(run.SerialNumber, currentSerialNumber, StringComparison.Ordinal)
                    && (run.RunRecordId == null || run.RunRecordId == currentRunRecordId))
                {
                    return index;
                }
            }
            return -1;
        }

        private static string FormatRunLabel(string serialNumber)
        {
            return string.IsNullOrWhiteSpace(serialNumber) ? EngineLocalization.Get("无 SN 流程") : serialNumber;
        }

        private static string FormatRunLabel(FlowRunNavigationItem run)
        {
            string label = $"Batch {run.BatchId} · {FormatRunLabel(run.SerialNumber)}";
            return run.RunRecordId is int id ? $"{label} · Run #{id}" : label;
        }

        private static string NormalizeRunSerialNumber(string? serialNumber)
        {
            return string.IsNullOrWhiteSpace(serialNumber) ? string.Empty : serialNumber;
        }

        private void UpdateHeader(string title, string subtitle)
        {
            ClearCurrentFlowMenuItem.Visibility = !_dataSource.IsReadOnly && _currentState?.PageKind == FlowAnalysisPageKind.Overview
                ? Visibility.Visible : Visibility.Collapsed;
            ClearCurrentNodeMenuItem.Visibility = !_dataSource.IsReadOnly && _currentState?.PageKind == FlowAnalysisPageKind.Node
                ? Visibility.Visible : Visibility.Collapsed;
            HeaderTitleText.Text = EngineLocalization.Get(title);
            HeaderSubtitleText.Text = _dataSource.IsReadOnly ? LocalizedText.Format($"{_dataSource.Label} · 只读 · {subtitle}") : subtitle;
        }

        private static string BuildRunSubtitle(FlowExecutionAnalysisSession session)
        {
            string serialText = string.IsNullOrWhiteSpace(session.SerialNumber)
                ? string.Empty
                : $" · SN {session.SerialNumber}";
            return $"Batch {session.BatchId}{serialText}";
        }

        private static string CsvEscape(string value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;
            if (value.Contains(',') || value.Contains('"') || value.Contains('\n'))
                return $"\"{value.Replace("\"", "\"\"")}\"";
            return value;
        }

        private readonly record struct InitialRunSelection(
            int? BatchId,
            string SerialNumber,
            int? InitialRecordId,
            int? RunRecordId = null);
    }
}
