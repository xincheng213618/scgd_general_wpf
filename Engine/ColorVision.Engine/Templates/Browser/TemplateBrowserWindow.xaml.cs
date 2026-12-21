using ColorVision.Engine.Templates.Flow;
using ColorVision.Themes;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.UI;
using log4net;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using EngineResources = ColorVision.Engine.Properties.Resources;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.Engine.Templates.Browser;

/// <summary>Shared browsing behavior; each template retains its own storage and editor.</summary>
public partial class TemplateBrowserWindow : Window
{
    public static readonly DependencyProperty TileWidthProperty = DependencyProperty.Register(nameof(TileWidth), typeof(double), typeof(TemplateBrowserWindow), new PropertyMetadata(128d));
    public double TileWidth { get => (double)GetValue(TileWidthProperty); private set => SetValue(TileWidthProperty, value); }
    public static readonly DependencyProperty TileColumnsProperty = DependencyProperty.Register(nameof(TileColumns), typeof(int), typeof(TemplateBrowserWindow), new PropertyMetadata(1));
    public int TileColumns { get => (int)GetValue(TileColumnsProperty); private set => SetValue(TileColumnsProperty, value); }
    public static readonly DependencyProperty CoverHeightProperty = DependencyProperty.Register(nameof(CoverHeight), typeof(double), typeof(TemplateBrowserWindow), new PropertyMetadata(66.375d));
    public double CoverHeight { get => (double)GetValue(CoverHeightProperty); private set => SetValue(CoverHeightProperty, value); }
    private static readonly ILog log = LogManager.GetLogger(typeof(TemplateBrowserWindow));
    private const string DragFormat = "ColorVision.TemplateBrowser.Template";
    private readonly ITemplate template;
    private readonly TemplateBrowserOptions options;
    private readonly TemplateSetting settings;
    private readonly ThemeManager themeManager;
    private readonly FlowEditorSettings? editorSettings;
    private IEnumerable<TemplateBase> SourceItems => template.ItemsSource.Cast<TemplateBase>();
    private readonly ListCollectionView items;
    private readonly ObservableCollection<TemplateBase> browserItems;
    private readonly HashSet<TemplateBase> renamed = [];
    private readonly HashSet<FlowTemplateCover> covers = [];
    private readonly Dictionary<TemplateBase, int> savedPositions = [];
    private TemplateBrowserIconSize iconSize;
    private TemplateBrowserSort sort;
    private TemplateBrowserGroup grouping;
    private bool descending, updatingSelection, organizationRefreshPending;
    private bool previewVisible = true;
    private Point? selectionOrigin;
    private HashSet<TemplateBase> selectionBeforeDrag = [];
    private bool isClosed, coverRefreshPending, loadFailed;
    private ListViewItem? dropTarget;
    private long lastDragScroll;
    internal Task OrderSaveTask { get; private set; } = Task.CompletedTask;
    private Point dragStart;
    private TemplateBase? dragItem;

    internal TemplateBrowserWindow(ITemplate template, int selectedIndex, TemplateBrowserOptions options)
    {
        this.options = options;
        this.template = template;
        settings = TemplateSetting.Instance;
        themeManager = ThemeManager.Current;
        editorSettings = ConfigService.Instance?.GetRequiredService<FlowEditorSettings>();
        string? loadFailure = null;
        try { template.Load(); }
        catch (Exception ex)
        {
            log.Warn("Reading the workstation template catalogue failed.", ex);
            loadFailed = true;
            loadFailure = ex.Message;
        }
        // Reverse only the browser projection; shared picker indexes and local negative IDs retain their meaning.
        browserItems = new ObservableCollection<TemplateBase>(SourceItems.Reverse());
        UpdateSavedPositions();
        items = new ListCollectionView(browserItems);
        iconSize = options.HasCovers ? this.settings.FlowBrowserIconSize : this.settings.PoiBrowserIconSize;
        sort = options.HasCovers ? this.settings.FlowBrowserSort : this.settings.PoiBrowserSort;
        grouping = options.HasCovers ? this.settings.FlowBrowserGroup : this.settings.PoiBrowserGroup;
        descending = options.HasCovers ? this.settings.FlowBrowserSortDescending : this.settings.PoiBrowserSortDescending;
        if (!Enum.IsDefined(iconSize)) iconSize = TemplateBrowserIconSize.Medium;
        if (!Enum.IsDefined(sort)) sort = TemplateBrowserSort.SavedOrder;
        if (!Enum.IsDefined(grouping)) grouping = TemplateBrowserGroup.None;
        InitializeComponent();
        this.ApplyCaption();
        if (loadFailure != null)
            ShowLoadWarning(EngineLocalization.Get("模板读取失败"), loadFailure);
        NewLabel.Text = string.Format(EngineResources.TemplateBrowserNew, options.Label);
        NewButton.ToolTip = NewLabel.Text;
        System.Windows.Automation.AutomationProperties.SetName(NewButton, NewLabel.Text);
        SearchPlaceholder.Text = string.Format(EngineResources.TemplateBrowserSearch, options.Label);
        System.Windows.Automation.AutomationProperties.SetName(SearchBox, SearchPlaceholder.Text);
        Title = template.Title;
        TemplateList.ItemsSource = items;
        TemplateList.SelectedItem = SourceItems.ElementAtOrDefault(selectedIndex);
        ApplyViewMode(options.HasCovers ? this.settings.FlowBrowserListView : this.settings.PoiBrowserListView);
        ApplyPreviewVisibility();
        CreateBackgroundMenu();
        ((INotifyCollectionChanged)items).CollectionChanged += Items_CollectionChanged;
        ((INotifyCollectionChanged)template.ItemsSource).CollectionChanged += Source_CollectionChanged;
        foreach (var item in browserItems) item.PropertyChanged += Item_PropertyChanged;
        UpdateEmptyState();
        UpdateStatus();
        CommandBindings.Add(new CommandBinding(ApplicationCommands.New, (_, _) => TryAction(Create, EngineResources.TemplateBrowserCreateFailed)));
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Delete, (_, _) => TryAction(Delete, EngineResources.TemplateBrowserDeleteFailed), (_, e) =>
            e.CanExecute = FindParent<TextBoxBase>(e.OriginalSource as DependencyObject) == null && (Selected != null || browserItems.Any(item => item.IsSelected))));
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Save, (_, _) =>
        {
            TryAction(SaveRenames, EngineResources.TemplateBrowserSaveFailed);
            UpdateStatus();
        }, (_, e) => e.CanExecute = renamed.Count > 0));
        CommandBindings.Add(new CommandBinding(Commands.ReName, (_, _) => BeginRename(), (_, e) => e.CanExecute = Selected != null));
        InputBindings.Add(new KeyBinding(Commands.ReName, Key.F2, ModifierKeys.None));
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { SearchBox.Focus(); e.Handled = true; }
        };
        TemplateList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => { UpdateTileSize(); QueueCoverRefresh(); }));
        TemplateList.SelectionChanged += TemplateList_SelectionChanged;
        foreach (var item in browserItems.Where(item => item.IsSelected && items.Contains(item)))
            if (!TemplateList.SelectedItems.Contains(item)) TemplateList.SelectedItems.Add(item);
        if (Selected != null) Selected.IsSelected = true;
        TemplateList.SizeChanged += (_, _) =>
        {
            UpdateTileSize();
            QueueCoverRefresh();
        };
        Activated += (_, _) => { QueueCoverRefresh(); RefreshPreview(); };
        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (isClosed) return;
            if (Selected != null) TemplateList.ScrollIntoView(Selected);
            QueueCoverRefresh();
            RefreshPreview();
        });
        Closing += Window_Closing;
        themeManager.CurrentUIThemeChanged += PreviewThemeChanged;
        if (editorSettings != null) editorSettings.PropertyChanged += PreviewSettingsChanged;
        Closed += (_, _) =>
        {
            isClosed = true;
            themeManager.CurrentUIThemeChanged -= PreviewThemeChanged;
            if (editorSettings != null) editorSettings.PropertyChanged -= PreviewSettingsChanged;
            ((INotifyCollectionChanged)items).CollectionChanged -= Items_CollectionChanged;
            ((INotifyCollectionChanged)template.ItemsSource).CollectionChanged -= Source_CollectionChanged;
            foreach (var item in browserItems) item.PropertyChanged -= Item_PropertyChanged;
            foreach (var item in renamed) item.IsEditMode = false;
            foreach (var cover in covers.ToArray()) cover.Cancel();
            PreviewContent.Cancel();
            // Reload shared templates after the manager closes.
            try { template.Load(); }
            catch (Exception ex) { log.Warn("Reloading templates after closing the manager failed.", ex); }
        };
    }

    private void PreviewThemeChanged(Theme _) => RefreshPreviewStyle();
    private void PreviewSettingsChanged(object? sender, PropertyChangedEventArgs e) => RefreshPreviewStyle();
    private void RefreshPreviewStyle()
    {
        if (!options.HasCovers || isClosed) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(RefreshPreviewStyle); return; }
        QueueCoverRefresh();
        if (previewVisible) RefreshPreview();
    }

    private void UpdateTileSize()
    {
        double available = FindChild<ScrollContentPresenter>(TemplateList)?.ActualWidth ?? TemplateList.ActualWidth;
        if (available <= 0) return;
        if (TemplateList.View is GridView view)
        {
            view.Columns[2].Width = Math.Max(140, available - 278);
            return;
        }
        double width = iconSize switch { TemplateBrowserIconSize.Small => 212, TemplateBrowserIconSize.Large => 176, TemplateBrowserIconSize.ExtraLarge => 256, _ => 128 };
        width = Math.Min(width, Math.Max(100, available - 8));
        // Include the two 2-DIP margins. UniformGrid shares any spare width across all columns.
        TileColumns = Math.Max(1, (int)(available / (width + 4)));
        if (Math.Abs(TileWidth - width) < 0.5) return;
        TileWidth = width;
        CoverHeight = (TileWidth - 10) * 9 / 16;
    }

    private void ListView_Click(object sender, RoutedEventArgs e) => ApplyViewMode(true);

    private void IconSize_Click(object sender, RoutedEventArgs e)
    {
        iconSize = Enum.Parse<TemplateBrowserIconSize>(MenuValue(sender));
        if (options.HasCovers) settings.FlowBrowserIconSize = iconSize;
        else settings.PoiBrowserIconSize = iconSize;
        ApplyViewMode(false);
    }

    private void ApplyViewMode(bool useList)
    {
        var selected = Selected;
        updatingSelection = true;
        SetDropTarget(null);
        if (options.HasCovers) settings.FlowBrowserListView = useList;
        else settings.PoiBrowserListView = useList;
        if (useList)
        {
            TemplateList.ClearValue(TemplateProperty);
            TemplateList.ClearValue(ItemsControl.ItemsPanelProperty);
            TemplateList.ClearValue(ItemsControl.ItemTemplateProperty);
            TemplateList.ItemContainerStyle = (Style)Resources["TemplateRowItem"];
            TemplateList.View = (GridView)Resources["TemplateDetailsView"];
        }
        else
        {
            TemplateList.View = null;
            TemplateList.ItemContainerStyle = (Style)Resources["TemplateTileItem"];
            string tile = options.HasCovers ? "FlowTile" : "PoiTile";
            TemplateList.ItemTemplate = (DataTemplate)Resources[iconSize == TemplateBrowserIconSize.Small ? "Small" + tile : tile];
            TemplateList.ItemsPanel = (ItemsPanelTemplate)Resources["TemplateTilePanel"];
            TemplateList.Template = (ControlTemplate)Resources["TemplateTileList"];
        }
        ScrollViewer.SetCanContentScroll(TemplateList, useList);
        ScrollViewer.SetHorizontalScrollBarVisibility(TemplateList, useList ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled);
        TemplateList.SelectedItem = selected;
        ApplyOrganization();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (isClosed) return;
            UpdateTileSize();
            if (Selected != null) TemplateList.ScrollIntoView(Selected);
            QueueCoverRefresh();
        });
    }

    private static string MenuValue(object sender) => ((string)((MenuItem)sender).Tag).Split(':')[^1];
    private bool CanSwap => sort == TemplateBrowserSort.SavedOrder && grouping == TemplateBrowserGroup.None;

    private void Sort_Click(object sender, RoutedEventArgs e)
    {
        var next = Enum.Parse<TemplateBrowserSort>(MenuValue(sender));
        if (next != sort) descending = next != TemplateBrowserSort.Name;
        sort = next;
        SaveOrganizationSettings();
        ApplyOrganization();
    }

    private void SortDirection_Click(object sender, RoutedEventArgs e)
    {
        descending = bool.Parse(MenuValue(sender));
        SaveOrganizationSettings();
        ApplyOrganization();
    }

    private void Group_Click(object sender, RoutedEventArgs e)
    {
        grouping = Enum.Parse<TemplateBrowserGroup>(MenuValue(sender));
        SaveOrganizationSettings();
        ApplyOrganization();
    }

    private void SaveOrganizationSettings()
    {
        if (options.HasCovers)
        {
            settings.FlowBrowserSort = sort;
            settings.FlowBrowserSortDescending = descending;
            settings.FlowBrowserGroup = grouping;
        }
        else
        {
            settings.PoiBrowserSort = sort;
            settings.PoiBrowserSortDescending = descending;
            settings.PoiBrowserGroup = grouping;
        }
    }

    private void ApplyOrganization()
    {
        var selected = Selected;
        updatingSelection = true;
        try
        {
            using (items.DeferRefresh())
            {
                items.CustomSort = new TemplateBrowserComparer(sort, descending, item => savedPositions.GetValueOrDefault(item));
                items.GroupDescriptions.Clear();
                if (grouping != TemplateBrowserGroup.None)
                {
                    var description = new TemplateBrowserGrouping(grouping, DateTime.Today)
                    {
                        CustomSort = Comparer<CollectionViewGroup>.Create((left, right) =>
                            ((TemplateBrowserGroupKey)left.Name).Order.CompareTo(((TemplateBrowserGroupKey)right.Name).Order))
                    };
                    items.GroupDescriptions.Add(description);
                }
            }
            bool useList = TemplateList.View != null;
            // GroupStyle.Panel arranges the groups; ItemsPanel arranges each group's leaf items.
            TemplateList.GroupStyle[0].Panel = (ItemsPanelTemplate)Resources["TemplateGroupPanel"];
            if (useList) TemplateList.ClearValue(ItemsControl.ItemsPanelProperty);
            else TemplateList.ItemsPanel = (ItemsPanelTemplate)Resources["TemplateTilePanel"];
            ScrollViewer.SetCanContentScroll(TemplateList, useList && grouping == TemplateBrowserGroup.None);
            RestoreSelection(selected);
        }
        finally { updatingSelection = false; }
        StatusText.Text = CanSwap ? EngineResources.TemplateBrowserInteractionHint : EngineLocalization.Get("双击打开 · Delete 删除 · 按模板顺序且不分组时可拖放交换");
        UpdateMenus();
        UpdateStatus();
        RefreshPreview();
        UpdateTileSize();
        QueueCoverRefresh();
    }

    private void RestoreSelection(TemplateBase? current)
    {
        TemplateList.SelectedItems.Clear();
        if (current != null && items.Contains(current)) TemplateList.SelectedItem = current;
        foreach (var item in browserItems.Where(item => item.IsSelected && items.Contains(item)))
            if (!TemplateList.SelectedItems.Contains(item)) TemplateList.SelectedItems.Add(item);
    }

    private void QueueOrganizationRefresh()
    {
        if (sort == TemplateBrowserSort.SavedOrder && grouping == TemplateBrowserGroup.None || organizationRefreshPending) return;
        organizationRefreshPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            organizationRefreshPending = false;
            if (!isClosed) ApplyOrganization();
        });
    }

    private void UpdateMenus()
    {
        ListViewMenu.IsChecked = TemplateList.View != null;
        PreviewMenu.IsChecked = previewVisible;
        SmallIconsMenu.IsChecked = TemplateList.View == null && iconSize == TemplateBrowserIconSize.Small;
        MediumIconsMenu.IsChecked = TemplateList.View == null && iconSize == TemplateBrowserIconSize.Medium;
        LargeIconsMenu.IsChecked = TemplateList.View == null && iconSize == TemplateBrowserIconSize.Large;
        ExtraLargeIconsMenu.IsChecked = TemplateList.View == null && iconSize == TemplateBrowserIconSize.ExtraLarge;
        SortSavedMenu.IsChecked = sort == TemplateBrowserSort.SavedOrder;
        SortNameMenu.IsChecked = sort == TemplateBrowserSort.Name;
        SortDateMenu.IsChecked = sort == TemplateBrowserSort.Date;
        SortAscendingMenu.IsChecked = !descending;
        SortDescendingMenu.IsChecked = descending;
        GroupNoneMenu.IsChecked = grouping == TemplateBrowserGroup.None;
        GroupNameMenu.IsChecked = grouping == TemplateBrowserGroup.Name;
        GroupDateMenu.IsChecked = grouping == TemplateBrowserGroup.Date;
    }

    private void CreateBackgroundMenu()
    {
        var copies = new List<(MenuItem Source, MenuItem Copy)>();
        MenuItem Copy(MenuItem source)
        {
            var copy = new MenuItem { Header = source.Header, IsCheckable = source.IsCheckable };
            copies.Add((source, copy));
            copy.Click += (_, e) =>
            {
                source.IsChecked = copy.IsChecked;
                source.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, source));
                e.Handled = true;
            };
            return copy;
        }
        var menu = new ContextMenu();
        var view = new MenuItem { Header = EngineLocalization.Get("查看") };
        foreach (object item in ViewCommandsMenu.Items) view.Items.Add(item is MenuItem action ? Copy(action) : new Separator());
        var order = new MenuItem { Header = EngineLocalization.Get("排序") };
        foreach (var action in new[] { SortSavedMenu, SortNameMenu, SortDateMenu }) order.Items.Add(Copy(action));
        order.Items.Add(new Separator());
        order.Items.Add(Copy(SortAscendingMenu));
        order.Items.Add(Copy(SortDescendingMenu));
        var groups = new MenuItem { Header = EngineLocalization.Get("分组依据") };
        foreach (MenuItem action in GroupingCommandsMenu.Items) groups.Items.Add(Copy(action));
        menu.Items.Add(view);
        menu.Items.Add(order);
        menu.Items.Add(groups);
        menu.Items.Add(new Separator());
        var refresh = new MenuItem { Header = EngineLocalization.Get("刷新"), InputGestureText = "F5" };
        refresh.Click += Refresh_Click;
        menu.Items.Add(refresh);
        menu.Items.Add(new MenuItem { Header = NewLabel.Text, Command = ApplicationCommands.New, CommandTarget = this });
        menu.Opened += (_, _) =>
        {
            UpdateMenus();
            foreach (var (source, copy) in copies) { copy.IsChecked = source.IsChecked; copy.IsEnabled = source.IsEnabled; }
        };
        TemplateList.ContextMenu = menu;
        TemplateList.InputBindings.Add(new KeyBinding(new ColorVision.Common.MVVM.RelayCommand(_ => Refresh_Click(this, new RoutedEventArgs())), Key.F5, ModifierKeys.None));
    }

    private void TemplateList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingSelection) return;
        updatingSelection = true;
        try
        {
            foreach (TemplateBase item in e.RemovedItems) item.IsSelected = false;
            foreach (TemplateBase item in e.AddedItems) item.IsSelected = true;
        }
        finally { updatingSelection = false; }
        UpdateStatus();
        RefreshPreview();
    }

    private void EndBoxSelection(object sender, RoutedEventArgs e)
    {
        if (selectionOrigin == null) return;
        selectionOrigin = null;
        selectionBeforeDrag.Clear();
        SelectionRectangle.Visibility = Visibility.Collapsed;
        if (TemplateList.IsMouseCaptured) TemplateList.ReleaseMouseCapture();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => TryAction(() =>
    {
        template.Load();
        if (loadFailed)
        {
            loadFailed = false;
            LoadWarningText.Visibility = Visibility.Collapsed;
            LoadWarningText.ToolTip = null;
        }
        ApplyOrganization();
    }, EngineResources.TemplateBrowserOpenFailed);

    protected void ShowLoadWarning(string message, string details)
    {
        LoadWarningText.Text = message;
        LoadWarningText.ToolTip = details;
        LoadWarningText.Visibility = Visibility.Visible;
    }

    private void Preview_Click(object sender, RoutedEventArgs e)
    {
        previewVisible = ((MenuItem)sender).IsChecked;
        ApplyPreviewVisibility();
        UpdateMenus();
    }

    private void ApplyPreviewVisibility()
    {
        bool show = previewVisible;
        PreviewPane.Visibility = PreviewSplitter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PreviewColumn.MinWidth = show ? 220 : 0;
        PreviewColumn.Width = show ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        RefreshPreview();
    }

    private void RefreshPreview()
    {
        if (!IsLoaded) return;
        if (isClosed || !previewVisible) { PreviewContent.Cancel(); return; }
        _ = PreviewContent.ShowAsync(Selected);
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!OrderSaveTask.IsCompleted)
        {
            e.Cancel = true;
            await OrderSaveTask;
            if (!isClosed) Close();
            return;
        }
        if (!renamed.Any(SourceItems.Contains)) return;
        Keyboard.ClearFocus();
        var result = MessageBox.Show(this, EngineResources.TemplateBrowserSavePrompt, Title, MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (result == MessageBoxResult.Cancel) e.Cancel = true;
        else if (result == MessageBoxResult.Yes)
        {
            try { SaveRenames(); }
            catch (Exception ex) { e.Cancel = true; log.Warn("Saving template names failed.", ex); MessageBox.Show(this, ex.Message, EngineResources.TemplateBrowserSaveFailed, MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
    }

    private void Source_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var selected = Selected;
        updatingSelection = true;
        try
        {
            if (!TryApplyIndexedSourceChange(e))
            {
                var source = SourceItems.ToHashSet();
                foreach (var removed in browserItems.Where(item => !source.Contains(item)).ToArray())
                {
                    removed.PropertyChanged -= Item_PropertyChanged;
                    browserItems.Remove(removed);
                }
                foreach (var added in SourceItems.Where(item => !browserItems.Contains(item)))
                {
                    added.PropertyChanged += Item_PropertyChanged;
                    browserItems.Add(added);
                }
                int index = 0;
                foreach (var item in SourceItems.Reverse())
                {
                    int previous = browserItems.IndexOf(item);
                    if (previous != index) browserItems.Move(previous, index);
                    index++;
                }
            }
            UpdateSavedPositions();
            items.Refresh();
            RestoreSelection(selected);
        }
        finally { updatingSelection = false; }
        UpdateStatus();
        RefreshPreview();
    }

    private bool TryApplyIndexedSourceChange(NotifyCollectionChangedEventArgs change)
    {
        if (template.ItemsSource is not IList source) return false;

        int count = browserItems.Count;
        // Collection notifications use source order, while the browser keeps a reversed copy.
        int oldIndex = count - 1 - change.OldStartingIndex;
        int newIndex = source.Count - 1 - change.NewStartingIndex;
        switch (change.Action)
        {
            case NotifyCollectionChangedAction.Add when source.Count == count + 1 && (uint)newIndex <= (uint)count
                && change.NewItems is [TemplateBase added] && !savedPositions.ContainsKey(added):
                added.PropertyChanged += Item_PropertyChanged;
                browserItems.Insert(newIndex, added);
                return true;

            case NotifyCollectionChangedAction.Remove when source.Count == count - 1 && (uint)oldIndex < (uint)count
                && change.OldItems is [TemplateBase removed] && ReferenceEquals(browserItems[oldIndex], removed):
                removed.PropertyChanged -= Item_PropertyChanged;
                browserItems.RemoveAt(oldIndex);
                return true;

            case NotifyCollectionChangedAction.Move when source.Count == count && (uint)oldIndex < (uint)count && (uint)newIndex < (uint)count
                && change.OldItems is [TemplateBase moved] && ReferenceEquals(browserItems[oldIndex], moved):
                browserItems.Move(oldIndex, newIndex);
                return true;

            default:
                return false;
        }
    }

    private void UpdateSavedPositions()
    {
        savedPositions.Clear();
        int index = 0;
        foreach (var item in SourceItems) savedPositions[item] = index++;
    }

    private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TemplateBase.IsSelected) && updatingSelection) return;
        if (e.PropertyName == nameof(TemplateBase.IsSelected) && sender is TemplateBase selected && !updatingSelection)
        {
            updatingSelection = true;
            try
            {
                if (selected.IsSelected && items.Contains(selected) && !TemplateList.SelectedItems.Contains(selected)) TemplateList.SelectedItems.Add(selected);
                else if (!selected.IsSelected) TemplateList.SelectedItems.Remove(selected);
            }
            finally { updatingSelection = false; }
            RefreshPreview();
        }
        if (e.PropertyName is nameof(TemplateBase.IsSelected) or nameof(TemplateBase.Key)) UpdateStatus();
        if ((e.PropertyName is nameof(TemplateBase.Key) or nameof(TemplateBase.Date) && sender is TemplateBase { IsEditMode: false })
            || e.PropertyName == nameof(TemplateBase.IsEditMode) && sender is TemplateBase { IsEditMode: false }) QueueOrganizationRefresh();
        if (e.PropertyName == nameof(TemplateBase.Key) && ReferenceEquals(sender, Selected)) PreviewContent.SetTitle(Selected?.Key);
        if (e.PropertyName == nameof(TemplateBase.Id) && ReferenceEquals(sender, Selected)) RefreshPreview();
    }

    private void UpdateStatus()
    {
        int marked = browserItems.Count(item => item.IsSelected);
        int count = Math.Max(marked, TemplateList.SelectedItems.Count);
        SelectionText.Text = count == 0 ? EngineResources.TemplateBrowserNoSelection : EngineLocalization.Format($"已选择 {count} 项");
        DeleteButton.ToolTip = (count > 0 ? string.Format(EngineResources.TemplateBrowserDeleteCount, count) : EngineResources.TemplateBrowserDeleteHint) + " (Delete)";
        CommandManager.InvalidateRequerySuggested();
    }

    private TemplateBase? Selected => TemplateList.SelectedItem as TemplateBase;

    internal void SelectTemplate(int id) => TemplateList.SelectedItem = browserItems.FirstOrDefault(item => item.Id == id);
    private int SourceIndex => Selected == null ? -1 : SourceItems.ToList().IndexOf(Selected);

    internal void RegisterCover(FlowTemplateCover cover) { covers.Add(cover); QueueCoverRefresh(); }
    internal void UnregisterCover(FlowTemplateCover cover) { covers.Remove(cover); cover.Cancel(); }

    private void QueueCoverRefresh()
    {
        if (!options.HasCovers || isClosed || coverRefreshPending) return;
        coverRefreshPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            coverRefreshPending = false;
            if (isClosed) return;
            var viewport = FindChild<ScrollContentPresenter>(TemplateList);
            if (viewport == null) return;
            foreach (var cover in covers.ToArray())
            {
                // Template reloads replace TemplateModel.Value without notifying its binding.
                cover.GetBindingExpression(FlowTemplateCover.FlowProperty)?.UpdateTarget();
                cover.Refresh(viewport);
            }
        });
    }

    private void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) { UpdateEmptyState(); UpdateStatus(); QueueCoverRefresh(); }
    private void UpdateEmptyState()
    {
        EmptyText.Visibility = items.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = string.IsNullOrWhiteSpace(SearchBox.Text) ? string.Format(EngineResources.TemplateBrowserEmpty, options.Label) : EngineResources.TemplateBrowserNoMatches;
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (items == null || TemplateList == null) return;
        var selected = Selected;
        string[] words = SearchBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        updatingSelection = true;
        try
        {
            items.Filter = words.Length == 0 ? null : value => value is TemplateBase flow && words.All(word => flow.Key.Contains(word, StringComparison.OrdinalIgnoreCase));
            RestoreSelection(selected);
        }
        finally { updatingSelection = false; }
        UpdateStatus();
        RefreshPreview();
        UpdateEmptyState();
        QueueCoverRefresh();
    }

    internal void OpenSelected()
    {
        int index = SourceIndex;
        if (index >= 0) TryAction(() => template.PreviewMouseDoubleClick(index), EngineResources.TemplateBrowserOpenFailed);
    }

    private void Open_Click(object sender, RoutedEventArgs e) => OpenSelected();
    private void TemplateList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindParent<ListViewItem>(e.OriginalSource as DependencyObject) is { Content: TemplateBase item }
            && !IsEditingControl(e.OriginalSource as DependencyObject)) { TemplateList.SelectedItem = item; OpenSelected(); e.Handled = true; }
    }
    private void TemplateList_KeyDown(object sender, KeyEventArgs e)
    {
        if (FindParent<TextBoxBase>(e.OriginalSource as DependencyObject) != null) return;
        if (e.Key == Key.Delete && ApplicationCommands.Delete.CanExecute(null, this)) { ApplicationCommands.Delete.Execute(null, this); e.Handled = true; }
        else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control) { TemplateList.SelectAll(); e.Handled = true; }
        else if (e.Key == Key.Enter && !IsEditingControl(e.OriginalSource as DependencyObject)) { OpenSelected(); e.Handled = true; }
    }
    private void Search_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { OpenSelected(); e.Handled = true; } }
    private void TemplateContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu { PlacementTarget: FrameworkElement { DataContext: TemplateBase item } } && !TemplateList.SelectedItems.Contains(item)) TemplateList.SelectedItem = item;
    }

    private void BeginRename()
    {
        if (Selected is not { } item) return;
        TryAction(() =>
        {
            options.BeforeRename?.Invoke(item);
            renamed.Add(item);
            item.IsEditMode = true;
            StatusText.Text = EngineResources.TemplateBrowserUnsavedNames;
            UpdateStatus();
        }, EngineResources.TemplateBrowserSaveFailed);
    }
    private void RenameBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox { IsVisible: true } box) { box.Focus(); box.SelectAll(); }
    }
    private void RenameBox_LostFocus(object sender, RoutedEventArgs e) { if (sender is TextBox { DataContext: TemplateBase item }) item.IsEditMode = false; }
    private void RenameBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { RenameBox_LostFocus(sender, e); e.Handled = true; } }

    private void Create() => CreateFrom(() => { template.ClearCreateTemplateSource(); template.OpenCreate(); });
    private void Copy_Click(object sender, RoutedEventArgs e) => TryAction(() =>
    {
        int index = SourceIndex;
        if (index < 0) return;
        CreateFrom(() =>
        {
            template.ClearCreateTemplateSource();
            if (!template.CopyTo(index)) return;
            template.ImportName = template.NewCreateFileName($"{template.GetTemplateName(index)}_Copy");
            template.OpenCreate();
        });
    }, EngineResources.TemplateBrowserCopyFailed);

    private void CreateFrom(Action action)
    {
        var previous = SourceItems.ToHashSet();
        action();
        var added = SourceItems.LastOrDefault(item => !previous.Contains(item));
        if (added == null) return;
        SearchBox.Clear();
        TemplateList.SelectedItem = added;
        TemplateList.ScrollIntoView(added);
    }

    private void Delete()
    {
        var targets = SourceItems.Where(item => item.IsSelected).ToArray();
        if (targets.Length == 0) targets = TemplateList.SelectedItems.Cast<TemplateBase>().ToArray();
        if (targets.Length == 0) return;
        string names = string.Join("\n", targets.Take(8).Select(item => item.Key));
        if (targets.Length > 8) names += "\n…";
        if (MessageBox.Show(this, string.Format(EngineResources.TemplateBrowserDeletePrompt, targets.Length, options.Label, names), Title, MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        DeleteItems(targets);
        renamed.RemoveWhere(item => !SourceItems.Contains(item));
        TemplateList.SelectedItem = items.Cast<object>().FirstOrDefault();
    }

    internal void DeleteItems(IEnumerable<TemplateBase> targets)
    {
        // Some templates delete one item, while Flow deletes all checked items in one call.
        foreach (var item in targets.ToArray())
        {
            int index = SourceItems.ToList().IndexOf(item);
            if (index >= 0) template.Delete(index);
        }
    }

    private void SaveRenames()
    {
        Keyboard.ClearFocus();
        foreach (var item in renamed.Where(SourceItems.Contains)) { item.IsEditMode = false; options.SaveName(item); }
        renamed.Clear();
        ApplyOrganization();
        StatusText.Text = EngineResources.TemplateBrowserNamesSaved;
        UpdateStatus();
    }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void ClearSearch_Click(object sender, RoutedEventArgs e) { SearchBox.Clear(); SearchBox.Focus(); }
    private void Export_Click(object sender, RoutedEventArgs e) { if (SourceIndex >= 0) TryAction(() => template.Export(SourceIndex), EngineResources.TemplateBrowserExportFailed); }
    private void Import_Click(object sender, RoutedEventArgs e) => TryAction(() => CreateFrom(() =>
    {
        template.ClearCreateTemplateSource();
        if (template.Import()) new TemplateCreate(template, true) { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
    }), EngineResources.TemplateBrowserImportFailed);

    private void TryAction(Action action, string message)
    {
        try { action(); }
        catch (Exception ex) { log.Warn(message, ex); MessageBox.Show(this, string.Format(EngineResources.TemplateBrowserActionError, message, ex.Message), Title, MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void TemplateList_MouseDown(object sender, MouseButtonEventArgs e)
    {
        dragStart = e.GetPosition(TemplateList);
        var origin = e.OriginalSource as DependencyObject;
        var container = FindParent<ListViewItem>(origin);
        dragItem = CanSwap && !IsEditingControl(origin) ? container?.Content as TemplateBase : null;
        if (container != null || IsEditingControl(origin) || FindParent<ScrollBar>(origin) != null) return;
        selectionBeforeDrag = (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0
            ? browserItems.Where(item => item.IsSelected).ToHashSet() : [];
        if (selectionBeforeDrag.Count == 0)
        {
            TemplateList.SelectedItems.Clear();
            foreach (var item in browserItems.Where(item => item.IsSelected).ToArray()) item.IsSelected = false;
        }
        selectionOrigin = dragStart;
        TemplateList.Focus();
        TemplateList.CaptureMouse();
        e.Handled = true;
    }
    private void TemplateList_MouseMove(object sender, MouseEventArgs e)
    {
        if (selectionOrigin is Point start && e.LeftButton == MouseButtonState.Pressed)
        {
            Point point = e.GetPosition(TemplateList);
            var rect = new Rect(start, new Point(Math.Clamp(point.X, 0, TemplateList.ActualWidth), Math.Clamp(point.Y, 0, TemplateList.ActualHeight)));
            Canvas.SetLeft(SelectionRectangle, rect.Left);
            Canvas.SetTop(SelectionRectangle, rect.Top);
            SelectionRectangle.Width = rect.Width;
            SelectionRectangle.Height = rect.Height;
            SelectionRectangle.Visibility = Visibility.Visible;
            SelectInRectangle(rect, selectionBeforeDrag);
            e.Handled = true;
            return;
        }
        if (dragItem == null || e.LeftButton != MouseButtonState.Pressed) return;
        Vector delta = e.GetPosition(TemplateList) - dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var dragSource = dragItem;
        dragItem = null;
        try { DragDrop.DoDragDrop(TemplateList, new DataObject(DragFormat, dragSource), DragDropEffects.Move); }
        finally { SetDropTarget(null); }
    }

    internal void SelectInRectangle(Rect rectangle, IReadOnlySet<TemplateBase> previous)
    {
        var current = Selected;
        // Grouped views have nested generators; walk realized containers instead of querying only the root generator.
        var hit = ItemContainers(TemplateList).Where(container => container.IsVisible &&
            rectangle.IntersectsWith(container.TransformToAncestor(TemplateList).TransformBounds(new Rect(container.RenderSize))))
            .Select(container => container.Content).OfType<TemplateBase>().ToHashSet();
        updatingSelection = true;
        try
        {
            foreach (var item in browserItems)
            {
                bool selected = previous.Contains(item) || hit.Contains(item);
                if (item.IsSelected != selected) item.IsSelected = selected;
                if (selected && items.Contains(item) && !TemplateList.SelectedItems.Contains(item)) TemplateList.SelectedItems.Add(item);
                else if (!selected) TemplateList.SelectedItems.Remove(item);
            }
        }
        finally { updatingSelection = false; }
        UpdateStatus();
        if (!ReferenceEquals(current, Selected)) RefreshPreview();
    }

    private static IEnumerable<ListViewItem> ItemContainers(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ListViewItem item) yield return item;
            else foreach (var nested in ItemContainers(child)) yield return nested;
        }
    }
    private void TemplateList_DragOver(object sender, DragEventArgs e)
    {
        var target = FindParent<ListViewItem>(e.OriginalSource as DependencyObject);
        bool canSwap = CanSwap && e.Data.GetData(DragFormat) is TemplateBase source && browserItems.Contains(source)
            && target?.Content is TemplateBase destination && !ReferenceEquals(source, destination);
        e.Effects = canSwap ? DragDropEffects.Move : DragDropEffects.None;
        SetDropTarget(canSwap ? target : null);
        if (e.Data.GetDataPresent(DragFormat) && Environment.TickCount64 - lastDragScroll >= 80 && FindChild<ScrollViewer>(TemplateList) is { } scroll)
        {
            lastDragScroll = Environment.TickCount64;
            double y = e.GetPosition(TemplateList).Y;
            if (y < 24) scroll.LineUp(); else if (y > TemplateList.ActualHeight - 24) scroll.LineDown();
        }
        e.Handled = true;
    }
    private void SetDropTarget(ListViewItem? target)
    {
        if (ReferenceEquals(target, dropTarget)) return;
        if (dropTarget != null) dropTarget.Tag = null;
        dropTarget = target;
        if (target != null) target.Tag = "SwapTarget";
    }
    private void TemplateList_DragLeave(object sender, DragEventArgs e) => SetDropTarget(null);

    private async void TemplateList_Drop(object sender, DragEventArgs e)
    {
        if (!CanSwap || e.Data.GetData(DragFormat) is not TemplateBase source
            || FindParent<ListViewItem>(e.OriginalSource as DependencyObject)?.Content is not TemplateBase target || ReferenceEquals(source, target)) return;
        SetDropTarget(null);
        e.Handled = true;
        await SwapItemsAsync(source, target);
    }

    internal Task SwapItemsAsync(TemplateBase source, TemplateBase target)
    {
        if (!OrderSaveTask.IsCompleted) return OrderSaveTask;
        var sourceItems = SourceItems.ToList();
        int from = sourceItems.IndexOf(source), to = sourceItems.IndexOf(target);
        if (from < 0 || to < 0 || from == to) return Task.CompletedTask;
        OrderSaveTask = SaveDatabaseOrderAsync(source, from, to);
        return OrderSaveTask;
    }

    private async Task SaveDatabaseOrderAsync(TemplateBase selected, int from, int to)
    {
        IsEnabled = false;
        StatusText.Text = EngineResources.TemplateBrowserSavingOrder;
        try
        {
            bool saved = await template.SwapTemplateOrderAsync(from, to);
            if (isClosed) return;
            TemplateList.SelectedItem = selected;
            StatusText.Text = saved ? EngineResources.TemplateBrowserOrderSaved : EngineResources.TemplateBrowserOrderFailed;
            UpdateStatus();
        }
        finally { IsEnabled = true; }
    }

    private static bool IsEditingControl(DependencyObject? element)
    {
        while (element != null && element is not ListViewItem)
        {
            if (element is TextBox or ButtonBase) return true;
            element = GetParent(element);
        }
        return false;
    }
    private static T? FindParent<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element != null) { if (element is T match) return match; element = GetParent(element); }
        return null;
    }
    private static DependencyObject? GetParent(DependencyObject element) => element is Visual or System.Windows.Media.Media3D.Visual3D
        ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
    internal static T? FindChild<T>(DependencyObject element) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
        {
            var child = VisualTreeHelper.GetChild(element, i);
            if (child is T match) return match;
            if (FindChild<T>(child) is { } descendant) return descendant;
        }
        return null;
    }
}
