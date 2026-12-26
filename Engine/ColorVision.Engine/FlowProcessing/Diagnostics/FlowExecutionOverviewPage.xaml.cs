using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.Engine.FlowProcessing.Diagnostics
{
    internal partial class FlowExecutionOverviewPage : Page
    {
        private readonly FlowExecutionAnalysisSession _session;
        private readonly Action<FlowNodeRecord> _openNode;
        private readonly Action<FlowNodeRecord> _compareNode;
        private readonly Action<FlowNodeRecord> _locateNode;
        private readonly Action<int?> _openMessages;
        private FlowNodeMessage? _firstIssue;
        private bool _isTimelineRendered;

        internal FlowExecutionOverviewPage(
            FlowExecutionAnalysisSession session,
            Action<FlowNodeRecord> openNode,
            Action<FlowNodeRecord> compareNode,
            Action<FlowNodeRecord> locateNode,
            Action<int?> openMessages,
            bool canLocate)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _openNode = openNode ?? throw new ArgumentNullException(nameof(openNode));
            _compareNode = compareNode ?? throw new ArgumentNullException(nameof(compareNode));
            _locateNode = locateNode ?? throw new ArgumentNullException(nameof(locateNode));
            _openMessages = openMessages ?? throw new ArgumentNullException(nameof(openMessages));
            CanLocate = canLocate;

            InitializeComponent();
            DurationListBox.ItemsSource = _session.DurationItems;
            PopulateSummary();
            UpdateEmptyState();
        }

        public bool CanLocate { get; }

        private void PopulateSummary()
        {
            FlowExecutionAnalysisSummary summary = _session.Summary;
            long wallClockMs = _session.WallClockMs;

            SummaryTotalTimeText.Text = FlowExecutionAnalysisPresentation.FormatDuration(wallClockMs);
            var timingParts = new List<string>();
            if (_session.PhaseSummary.PreProcessMs is long preProcessMs)
            {
                timingParts.Add(
                    EngineLocalization.Format($"前处理 {FlowExecutionAnalysisPresentation.FormatDuration(preProcessMs)}"));
            }
            timingParts.Add(
                EngineLocalization.Format($"节点活动 {FlowExecutionAnalysisPresentation.FormatDuration(summary.ActiveMs)}"));
            timingParts.Add(
                _session.PhaseSummary.PreProcessMs.HasValue
                    ? EngineLocalization.Format($"其他流程开销 {FlowExecutionAnalysisPresentation.FormatDuration(_session.OtherExecutionMs)}")
                    : EngineLocalization.Format($"节点外耗时 {FlowExecutionAnalysisPresentation.FormatDuration(_session.NodeInactiveMs)}"));
            if (_session.PhaseSummary.PostProcessMs is long postProcessMs)
            {
                timingParts.Add(
                    EngineLocalization.Format($"后处理 {FlowExecutionAnalysisPresentation.FormatDuration(postProcessMs)}（另计）"));
            }
            if (summary.OverlapMs > 0)
            {
                timingParts.Add(
                    EngineLocalization.Format($"节点并行重叠 {FlowExecutionAnalysisPresentation.FormatDuration(summary.OverlapMs)}"));
            }
            SummaryTotalTimeHintText.Text = string.Join(" · ", timingParts);

            SummaryNodeCountText.Text = summary.NodeCount.ToString();
            SummaryNodeStateText.Text = BuildNodeStateSummary(summary);
            SummaryNodeCountText.ToolTip = SummaryNodeStateText.Text;
            if (summary.TimeoutCount == 0 && summary.WarningCount == 0)
                SummaryNodeStateText.Visibility = Visibility.Collapsed;
            SummarySlowestNodeText.Text = summary.SlowestNodeName;
            SummarySlowestTimeText.Text = summary.SlowestNodeName == "—"
                ? "—"
                : FlowExecutionAnalysisPresentation.FormatDuration(summary.SlowestNodeElapsedMs);

            SummaryMessageCountText.Text = _session.Messages.Count.ToString();
            int messageIssueCount = _session.Messages.Count(item =>
                item.State == FlowMessageState.Fail || item.State == FlowMessageState.Timeout);
            if (messageIssueCount == 0)
            {
                OpenMessagesButton.ToolTip = _session.Messages.Count > 0
                    ? EngineLocalization.Get("未发现失败或超时")
                    : EngineLocalization.Get("本批次没有 MQTT 记录");
                return;
            }

            _firstIssue = _session.Messages.First(item => item.State is FlowMessageState.Fail or FlowMessageState.Timeout);
            SummaryMessageStateText.Text = EngineLocalization.Format($"{messageIssueCount} 条失败或超时");
            IssueReasonText.Text = string.Join("  ·  ", new[] { _firstIssue.NodeName, _firstIssue.EventName, _firstIssue.StatusMessage }
                .Where(text => !string.IsNullOrWhiteSpace(text)));
            IssueButton.Visibility = Visibility.Visible;
        }

        private static string BuildNodeStateSummary(FlowExecutionAnalysisSummary summary)
        {
            var parts = new List<string>();
            int completedCount = summary.NodeCount - summary.TimeoutCount;
            if (completedCount > 0)
                parts.Add(EngineLocalization.Format($"{completedCount} 已完成"));
            if (summary.TimeoutCount > 0)
                parts.Add(EngineLocalization.Format($"{summary.TimeoutCount} 超时"));
            if (summary.WarningCount > 0)
                parts.Add(EngineLocalization.Format($"{summary.WarningCount} 个慢节点"));
            return parts.Count == 0 ? EngineLocalization.Get("等待执行记录") : string.Join(" · ", parts);
        }

        private void UpdateEmptyState()
        {
            bool hasRecords = _session.Records.Count > 0;
            DurationEmptyText.Visibility = hasRecords ? Visibility.Collapsed : Visibility.Visible;
            TimelineEmptyText.Visibility = hasRecords ? Visibility.Collapsed : Visibility.Visible;
        }

        private async void Page_Loaded(object sender, RoutedEventArgs e)
        {
            // Let the node list and summary paint before initializing the chart library.
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (!IsLoaded || _isTimelineRendered)
                return;

            ShowTimeline();
        }

        private void ShowTimeline()
        {
            if (_isTimelineRendered)
                return;

            _isTimelineRendered = true;
            var plot = new ScottPlot.WPF.WpfPlot();
            TimelineHost.Content = plot;
            RenderTimeline(plot);
        }

        private void OpenMessagesButton_Click(object sender, RoutedEventArgs e)
        {
            _openMessages(null);
        }

        private void IssueButton_Click(object sender, RoutedEventArgs e)
        {
            _openMessages(_firstIssue?.Id);
        }

        private void OpenNodeButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: FlowNodeRecord record })
                _openNode(record);
        }

        private void CompareNodeButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: FlowNodeRecord record })
                _compareNode(record);
        }

        private void LocateNodeButton_Click(object sender, RoutedEventArgs e)
        {
            if (CanLocate && sender is Button { Tag: FlowNodeRecord record })
                _locateNode(record);
        }

        private void DurationListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            DependencyObject? source = e.OriginalSource as DependencyObject;
            if (FindVisualAncestor<Button>(source) != null)
                return;

            if (FindVisualAncestor<ListBoxItem>(source)?.DataContext is not FlowNodeDurationAnalysis item)
                return;

            _openNode(item.Record);
            e.Handled = true;
        }

        private void DurationListBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter
                || FindVisualAncestor<Button>(e.OriginalSource as DependencyObject) != null)
            {
                return;
            }

            if (OpenSelectedNode())
                e.Handled = true;
        }

        private bool OpenSelectedNode()
        {
            if (DurationListBox.SelectedItem is not FlowNodeDurationAnalysis item)
                return false;

            _openNode(item.Record);
            return true;
        }

        private static T? FindVisualAncestor<T>(DependencyObject? source)
            where T : DependencyObject
        {
            DependencyObject? current = source;
            while (current != null)
            {
                if (current is T ancestor)
                    return ancestor;
                current = VisualTreeHelper.GetParent(current);
            }

            return null;
        }

        private void RenderTimeline(ScottPlot.WPF.WpfPlot timelinePlot)
        {
            timelinePlot.Plot.Clear();
            timelinePlot.Plot.Legend.ManualItems.Clear();
            timelinePlot.Plot.Legend.IsVisible = false;

            if (_session.Records.Count == 0)
            {
                timelinePlot.Plot.Title(string.Empty);
                timelinePlot.Plot.XLabel(string.Empty);
                timelinePlot.Plot.YLabel(string.Empty);
                timelinePlot.Plot.Axes.Left.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic();
                timelinePlot.Plot.Axes.NumericTicksBottom();
                timelinePlot.Plot.Axes.SetLimits(0, 1, 0, 1);
                timelinePlot.Refresh();
                return;
            }

            SetupChineseFonts(timelinePlot);
            // Cap the height per lane so a single short execution never fills the entire plot.
            TimelineHost.MaxHeight = 86 + _session.Records.Count * 40d;
            timelinePlot.Plot.FigureBackground.Color = ScottPlot.Colors.Transparent;
            timelinePlot.Plot.DataBackground.Color = ScottPlot.Colors.Transparent;
            timelinePlot.Plot.Axes.Color(PlotColor("SecondaryTextBrush"));
            timelinePlot.Plot.Grid.MajorLineColor = PlotColor("ButtonBorderBrush");
            DateTime baseTime = _session.Records.Min(item => item.StartTime);
            double totalMs = _session.Records.Max(item =>
                ((item.EndTime ?? item.StartTime) - baseTime).TotalMilliseconds);
            totalMs = Math.Max(1, totalMs);

            ScottPlot.Color completedColor = ScottPlot.Color.FromHex("#4D8DFF");
            ScottPlot.Color timeoutColor = PlotColor("AnalysisFailure");
            ScottPlot.Color warningColor = PlotColor("AnalysisWarning");
            var bars = new List<ScottPlot.Bar>(_session.Records.Count);
            var ticks = new List<ScottPlot.Tick>(_session.Records.Count);
            var durations = _session.DurationItems.ToDictionary(item => item.Record);

            for (int index = 0; index < _session.Records.Count; index++)
            {
                FlowNodeRecord record = _session.Records[index];
                FlowNodeDurationAnalysis duration = durations[record];
                double startOffset = Math.Max(0, (record.StartTime - baseTime).TotalMilliseconds);
                double endOffset = Math.Max(
                    startOffset,
                    ((record.EndTime ?? record.StartTime) - baseTime).TotalMilliseconds);
                double yPosition = _session.Records.Count - 1 - index;
                ScottPlot.Color color = duration.IsTimedOut
                    ? timeoutColor
                    : duration.IsWarning
                        ? warningColor
                        : completedColor;

                if (endOffset == startOffset)
                {
                    // An instantaneous step or a missing end time has a position, but no interval to draw.
                    timelinePlot.Plot.Add.Marker(startOffset, yPosition, ScottPlot.MarkerShape.FilledCircle, 9, color);
                }
                else
                {
                    bars.Add(new ScottPlot.Bar
                    {
                        Position = yPosition,
                        ValueBase = startOffset,
                        Value = endOffset,
                        FillColor = color,
                        Size = 0.44,
                        LineWidth = 0
                    });
                }

                string nodeName = string.IsNullOrWhiteSpace(record.NodeName) ? "Unknown" : record.NodeName;
                string label = nodeName.Length <= 18 ? nodeName : nodeName[..17] + "…";
                ticks.Add(new ScottPlot.Tick(yPosition, $"{index + 1}. {label}"));
            }

            if (bars.Count > 0)
                timelinePlot.Plot.Add.Bars(bars.ToArray()).Horizontal = true;
            timelinePlot.Plot.Axes.Left.TickGenerator =
                new ScottPlot.TickGenerators.NumericManual(ticks.ToArray());
            timelinePlot.Plot.XLabel(EngineLocalization.Get("时间 (ms)"));
            timelinePlot.Plot.YLabel(string.Empty);
            double left = bars.Count == _session.Records.Count ? 0 : -totalMs * 0.015;
            timelinePlot.Plot.Axes.SetLimitsX(left, totalMs * 1.04);
            UpdateTimelineViewport();
        }

        private void TimelineHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.HeightChanged)
                UpdateTimelineViewport();
        }

        private void UpdateTimelineViewport()
        {
            if (TimelineHost.Content is not ScottPlot.WPF.WpfPlot || _session.Records.Count == 0)
                return;

            // Keep a readable lane for each name and a fixed time axis, even for very long runs.
            int count = _session.Records.Count;
            int visible = Math.Clamp((int)((TimelineHost.ActualHeight - 64) / 20), 1, count);
            TimelineScroll.ViewportSize = visible;
            TimelineScroll.LargeChange = visible;
            TimelineScroll.Maximum = count - visible;
            TimelineScroll.Visibility = visible < count ? Visibility.Visible : Visibility.Collapsed;
            SetTimelineRange();
        }

        private void TimelineScroll_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => SetTimelineRange();

        private void SetTimelineRange()
        {
            if (TimelineHost.Content is not ScottPlot.WPF.WpfPlot plot)
                return;

            double top = _session.Records.Count - Math.Round(TimelineScroll.Value) - 0.5;
            plot.Plot.Axes.SetLimitsY(top - TimelineScroll.ViewportSize, top);
            plot.Refresh();
        }

        private void Timeline_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (!TimelineScroll.IsVisible || Keyboard.Modifiers != ModifierKeys.None)
                return;

            double lines = SystemParameters.WheelScrollLines < 0 ? TimelineScroll.LargeChange : SystemParameters.WheelScrollLines;
            TimelineScroll.Value = Math.Clamp(TimelineScroll.Value - e.Delta * lines / 120d, 0, TimelineScroll.Maximum);
            e.Handled = true;
        }

        private ScottPlot.Color PlotColor(string resource)
        {
            Color color = ((SolidColorBrush)FindResource(resource)).Color;
            return new ScottPlot.Color(color.R, color.G, color.B);
        }

        private static void SetupChineseFonts(ScottPlot.WPF.WpfPlot timelinePlot)
        {
            string chineseFont = ScottPlot.Fonts.Detect("中文");
            timelinePlot.Plot.Axes.Title.Label.FontName = chineseFont;
            timelinePlot.Plot.Axes.Left.Label.FontName = chineseFont;
            timelinePlot.Plot.Axes.Bottom.Label.FontName = chineseFont;
            timelinePlot.Plot.Axes.Left.TickLabelStyle.FontName = chineseFont;
            timelinePlot.Plot.Axes.Left.TickLabelStyle.FontSize = 15;
            timelinePlot.Plot.Axes.Bottom.TickLabelStyle.FontSize = 14;
            timelinePlot.Plot.Axes.Bottom.TickLabelStyle.FontName = chineseFont;
            timelinePlot.Plot.Legend.FontName = chineseFont;
        }
    }
}
