using ColorVision.ImageEditor.Algorithms.Mtf;
using ColorVision.ImageEditor.Settings;
using ColorVision.ImageEditor.Tooling;
using System.Windows.Controls.Primitives;
using ColorVision.UI;
using System;
using System.Collections.Generic;
using System.Linq;
using ColorVision.Algorithms;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using static ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

internal partial class AnalysisWorkbenchPanel : UserControl, IDisposable
{
    private readonly EditorContext _editor;
    private readonly AnalysisWorkbenchSession _session;
    private readonly ImageContextMenuComposer _menus;
    private IReadOnlyList<AnalysisAction> _actions = [];
    private AnalysisAction? _selected;
    private AnalysisWorkbenchEditor? _extension;
    private object? _draft;
    private string? _firstMatch;
    private bool _closed;
    private bool _busy;
    private bool _refreshPending;
    private bool _catalogVisible = true;
    private bool _compact;
    private double _inspectorWidth = 362;
    private bool IsSpecialized => _selected != null && _draft == null && !AnalysisWorkbenchSession.Parameterless(_selected);

    internal AnalysisWorkbenchPanel(EditorContext editor, AnalysisWorkbenchSession session)
    {
        _editor = editor;
        _session = session;
        _menus = new(editor);
        InitializeComponent();
        editor.ImageView.ImageContentGrid.SizeChanged += HostSizeChanged;
        editor.DrawCanvas.IsVisibleChanged += CanvasVisibilityChanged;
        editor.ImageView.ImageSourceLoaded += ImageLoaded;
        editor.ImageView.ClearImageEventHandler += ImageCleared;
        editor.ProcessingContext.DocumentScopeChanged += InvalidateResult;
        Refresh();
    }

    public void Dispose()
    {
        _closed = true;
        _editor.ImageView.ImageContentGrid.SizeChanged -= HostSizeChanged;
        _editor.DrawCanvas.IsVisibleChanged -= CanvasVisibilityChanged;
        _editor.ImageView.ImageSourceLoaded -= ImageLoaded;
        _editor.ImageView.ClearImageEventHandler -= ImageCleared;
        _editor.ProcessingContext.DocumentScopeChanged -= InvalidateResult;
        _session.ClearResults();
    }

    internal void SetOpen(bool open)
    {
        if (open) Refresh();
        ResizeViewport(() =>
        {
            _editor.ImageView.AnalysisHost.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (open) LayoutPanel();
        });
        if (!open) _editor.DrawCanvas.Focus();
    }

    private void HidePanel(object sender, RoutedEventArgs e) => SetOpen(false);

    private void ToggleLibrary(object sender, RoutedEventArgs e)
    {
        _catalogVisible = !_catalogVisible;
        ResizeViewport(LayoutPanel);
    }

    private void ResizePanel(object sender, DragDeltaEventArgs e)
    {
        _inspectorWidth = Math.Clamp(Width - 5 - (_catalogVisible && !_compact ? LibraryColumn.ActualWidth : 0)
            - e.HorizontalChange, 315, 800);
        ResizeViewport(LayoutPanel);
    }

    private void HostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && _editor.ImageView.AnalysisHost.IsVisible) LayoutPanel();
    }

    private void LayoutPanel()
    {
        double available = _editor.ImageView.ImageContentGrid.ActualWidth;
        if (available <= 0) return;
        const double libraryWidth = 206;
        _compact = available < 840;
        bool listOnly = _compact && _catalogVisible;
        double maxWidth = Math.Max(0, available - Math.Min(290, available * .35));
        Width = Math.Min(maxWidth, _inspectorWidth + 5 + (_catalogVisible && !_compact ? libraryWidth : 0));
        LibraryColumn.Width = new GridLength(!_catalogVisible ? 0 : listOnly ? Math.Max(0, Width - 5) : libraryWidth);
        Catalog.Visibility = _catalogVisible ? Visibility.Visible : Visibility.Collapsed;
        Inspector.Visibility = listOnly ? Visibility.Collapsed : Visibility.Visible;
        ShortcutText.Visibility = Width - LibraryColumn.Width.Value < 346 ? Visibility.Collapsed : Visibility.Visible;
    }

    // Fitted images remain fitted. Preserve the user's magnification and center when inspecting a detail.
    private void ResizeViewport(Action change)
    {
        var zoom = _editor.Zoombox;
        var viewport = zoom.RenderSize;
        var matrix = zoom.ContentMatrix;
        var image = _editor.DrawCanvas.DesiredSize;
        change();
        _editor.ImageView.ImageContentGrid.UpdateLayout();
        if (zoom.RenderSize == viewport || zoom.ContentMatrix != matrix || zoom.ActualWidth <= 0 ||
            viewport.Width <= 0 || !_editor.DrawCanvas.HasImage) return;
        if (Math.Abs(matrix.OffsetX * 2 + image.Width * matrix.M11 - viewport.Width) < 1 &&
            Math.Abs(matrix.OffsetY * 2 + image.Height * matrix.M22 - viewport.Height) < 1 &&
            (Math.Abs(matrix.OffsetX) < 1 || Math.Abs(matrix.OffsetY) < 1))
            zoom.ZoomUniform();
        else
            zoom.Pan(new Vector((zoom.ActualWidth - viewport.Width) / 2, 0));
    }

    private void CanvasVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateStatus();

    private void ImageLoaded(object? sender, ImageViewImageSourceLoadedEventArgs e) => ScheduleRefresh();

    private void ImageCleared(object? sender, EventArgs e) => ScheduleRefresh();

    private void ScheduleRefresh()
    {
        if (_refreshPending) return;
        _refreshPending = true;
        Dispatcher.InvokeAsync(() =>
        {
            _refreshPending = false;
            if (!_closed) Refresh();
        }, DispatcherPriority.Background);
    }

    private void Refresh()
    {
        if (_closed) return;
        _actions = _menus.GetAnalysisActions();
        var next = _actions.FirstOrDefault(a => a.Id == _session.SelectedId)
            ?? Favorites().Concat(_actions).FirstOrDefault();
        if (!SameAction(next, _selected) || _extension?.IsCurrent() == false)
            Select(next);
        else
        {
            _selected = next;
            RenderLibrary();
            UpdateStatus();
        }
    }

    private static bool SameAction(AnalysisAction? current, AnalysisAction? selected) =>
        current?.Id == selected?.Id && current?.Title == selected?.Title && ReferenceEquals(current?.Provider, selected?.Provider);

    private IEnumerable<AnalysisAction> Favorites() => ByIds(_session.FavoritesConfig.Favorites);

    private IEnumerable<AnalysisAction> ByIds(IEnumerable<string> ids) =>
        ids.Select(id => _actions.FirstOrDefault(a => a.Id == id)).OfType<AnalysisAction>();

    private void Select(AnalysisAction? action, bool reset = false)
    {
        _selected = action;
        if (action != null) _session.SelectedId = action.Id;
        _extension = action == null ? null : _session.GetExtension(action, reset);
        _draft = _extension?.Parameters ?? (action == null ? null : _session.GetDraft(action, reset));
        AlgorithmTitle.Text = action?.Title ?? Get("请选择算法");
        ScopeText.Text = _extension?.Scope;
        ScopeText.ToolTip = ScopeText.Text;
        ScopeText.Visibility = _extension == null ? Visibility.Collapsed : Visibility.Visible;
        GlobalButton.Visibility = _extension?.RestoreGlobal == null ? Visibility.Collapsed : Visibility.Visible;
        ParameterBar.Visibility = _draft == null ? Visibility.Collapsed : Visibility.Visible;
        ToolHint.Visibility = _draft == null && action != null ? Visibility.Visible : Visibility.Collapsed;
        ToolHint.Text = IsSpecialized ? Get("此算法需要在专用工具中完成设置。") : Get("无需设置参数，可直接运行。");
        ShowParameters();
        RunLabel.Text = IsSpecialized ? Get("打开专用工具") : _extension != null ? Get("保存并运行")
            : action != null && AnalysisWorkbenchSession.Selection(action.Id) != null ? Get("选区并运行") : Get("运行");
        ShowResult();
        RenderLibrary();
        UpdateStatus();
    }

    private void ShowParameters()
    {
        Parameters.Content = _draft == null ? null : PropertyEditorHelper.GenPropertyEditorControl(_draft,
            advancedOptions: new PropertyEditorAdvancedOptions(_ => false) { ShowFirstCategoryHeader = false, PropertyLabelWidth = 120 });
        ParametersScroll.ScrollToTop();
    }

    private bool CanAnalyze => !_closed && !_busy && !_editor.ProcessingContext.IsDisposed &&
        _editor.DrawCanvas.IsVisible && _editor.DrawCanvas.HasImage && _editor.ViewBitmapSource is BitmapSource;

    private void UpdateStatus()
    {
        var bitmap = _editor.ViewBitmapSource as BitmapSource;
        string path = _editor.Config.FilePath;
        string source = string.IsNullOrWhiteSpace(path) ? Get("当前图像") : System.IO.Path.GetFileName(path);
        SourceText.Text = bitmap == null ? Get("请先打开待分析图像。") : $"{source}    ·    {bitmap.PixelWidth} × {bitmap.PixelHeight} px";
        SourceText.ToolTip = string.IsNullOrWhiteSpace(path) ? SourceText.Text : path;
        bool inResults = _selected?.Matches(SearchBox.Text) == true;
        RunButton.IsEnabled = CanAnalyze && inResults && _selected?.CanExecute() == true;
        ResetButton.IsEnabled = GlobalButton.IsEnabled = Parameters.IsEnabled = !_busy && _draft != null && inResults;
        Catalog.IsEnabled = !_busy;
        StatusText.Text = _busy ? Get("分析中…")
            : bitmap == null ? Get("请先打开待分析图像。")
            : _selected == null || !inResults ? Get("请选择算法")
            : IsSpecialized ? _selected.Group
            : _draft is StripeMtfParameters ? Get("测量全部矩形，无矩形时使用全图。")
            : AnalysisWorkbenchSession.Selection(_selected.Id) != null ? Get("点击运行后在原图上选区，Esc 取消。")
            : Get("分析范围 · 全图");
    }

    private void RenderLibrary()
    {
        Library.Children.Clear();
        _firstMatch = null;
        string query = SearchBox.Text.Trim();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        AddGroup(Get("常用"), Favorites());
        if (query.Length == 0) AddGroup(Get("最近使用"), ByIds(_session.Recent));
        foreach (var group in _actions.GroupBy(a => a.Group)) AddGroup(group.Key, group);
        if (_firstMatch == null) AddHeading(_actions.Count == 0 ? Get("暂无可用算法") : Get("未找到匹配的算法"));

        void AddGroup(string title, IEnumerable<AnalysisAction> actions)
        {
            bool first = true;
            foreach (var item in actions)
            {
                if (!item.Matches(query) || !seen.Add(item.Id)) continue;
                if (first) AddHeading(title);
                first = false;
                _firstMatch ??= item.Id;
                AddRow(item);
            }
        }
    }

    private void AddHeading(string title) => Library.Children.Add(new TextBlock
    {
        Text = title, Style = (Style)FindResource("Hint"), Margin = new Thickness(9, 10, 0, 4)
    });

    private void AddRow(AnalysisAction item)
    {
        var row = new DockPanel { Margin = new Thickness(0, 1, 0, 1) };
        bool favorite = _session.FavoritesConfig.Favorites.Contains(item.Id);
        bool active = _selected?.Id == item.Id;
        var star = new Button
        {
            Content = favorite ? "\uE735" : "\uE734", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13,
            Style = (Style)FindResource("Flat"), ToolTip = favorite ? Get("移出常用") : Get("加入常用"),
            Opacity = favorite ? 1 : .55, Padding = new Thickness(4, 6, 4, 6)
        };
        star.SetResourceReference(ForegroundProperty, favorite ? "PrimaryBrush" : "SecondaryTextBrush");
        AutomationProperties.SetName(star, $"{star.ToolTip} {item.Title}");
        string id = item.Id;
        star.Click += (_, _) => ToggleFavorite(id);
        DockPanel.SetDock(star, Dock.Right);
        row.Children.Add(star);

        var label = new DockPanel();
        label.Children.Add(new TextBlock { Text = item.Title, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal });
        var button = new Button
        {
            Tag = id, Content = label, Style = (Style)FindResource("Flat"), Padding = new Thickness(7, 6, 2, 6),
            ToolTip = $"{item.Title} · {item.Group}"
        };
        AutomationProperties.SetName(button, item.Title);
        button.Click += (_, _) => Choose(id);
        if (active)
        {
            var accent = new Border { Width = 3, Margin = new Thickness(0, 5, 0, 5), CornerRadius = new CornerRadius(2) };
            accent.SetResourceReference(BackgroundProperty, "PrimaryBrush");
            row.Children.Add(accent);
            button.SetResourceReference(BackgroundProperty, "GlobalBorderBrush");
        }
        row.Children.Add(button);
        Library.Children.Add(row);
    }

    private void ToggleFavorite(string id)
    {
        var config = _session.FavoritesConfig;
        var previous = config.Favorites;
        config.Favorites = previous.Contains(id) ? previous.Where(x => x != id).ToArray() : [.. previous, id];
        try
        {
            if (ConfigService.Instance != null) ImageSettingsPersistence.Save(config);
        }
        catch (Exception error)
        {
            config.Favorites = previous;
            StatusText.Text = error.Message;
        }
        RenderLibrary();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        bool empty = SearchBox.Text.Length == 0;
        Placeholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearSearch.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        if (!empty && !_busy && _selected?.Matches(SearchBox.Text) != true &&
            Favorites().Concat(_actions).FirstOrDefault(a => a.Matches(SearchBox.Text)) is { } match)
            Select(match);
        else
        {
            RenderLibrary();
            UpdateStatus();
        }
        LibraryScroll.ScrollToTop();
    }

    private void ClearClicked(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void HandleKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
        {
            if (!_catalogVisible) ToggleLibrary(this, e);
            SearchBox.Focus();
            SearchBox.SelectAll();
        }
        else if (e.Key == Key.Escape && SearchBox.Text.Length > 0) SearchBox.Clear();
        else if (SearchBox.IsKeyboardFocused && e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (!e.IsRepeat && _firstMatch != null) Choose(_firstMatch);
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Enter && RunButton.IsEnabled)
        {
            if (!e.IsRepeat) RunClicked(sender, e);
        }
        else return;
        e.Handled = true;
    }

    private void Choose(string id)
    {
        if (_busy) return;
        var action = _menus.GetAnalysisActions().FirstOrDefault(a => a.Id == id);
        if (action == null) { Refresh(); return; }
        Select(action);
        if (_compact && _catalogVisible) ToggleLibrary(this, new RoutedEventArgs());
        RunButton.Focus();
    }

    private void ResetClicked(object sender, RoutedEventArgs e) => Select(_selected, reset: true);

    private void RestoreGlobal(object sender, RoutedEventArgs e)
    {
        if (_extension?.IsCurrent() != true) { Refresh(); return; }
        _extension.RestoreGlobal?.Invoke();
        ShowParameters();
    }

    private async void RunClicked(object sender, RoutedEventArgs e)
    {
        if (!CanAnalyze || _selected == null || !_selected.Matches(SearchBox.Text)) return;
        RunButton.Focus();
        if (HasInvalidInput(Parameters))
        {
            StatusText.Text = Get("请检查标红的参数。");
            return;
        }

        var current = _menus.GetAnalysisActions().FirstOrDefault(a => a.Id == _selected.Id);
        if (current == null || !SameAction(current, _selected) || !current.CanExecute() || _extension?.IsCurrent() == false)
        {
            Refresh();
            return;
        }
        _busy = true;
        UpdateStatus();
        var image = _editor.ProcessingContext;
        long revision = image.ImageRevision;
        var extension = _extension;
        void Report(string text, bool warning, Action? details)
        {
            if (_closed || image.IsDisposed || !image.IsCurrentImageRevision(revision) || extension?.IsCurrent() == false) return;
            _session.Record(current, text, warning, details);
            if (SameAction(current, _selected)) ShowResult();
        }

        try
        {
            if (IsSpecialized)
            {
                _session.Remember(current.Id);
                current.Execute();
                return;
            }
            if (extension != null)
            {
                _session.Remember(current.Id);
                await extension.RunAsync(Report);
                return;
            }

            object? snapshot = _draft is IAlgorithmParameters && current.Provider is AlgorithmsContextMenu || _draft == null ? _draft
                : PropertyEditSession.Create(_draft, PropertyEditorEditMode.Transactional).EditableObject;
            SelectResult? selection = null;
            if (AnalysisWorkbenchSession.Selection(current.Id) is { } shape)
            {
                _editor.DrawCanvas.Focus();
                selection = await new TransientRoiSelectionSession(_editor.DrawEditorContext, shape).Start();
                if (_closed || selection?.SourceScope is not { } scope ||
                    !TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope)) return;
            }
            _session.Remember(current.Id);
            await AnalysisWorkbenchSession.RunAsync(_editor, current, snapshot, selection, Report);
        }
        catch (Exception error) { Report(error.Message, true, null); }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                RenderLibrary();
                UpdateStatus();
            }
        }
    }

    private static bool HasInvalidInput(DependencyObject element)
    {
        if (Validation.GetHasError(element)) return true;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            if (HasInvalidInput(VisualTreeHelper.GetChild(element, i))) return true;
        return false;
    }

    private void InvalidateResult(object? sender, EventArgs e)
    {
        _session.ClearResults();
        ShowResult();
    }

    private void ShowResult()
    {
        var result = _session.ResultFor(_selected);
        Results.Visibility = result == null ? Visibility.Collapsed : Visibility.Visible;
        ResultRow.Height = result == null ? new GridLength(0) : new GridLength(_draft == null ? 1 : .82, GridUnitType.Star);
        ParametersScroll.Visibility = _draft == null ? Visibility.Collapsed : Visibility.Visible;
        ParameterRow.Height = _draft == null ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        ResultText.Text = result?.Text ?? "";
        ResultText.ScrollToHome();
        DetailsButton.Visibility = result?.Details == null ? Visibility.Collapsed : Visibility.Visible;
        ResultTitle.Text = result == null ? "" :
            (result.Warning ? Get("运行结果 · 需复核") : Get("运行结果")) + $"   {result.Time:HH:mm:ss}";
    }

    private void ShowDetails(object sender, RoutedEventArgs e)
    {
        try { _session.ResultFor(_selected)?.Details?.Invoke(); }
        catch (Exception error) { StatusText.Text = error.Message; }
    }

    private void CopyResult(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(ResultText.Text); }
        catch (System.Runtime.InteropServices.ExternalException error) { StatusText.Text = error.Message; }
    }
}
