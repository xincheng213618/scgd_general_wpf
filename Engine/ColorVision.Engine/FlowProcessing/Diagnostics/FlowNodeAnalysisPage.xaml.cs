using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ColorVision.Engine.FlowProcessing.Diagnostics
{
    internal partial class FlowNodeAnalysisPage : Page
    {
        private readonly FlowExecutionAnalysisSession _session;
        private readonly FlowNodeRecord _record;
        private readonly Action<FlowNodeRecord> _navigateNode;
        private readonly Action<FlowNodeRecord> _navigateHistoryRecord;
        private readonly Action<FlowNodeRecord> _compareNode;
        private readonly Action<FlowNodeRecord> _locateNode;
        private readonly Action<FlowNodeRecord?, int?> _openMessages;
        private readonly Action _showOverview;
        private readonly IReadOnlyList<FlowNodeMessage> _messages;
        private CancellationTokenSource? _historyLoadCts;
        private int _historyLoadVersion;
        private bool _suppressHistorySelection;

        internal FlowNodeAnalysisPage(
            FlowExecutionAnalysisSession session,
            FlowNodeRecord record,
            bool canLocate,
            Action<FlowNodeRecord> navigateNode,
            Action<FlowNodeRecord> navigateHistoryRecord,
            Action<FlowNodeRecord> compareNode,
            Action<FlowNodeRecord> locateNode,
            Action<FlowNodeRecord?, int?> openMessages,
            Action showOverview)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _record = record ?? throw new ArgumentNullException(nameof(record));
            _navigateNode = navigateNode ?? throw new ArgumentNullException(nameof(navigateNode));
            _navigateHistoryRecord = navigateHistoryRecord
                ?? throw new ArgumentNullException(nameof(navigateHistoryRecord));
            _compareNode = compareNode ?? throw new ArgumentNullException(nameof(compareNode));
            _locateNode = locateNode ?? throw new ArgumentNullException(nameof(locateNode));
            _openMessages = openMessages ?? throw new ArgumentNullException(nameof(openMessages));
            _showOverview = showOverview ?? throw new ArgumentNullException(nameof(showOverview));
            _messages = _session.GetMessages(_record);

            InitializeComponent();
            LocateFlowNodeButton.Visibility = canLocate ? Visibility.Visible : Visibility.Collapsed;
            bool hasAdjacentNodes = _session.Records.Count > 1;
            PreviousNodeButton.IsEnabled = hasAdjacentNodes;
            NextNodeButton.IsEnabled = hasAdjacentNodes;
            PopulateExecution();
            PopulateMessages();
        }

        private void NodeHeader_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            double width = e.NewSize.Width;
            CompareLabel.Visibility = TraceLabel.Visibility = width < 695 ? Visibility.Collapsed : Visibility.Visible;
            NodeTitleText.MaxWidth = Math.Min(400, width * 0.32);
            NodeStateText.MaxWidth = width * 0.18;
        }

        private void Messages_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // Reserve room for the topic and payload even when a node sent many requests.
            MessageListView.MaxHeight = Math.Clamp(e.NewSize.Height - 150, 32, 112);
            if (e.HeightChanged && MessageListView.SelectedItem != null)
                MessageListView.ScrollIntoView(MessageListView.SelectedItem);
        }

        private void PopulateExecution()
        {
            FlowNodeDurationAnalysis? duration = _session.FindDuration(_record);
            bool timedOut = _messages.Any(message =>
                    message.State == FlowMessageState.Timeout
                    || message.StatusCode == -2)
                || !_record.EndTime.HasValue;
            MessageListView.Tag = timedOut;
            long? elapsedMs = timedOut
                ? null
                : duration?.ElapsedMs
                    ?? FlowExecutionAnalysisPresentation.GetEffectiveElapsedMs(
                        _record,
                        _session.CapturedAt);

            NodeTitleText.Text = string.IsNullOrWhiteSpace(_record.NodeName) ? EngineLocalization.Get("未知节点") : _record.NodeName;
            NodeTitleText.ToolTip = $"{NodeTitleText.Text}\nBatch {_record.BatchId} · SN {_record.SerialNumber}\nNodeId {_record.NodeId}";
            string end = _record.EndTime?.ToString("HH:mm:ss.fff") ?? "—";
            string type = string.IsNullOrWhiteSpace(_record.NodeType) ? string.Empty : $"{_record.NodeType}   ·   ";
            NodeSubtitleText.Text = $"{type}{_record.StartTime:yyyy/MM/dd HH:mm:ss.fff}  →  {end}";
            NodeElapsedText.Text = elapsedMs.HasValue
                ? FlowExecutionAnalysisPresentation.FormatDuration(elapsedMs.Value)
                : "—";
            string share = timedOut || duration == null ? "—" : $"{duration.ShareOfNodeWorkPercent:N1}%";
            NodeShareText.Text = $"{EngineLocalization.Get("节点工作量占比")}  {share}";
            NodeIdText.Text = $"NodeId   {(string.IsNullOrWhiteSpace(_record.NodeId) ? "—" : _record.NodeId)}";

            FlowNodeExecutionOutcome outcome =
                FlowExecutionAnalysisPresentation.GetNodeExecutionOutcome(_record, _messages);
            if (outcome == FlowNodeExecutionOutcome.Failed)
            {
                NodeStateText.Text = timedOut ? EngineLocalization.Get("失败 · 超时") : EngineLocalization.Get("失败");
                NodeStateText.Foreground = (Brush)FindResource("AnalysisFailure");
            }
            else if (outcome == FlowNodeExecutionOutcome.Succeeded)
            {
                NodeStateText.Text = duration?.IsWarning == true ? EngineLocalization.Get("成功 · 慢节点") : EngineLocalization.Get("成功");
                NodeStateText.Foreground = (Brush)FindResource("AnalysisSuccess");
            }
            else if (outcome == FlowNodeExecutionOutcome.Canceled)
            {
                NodeStateText.Text = EngineLocalization.Get("已取消");
                NodeStateText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
            }
            else
            {
                NodeStateText.Text = duration?.IsWarning == true
                    ? EngineLocalization.Get("已完成 · 未记录结果 · 慢节点")
                    : EngineLocalization.Get("已完成 · 未记录结果");
                NodeStateText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
            }
        }

        private void PopulateMessages()
        {
            MessageListView.ItemsSource = _messages;
            bool hasMessages = _messages.Count > 0;
            NodePanes.PrimaryTitle = $"{EngineLocalization.Get("本次节点消息")}  {_messages.Count}";
            MessageEmptyText.Visibility = hasMessages ? Visibility.Collapsed : Visibility.Visible;
            MessageListView.Visibility = PayloadPanes.Visibility = hasMessages ? Visibility.Visible : Visibility.Collapsed;
            if (!hasMessages)
            {
                ClearMessageDetails();
                return;
            }

            // Keep the original send order, but open the response that explains the failure first.
            FlowNodeMessage selected = _messages.FirstOrDefault(message => HasIssue(message) && !string.IsNullOrWhiteSpace(message.StatusMessage))
                ?? _messages.FirstOrDefault(HasIssue) ?? _messages[0];
            MessageListView.SelectedItem = selected;
            MessageListView.ScrollIntoView(selected);
        }

        private static bool HasIssue(FlowNodeMessage message) =>
            message.State is FlowMessageState.Fail or FlowMessageState.Timeout or FlowMessageState.Canceled
            || message.StatusCode is not (null or 0);

        private async void Page_Loaded(object sender, RoutedEventArgs e)
        {
            await LoadHistoryAsync();
        }

        private void Page_Unloaded(object sender, RoutedEventArgs e)
        {
            Interlocked.Increment(ref _historyLoadVersion);
            CancellationTokenSource? cancellationTokenSource = Interlocked.Exchange(ref _historyLoadCts, null);
            cancellationTokenSource?.Cancel();
            cancellationTokenSource?.Dispose();
        }

        private async Task LoadHistoryAsync()
        {
            var cancellationTokenSource = new CancellationTokenSource();
            CancellationTokenSource? previous = Interlocked.Exchange(ref _historyLoadCts, cancellationTokenSource);
            previous?.Cancel();
            previous?.Dispose();
            int loadVersion = Interlocked.Increment(ref _historyLoadVersion);
            CancellationToken cancellationToken = cancellationTokenSource.Token;

            SetHistoryStatisticsLoading();
            NodeHistoryHintText.Visibility = Visibility.Visible;
            NodeHistoryHintText.Text = EngineLocalization.Get("正在加载该节点最近的执行记录…");

            try
            {
                List<FlowNodeRecord> history;
                List<FlowNodeMessage> historyMessages;
                if (string.IsNullOrWhiteSpace(_record.NodeId))
                {
                    history = _session.Records
                        .Where(item => string.Equals(item.NodeName, _record.NodeName, StringComparison.Ordinal)
                            && string.Equals(item.NodeType, _record.NodeType, StringComparison.Ordinal))
                        .OrderByDescending(item => item.StartTime)
                        .ToList();
                    historyMessages = _session.Messages.ToList();
                }
                else
                {
                    string nodeId = _record.NodeId;
                    var result = await Task.Run(
                        () =>
                        {
                            List<FlowNodeRecord> records =
                                _session.DataSource.GetByNodeId(nodeId, 50);
                            int[] batchIds = records
                                .Select(item => item.BatchId)
                                .Append(_record.BatchId)
                                .Distinct()
                                .ToArray();
                            List<FlowNodeMessage> messages =
                                _session.DataSource.GetHistoryMessagesByNodeId(
                                    nodeId,
                                    batchIds);
                            return (Records: records, Messages: messages);
                        },
                        cancellationToken);
                    history = result.Records;
                    historyMessages = result.Messages;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (loadVersion != Volatile.Read(ref _historyLoadVersion) || !IsLoaded)
                    return;

                if (!history.Any(item => IsSameRecord(item, _record)))
                    history.Insert(0, _record);

                IReadOnlyList<FlowNodeHistoryAnalysis> historyItems =
                    FlowExecutionAnalysisPresentation.BuildNodeHistoryItems(
                        history,
                        historyMessages,
                        DateTime.Now);
                FlowNodeHistorySummary summary =
                    FlowExecutionAnalysisPresentation.BuildNodeHistorySummary(historyItems);

                _suppressHistorySelection = true;
                try
                {
                    NodeHistoryListView.ItemsSource = historyItems;
                    NodeHistoryListView.SelectedItem = historyItems
                        .FirstOrDefault(item => IsSameRecord(item.Record, _record));
                    if (NodeHistoryListView.SelectedItem != null)
                        NodeHistoryListView.ScrollIntoView(NodeHistoryListView.SelectedItem);
                }
                finally
                {
                    _suppressHistorySelection = false;
                }

                UpdateHistoryStatistics(summary);
                NodePanes.SecondaryTitle = $"{EngineLocalization.Get("最近执行历史")}  {summary.TotalCount}";
                NodeHistoryHintText.Visibility = summary.TotalCount == 0 ? Visibility.Visible : Visibility.Collapsed;
                NodeHistoryHintText.Text = EngineLocalization.Get("暂时没有该节点的历史记录");
                NodeHistoryListView.ToolTip = EngineLocalization.Format(
                    $"最近 {summary.TotalCount} 次执行 · 单击一行切换；失败包含超时，超时不统计耗时");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (loadVersion != Volatile.Read(ref _historyLoadVersion) || !IsLoaded)
                    return;

                ClearHistoryStatistics();
                NodeHistoryHintText.Text = EngineLocalization.Format($"历史记录加载失败：{ex.Message}");
            }
            finally
            {
                if (ReferenceEquals(
                    Interlocked.CompareExchange(ref _historyLoadCts, null, cancellationTokenSource),
                    cancellationTokenSource))
                {
                    cancellationTokenSource.Dispose();
                }
            }
        }

        private void SetHistoryStatisticsLoading()
        {
            NodeHistorySuccessAverageText.Text = EngineLocalization.Get("加载中…");
            NodeHistorySuccessP95Text.Text = "P95 —";
            NodeHistoryFailureAverageText.Text = EngineLocalization.Get("加载中…");
            NodeHistoryFailureP95Text.Text = "P95 —";
            NodeHistorySuccessCountText.Text = "—";
            NodeHistoryFailureCountText.Text = "—";
            NodeHistoryOtherCountText.Text = EngineLocalization.Get("其中超时 — · 未判定 —");
        }

        private void ClearHistoryStatistics()
        {
            NodeHistorySuccessAverageText.Text = "—";
            NodeHistorySuccessP95Text.Text = "P95 —";
            NodeHistoryFailureAverageText.Text = "—";
            NodeHistoryFailureP95Text.Text = "P95 —";
            NodeHistorySuccessCountText.Text = "0";
            NodeHistoryFailureCountText.Text = "0";
            NodeHistoryOtherCountText.Text = EngineLocalization.Get("其中超时 0 · 未判定 0");
        }

        private void UpdateHistoryStatistics(FlowNodeHistorySummary summary)
        {
            NodeHistorySuccessAverageText.Text = FormatHistoryDuration(summary.SuccessAverageMs);
            NodeHistorySuccessP95Text.Text = $"P95 {FormatHistoryDuration(summary.SuccessP95Ms)}";
            NodeHistoryFailureAverageText.Text = FormatHistoryDuration(summary.FailureAverageMs);
            NodeHistoryFailureP95Text.Text = $"P95 {FormatHistoryDuration(summary.FailureP95Ms)}";
            NodeHistorySuccessCountText.Text = summary.SuccessCount.ToString();
            NodeHistoryFailureCountText.Text = summary.FailureCount.ToString();
            string successRate = summary.SuccessRatePercent.HasValue
                ? $"{summary.SuccessRatePercent.Value:N1}%"
                : "—";
            NodeHistoryOtherCountText.Text = EngineLocalization.Format(
                $"其中超时 {summary.TimeoutCount} · 未判定 {summary.CompletedCount} · 成功率 {successRate}");
        }

        private static string FormatHistoryDuration(long? elapsedMs)
        {
            return elapsedMs.HasValue
                ? FlowExecutionAnalysisPresentation.FormatDuration(elapsedMs.Value)
                : "—";
        }

        private static bool IsSameRecord(FlowNodeRecord left, FlowNodeRecord right)
        {
            if (left.Id > 0 && right.Id > 0)
                return left.Id == right.Id;

            return left.BatchId == right.BatchId
                && left.StartTime == right.StartTime
                && string.Equals(left.NodeId, right.NodeId, StringComparison.Ordinal)
                && string.Equals(left.SerialNumber, right.SerialNumber, StringComparison.Ordinal);
        }

        private void NodeHistoryListView_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.HeightChanged && NodeHistoryListView.SelectedItem != null)
                NodeHistoryListView.ScrollIntoView(NodeHistoryListView.SelectedItem);
        }

        private void NodeHistoryListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressHistorySelection
                || NodeHistoryListView.SelectedItem is not FlowNodeHistoryAnalysis historyItem
                || IsSameRecord(historyItem.Record, _record))
            {
                return;
            }

            _navigateHistoryRecord(historyItem.Record);
        }

        private async void MessageListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (MessageListView.SelectedItem is not FlowNodeMessage message)
            {
                ClearMessageDetails();
                return;
            }

            IssuePanel.Visibility = string.IsNullOrWhiteSpace(message.StatusMessage) ? Visibility.Collapsed : Visibility.Visible;
            IssueEventText.Text = string.IsNullOrWhiteSpace(message.EventName) ? EngineLocalization.Get("状态消息") : message.EventName;
            IssueReasonText.Text = message.StatusMessage;
            IssuePanel.BorderBrush = IssueEventText.Foreground = (Brush)FindResource(HasIssue(message) ? "AnalysisFailure" : "SecondaryTextBrush");
            IssuePanel.Background = HasIssue(message) ? (Brush)FindResource("IssueBackground") : Brushes.Transparent;
            SendTopicText.Text = string.IsNullOrWhiteSpace(message.SendTopic)
                ? EngineLocalization.Get("未记录发送 Topic")
                : message.SendTopic;
            RecvTopicText.Text = string.IsNullOrWhiteSpace(message.RecvTopic)
                ? EngineLocalization.Get("尚未收到响应或未记录接收 Topic")
                : message.RecvTopic;
            if (message.Id <= 0)
            {
                UpdatePayloadDetails(new(message.SendPayload, message.RecvPayload));
                return;
            }
            SendPayloadTextBox.Text = EngineLocalization.Get("正在加载 Payload…");
            RecvPayloadTextBox.Text = EngineLocalization.Get("正在加载 Payload…");

            try
            {
                FlowNodeMessagePayloads payloads = await Task.Run(
                    () => _session.DataSource.GetMessagePayloads(message.Id));
                if (!ReferenceEquals(MessageListView.SelectedItem, message))
                    return;

                UpdatePayloadDetails(payloads);
            }
            catch (Exception ex)
            {
                if (!ReferenceEquals(MessageListView.SelectedItem, message))
                    return;

                string error = EngineLocalization.Format($"Payload 读取失败：{ex.Message}");
                SendPayloadTextBox.Text = error;
                RecvPayloadTextBox.Text = error;
            }
        }

        private void UpdatePayloadDetails(FlowNodeMessagePayloads payloads)
        {
            SendPayloadTextBox.Text = FormatJsonSafe(payloads.SendPayload);
            RecvPayloadTextBox.Text = FormatJsonSafe(payloads.RecvPayload);
        }

        private void ClearMessageDetails()
        {
            IssuePanel.Visibility = Visibility.Collapsed;
            SendTopicText.Text = EngineLocalization.Get("选择一条消息查看 Topic 与 Payload");
            RecvTopicText.Text = EngineLocalization.Get("选择一条消息查看 Topic 与 Payload");
            SendPayloadTextBox.Text = string.Empty;
            RecvPayloadTextBox.Text = string.Empty;
        }

        private static string FormatJsonSafe(string? json)
        {
            if (string.IsNullOrEmpty(json))
                return string.Empty;

            try
            {
                object? value = JsonConvert.DeserializeObject(json);
                return JsonConvert.SerializeObject(value, Formatting.Indented);
            }
            catch
            {
                return json;
            }
        }

        private void CompareNodeButton_Click(object sender, RoutedEventArgs e) => _compareNode(_record);

        private void ShowOverviewButton_Click(object sender, RoutedEventArgs e)
        {
            _showOverview();
        }

        private void PreviousNodeButton_Click(object sender, RoutedEventArgs e)
        {
            NavigateAdjacent(-1);
        }

        private void NextNodeButton_Click(object sender, RoutedEventArgs e)
        {
            NavigateAdjacent(1);
        }

        private void NavigateAdjacent(int offset)
        {
            FlowNodeRecord? adjacent = _session.GetAdjacentRecord(_record, offset);
            if (adjacent != null && !ReferenceEquals(adjacent, _record))
                _navigateNode(adjacent);
        }

        private void LocateFlowNodeButton_Click(object sender, RoutedEventArgs e)
        {
            _locateNode(_record);
        }

        private void OpenMessagesButton_Click(object sender, RoutedEventArgs e)
        {
            OpenSelectedMessage();
        }

        private void MessageListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (MessageListView.SelectedItem is FlowNodeMessage)
                OpenSelectedMessage();
        }

        private void OpenSelectedMessage()
        {
            int? messageId = MessageListView.SelectedItem is FlowNodeMessage message && message.Id > 0
                ? message.Id
                : null;
            _openMessages(_record, messageId);
        }

    }
}
