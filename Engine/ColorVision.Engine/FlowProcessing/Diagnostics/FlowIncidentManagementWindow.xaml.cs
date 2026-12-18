using ColorVision.Themes;
using ColorVision.UI;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.Engine.FlowProcessing.Diagnostics
{
    internal partial class FlowIncidentManagementWindow : Window
    {
        private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(typeof(FlowIncidentManagementWindow));
        private readonly HashSet<Task> serviceOperations = new();
        private readonly Func<FlowIncidentDetail, bool>? focusFlowNode;
        private readonly bool autoLoad;
        private readonly Func<long, Task<FlowIncidentDetail>>? detailLoader;
        private readonly Action<string, Exception>? reportError;
        private FlowIncidentService? service;
        private FlowIncidentQuery? appliedQuery;
        private FlowIncidentPage? currentPage;
        private FlowIncidentDetail? selectedDetail;
        private long? actionNoteIncidentId;
        private bool isBusy;
        private bool isClosed;
        private int selectionVersion;
        private CopilotDynamicContextSession? copilotContextSession;
        private CopilotFlowIncidentContextSnapshot? copilotSelectionSnapshot;

        internal FlowIncidentManagementWindow(
            Func<FlowIncidentDetail, bool>? focusFlowNode = null,
            bool autoLoad = true,
            Func<long, Task<FlowIncidentDetail>>? detailLoader = null,
            Action<string, Exception>? reportError = null)
        {
            this.focusFlowNode = focusFlowNode;
            this.autoLoad = autoLoad;
            this.detailLoader = detailLoader;
            this.reportError = reportError;
            InitializeComponent();
            Loaded += Window_Loaded;
            this.ApplyCaption();
            OperatorTextBox.Text = Environment.UserName;
            UpdateActionButtons();
        }

        private async void Window_Initialized(object sender, EventArgs e)
        {
            if (autoLoad)
                await RefreshAsync();
        }

        private async Task RefreshAsync(
            int? requestedPage = null,
            long? preferredIncidentId = null)
        {
            if (isClosed || isBusy)
                return;
            FlowIncidentQuery query = requestedPage is int page && appliedQuery != null
                ? appliedQuery with { PageNumber = page }
                : CreateQuery();

            SetBusy(true);
            try
            {
                FlowIncidentService? targetService = service;
                if (targetService == null)
                {
                    targetService = await Task.Run(() => new FlowIncidentService());
                    if (isClosed)
                    {
                        _ = DisposeServiceAsync(targetService, Task.CompletedTask);
                        return;
                    }
                    service = targetService;
                }
                FlowIncidentPage result =
                    await RunServiceOperationAsync(() => targetService.Query(query));
                if (isClosed)
                    return;
                appliedQuery = query;
                currentPage = result;
                IncidentDataGrid.ItemsSource = result.Items;
                PageStatusText.Text = EngineLocalization.Format(
                    $"第 {result.PageNumber} / {result.TotalPages} 页，共 {result.TotalCount} 条");

                FlowIncidentListItem? preferred = null;
                if (preferredIncidentId.HasValue)
                {
                    foreach (FlowIncidentListItem item in result.Items)
                    {
                        if (item.IncidentId == preferredIncidentId.Value)
                        {
                            preferred = item;
                            break;
                        }
                    }
                }
                IncidentDataGrid.SelectedItem =
                    preferred
                    ?? (result.Items.Count > 0 ? result.Items[0] : null);
                if (result.Items.Count == 0)
                    ClearDetail();
            }
            catch (Exception ex)
            {
                if (!isClosed)
                    ShowError("读取 Incident 失败", ex);
            }
            finally
            {
                if (!isClosed)
                    SetBusy(false);
            }
        }

        private FlowIncidentQuery CreateQuery()
        {
            string state =
                (StateFilterComboBox.SelectedItem as ComboBoxItem)?.Tag
                    ?.ToString()
                ?? FlowIncidentStates.Active;
            return new FlowIncidentQuery
            {
                State = state,
                Severity = SeverityFilterTextBox.Text,
                Kind = KindFilterTextBox.Text,
                SearchText = SearchTextBox.Text,
                PageSize = 50,
            };
        }

        private async void IncidentDataGrid_SelectionChanged(
            object sender,
            SelectionChangedEventArgs e)
        {
            ClearDetail();
            var version = selectionVersion;
            if (IncidentDataGrid.SelectedItem
                is not FlowIncidentListItem selected
                || isClosed || service == null && detailLoader == null)
            {
                return;
            }
            if (actionNoteIncidentId != selected.IncidentId)
            {
                actionNoteIncidentId = selected.IncidentId;
                ActionNoteTextBox.Clear();
            }

            try
            {
                var capturedService = service;
                FlowIncidentDetail detail =
                    detailLoader != null ? await detailLoader(selected.IncidentId)
                        : await RunServiceOperationAsync(() => capturedService!.GetDetail(selected.IncidentId));
                if (!IsCurrentSelection(version, selected.IncidentId)
                    || detail.Incident.Id != selected.IncidentId)
                    return;

                selectedDetail = detail;
                DataContext = detail;
                EventDataGrid.ItemsSource = detail.Events;
                AttemptDataGrid.ItemsSource = detail.Attempts;
                var incident = detail.Incident;
                copilotSelectionSnapshot = new(incident.Id, incident.RunRecordId, incident.AttemptId,
                    incident.NodeId ?? string.Empty, incident.State, incident.Kind, incident.Severity);
                PublishCopilotContext();
                UpdateActionButtons();
            }
            catch (Exception ex)
            {
                if (!IsCurrentSelection(version, selected.IncidentId))
                    return;
                ClearDetail();
                ShowError("读取 Incident 详情失败", ex);
            }
        }

        private async void RefreshButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            await RefreshAsync();
        }

        private async void SearchTextBox_KeyDown(
            object sender,
            KeyEventArgs e)
        {
            if (e.Key != Key.Enter)
                return;
            e.Handled = true;
            await RefreshAsync();
        }

        private async void PreviousPageButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (currentPage is { PageNumber: > 1 } page)
                await RefreshAsync(page.PageNumber - 1);
        }

        private async void NextPageButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (currentPage is { } page && page.PageNumber < page.TotalPages)
                await RefreshAsync(page.PageNumber + 1);
        }

        private async void AcknowledgeButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (selectedDetail == null || service is not { } targetService || isBusy)
                return;

            long incidentId = selectedDetail.Incident.Id;
            string operatorName = OperatorTextBox.Text;
            string note = ActionNoteTextBox.Text;
            SetBusy(true);
            try
            {
                await RunServiceOperationAsync(() => targetService.Acknowledge(incidentId, operatorName, note));
                if (!isClosed)
                    ActionNoteTextBox.Clear();
            }
            catch (Exception ex)
            {
                if (!isClosed)
                    ShowError("确认 Incident 失败", ex);
                return;
            }
            finally
            {
                if (!isClosed)
                    SetBusy(false);
            }
            await RefreshAsync(currentPage?.PageNumber ?? 1, incidentId);
        }

        private async void ResolveButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (selectedDetail == null || service is not { } targetService || isBusy)
                return;
            string note = ActionNoteTextBox.Text;
            if (string.IsNullOrWhiteSpace(note))
            {
                MessageBox.Show(
                    this,
                    EngineLocalization.Get("关闭 Incident 前请填写处置结果。"),
                    EngineLocalization.Get("流程 Incident"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                ActionNoteTextBox.Focus();
                return;
            }

            long incidentId = selectedDetail.Incident.Id;
            string operatorName = OperatorTextBox.Text;
            SetBusy(true);
            try
            {
                await RunServiceOperationAsync(() => targetService.Resolve(incidentId, operatorName, note));
                if (!isClosed)
                    ActionNoteTextBox.Clear();
            }
            catch (Exception ex)
            {
                if (!isClosed)
                    ShowError("关闭 Incident 失败", ex);
                return;
            }
            finally
            {
                if (!isClosed)
                    SetBusy(false);
            }
            await RefreshAsync(currentPage?.PageNumber ?? 1, incidentId);
        }

        private void OpenRunAnalysisButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            FlowIncidentDetail? detail = selectedDetail;
            if (detail?.Run is not { Id: > 0, NodeBatchId: int batchId } run || batchId < 0)
            {
                MessageBox.Show(
                    this,
                    EngineLocalization.Get("该运行没有关联旧版 Batch 记录，无法打开节点耗时分析。")
                        + Environment.NewLine
                        + BuildStableIdentifiers(),
                    EngineLocalization.Get("流程 Incident"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            try
            {
                FlowNodeAttempt? attempt = detail.LinkedAttempt;
                var window = new FlowExecutionAnalysisWindow(
                    batchId,
                    run.SerialNumber,
                    detail.Incident.NodeId ?? attempt?.NodeId,
                    runRecordId: run.Id,
                    nodeRecordId: attempt?.LegacyNodeRecordId)
                {
                    Owner = this,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                };
                window.Show();
            }
            catch (Exception ex)
            {
                ShowError("打开运行分析失败", ex);
            }
        }

        private void LocateFlowNodeButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            try
            {
                if (selectedDetail != null
                    && focusFlowNode?.Invoke(selectedDetail) == true)
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                ShowError("定位流程节点失败", ex);
                return;
            }

            MessageBox.Show(
                this,
                EngineLocalization.Get("当前画布不是该 Incident 对应流程，或节点已不在当前版本中。")
                    + Environment.NewLine
                    + BuildStableIdentifiers(),
                EngineLocalization.Get("流程 Incident"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        private void CopyIdentifiersButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (selectedDetail == null)
                return;
            try
            {
                ColorVision.Common.Clipboard.SetText(BuildStableIdentifiers());
            }
            catch (Exception ex)
            {
                ShowError("复制稳定标识失败", ex);
            }
        }

        private string BuildStableIdentifiers()
        {
            if (selectedDetail == null)
                return EngineLocalization.Get("未选择 Incident。");
            return $"IncidentId={selectedDetail.Incident.Id}"
                + Environment.NewLine
                + $"RunRecordId={selectedDetail.Incident.RunRecordId}"
                + Environment.NewLine
                + $"RunKey={selectedDetail.Run?.RunKey ?? "—"}"
                + Environment.NewLine
                + $"FlowKey={selectedDetail.Run?.FlowKey ?? "—"}"
                + Environment.NewLine
                + $"TemplateId={selectedDetail.Run?.TemplateId.ToString() ?? "—"}"
                + Environment.NewLine
                + $"NodeId={selectedDetail.Incident.NodeId ?? "—"}";
        }

        private void ClearDetail()
        {
            selectionVersion++;
            copilotSelectionSnapshot = null;
            if (copilotContextSession?.IsCurrent == true)
                CopilotLiveContextRegistry.Clear(CopilotFlowIncidentAgentExtension.SourceId);
            selectedDetail = null;
            DataContext = null;
            EventDataGrid.ItemsSource = null;
            AttemptDataGrid.ItemsSource = null;
            UpdateActionButtons();
        }

        private void UpdateActionButtons()
        {
            string? state = selectedDetail?.Incident.State;
            bool canAcknowledge =
                string.Equals(
                    state,
                    FlowIncidentStates.Open,
                    StringComparison.Ordinal);
            bool canResolve =
                canAcknowledge
                || string.Equals(
                    state,
                    FlowIncidentStates.Acknowledged,
                    StringComparison.Ordinal);
            AcknowledgeButton.IsEnabled = !isBusy && canAcknowledge;
            ResolveButton.IsEnabled = !isBusy && canResolve;
            ActionNoteTextBox.IsEnabled = !isBusy && canResolve;
            PreviousPageButton.IsEnabled = !isBusy && currentPage?.PageNumber > 1;
            NextPageButton.IsEnabled = !isBusy && currentPage is { } page && page.PageNumber < page.TotalPages;
            OpenRunAnalysisButton.IsEnabled =
                !isBusy && selectedDetail != null;
            LocateFlowNodeButton.IsEnabled =
                !isBusy && focusFlowNode != null && selectedDetail?.Incident.NodeId != null;
            DiagnoseIncidentButton.IsEnabled = !isClosed && !isBusy && copilotSelectionSnapshot?.IncidentId > 0;
        }

        private bool IsCurrentSelection(int version, long incidentId) =>
            !isClosed && version == selectionVersion
            && IncidentDataGrid.SelectedItem is FlowIncidentListItem current && current.IncidentId == incidentId;

        private void Window_Loaded(object sender, RoutedEventArgs e) => EnsureCopilotContextRegistered();

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            EnsureCopilotContextRegistered();
            copilotContextSession?.Activate();
            PublishCopilotContext();
        }

        private void EnsureCopilotContextRegistered()
        {
            if (isClosed || copilotContextSession != null)
                return;
            try
            {
                copilotContextSession = CopilotFlowIncidentContextHub.Shared.Register(
                    CaptureCopilotSelectionAsync, GetType().Assembly.GetName().Version?.ToString());
                PublishCopilotContext();
            }
            catch (Exception ex)
            {
                Log.Warn("注册事故 Copilot 上下文失败", ex);
            }
        }

        private async Task<CopilotFlowIncidentContextSnapshot?> CaptureCopilotSelectionAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Dispatcher.CheckAccess())
                return await Dispatcher.InvokeAsync(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return isClosed ? null : copilotSelectionSnapshot;
                });
            return isClosed ? null : copilotSelectionSnapshot;
        }

        private void PublishCopilotContext()
        {
            if (isClosed || copilotContextSession?.IsCurrent != true || !IsActive || copilotSelectionSnapshot == null)
                return;
            CopilotBusinessContextCoordinator.Publish(CopilotBusinessContextBundle.FromItem(
                CopilotFlowIncidentAgentExtension.SourceId, CopilotFlowIncidentContextBuilder.BuildContextItem(copilotSelectionSnapshot)));
        }

        private void DiagnoseIncidentButton_Click(object sender, RoutedEventArgs e)
        {
            var snapshot = copilotSelectionSnapshot;
            if (isClosed || isBusy || snapshot == null || !IsCurrentSelection(selectionVersion, snapshot.IncidentId))
                return;
            var result = CopilotBusinessContextCoordinator.DispatchDiagnosis(
                CopilotBusinessContextBundle.FromItem(CopilotFlowIncidentAgentExtension.SourceId,
                    CopilotFlowIncidentContextBuilder.BuildContextItem(snapshot)),
                CopilotFlowIncidentContextBuilder.BuildDiagnosisPrompt(snapshot));
            if (!result.WasSent)
                MessageBox.Show(this, result.StatusMessage, "ColorVision", MessageBoxButton.OK,
                    result.IsAvailable ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }

        private void SetBusy(bool value)
        {
            isBusy = value;
            Mouse.OverrideCursor = value ? Cursors.Wait : null;
            UpdateActionButtons();
        }

        private void ShowError(string title, Exception ex)
        {
            if (reportError != null)
            {
                reportError(title, ex);
                return;
            }

            MessageBox.Show(
                this,
                ex.Message,
                EngineLocalization.Get(title),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }

        private async Task<T> RunServiceOperationAsync<T>(Func<T> operation)
        {
            Task<T> pending = Task.Run(operation);
            serviceOperations.Add(pending);
            try { return await pending; }
            finally { serviceOperations.Remove(pending); }
        }

        private static async Task DisposeServiceAsync(FlowIncidentService retired, Task pending)
        {
            try { await pending.ConfigureAwait(false); }
            catch (Exception ex) { Log.Warn("事故窗口关闭后，已发出的数据库操作失败。", ex); }

            try { await Task.Run(retired.Dispose).ConfigureAwait(false); }
            catch (Exception ex) { Log.Warn("释放事故窗口的数据库服务失败。", ex); }
        }

        protected override void OnClosed(EventArgs e)
        {
            isClosed = true;
            ClearDetail();
            copilotContextSession?.Dispose();
            copilotContextSession = null;
            FlowIncidentService? retired = service;
            service = null;
            if (retired != null)
                _ = DisposeServiceAsync(retired, Task.WhenAll(serviceOperations));
            Mouse.OverrideCursor = null;
            base.OnClosed(e);
        }
    }
}
