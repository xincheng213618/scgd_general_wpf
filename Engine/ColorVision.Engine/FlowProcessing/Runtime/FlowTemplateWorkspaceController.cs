using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.Services.RC;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;
using FlowEngineLib.Base;
using log4net;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace ColorVision.Engine.FlowProcessing;

internal sealed class FlowTemplateWorkspaceController : IDisposable
{
    private static readonly ILog log =
        LogManager.GetLogger(typeof(FlowTemplateWorkspaceController));

    private readonly FlowEngineManager _flowEngineManager;
    private readonly ViewFlow _view;
    private readonly Func<Task> _closeRunningFlowBeforeRefreshAsync;
    private readonly Action _invalidateExecutionPresentation;
    private readonly Action _resetNodeTitleProgress;
    private readonly Action<CVCommonNode> _unsubscribeNodeEvents;
    private readonly Action<CVCommonNode> _subscribeNodeEvents;
    private readonly Func<bool> _confirmDocumentReplacement;
    private readonly FlowTemplateRefreshGate _refreshGate = new();
    private readonly FlowTemplateWorkspaceState _workspaceState = new();
    private readonly object _selectionSync = new();
    private readonly List<CVBaseServerNode> _workspaceServerNodes = [];
    private CancellationTokenSource? _refreshCts;
    private bool _suppressSelectionRefresh;
    private FlowParam? _requestedFlowParam;
    private bool _requestedTemplateWasListed;
    private FlowParam? _loadedFlowParam;
    private bool _loadedTemplateWasListed;
    private string? _startNodeName;
    private bool _disposed;

    public FlowTemplateWorkspaceController(
        FlowEngineManager flowEngineManager,
        ViewFlow view,
        Func<Task> closeRunningFlowBeforeRefreshAsync,
        Action invalidateExecutionPresentation,
        Action resetNodeTitleProgress,
        Action<CVCommonNode> unsubscribeNodeEvents,
        Action<CVCommonNode> subscribeNodeEvents,
        Func<bool>? confirmDocumentReplacement = null)
    {
        _flowEngineManager = flowEngineManager;
        _view = view;
        _closeRunningFlowBeforeRefreshAsync =
            closeRunningFlowBeforeRefreshAsync;
        _invalidateExecutionPresentation =
            invalidateExecutionPresentation;
        _resetNodeTitleProgress = resetNodeTitleProgress;
        _unsubscribeNodeEvents = unsubscribeNodeEvents;
        _subscribeNodeEvents = subscribeNodeEvents;
        _confirmDocumentReplacement = confirmDocumentReplacement ?? view.ConfirmDocumentReplacement;
    }

    public void InitializeSelection()
    {
        int lastSelectedId = FlowEngineConfig.Instance.LastSelectFlow;
        if (TemplateFlow.IsUnavailableLocalTemplate(lastSelectedId))
        {
            MarkUnavailableSelection(lastSelectedId);
            return;
        }

        TemplateModel<FlowParam>? selectedTemplate =
            TemplateFlow.Params.FirstOrDefault(
                item => item.Id == lastSelectedId)
            ?? TemplateFlow.Params.FirstOrDefault();
        if (selectedTemplate == null)
            return;

        long generation;
        _suppressSelectionRefresh = true;
        try
        {
            generation = SetSelectedFlowTemplate(selectedTemplate);
        }
        finally
        {
            _suppressSelectionRefresh = false;
        }
        _ = RefreshAsync(generation, allowEmptyFlow: false, FlowWorkspaceReplacementMode.PreserveChanges);
    }

    public void OnFlowSelectionChanged(
        TemplateModel<FlowParam>? flowTemplate)
    {
        if (flowTemplate == null || _suppressSelectionRefresh)
            return;

        long generation = SetSelectedFlowTemplate(flowTemplate);
        _ = QueueSelectionRefreshAsync(generation);
    }

    public async Task<FlowTemplateExecutionSnapshotResult> SelectFlowTemplateAsync(
        TemplateModel<FlowParam> flowTemplate,
        bool allowEmptyFlow = false,
        FlowWorkspaceReplacementMode replacementMode = FlowWorkspaceReplacementMode.PreserveChanges)
    {
        CancelPendingRefresh();

        long generation;
        _suppressSelectionRefresh = true;
        try
        {
            generation = SetSelectedFlowTemplate(flowTemplate);
        }
        finally
        {
            _suppressSelectionRefresh = false;
        }

        return await RefreshAsync(generation, allowEmptyFlow, replacementMode);
    }

    public Task RefreshAsync(FlowWorkspaceReplacementMode replacementMode = FlowWorkspaceReplacementMode.PreserveChanges)
    {
        CancelPendingRefresh();
        long generation = _refreshGate.Advance();
        lock (_selectionSync)
        {
            _workspaceState.BeginRequest(
                generation,
                _requestedFlowParam?.Id);
        }
        return RefreshAsync(generation, allowEmptyFlow: false, replacementMode, reloadSavedContent: true);
    }

    public Task ReconcileTemplatesAsync()
    {
        if (_disposed || _view.IsStandalone)
            return Task.CompletedTask;

        FlowParam? loaded;
        bool wasListed;
        lock (_selectionSync)
        {
            loaded = _loadedFlowParam;
            wasListed = _loadedTemplateWasListed;
        }
        if (loaded == null || !wasListed)
            return Task.CompletedTask;

        TemplateModel<FlowParam>? latest = FindMatchingTemplate(loaded);
        bool sameCanvas = latest != null && string.Equals(loaded.DataBase64, latest.Value.DataBase64, StringComparison.Ordinal);
        bool unavailable = TemplateFlow.IsUnavailableLocalTemplate(loaded.Id);
        if (latest == null || (latest.Id != loaded.Id && !sameCanvas))
        {
            // A removed template or an old ID now assigned to a different flow
            // cannot remain the save target if the user keeps the draft.
            lock (_selectionSync)
            {
                _loadedFlowParam = null;
                _loadedTemplateWasListed = false;
                if (!_workspaceState.IsPending && ReferenceEquals(_requestedFlowParam, loaded))
                {
                    _requestedFlowParam = null;
                    _requestedTemplateWasListed = false;
                }
            }
            _flowEngineManager.SelectedFlowParam = null;
            _view.SetDocumentBaseline(null);
            _view.EditorCanvas.SetFlowDocumentViewKey(null);
            if (RequestedTemplateId == null && !unavailable)
                UpdateSelectedTemplateIndex(null);
            if (_workspaceState.IsPending)
                return Task.CompletedTask;
            if (unavailable)
            {
                MarkUnavailableSelection(loaded.Id);
                return Task.CompletedTask;
            }
            TemplateModel<FlowParam>? next = latest ?? TemplateFlow.Params.FirstOrDefault();
            return next == null
                ? RefreshAsync(FlowWorkspaceReplacementMode.Confirm)
                : SelectFlowTemplateAsync(next, allowEmptyFlow: true, FlowWorkspaceReplacementMode.Confirm);
        }

        // A newer user selection owns its pending refresh; closing the manager
        // must not cancel that request or interrupt a run on an unchanged graph.
        long generation = _refreshGate.Generation;
        if (_workspaceState.GetLoadedTemplateId(generation) is not int settledId
            || RequestedTemplateId != loaded.Id)
        {
            return Task.CompletedTask;
        }
        if (!sameCanvas)
            return SelectFlowTemplateAsync(latest, replacementMode: FlowWorkspaceReplacementMode.Confirm);

        lock (_selectionSync)
        {
            _requestedFlowParam = latest.Value;
            _requestedTemplateWasListed = true;
            _loadedFlowParam = latest.Value;
            if (settledId != latest.Id)
            {
                // The graph is unchanged, but an execution snapshot for the old
                // numeric ID must no longer authorize a new run.
                long reboundGeneration = _refreshGate.Advance();
                _workspaceState.BeginRequest(reboundGeneration, latest.Id);
                _workspaceState.TryCompleteLoaded(reboundGeneration, latest.Id);
            }
        }
        _flowEngineManager.SelectedFlowParam = latest.Value;
        UpdateSelectedTemplateIndex(latest);
        return Task.CompletedTask;
    }

    private static TemplateModel<FlowParam>? FindMatchingTemplate(FlowParam flowParam)
    {
        TemplateModel<FlowParam>? byId = TemplateFlow.Params.FirstOrDefault(item => item.Id == flowParam.Id);
        if (string.IsNullOrWhiteSpace(flowParam.FlowKey) || string.Equals(byId?.Value.FlowKey, flowParam.FlowKey, StringComparison.Ordinal))
            return byId;

        // A legacy shared resource can appear under several templates. Without
        // the same ID, an ambiguous FlowKey cannot identify the old document.
        var matches = TemplateFlow.Params.Where(item => string.Equals(item.Value.FlowKey, flowParam.FlowKey, StringComparison.Ordinal)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private void UpdateSelectedTemplateIndex(TemplateModel<FlowParam>? selected, bool rememberSelection = true)
    {
        int index = selected == null ? -1 : FlowTemplateSelectionRules.ResolveTemplateIndex(
            TemplateFlow.Params.Select(item => item.Id), selected.Id);
        bool wasSuppressed = _suppressSelectionRefresh;
        _suppressSelectionRefresh = true;
        try
        {
            if (_flowEngineManager.TemplateFlowParamsIndex != index)
                _flowEngineManager.TemplateFlowParamsIndex = index;
            if (rememberSelection)
                FlowEngineConfig.Instance.LastSelectFlow = selected?.Id ?? 0;
        }
        finally
        {
            _suppressSelectionRefresh = wasSuppressed;
        }
    }

    private void MarkUnavailableSelection(int templateId)
    {
        long generation = _refreshGate.Advance();
        _workspaceState.BeginRequest(generation, templateId);
        _workspaceState.TryCompleteFailed(generation, UnavailableTemplateMessage());
        UpdateSelectedTemplateIndex(null, rememberSelection: false);
    }

    private static string UnavailableTemplateMessage()
        => EngineLocalization.Get("所选本地流程无法读取，请在流程模板管理器中核对后重新选择。");

    public bool IsConfirmingDocumentReplacement { get; private set; }

    public void AdoptSavedCanvas(TemplateModel<FlowParam> flowTemplate)
    {
        // A first save inside the replacement prompt belongs to the visible canvas.
        // Keep the pending selection (including any newer debounced request) alive.
        if (IsConfirmingDocumentReplacement)
        {
            lock (_selectionSync)
            {
                _loadedFlowParam = flowTemplate.Value;
                _loadedTemplateWasListed = TemplateFlow.Params.Any(item => item.Id == flowTemplate.Id);
            }
            _flowEngineManager.SelectedFlowParam = flowTemplate.Value;
            RefreshStartNodeSelection();
            return;
        }

        // First save associates the canvas already on screen; reloading it would
        // discard its editing state and race the ComboBox selection refresh.
        CancelPendingRefresh();
        long generation = SetSelectedFlowTemplate(flowTemplate);
        lock (_selectionSync)
        {
            _loadedFlowParam = flowTemplate.Value;
            _loadedTemplateWasListed = TemplateFlow.Params.Any(item => item.Id == flowTemplate.Id);
        }
        _flowEngineManager.SelectedFlowParam = flowTemplate.Value;
        RefreshStartNodeSelection();
        _workspaceState.TryCompleteLoaded(generation, flowTemplate.Id);
    }

    private async Task<FlowTemplateExecutionSnapshotResult> RefreshAsync(
        long generation,
        bool allowEmptyFlow,
        FlowWorkspaceReplacementMode replacementMode,
        bool reloadSavedContent = false)
    {
        var result = SelectionChangedResult();
        await _refreshGate.ExecuteLatestAsync(
            generation,
            async isCurrent => result = await RefreshCoreAsync(
                generation,
                allowEmptyFlow,
                replacementMode,
                reloadSavedContent,
                isCurrent));
        return result;
    }

    private async Task<FlowTemplateExecutionSnapshotResult> RefreshCoreAsync(
        long generation,
        bool allowEmptyFlow,
        FlowWorkspaceReplacementMode replacementMode,
        bool reloadSavedContent,
        Func<bool> isCurrent)
    {
        byte[]? previousCanvasData = null;
        bool attemptedCanvasReplacement = false;
        try
        {
            if (!_workspaceState.TryMarkLoading(generation))
                return SelectionChangedResult();

            if (_view.STNodeEditorMain.IsModified && replacementMode != FlowWorkspaceReplacementMode.AlreadyConfirmed)
            {
                bool replace = false;
                if (replacementMode == FlowWorkspaceReplacementMode.Confirm)
                {
                    IsConfirmingDocumentReplacement = true;
                    try
                    {
                        replace = _confirmDocumentReplacement();
                    }
                    finally
                    {
                        IsConfirmingDocumentReplacement = false;
                    }
                }
                // A modal save/confirmation can pump a newer selection. Only its
                // own request may restore the selection or replace the canvas.
                if (!isCurrent() || _disposed)
                    return SelectionChangedResult();
                if (!replace)
                {
                    RestoreSelection(generation);
                    return FlowTemplateExecutionSnapshotResult.Failed(
                        EngineLocalization.Get("当前流程有未保存的修改，已取消切换。"));
                }
            }

            await _closeRunningFlowBeforeRefreshAsync();
            if (!isCurrent() || _disposed)
                return SelectionChangedResult();

            MqttRCService.GetInstance().QueryServices();
            if (!isCurrent() || _disposed)
                return SelectionChangedResult();

            FlowParam? flowParam = ResolveRequestedFlow(out TemplateModel<FlowParam>? selectedTemplate, reloadSavedContent);
            if (reloadSavedContent && flowParam != null)
                flowParam = TemplateFlow.ReadLatestSavedFlow(flowParam);
            if (flowParam == null)
            {
                if (RequestedTemplateId is int requestedId)
                {
                    string reason = TemplateFlow.IsUnavailableLocalTemplate(requestedId)
                        ? UnavailableTemplateMessage()
                        : EngineLocalization.Get("所选流程模板已不存在或无法识别，已保留原画布。请重新选择。");
                    RestoreSelection(generation, reason);
                    return FlowTemplateExecutionSnapshotResult.Failed(reason);
                }
                if (isCurrent())
                {
                    ClearDisplayedFlow(null);
                    _workspaceState.TryCompleteEmpty(generation);
                }
                return FlowTemplateExecutionSnapshotResult.Failed(
                    ColorVision.Engine.Properties.Resources.Flow_NoValidFlowTemplateSelected);
            }

            if (string.IsNullOrEmpty(flowParam.DataBase64))
            {
                if (replacementMode != FlowWorkspaceReplacementMode.PreserveChanges
                    && !allowEmptyFlow && !LocalFlowTemplateStorage.IsLocalId(flowParam.Id))
                {
                    MessageBox.Show(
                        ColorVision.Engine.Properties.Resources
                            .Flow_CreateTemplateBeforeSelection);
                }
                if (isCurrent())
                {
                    ClearDisplayedFlow(flowParam);
                    CompleteLoadedSelection(generation, flowParam, selectedTemplate);
                }
                return LoadedSelectionResult(generation, flowParam);
            }

            previousCanvasData =
                _view.STNodeEditorMain.GetCanvasData();
            CVCommonNode[] previousNodes =
                _view.STNodeEditorMain.Nodes
                    .OfType<CVCommonNode>()
                    .ToArray();
            attemptedCanvasReplacement = true;
            _view.FlowEngineControl.LoadFromBase64(
                flowParam.DataBase64,
                MqttRCService.GetInstance().ServiceTokens);
            foreach (CVCommonNode node in previousNodes)
                _unsubscribeNodeEvents(node);
            if (!isCurrent() || _disposed)
                return SelectionChangedResult();

            _invalidateExecutionPresentation();
            _view.ShowExecutionSummary(string.Empty);
            IList<CVBaseServerNode> serverNodes =
                _view.IsStandalone
                    ? _workspaceServerNodes
                    : _flowEngineManager.CVBaseServerNodes;
            serverNodes.Clear();
            _resetNodeTitleProgress();
            _view.SetDocumentBaseline(flowParam);
            RefreshStartNodeSelection();

            lock (_selectionSync)
            {
                _loadedFlowParam = flowParam;
                _loadedTemplateWasListed = selectedTemplate != null;
            }
            if (!_view.IsStandalone)
                _flowEngineManager.SelectedFlowParam = flowParam;

            foreach (CVCommonNode node in
                _view.STNodeEditorMain.Nodes
                    .OfType<CVCommonNode>())
            {
                if (node is CVBaseServerNode serverNode)
                    serverNodes.Insert(0, serverNode);
                _subscribeNodeEvents(node);
            }
            _view.STNodeEditorMain.Invalidate();
            _flowEngineManager.Copilot.PublishContext();
            CompleteLoadedSelection(generation, flowParam, selectedTemplate);
            _view.FitLoadedFlowToViewport(FlowDisplayPreferenceStore.TemplateKey(flowParam));
            return LoadedSelectionResult(generation, flowParam);
        }
        catch (Exception ex)
        {
            log.Error(ex);
            if (isCurrent() && !_disposed)
            {
                if (attemptedCanvasReplacement
                    && previousCanvasData != null)
                {
                    RestorePreviousCanvas(previousCanvasData);
                }
                RestoreSelection(generation, "流程模板加载失败，已保留原画布。请刷新后重试。");
                if (replacementMode != FlowWorkspaceReplacementMode.PreserveChanges)
                {
                    Application.Current.Dispatcher.Invoke(() => MessageBox.Show(
                        Application.Current.GetActiveWindow(), ex.Message));
                }
            }
            return FlowTemplateExecutionSnapshotResult.Failed(ex.Message);
        }
    }

    private FlowTemplateExecutionSnapshotResult LoadedSelectionResult(long generation, FlowParam flowParam)
    {
        return _workspaceState.IsCurrentLoaded(generation, flowParam.Id)
            ? FlowTemplateExecutionSnapshotResult.Loaded(FlowTemplateExecutionSnapshot.Create(generation, flowParam))
            : SelectionChangedResult();
    }

    private static FlowTemplateExecutionSnapshotResult SelectionChangedResult()
    {
        return FlowTemplateExecutionSnapshotResult.Failed(
            EngineLocalization.Get("流程模板正在切换，请稍后重试。"));
    }

    private void CompleteLoadedSelection(long generation, FlowParam flowParam, TemplateModel<FlowParam>? selectedTemplate)
    {
        lock (_selectionSync)
        {
            if (!_workspaceState.TryCompleteLoaded(generation, flowParam.Id))
                return;
            _requestedFlowParam = flowParam;
            _requestedTemplateWasListed = selectedTemplate != null;
        }
        if (selectedTemplate != null && !ReferenceEquals(selectedTemplate.Value, flowParam))
        {
            selectedTemplate.Value = flowParam;
            selectedTemplate.Key = flowParam.Name;
        }
        if (!_view.IsStandalone && selectedTemplate != null)
            UpdateSelectedTemplateIndex(selectedTemplate);
    }

    private FlowParam? ResolveRequestedFlow(out TemplateModel<FlowParam>? listedTemplate, bool reloadSavedContent = false)
    {
        FlowParam? requested;
        bool wasListed;
        lock (_selectionSync)
        {
            requested = _requestedFlowParam;
            wasListed = _requestedTemplateWasListed;
        }
        listedTemplate = requested == null ? null : FindMatchingTemplate(requested);
        if (reloadSavedContent && (requested?.Database != null || requested?.LocalStorage != null))
            return requested;
        if (listedTemplate != null)
            return TemplateFlow.IsUnavailableLocalTemplate(listedTemplate.Id) ? null : listedTemplate.Value;

        return requested != null && !wasListed && !TemplateFlow.IsUnavailableLocalTemplate(requested.Id)
            ? requested
            : null;
    }

    public async Task<FlowTemplateExecutionSnapshotResult>
        WaitForExecutionSnapshotAsync()
    {
        if (_view.IsStandalone)
        {
            TemplateModel<FlowParam>? standaloneTemplate =
                _view.GetStandaloneExecutionTemplate();
            return standaloneTemplate == null
                ? FlowTemplateExecutionSnapshotResult.Failed(
                    ColorVision.Engine.Properties.Resources
                        .Flow_NoValidFlowTemplateSelected)
                : FlowTemplateExecutionSnapshotResult.Loaded(
                    FlowTemplateExecutionSnapshot.Create(
                        generation: 0,
                        standaloneTemplate.Value));
        }

        while (true)
        {
            FlowTemplateWorkspaceSettlement settlement =
                await _workspaceState.WaitForCurrentSettlementAsync();
            await _refreshGate.WaitUntilIdleAsync();
            if (settlement.Status
                != FlowTemplateWorkspaceStatus.Loaded)
            {
                return FlowTemplateExecutionSnapshotResult.Failed(
                    settlement.FailureReason
                    ?? ColorVision.Engine.Properties.Resources
                        .Flow_NoValidFlowTemplateSelected);
            }

            lock (_selectionSync)
            {
                if (!_workspaceState.IsCurrentLoaded(
                        settlement.Generation,
                        settlement.TemplateId))
                {
                    continue;
                }
                if (_loadedFlowParam == null
                    || _loadedFlowParam.Id != settlement.TemplateId)
                {
                    return FlowTemplateExecutionSnapshotResult.Failed(
                        "流程工作区状态不一致，请刷新后重试。");
                }

                if (TemplateFlow.IsUnavailableLocalTemplate(_loadedFlowParam.Id))
                    return FlowTemplateExecutionSnapshotResult.Failed(UnavailableTemplateMessage());

                return FlowTemplateExecutionSnapshotResult.Loaded(
                    FlowTemplateExecutionSnapshot.Create(
                        settlement.Generation,
                        _loadedFlowParam));
            }
        }
    }

    public bool IsCurrentExecutionSnapshot(
        FlowTemplateExecutionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return _view.IsStandalone
            || (!TemplateFlow.IsUnavailableLocalTemplate(snapshot.TemplateId)
                && _workspaceState.IsCurrentLoaded(
                snapshot.Generation,
                snapshot.TemplateId));
    }

    public FlowParam? ActiveFlowParam
    {
        get
        {
            if (_view.IsStandalone)
                return _view.GetStandaloneExecutionTemplate()?.Value;
            lock (_selectionSync)
                return _loadedFlowParam;
        }
    }

    /// <summary>
    /// Flow selected by the user, even while its canvas is still loading.
    /// Commands that operate on the current canvas must use ActiveFlowParam;
    /// history queries use this value so selection and analysis stay aligned.
    /// </summary>
    public FlowParam? RequestedFlowParam
    {
        get
        {
            if (_view.IsStandalone)
                return _view.GetStandaloneExecutionTemplate()?.Value;
            return ResolveRequestedFlow(out _)
                ?? ActiveFlowParam;
        }
    }

    public int? RequestedTemplateId
    {
        get
        {
            lock (_selectionSync)
                return _requestedFlowParam?.Id;
        }
    }

    public string[] RefreshStartNodeSelection(
        string? selectedName = null)
    {
        string[] startNodeNames =
            _view.FlowEngineControl.GetStartNodeNames();
        _startNodeName =
            FlowTemplateSelectionRules.ResolveStartNodeName(
                startNodeNames,
                selectedName,
                _startNodeName);
        return startNodeNames;
    }

    public string? SelectedStartNodeName => _startNodeName;

    public void SelectStartNode(string? startNodeName)
    {
        _startNodeName = startNodeName;
    }

    public void Dispose()
    {
        _disposed = true;
        CancelPendingRefresh();
        _workspaceState.Dispose();
        GC.SuppressFinalize(this);
    }

    private long SetSelectedFlowTemplate(
        TemplateModel<FlowParam> flowTemplate)
    {
        long generation = _refreshGate.Advance();
        lock (_selectionSync)
        {
            // A list refresh can replace Value on the wrapper for a reused ID.
            _requestedFlowParam = flowTemplate.Value;
            _requestedTemplateWasListed = FindMatchingTemplate(flowTemplate.Value) != null;
            _workspaceState.BeginRequest(
                generation,
                flowTemplate.Id);
        }
        int selectedIndex =
            FlowTemplateSelectionRules.ResolveTemplateIndex(
                TemplateFlow.Params.Select(item => item.Id),
                flowTemplate.Id);
        if (!_view.IsStandalone)
        {
            _flowEngineManager.TemplateFlowParamsIndex = selectedIndex;
            FlowEngineConfig.Instance.LastSelectFlow = flowTemplate.Id;
        }
        return generation;
    }

    private async Task QueueSelectionRefreshAsync(long generation)
    {
        CancelPendingRefresh();
        var cts = new CancellationTokenSource();
        _refreshCts = cts;
        try
        {
            // Coalesce selection events and let WPF finish processing input and bindings first.
            await _view.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, cts.Token);
            if (!_disposed)
                await RefreshAsync(generation, allowEmptyFlow: false, FlowWorkspaceReplacementMode.Confirm);
        }
        catch (TaskCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_refreshCts, cts))
            {
                _refreshCts = null;
                cts.Dispose();
            }
        }
    }

    private void CancelPendingRefresh()
    {
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = null;
    }

    private void ClearDisplayedFlow(FlowParam? flowParam)
    {
        foreach (CVCommonNode node in
            _view.STNodeEditorMain.Nodes
                .OfType<CVCommonNode>())
        {
            _unsubscribeNodeEvents(node);
        }

        _resetNodeTitleProgress();
        _view.FlowEngineControl.LoadFromBase64(string.Empty);
        _view.EditorCanvas.SetFlowDocumentViewKey(FlowDisplayPreferenceStore.TemplateKey(flowParam));
        _view.EditorCanvas.ResetCanvasInteractionMode();
        _view.SetDocumentBaseline(flowParam);
        RefreshStartNodeSelection();
        _workspaceServerNodes.Clear();
        if (!_view.IsStandalone)
            _flowEngineManager.CVBaseServerNodes.Clear();
        lock (_selectionSync)
        {
            _loadedFlowParam = flowParam;
            _loadedTemplateWasListed = flowParam != null && FindMatchingTemplate(flowParam) != null;
        }
        if (!_view.IsStandalone)
        {
            _flowEngineManager.SelectedFlowParam = flowParam;
            if (flowParam == null)
                _flowEngineManager.TemplateFlowParamsIndex = -1;
        }
        _view.STNodeEditorMain.Invalidate();
        _flowEngineManager.Copilot.PublishContext();
    }

    private void RestorePreviousCanvas(byte[] previousCanvasData)
    {
        try
        {
            byte[] currentCanvasData =
                _view.STNodeEditorMain.GetCanvasData();
            if (currentCanvasData.SequenceEqual(
                    previousCanvasData))
            {
                return;
            }

            foreach (CVCommonNode node in
                _view.STNodeEditorMain.Nodes
                    .OfType<CVCommonNode>())
            {
                _unsubscribeNodeEvents(node);
            }

            _view.FlowEngineControl.LoadFromBase64(
                Convert.ToBase64String(previousCanvasData));
            FlowParam? loadedFlowParam;
            lock (_selectionSync)
                loadedFlowParam = _loadedFlowParam;
            _view.SetDocumentBaseline(loadedFlowParam);
            RefreshStartNodeSelection();

            IList<CVBaseServerNode> serverNodes =
                _view.IsStandalone
                    ? _workspaceServerNodes
                    : _flowEngineManager.CVBaseServerNodes;
            serverNodes.Clear();
            foreach (CVCommonNode node in
                _view.STNodeEditorMain.Nodes
                    .OfType<CVCommonNode>())
            {
                if (node is CVBaseServerNode serverNode)
                    serverNodes.Insert(0, serverNode);
                _subscribeNodeEvents(node);
            }
            _view.STNodeEditorMain.Invalidate();
        }
        catch (Exception restoreException)
        {
            log.Error(
                "恢复流程加载失败前的画布失败。",
                restoreException);
        }
    }

    private void RestoreSelection(long generation, string? failureReason = null)
    {
        FlowParam? loadedFlowParam;
        TemplateModel<FlowParam>? loadedTemplate;
        lock (_selectionSync)
        {
            loadedFlowParam = _loadedFlowParam;
            loadedTemplate = loadedFlowParam == null ? null : FindMatchingTemplate(loadedFlowParam);
            _requestedFlowParam = loadedFlowParam;
            _requestedTemplateWasListed = _loadedTemplateWasListed;
            if (failureReason != null)
                _workspaceState.TryCompleteFailed(generation, failureReason);
            else if (loadedFlowParam != null)
                _workspaceState.TryCompleteLoaded(generation, loadedFlowParam.Id);
            else
                _workspaceState.TryCompleteEmpty(generation);
        }

        if (_view.IsStandalone)
            return;

        _flowEngineManager.SelectedFlowParam = loadedFlowParam;
        UpdateSelectedTemplateIndex(loadedTemplate, rememberSelection: loadedTemplate != null || loadedFlowParam == null);
        if (loadedTemplate == null && loadedFlowParam != null)
            FlowEngineConfig.Instance.LastSelectFlow = loadedFlowParam.Id;
    }
}

internal enum FlowWorkspaceReplacementMode
{
    PreserveChanges,
    Confirm,
    AlreadyConfirmed,
}

internal enum FlowTemplateWorkspaceStatus
{
    Empty,
    Pending,
    Loading,
    Loaded,
    Failed,
    Superseded,
    Disposed,
}

internal readonly record struct FlowTemplateWorkspaceSettlement(
    long Generation,
    FlowTemplateWorkspaceStatus Status,
    int? TemplateId,
    string? FailureReason);

internal sealed class FlowTemplateWorkspaceState : IDisposable
{
    private readonly object _sync = new();
    private long _generation;
    private FlowTemplateWorkspaceStatus _status =
        FlowTemplateWorkspaceStatus.Empty;
    private int? _templateId;
    private TaskCompletionSource<FlowTemplateWorkspaceSettlement>
        _settlement = CreateCompletedEmpty();
    private bool _disposed;

    public bool IsPending
    {
        get
        {
            lock (_sync)
                return !_disposed && _status is FlowTemplateWorkspaceStatus.Pending or FlowTemplateWorkspaceStatus.Loading;
        }
    }

    public void BeginRequest(long generation, int? templateId)
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _settlement.TrySetResult(
                new FlowTemplateWorkspaceSettlement(
                    _generation,
                    FlowTemplateWorkspaceStatus.Superseded,
                    _templateId,
                    null));
            _generation = generation;
            _templateId = templateId;
            _status = FlowTemplateWorkspaceStatus.Pending;
            _settlement =
                new TaskCompletionSource<
                    FlowTemplateWorkspaceSettlement>(
                    TaskCreationOptions
                        .RunContinuationsAsynchronously);
        }
    }

    public bool TryMarkLoading(long generation)
    {
        lock (_sync)
        {
            if (_disposed || generation != _generation)
                return false;
            _status = FlowTemplateWorkspaceStatus.Loading;
            return true;
        }
    }

    public bool TryCompleteLoaded(
        long generation,
        int templateId)
    {
        return TryComplete(
            generation,
            FlowTemplateWorkspaceStatus.Loaded,
            templateId,
            null);
    }

    public bool TryCompleteEmpty(long generation)
    {
        return TryComplete(
            generation,
            FlowTemplateWorkspaceStatus.Empty,
            null,
            null);
    }

    public bool TryCompleteFailed(
        long generation,
        string failureReason)
    {
        return TryComplete(
            generation,
            FlowTemplateWorkspaceStatus.Failed,
            _templateId,
            failureReason);
    }

    public async Task<FlowTemplateWorkspaceSettlement>
        WaitForCurrentSettlementAsync()
    {
        while (true)
        {
            Task<FlowTemplateWorkspaceSettlement> waitTask;
            long generation;
            lock (_sync)
            {
                generation = _generation;
                waitTask = _settlement.Task;
            }

            FlowTemplateWorkspaceSettlement settlement =
                await waitTask;
            lock (_sync)
            {
                if (generation == _generation
                    && settlement.Generation == _generation)
                {
                    return settlement;
                }
            }
        }
    }

    public bool IsCurrentLoaded(long generation, int? templateId)
        => templateId.HasValue && GetLoadedTemplateId(generation) == templateId;

    public int? GetLoadedTemplateId(long generation)
    {
        lock (_sync)
        {
            return !_disposed && _generation == generation && _status == FlowTemplateWorkspaceStatus.Loaded
                ? _templateId
                : null;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            _status = FlowTemplateWorkspaceStatus.Disposed;
            var disposedSettlement =
                new FlowTemplateWorkspaceSettlement(
                    _generation,
                    _status,
                    _templateId,
                    "流程工作区已经关闭。");
            _settlement.TrySetResult(disposedSettlement);
            _settlement =
                new TaskCompletionSource<
                    FlowTemplateWorkspaceSettlement>(
                    TaskCreationOptions
                        .RunContinuationsAsynchronously);
            _settlement.SetResult(disposedSettlement);
        }
    }

    private bool TryComplete(
        long generation,
        FlowTemplateWorkspaceStatus status,
        int? templateId,
        string? failureReason)
    {
        lock (_sync)
        {
            if (_disposed || generation != _generation)
                return false;
            _status = status;
            _templateId = templateId;
            _settlement.TrySetResult(
                new FlowTemplateWorkspaceSettlement(
                    generation,
                    status,
                    templateId,
                    failureReason));
            return true;
        }
    }

    private static TaskCompletionSource<
        FlowTemplateWorkspaceSettlement>
        CreateCompletedEmpty()
    {
        var completion =
            new TaskCompletionSource<
                FlowTemplateWorkspaceSettlement>(
                TaskCreationOptions
                    .RunContinuationsAsynchronously);
        completion.SetResult(
            new FlowTemplateWorkspaceSettlement(
                0,
                FlowTemplateWorkspaceStatus.Empty,
                null,
                null));
        return completion;
    }
}

internal sealed record FlowTemplateExecutionSnapshot(
    long Generation,
    int TemplateId,
    string FlowName,
    string DataBase64,
    int? ResourceId,
    string? ResourceCode,
    string? FlowKey,
    int? TemplateRevision,
    string? TemplateContentHash,
    string? LoadedContentHash)
{
    public static FlowTemplateExecutionSnapshot Create(
        long generation,
        FlowParam flowParam)
    {
        ArgumentNullException.ThrowIfNull(flowParam);
        return new FlowTemplateExecutionSnapshot(
            generation,
            flowParam.Id,
            flowParam.Name,
            flowParam.DataBase64,
            flowParam.ResourceId,
            flowParam.ResourceCode,
            flowParam.FlowKey,
            flowParam.TemplateRevision,
            flowParam.TemplateContentHash,
            flowParam.LoadedContentHash);
    }

    public FlowParam CreateFlowParam()
    {
        return new FlowParam
        {
            Id = TemplateId,
            Name = FlowName,
            DataBase64 = DataBase64,
            ResourceId = ResourceId,
            ResourceCode = ResourceCode,
            FlowKey = FlowKey,
            TemplateRevision = TemplateRevision,
            TemplateContentHash = TemplateContentHash,
            LoadedContentHash = LoadedContentHash,
        };
    }
}

internal readonly record struct
    FlowTemplateExecutionSnapshotResult(
        FlowTemplateExecutionSnapshot? Snapshot,
        string? FailureReason)
{
    public static FlowTemplateExecutionSnapshotResult Loaded(
        FlowTemplateExecutionSnapshot snapshot)
    {
        return new FlowTemplateExecutionSnapshotResult(
            snapshot,
            null);
    }

    public static FlowTemplateExecutionSnapshotResult Failed(
        string failureReason)
    {
        return new FlowTemplateExecutionSnapshotResult(
            null,
            failureReason);
    }
}

internal sealed class FlowTemplateRefreshGate
{
    private readonly SemaphoreSlim _serialGate = new(1, 1);
    private long _generation;
    private int _isRefreshing;

    public bool IsRefreshing => Volatile.Read(ref _isRefreshing) != 0;

    public long Generation => Volatile.Read(ref _generation);

    public long Advance()
    {
        return Interlocked.Increment(ref _generation);
    }

    public bool IsCurrent(long generation)
    {
        return generation == Generation;
    }

    public async Task ExecuteLatestAsync(
        long generation,
        Func<Func<bool>, Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        await _serialGate.WaitAsync();
        try
        {
            if (!IsCurrent(generation))
                return;

            Interlocked.Exchange(ref _isRefreshing, 1);
            await action(() => IsCurrent(generation));
        }
        finally
        {
            Interlocked.Exchange(ref _isRefreshing, 0);
            _serialGate.Release();
        }
    }

    public async Task WaitUntilIdleAsync()
    {
        await _serialGate.WaitAsync();
        _serialGate.Release();
    }
}

internal static class FlowTemplateSelectionRules
{
    public static int ResolveTemplateIndex(
        IEnumerable<int> templateIds,
        int selectedTemplateId)
    {
        int index = 0;
        foreach (int templateId in templateIds)
        {
            if (templateId == selectedTemplateId)
                return index;
            index++;
        }
        return -1;
    }

    public static string? ResolveStartNodeName(
        IReadOnlyCollection<string> availableNames,
        string? requestedName,
        string? currentName)
    {
        if (!string.IsNullOrWhiteSpace(requestedName)
            && availableNames.Contains(requestedName))
        {
            return requestedName;
        }

        if (!string.IsNullOrWhiteSpace(currentName)
            && availableNames.Contains(currentName))
        {
            return currentName;
        }

        return availableNames.FirstOrDefault();
    }
}
