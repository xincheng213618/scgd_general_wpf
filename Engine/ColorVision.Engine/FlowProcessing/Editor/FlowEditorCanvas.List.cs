using ColorVision.Common.MVVM;
using FlowEngineLib.End;
using FlowEngineLib.Start;
using ST.Library.UI.NodeEditor;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Point = System.Drawing.Point;

namespace ColorVision.Engine.FlowProcessing.Editor;

public partial class FlowEditorCanvas
{
    private const double FlowListHorizontalMargin = 20;
    private const double FlowColumnConnectorWidth = 20;
    private const double FlowColumnMinFitWidth = 296;
    private const double FlowColumnScrollingWidth = 332;
    private const double FlowColumnMaxWidth = 368;

    private FlowListProjection? _flowList;
    private bool _refreshFlowListPending;
    private bool _syncingFlowListSelection;
    private bool _bringFlowStepIntoViewPending;
    private bool _suppressAutoScrollOnSelection;
    private ContextMenu? _flowListMenu;
    private Popup? _flowStepPicker;
    private string? _flowDocumentViewKey;
    private bool? _flowDocumentViewChoice;
    private FlowDisplayPreferenceStore _flowViewPreferences = FlowDisplayPreferenceStore.Default;

    // These controls belong to the list template's own namescope. Graph-only editors never create it.
    private Grid FlowListLayout = null!;
    private ListBox FlowStepsList = null!;
    private ToggleButton ListAdvancedButton = null!;
    private Button AddFlowStepButton = null!;
    private TextBlock FlowListNotice = null!;
    private TextBlock FlowStepCountText = null!;
    private Border FlowStepCountBadge = null!;

    private void EnsureFlowListContent()
    {
        if (FlowListLayout != null)
            return;

        var template = (DataTemplate)Resources["FlowListTemplate"];
        var layout = (Grid)template.LoadContent();
        FlowStepsList = (ListBox)layout.FindName(nameof(FlowStepsList));
        ListAdvancedButton = (ToggleButton)layout.FindName(nameof(ListAdvancedButton));
        AddFlowStepButton = (Button)layout.FindName(nameof(AddFlowStepButton));
        FlowListNotice = (TextBlock)layout.FindName(nameof(FlowListNotice));
        FlowStepCountText = (TextBlock)layout.FindName(nameof(FlowStepCountText));
        FlowStepCountBadge = (Border)layout.FindName(nameof(FlowStepCountBadge));
        FlowListLayout = layout;
        FlowListSurface.Children.Add(layout);
        UpdateInspectorViewButtons();
    }

    internal bool IsListView { get; private set; }
    internal FlowNodeContextMenuService? NodeContextMenus { get; set; }
    internal FlowDisplayPreferenceStore FlowViewPreferences
    {
        get => _flowViewPreferences;
        set
        {
            if (ReferenceEquals(_flowViewPreferences, value))
                return;

            _flowViewPreferences.PreferencesReset -= FlowViewPreferencesReset;
            _flowViewPreferences = value;
            _flowViewPreferences.PreferencesReset += FlowViewPreferencesReset;
        }
    }

    internal void SetFlowDocumentViewKey(string? key, bool carryExplicitChoice = false)
    {
        bool keyChanged = !string.Equals(_flowDocumentViewKey, key, StringComparison.Ordinal);
        _flowDocumentViewKey = key;
        if (!carryExplicitChoice)
            _flowDocumentViewChoice = null;
        else if (keyChanged && key != null && _flowDocumentViewChoice is bool choice)
            FlowViewPreferences.Write(key, choice);
    }

    private void ApplyDocumentFlowView()
    {
        var (explicitChoice, useGraphByDefault) = FlowViewPreferences.Read(_flowDocumentViewKey);
        _flowDocumentViewChoice = explicitChoice;
        FlowListProjection projection = FlowListProjection.Build(STNodeEditorMain, includeRows: explicitChoice ?? !useGraphByDefault);
        SetListView(explicitChoice ?? (!useGraphByDefault && projection.PreferListByDefault), projection);
    }

    private void FlowViewPreferencesReset(object? sender, EventArgs e)
    {
        _ = Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
        {
            if (_disposed || !ReferenceEquals(sender, FlowViewPreferences))
                return;

            CloseFlowListMenu();
            ApplyDocumentFlowView();
        }));
    }

    private void FlowViewSelector_Click(object sender, RoutedEventArgs e)
    {
        FlowListProjection projection = FlowListProjection.Build(STNodeEditorMain, includeRows: !IsListView);
        SetListView(!IsListView, projection);
        if (projection.CanShowList)
        {
            _flowDocumentViewChoice = IsListView;
            if (_flowDocumentViewKey != null)
                FlowViewPreferences.Write(_flowDocumentViewKey, IsListView);
        }
    }

    private void SetListView(bool showList, FlowListProjection projection)
    {
        showList &= projection.CanShowList;
        FlowViewSelector.Visibility = projection.CanShowList ? Visibility.Visible : Visibility.Collapsed;
        FlowViewSelector.IsChecked = showList;
        if (IsListView == showList)
        {
            if (showList)
                RefreshFlowList(projection);
            return;
        }

        if (showList)
            EnsureFlowListContent();
        IsListView = showList;
        // Keep the highlighted step, but wait for a canvas interaction before opening its inspector.
        _hidePropertyEditorUntilNextSelection = !showList;
        string action = EngineLocalization.Get(showList ? "Flow_ViewSelector_ShowGraph" : "Flow_ViewSelector_ShowList");
        FlowViewSelector.ToolTip = action;
        AutomationProperties.SetHelpText(FlowViewSelector, action);
        // Hidden keeps the editor measured for navigation and retains its viewport and history.
        STNodeEditorMain.Visibility = showList ? Visibility.Hidden : Visibility.Visible;
        CanvasDragLockButton.Visibility = showList ? Visibility.Collapsed : Visibility.Visible;
        FlowListSurface.Visibility = showList ? Visibility.Visible : Visibility.Collapsed;

        if (showList)
        {
            RefreshFlowList(projection);
        }
        else
        {
            CloseFlowListMenu();
            _syncingFlowListSelection = true;
            FlowStepsList.ItemsSource = null;
            _syncingFlowListSelection = false;
            _flowList = null;
        }
        UpdatePropertyPanelSizeLimit();
        RefreshNodePropertyPanel();
        QueuePropertyPanelPositionUpdate();
        CommandManager.InvalidateRequerySuggested();
    }

    private void QueueFlowListRefresh()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(QueueFlowListRefresh));
            return;
        }
        if (_disposed || _refreshFlowListPending)
            return;

        _refreshFlowListPending = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
        {
            _refreshFlowListPending = false;
            if (!_disposed)
                RefreshFlowList();
        }));
    }

    private void FlowListHistoryChanged(object? sender, EventArgs e) => QueueFlowListRefresh();

    private void RefreshFlowList() => SetListView(IsListView, FlowListProjection.Build(STNodeEditorMain, includeRows: IsListView));

    private void RefreshFlowList(FlowListProjection projection)
    {
        _flowList = projection;
        bool empty = STNodeEditorMain.Nodes.Count == 0;
        bool canConnectBoundaries = CanInsertBetweenBoundaries();
        AddFlowStepButton.Visibility = empty || canConnectBoundaries || projection.IsComplete ? Visibility.Visible : Visibility.Collapsed;

        string notice = empty || canConnectBoundaries || (projection.IsLinear && projection.LastStep == null)
            ? EngineLocalization.Get("添加第一个步骤，系统会连接流程首尾。")
            : !projection.IsComplete ? EngineLocalization.Get("流程连接不完整，可切换到节点图修改。") : string.Empty;
        FlowListNotice.Text = notice;
        FlowListNotice.Visibility = notice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        _syncingFlowListSelection = true;
        try
        {
            var previous = FlowStepsList.Items.OfType<StepItem>().ToDictionary(step => step.Row.Node);
            var steps = projection.Rows.Select(row =>
            {
                if (!previous.TryGetValue(row.Node, out var step))
                    step = new StepItem(this, row);
                step.Update(row, ReferenceEquals(row, projection.Rows[^1]), CanDeleteFlowStep(row.Node));
                return step;
            }).ToArray();
            if (!steps.SequenceEqual(FlowStepsList.Items.OfType<StepItem>()))
            {
                FlowStepsList.ItemsSource = steps;
            }
            UpdateFlowListColumnLayout();
        }
        finally
        {
            _syncingFlowListSelection = false;
        }
        FlowStepCountText.Text = projection.Rows.Count.ToString(CultureInfo.InvariantCulture);
        FlowStepCountBadge.Visibility = projection.Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SyncFlowListSelection(selectFirstIfNone: true);
        FlowStepsList.Visibility = projection.Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ListAdvancedButton.IsEnabled = projection.Rows.Count > 0;
    }

    private void SyncFlowListSelection(bool selectFirstIfNone = false)
    {
        if (!IsListView || _syncingFlowListSelection)
            return;

        StepItem? step = ShouldShowPropertyEditor(STNodeEditorMain) ? FlowStepsList.Items.OfType<StepItem>()
            .FirstOrDefault(item => ReferenceEquals(item.Row.Node, STNodeEditorMain.ActiveNode)) : null;
        if (step == null && selectFirstIfNone && FlowStepsList.Items.Count > 0)
        {
            step = (StepItem)FlowStepsList.Items[0];
            SelectFlowListNode(step.Row.Node);
        }

        _syncingFlowListSelection = true;
        try
        {
            if (!ReferenceEquals(FlowStepsList.SelectedItem, step))
            {
                FlowStepsList.SelectedItem = step;
                QueueBringSelectedFlowStepIntoView();
            }

            AddFlowStepButton.IsEnabled = TryGetAddStepPlacement(step, out _, out _);
        }
        finally
        {
            _syncingFlowListSelection = false;
        }
    }

    private void FlowStepsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsListView || _syncingFlowListSelection || !ReferenceEquals(e.OriginalSource, FlowStepsList))
            return;

        var step = FlowStepsList.SelectedItem as StepItem;
        SelectFlowListNode(step?.Row.Node);
        if (!_suppressAutoScrollOnSelection)
            QueueBringSelectedFlowStepIntoView();
        AddFlowStepButton.IsEnabled = TryGetAddStepPlacement(step, out _, out _);
    }

    private void FlowStepsList_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject element
            || ItemsControl.ContainerFromElement(FlowStepsList, element) is not ListBoxItem item)
            return;

        bool interactiveTarget = IsInteractiveStepElement(element, item);
        _suppressAutoScrollOnSelection = interactiveTarget;
        try
        {
            item.IsSelected = true;
        }
        finally
        {
            _suppressAutoScrollOnSelection = false;
        }

        if (!interactiveTarget)
            QueueBringSelectedFlowStepIntoView();
    }

    private void FlowStepsList_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed)
            return;

        if (e.OriginalSource is DependencyObject element
            && ItemsControl.ContainerFromElement(FlowStepsList, element) is ListBoxItem item)
        {
            item.IsSelected = true;
            QueueBringSelectedFlowStepIntoView();
        }
    }

    private static bool IsInteractiveStepElement(DependencyObject source, DependencyObject container)
    {
        if (container is ListBoxItem item
            && item.Template.FindName("ParameterColumn", item) is DependencyObject parameterColumn
            && IsDescendantOrSelf(source, parameterColumn))
            return true;

        DependencyObject? current = source;
        while (current != null && !ReferenceEquals(current, container))
        {
            if (current is ButtonBase or TextBoxBase or PasswordBox or ComboBox or Slider)
                return true;
            current = GetParent(current);
        }
        return false;
    }

    private static bool IsDescendantOrSelf(DependencyObject? element, DependencyObject ancestor)
    {
        DependencyObject? current = element;
        while (current != null)
        {
            if (ReferenceEquals(current, ancestor))
                return true;
            current = GetParent(current);
        }
        return false;
    }

    internal void UpdateFlowListColumnLayout()
    {
        if (FlowListLayout == null)
            return;

        double availableWidth = Math.Max(0, ActualWidth - 2 * FlowListHorizontalMargin);
        int count = FlowStepsList.Items.Count;
        if (count == 0)
        {
            FlowListLayout.MinWidth = availableWidth > 0 ? Math.Min(460, availableWidth) : 0;
            return;
        }

        FlowListLayout.MinWidth = 0;
        if (availableWidth <= 0)
            return;

        double totalConnectors = Math.Max(0, count - 1) * FlowColumnConnectorWidth;
        double fitWidth = Math.Floor((availableWidth - totalConnectors - 2) / count);
        double columnWidth = fitWidth >= FlowColumnMinFitWidth
            ? Math.Min(FlowColumnMaxWidth, fitWidth)
            : Math.Min(FlowColumnScrollingWidth, Math.Max(240, Math.Floor(availableWidth - 24)));

        if (FlowStepsList.Resources["FlowColumnWidth"] is not double current || Math.Abs(current - columnWidth) > 0.5)
            FlowStepsList.Resources["FlowColumnWidth"] = columnWidth;

        QueueBringSelectedFlowStepIntoView();
    }

    private void QueueBringSelectedFlowStepIntoView()
    {
        if (_bringFlowStepIntoViewPending)
            return;

        _bringFlowStepIntoViewPending = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _bringFlowStepIntoViewPending = false;
            if (_disposed || !IsListView || FlowStepsList.SelectedItem is not StepItem step
                || ViewHelper.FindVisualChild<ScrollViewer>(FlowStepsList) is not { ScrollableWidth: > 0 } scroll)
                return;

            FlowStepsList.UpdateLayout();
            if (FlowStepsList.ItemContainerGenerator.ContainerFromItem(step) is not ListBoxItem item)
                return;

            FrameworkElement target = item.Template.FindName("StepCard", item) as FrameworkElement ?? item;
            double cardLeft = target.TranslatePoint(new System.Windows.Point(0, 0), scroll).X;
            double cardRight = cardLeft + target.ActualWidth;
            const double edgePadding = 8;

            if (target.ActualWidth >= scroll.ViewportWidth)
            {
                scroll.ScrollToHorizontalOffset(Math.Clamp(scroll.HorizontalOffset + cardLeft, 0, scroll.ScrollableWidth));
            }
            else if (cardLeft < 0)
            {
                scroll.ScrollToHorizontalOffset(Math.Clamp(scroll.HorizontalOffset + cardLeft - edgePadding, 0, scroll.ScrollableWidth));
            }
            else if (cardRight > scroll.ViewportWidth)
            {
                scroll.ScrollToHorizontalOffset(Math.Clamp(
                    scroll.HorizontalOffset + cardRight - scroll.ViewportWidth + edgePadding,
                    0,
                    scroll.ScrollableWidth));
            }
        }));
    }

    private void FlowStepsList_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((sender == FlowStepsList && (Keyboard.Modifiers & ModifierKeys.Shift) != ModifierKeys.Shift)
            || ViewHelper.FindVisualChild<ScrollViewer>(FlowStepsList) is not { ScrollableWidth: > 0 } scroll)
            return;

        scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - e.Delta);
        e.Handled = true;
    }

    private void FlowStepScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer stepScroll)
            return;

        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        if (!shift && stepScroll.ScrollableHeight > 0)
            return;

        if (!shift && HasScrollableNestedControl(e.OriginalSource as DependencyObject, stepScroll))
            return;

        if (ViewHelper.FindVisualChild<ScrollViewer>(FlowStepsList) is { ScrollableWidth: > 0 } boardScroll)
        {
            boardScroll.ScrollToHorizontalOffset(boardScroll.HorizontalOffset - e.Delta);
            e.Handled = true;
        }
    }

    private static bool HasScrollableNestedControl(DependencyObject? source, DependencyObject stopAt)
    {
        DependencyObject? current = source;
        while (current != null && !ReferenceEquals(current, stopAt))
        {
            if (current is ScrollViewer { ScrollableHeight: > 0 }
                || current is TextBox { AcceptsReturn: true })
                return true;
            current = GetParent(current);
        }
        return false;
    }

    private void FlowStepDocumentation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { DataContext: StepItem step } button)
            return;

        bool show = button.IsChecked == true;
        _suppressAutoScrollOnSelection = true;
        try
        {
            FlowStepsList.SelectedItem = step;
        }
        finally
        {
            _suppressAutoScrollOnSelection = false;
        }
        step.ShowsDocumentation = show;
        e.Handled = true;
    }

    private void SelectFlowListNode(STNode? node)
    {
        if (node != null && !STNodeEditorMain.Nodes.Contains(node))
            return;

        _syncingFlowListSelection = true;
        try
        {
            foreach (STNode selected in STNodeEditorMain.GetSelectedNode())
            {
                if (!ReferenceEquals(selected, node))
                    selected.SetSelected(bSelected: false, bRedraw: false);
            }
            STNodeEditorMain.SetActiveNode(node!, bringToFront: false);
            node?.SetSelected(bSelected: true, bRedraw: true);
        }
        finally
        {
            _syncingFlowListSelection = false;
        }
    }

    private void AddFlowStep_Click(object sender, RoutedEventArgs e)
    {
        var step = FlowStepsList.SelectedItem as StepItem;
        if (!TryGetAddStepPlacement(step, out STNode? predecessor, out bool append))
            return;

        CloseFlowListMenu();
        string placement = EngineLocalization.Get(append ? "添加到流程末尾" : "在选中步骤后插入");
        Popup picker = NodeContextMenus!.CreateStepPicker(type => InsertFlowStep(predecessor, type), placement);
        _flowStepPicker = picker;
        picker.PlacementTarget = AddFlowStepButton;
        picker.Placement = PlacementMode.Bottom;
        picker.Closed += (_, _) =>
        {
            if (ReferenceEquals(_flowStepPicker, picker))
                _flowStepPicker = null;
        };
        picker.IsOpen = true;
    }

    private STNode? SelectedFlowStep => (FlowStepsList.SelectedItem as StepItem)?.Row.Node;

    private void FlowStepActions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: StepItem step } button)
            return;

        FlowStepsList.SelectedItem = step;
        var menu = new ContextMenu();
        AddStepActions(menu, step);
        if (menu.HasItems)
            OpenFlowListMenu(button, menu);
    }

    private void FlowList_RightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject target)
            return;

        var item = ItemsControl.ContainerFromElement(FlowStepsList, target) as ListBoxItem;
        if (item != null && item.Template.FindName("StepHeader", item) is Border { IsMouseOver: false })
            return;
        var step = item?.Content as StepItem;
        if (step != null)
            FlowStepsList.SelectedItem = step;

        ContextMenu? menu = CreateAddStepMenu(step);
        if (menu == null && step != null)
        {
            menu = new ContextMenu();
            AddStepActions(menu, step);
        }
        if (menu == null || !menu.HasItems)
            return;

        OpenFlowListMenu(FlowListSurface, menu, PlacementMode.MousePoint);
        e.Handled = true;
    }

    private void AddStepActions(ContextMenu menu, StepItem step)
    {
        bool canDelete = CanDeleteFlowStep(step.Row.Node);
        if (canDelete)
        {
            if (menu.HasItems)
                menu.Items.Add(new Separator());
            var remove = new MenuItem { Header = EngineLocalization.Get("删除步骤"), InputGestureText = "Del" };
            remove.Click += (_, _) => DeleteFlowStep(step.Row.Node);
            menu.Items.Add(remove);
        }
    }

    private STNode? GetStepPredecessor(StepItem? step) => step?.Row.Node ?? _flowList?.LastStep ?? _flowList?.Start;

    private bool CanInsertBetweenBoundaries() =>
        _flowList is { Rows.Count: 0, IsComplete: false, Start: { } start, End: { } end }
        && FlowListEditing.CanInsertFirstBetweenExistingBoundaries(STNodeEditorMain, start, end);

    private bool CanAddFlowStep(STNode? predecessor) => NodeContextMenus != null && STNodeEditorMain.EnableEdit
        && (STNodeEditorMain.Nodes.Count == 0 || CanInsertBetweenBoundaries() || _flowList is { IsComplete: true }
            && predecessor != null && FlowListEditing.CanInsertAfter(STNodeEditorMain, predecessor));

    private ContextMenu? CreateAddStepMenu(StepItem? step)
    {
        if (!TryGetAddStepPlacement(step, out STNode? predecessor, out bool append))
            return null;

        string? placementLabel = step != null && append ? EngineLocalization.Get("添加到流程末尾") : null;
        return NodeContextMenus!.CreateStepMenu(type => InsertFlowStep(predecessor, type), placementLabel,
            step != null ? menu => AddStepActions(menu, step) : null);
    }

    private bool TryGetAddStepPlacement(StepItem? step, out STNode? predecessor, out bool append)
    {
        predecessor = null;
        append = step == null;
        if (!IsListView)
            return false;

        predecessor = GetStepPredecessor(step);
        if (CanAddFlowStep(predecessor))
            return true;
        if (append)
            return false;

        append = true;
        predecessor = GetStepPredecessor(null);
        return CanAddFlowStep(predecessor);
    }

    private bool CanDeleteFlowStep(STNode? node) => IsListView && node != null
        && FlowListEditing.CanDeleteStep(STNodeEditorMain, node);

    private void DeleteFlowStep(STNode? node)
    {
        if (node == null || !CanDeleteFlowStep(node))
            return;

        bool deleted = false;
        try
        {
            deleted = FlowListEditing.TryDeleteStep(STNodeEditorMain, node);
        }
        catch (Exception ex)
        {
            log4net.LogManager.GetLogger(typeof(FlowEditorCanvas)).Error("Unable to delete flow step.", ex);
        }
        RefreshFlowList();
        if (!deleted)
            ShowFlowListNotice("无法删除此步骤");
    }

    private void InsertFlowStep(STNode? predecessor, Type type)
    {
        if (!IsListView || !STNodeEditorMain.EnableEdit)
            return;

        List<STNode> created = [];
        bool inserted = false;
        try
        {
            var position = predecessor == null ? new Point(250, 45) : new Point(predecessor.Left + 180, predecessor.Top + 85);
            STNode step = CreateNode(type, position);
            if (predecessor == null && STNodeEditorMain.Nodes.Count == 0)
            {
                STNode start = CreateNode(typeof(MQTTStartNode), new Point(30, 45));
                STNode end = CreateNode(typeof(CVEndNode), new Point(470, 45));
                inserted = FlowListEditing.TryInsertFirst(STNodeEditorMain, start, step, end);
            }
            else if (_flowList is { Rows.Count: 0, IsComplete: false, Start: { } start, End: { } end })
            {
                inserted = FlowListEditing.TryInsertFirst(STNodeEditorMain, start, step, end);
            }
            else if (predecessor != null && FlowListProjection.Build(STNodeEditorMain) is { CanShowList: true, IsComplete: true })
            {
                inserted = FlowListEditing.TryInsertAfter(STNodeEditorMain, predecessor, step);
            }

            if (inserted)
            {
                SelectFlowListNode(step);
                RefreshFlowList();
                return;
            }
        }
        catch (Exception ex)
        {
            log4net.LogManager.GetLogger(typeof(FlowEditorCanvas)).Error("Unable to insert flow step.", ex);
        }
        finally
        {
            foreach (STNode node in created)
            {
                if (!STNodeEditorMain.Nodes.Contains(node) && node is IDisposable disposable)
                    disposable.Dispose();
            }
        }
        if (!inserted)
            ShowFlowListNotice("此节点无法自动接入当前位置，请在图形模式连接。");

        STNode CreateNode(Type nodeType, Point position)
        {
            STNode node = FlowNodeContextMenuService.CreateInitializedNode(nodeType, position);
            created.Add(node);
            return node;
        }
    }

    private void OpenFlowListMenu(FrameworkElement target, ContextMenu menu, PlacementMode placement = PlacementMode.Bottom)
    {
        CloseFlowListMenu();
        _flowListMenu = menu;
        menu.PlacementTarget = target;
        menu.Placement = placement;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_flowListMenu, menu))
                _flowListMenu = null;
        };
        menu.IsOpen = true;
    }

    private void CloseFlowListMenu()
    {
        if (_flowListMenu != null)
            _flowListMenu.IsOpen = false;
        if (_flowStepPicker != null)
            _flowStepPicker.IsOpen = false;
    }

    private void ShowFlowListNotice(string text)
    {
        FlowListNotice.Text = EngineLocalization.Get(text);
        FlowListNotice.Visibility = Visibility.Visible;
    }

    private sealed class StepItem(FlowEditorCanvas owner, FlowListRow row) : ViewModelBase
    {
        private StackPanel? _configuration;
        private bool _showsDocumentation;
        public bool ShowsDocumentation
        {
            get => _showsDocumentation;
            set { if (_showsDocumentation != value) SetProperty(ref _showsDocumentation, value); }
        }
        public FrameworkElement Documentation => FlowNodeDocumentationPresenter.Create(Row.Node);
        public FlowListRow Row { get; private set; } = row;
        public bool IsLast { get; private set; }
        public bool HasMissingInput { get; private set; }
        public bool CanDelete { get; private set; }
        public int Number => Row.Number;
        public string Title => Row.Title;
        public string Summary => Row.Summary;
        public StackPanel Configuration
        {
            get
            {
                if (_configuration == null)
                {
                    _configuration = new StackPanel();
                    RefreshConfiguration();
                }
                return _configuration;
            }
        }

        public void RefreshConfiguration()
        {
            if (_configuration != null)
            {
                _configuration.IsEnabled = owner.NodeEditor.EnableEdit;
                owner.PopulateNodeConfiguration(Row.Node, _configuration, RefreshConfiguration);
            }
        }

        public void UpdateEditAccess()
        {
            if (_configuration != null)
                _configuration.IsEnabled = owner.NodeEditor.EnableEdit;
        }

        public void Update(FlowListRow next, bool isLast, bool canDelete)
        {
            bool numberChanged = Row.Number != next.Number;
            bool titleChanged = Row.Title != next.Title;
            bool summaryChanged = Row.Summary != next.Summary;
            Row = next;
            UpdateEditAccess();
            if (numberChanged) OnPropertyChanged(nameof(Number));
            if (titleChanged) OnPropertyChanged(nameof(Title));
            if (summaryChanged) OnPropertyChanged(nameof(Summary));
            if (canDelete != CanDelete)
            {
                CanDelete = canDelete;
                OnPropertyChanged(nameof(CanDelete));
            }
            if (IsLast != isLast)
            {
                IsLast = isLast;
                OnPropertyChanged(nameof(IsLast));
            }
            bool missingInput = next.InputPorts.Any(port => port.ConnectionCount == 0);
            if (HasMissingInput != missingInput)
            {
                HasMissingInput = missingInput;
                OnPropertyChanged(nameof(HasMissingInput));
            }
        }
    }
}
