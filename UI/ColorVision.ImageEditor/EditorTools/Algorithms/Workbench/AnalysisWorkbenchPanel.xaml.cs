using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Algorithms.Mtf;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using ColorVision.ImageEditor.Tooling;
using ColorVision.UI;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using static ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

internal partial class AnalysisWorkbenchPanel : UserControl, IDisposable
{
    private readonly EditorContext _editor;
    private readonly AnalysisWorkbenchSession _analysis;
    private readonly AnalysisWorkbenchSession _processing = new(WorkbenchMode.Processing);
    private readonly AnalysisWorkbenchSession _service = new(WorkbenchMode.Service);
    private AnalysisWorkbenchConfig _preferences;
    private LocalAlgorithmPreferences _local;
    private readonly WorkbenchImageProcessing _imageProcessing = new();
    private CancellationTokenSource? _tonePreview;
    private CancellationTokenSource? _toneRefinement;
    private long _toneVersion;
    private AnalysisWorkbenchSession _session;
    private bool Processing => _session.Mode == WorkbenchMode.Processing;
    private bool Service => _session.Mode == WorkbenchMode.Service;
    private readonly ImageContextMenuComposer _menus;
    private IReadOnlyList<AnalysisAction> _actions = [];
    private AnalysisAction? _selected;
    private AnalysisWorkbenchEditor? _extension;
    private IServiceWorkbenchEditor? _serviceEditor;
    private CancellationTokenSource? _serviceWait;
    private bool _suspended;
    private object? _draft;
    private string? _firstMatch;
    private bool _closed;
    private bool _busy;
    private TransientRoiSelectionSession? _selection;
    private bool _refreshPending;
    private bool _catalogVisible = true;
    private bool _compact;
    private bool IsSpecialized => _selected != null && _serviceEditor == null && _draft == null && (_session != _analysis || !AnalysisWorkbenchSession.Parameterless(_selected));
    private bool HasParameters => _serviceEditor != null || _draft is not (null or NoAlgorithmParameters);

    internal AnalysisWorkbenchPanel(EditorContext editor, AnalysisWorkbenchSession session)
    {
        _editor = editor;
        _analysis = session;
        _preferences = editor.ImageView.Preferences.Global<AnalysisWorkbenchConfig>();
        _local = editor.ImageView.Preferences.Global<LocalAlgorithmPreferences>();
        _menus = new(editor);
        InitializeComponent();
        var initialMode = PreferredModeButton;
        initialMode.IsChecked = true;
        _session = SessionFor(initialMode);
        AnalysisModeButton.Checked += ChangeMode;
        ProcessingModeButton.Checked += ChangeMode;
        ServiceModeButton.Checked += ChangeMode;
        Parameters.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(ParameterChanged), true);
        Parameters.AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler(ParameterChanged), true);
        Parameters.AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler(ParameterChanged), true);
        Parameters.AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler(ParameterChanged), true);
        IsVisibleChanged += (_, _) =>
        {
            if (_closed) return;
            if (IsVisible)
            {
                if (!_busy) PreferredModeButton.IsChecked = true;
                return;
            }
            _editor.DrawCanvas.MarksHidden = false;
            CancelPreview();
        };
        // Switching image tabs hides the window. Only detaching it ends the service editor's lifetime.
        Unloaded += (_, _) =>
        {
            _suspended = true;
            ReleaseServiceEditor();
        };
        Loaded += (_, _) =>
        {
            if (!_suspended) return;
            _suspended = false;
            Refresh();
        };
        Inspector.SizeChanged += (_, _) => SizeParameterArea();
        SizeChanged += (_, e) => { if (e.WidthChanged) LayoutPanel(); };
        editor.DrawCanvas.IsVisibleChanged += CanvasVisibilityChanged;
        editor.ImageView.ImageSourceLoaded += ImageLoaded;
        editor.ImageView.ClearImageEventHandler += ImageCleared;
        editor.ProcessingContext.DocumentScopeChanged += InvalidateResult;
        editor.ImageView.ConfigurationCodeChanged += ConfigurationChanged;
        _preferences.PropertyChanged += PreferencesChanged;
        _local.PropertyChanged += PreferencesChanged;
        Refresh();
    }

    public void Dispose()
    {
        _closed = true;
        ReleaseServiceEditor();
        _selection?.Cancel();
        _editor.DrawCanvas.IsVisibleChanged -= CanvasVisibilityChanged;
        _editor.ImageView.ImageSourceLoaded -= ImageLoaded;
        _editor.ImageView.ClearImageEventHandler -= ImageCleared;
        _editor.ProcessingContext.DocumentScopeChanged -= InvalidateResult;
        _editor.ImageView.ConfigurationCodeChanged -= ConfigurationChanged;
        _preferences.PropertyChanged -= PreferencesChanged;
        _local.PropertyChanged -= PreferencesChanged;
        _editor.DrawCanvas.MarksHidden = false;
        StopToneUpdates();
        _imageProcessing.Dispose();
        ClearResults();
    }

    internal void CancelSelection() => _selection?.Cancel();

    private void ConfigurationChanged(object? sender, EventArgs e)
    {
        _preferences.PropertyChanged -= PreferencesChanged;
        _local.PropertyChanged -= PreferencesChanged;
        _preferences = _editor.ImageView.Preferences.Global<AnalysisWorkbenchConfig>();
        _local = _editor.ImageView.Preferences.Global<LocalAlgorithmPreferences>();
        _preferences.PropertyChanged += PreferencesChanged;
        _local.PropertyChanged += PreferencesChanged;
        Refresh();
    }

    private void PreferencesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(Refresh); return; }
        if (_busy || _closed) return;
        if (sender == _local)
        {
            if (_selected != null && DraftChanged(_selected)) Select(_selected);
        }
        else if (e.PropertyName is nameof(AnalysisWorkbenchConfig.Favorites) or
            nameof(AnalysisWorkbenchConfig.ProcessingFavorites) or nameof(AnalysisWorkbenchConfig.ServiceFavorites))
            RenderLibrary();
        else if (PreferredModeButton.IsChecked != true || _selected?.Id != _session.SelectedId)
            Refresh();
    }

    private RadioButton PreferredModeButton => _preferences.LastMode switch
    {
        WorkbenchMode.Processing => ProcessingModeButton,
        WorkbenchMode.Service => ServiceModeButton,
        _ => AnalysisModeButton
    };

    private AnalysisWorkbenchSession SessionFor(object button) =>
        button == ProcessingModeButton ? _processing : button == ServiceModeButton ? _service : _analysis;

    private void ChangeMode(object sender, RoutedEventArgs e)
    {
        var next = SessionFor(sender);
        if (_session == next || _closed) return;
        CancelPreview();
        _session.SearchText = SearchBox.Text;
        _session.ScrollOffset = LibraryScroll.VerticalOffset;
        _session = next;
        SearchBox.TextChanged -= SearchChanged;
        SearchBox.Text = next.SearchText;
        SearchBox.TextChanged += SearchChanged;
        UpdateSearchHint();
        _actions = _menus.GetAnalysisActions(next.Mode);
        Select(PreferredAction());
        LibraryScroll.ScrollToVerticalOffset(next.ScrollOffset);
        if (!_catalogVisible) ToggleLibrary(this, e);
        if (_preferences.LastMode != next.Mode)
        {
            _preferences.LastMode = next.Mode;
            SavePreferences();
        }
    }

    private void ParameterChanged(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        // A slider also updates its numeric TextBox. That notification must not restore the original.
        if (_draft is BasicAdjustmentParameters)
        {
            if (HasInvalidInput(Parameters)) CancelPreview();
        }
        else if (_imageProcessing.IsPreviewing) CancelPreview();
    }

    private void StopToneUpdates()
    {
        var pending = _tonePreview;
        _tonePreview = null;
        _toneRefinement = null;
        pending?.Cancel();
    }

    private void StopPreview()
    {
        StopToneUpdates();
        _imageProcessing.Cancel();
    }

    private void CancelPreview()
    {
        StopPreview();
        if (Processing && !_closed) UpdateStatus();
    }

    // One worker per gesture. New edits replace the pending values, never the frame being displayed.
    private async void PreviewAdjustment(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!CanAnalyze || !IsVisible || _draft is not BasicAdjustmentParameters tone || _selected is not { } action) return;
        ++_toneVersion;
        if (_tonePreview != null)
        {
            _toneRefinement?.Cancel();
            return;
        }
        var image = _editor.ProcessingContext;
        var bitmap = (BitmapSource)image.ViewBitmapSource;
        bool large = (long)bitmap.PixelWidth * bitmap.PixelHeight > WorkbenchTonePreview.PixelBudget;
        long sequence = image.AlgorithmClaimSequence;
        using var request = new CancellationTokenSource();
        _tonePreview = request;
        PreviewButton.Content = Get("取消预览");
        try
        {
            while (true)
            {
                // Let bindings and input settle for this frame, including a numeric edit from the keyboard.
                await Dispatcher.Yield(DispatcherPriority.Input);
                if (request.IsCancellationRequested || !CanAnalyze || !IsVisible || image.AlgorithmClaimSequence != sequence
                    || !action.Matches(SearchBox.Text) || !action.CanExecute()) return;
                if (HasInvalidInput(Parameters) || !tone.Validate().IsValid) { CancelPreview(); return; }
                long version = _toneVersion;
                var snapshot = new BasicAdjustmentParameters
                {
                    Exposure = tone.Exposure, Brightness = tone.Brightness, Contrast = tone.Contrast, Gamma = tone.Gamma
                };
                if (large)
                {
                    if (!await _imageProcessing.PreviewToneFrameAsync(image, snapshot, request.Token)) return;
                    if (version == _toneVersion)
                    {
                        // Only full-resolution refinement waits for idle. Drag frames never wait for this timer.
                        using var refinement = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
                        _toneRefinement = refinement;
                        try
                        {
                            await Task.Delay(160, refinement.Token);
                            if (!refinement.IsCancellationRequested && _imageProcessing.OwnsPreview &&
                                await _imageProcessing.RunAsync(image, action, snapshot, false, refinement.Token)
                                && version == _toneVersion) break;
                        }
                        catch (OperationCanceledException) when (refinement.IsCancellationRequested) { }
                        finally { if (_toneRefinement == refinement) _toneRefinement = null; }
                    }
                }
                else
                {
                    if (!await _imageProcessing.RunAsync(image, action, snapshot, false, request.Token)) return;
                    if (version == _toneVersion) break;
                }
                if (request.IsCancellationRequested || !_imageProcessing.OwnsPreview || version == _toneVersion) return;
                sequence = image.AlgorithmClaimSequence;
            }
            if (!request.IsCancellationRequested && _processing.ResultFor(action)?.Warning == true)
            {
                _processing.ClearWarning(action);
                ShowResult();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!request.IsCancellationRequested)
            {
                _imageProcessing.Cancel();
                _processing.Record(action, error.Message, true, null);
                ShowResult();
            }
        }
        finally
        {
            if (_tonePreview == request)
            {
                _tonePreview = null;
                if (!_closed) UpdateStatus();
            }
        }
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Window.GetWindow(this)?.Close();

    private void ToggleMarksClicked(object sender, RoutedEventArgs e)
    {
        if (!CanAnalyze) return;
        _editor.DrawCanvas.MarksHidden = !_editor.DrawCanvas.MarksHidden;
        UpdateStatus();
    }

    private void ClearAnalysisMarks()
    {
        // Registered artifacts and older tagged visuals have different owners. Keep annotations and readings.
        _editor.ProcessingContext.AlgorithmOverlays.Clear();
        AlgorithmResultOverlay.ClearMeasurementTags(_editor.DrawCanvas);
        _editor.DrawCanvas.MarksHidden = false;
    }

    private void ClearMarksClicked(object sender, RoutedEventArgs e)
    {
        if (!CanAnalyze) return;
        ClearAnalysisMarks();
        UpdateStatus();
        StatusText.Text = Get("已清空分析标记");
    }

    private async void ReloadClicked(object sender, RoutedEventArgs e)
    {
        if (!CanAnalyze) return;
        var view = _editor.ImageView;
        if (!view.ImageOpenCompletion.IsCompletedSuccessfully || !view.CanRestoreOriginalImage)
        {
            UpdateStatus();
            return;
        }
        CancelPreview();
        _busy = true;
        UpdateStatus();
        string? error = null;
        try
        {
            if (view.RestoreOriginalImage())
            {
                var reload = view.ImageOpenCompletion;
                await reload;
                if (reload == view.ImageOpenCompletion && !_editor.ProcessingContext.IsDisposed)
                    ClearAnalysisMarks();
            }
            else error = Get("当前图像没有可重载的源文件。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { error = ex.Message; }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                Refresh();
                if (error != null) StatusText.Text = error;
            }
        }
    }

    private void MinimizeWindow(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is { } window) window.WindowState = WindowState.Minimized;
    }

    private void ToggleLibrary(object sender, RoutedEventArgs e)
    {
        _catalogVisible = !_catalogVisible;
        LayoutPanel();
    }

    private void LayoutPanel()
    {
        if (ActualWidth <= 0) return;
        _compact = ActualWidth < 522;
        bool narrow = ActualWidth < 460;
        AnalysisModeButton.Padding = ProcessingModeButton.Padding = ServiceModeButton.Padding =
            narrow ? new Thickness(5) : new Thickness(10, 5, 10, 5);
        CloseButton.Padding = MinimizeButton.Padding = narrow ? new Thickness(6) : new Thickness(11, 6, 11, 6);
        ToggleMarksButton.Padding = ClearMarksButton.Padding = ReloadButton.Padding =
            narrow ? new Thickness(3, 4, 3, 4) : new Thickness(7, 4, 7, 4);
        ToggleMarksText.Visibility = ClearMarksText.Visibility = ReloadText.Visibility = _compact ? Visibility.Collapsed : Visibility.Visible;
        if (!_compact)
        {
            // Leave a draggable part of the caption even when translated button titles are long.
            TitleBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (TitleBar.DesiredSize.Width - SourceText.DesiredSize.Width + 42 > ActualWidth)
                ToggleMarksText.Visibility = ClearMarksText.Visibility = ReloadText.Visibility = Visibility.Collapsed;
        }
        bool listOnly = _compact && _catalogVisible;
        LibraryColumn.Width = new GridLength(_catalogVisible && !_compact ? 206 : 0);
        Grid.SetColumnSpan(Catalog, listOnly ? 2 : 1);
        Catalog.Visibility = _catalogVisible ? Visibility.Visible : Visibility.Collapsed;
        Inspector.Visibility = listOnly ? Visibility.Collapsed : Visibility.Visible;
        ShortcutText.Visibility = ActualWidth - (_catalogVisible ? 206 : 0) < 346 ? Visibility.Collapsed : Visibility.Visible;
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

    internal void Refresh()
    {
        if (_closed || _busy || _suspended) return;
        if (PreferredModeButton.IsChecked != true)
        {
            PreferredModeButton.IsChecked = true;
            return;
        }
        _actions = _menus.GetAnalysisActions(_session.Mode);
        var next = PreferredAction();
        if (next == null || !SameAction(next, _selected) || _extension?.IsCurrent() == false ||
            (Service && next.Provider is IServiceWorkbenchProvider && _serviceEditor?.IsCurrent != true) || DraftChanged(next))
            Select(next);
        else
        {
            _selected = next;
            RenderLibrary();
            UpdateStatus();
        }
    }

    private bool DraftChanged(AnalysisAction action) => _extension == null && _draft != null &&
        !Parameters.IsKeyboardFocusWithin && !HasInvalidInput(Parameters) && !ReferenceEquals(_draft, _session.GetDraft(action));

    private static bool SameAction(AnalysisAction? current, AnalysisAction? selected) =>
        current?.Id == selected?.Id && current?.Title == selected?.Title && ReferenceEquals(current?.Provider, selected?.Provider);

    private AnalysisAction? PreferredAction() =>
        _actions.FirstOrDefault(a => a.Id == _session.SelectedId && a.Matches(SearchBox.Text))
        ?? Favorites().Concat(_actions).FirstOrDefault(a => a.Matches(SearchBox.Text));

    private IEnumerable<AnalysisAction> Favorites() => ByIds(_session.Favorites);

    private IEnumerable<AnalysisAction> ByIds(IEnumerable<string> ids) =>
        ids.Select(id => _actions.FirstOrDefault(a => a.Id == id)).OfType<AnalysisAction>();

    private void ReleaseServiceEditor()
    {
        _serviceWait?.Cancel();
        if (_serviceEditor == null) return;
        _serviceEditor.CanRunChanged -= ServiceStatusChanged;
        Parameters.Content = null;
        _serviceEditor.Dispose();
        _serviceEditor = null;
    }

    private void ServiceStatusChanged(object? sender, EventArgs e) => UpdateStatus();

    private void Select(AnalysisAction? action, bool reset = false)
    {
        StopPreview();
        ReleaseServiceEditor();
        _selected = action;
        if (Service && !_suspended && action?.Provider is IServiceWorkbenchProvider provider)
        {
            _serviceEditor = provider.CreateServiceEditor(action.Id);
            if (_serviceEditor != null) _serviceEditor.CanRunChanged += ServiceStatusChanged;
        }
        _extension = action != null && _session == _analysis ? _session.GetExtension(action, reset) : null;
        _draft = _extension?.Parameters ?? (action == null ? null : _session.GetDraft(action, reset));
        AlgorithmTitle.Text = action?.Title ?? Get("请选择算法");
        ScopeText.Text = Processing && _draft != null ? Get("应用会替换当前图像并清除旧测量结果，原文件不变。")
            : _draft is TrailingWidthParameters ? Get("按 POI 运行时只测选中的点、圆心或矩形中心。取消选择可测量全部 POI。")
            : _extension?.Scope;
        ScopeText.ToolTip = ScopeText.Text;
        ScopeText.Visibility = string.IsNullOrEmpty(ScopeText.Text) ? Visibility.Collapsed : Visibility.Visible;
        GlobalButton.Visibility = _extension?.RestoreGlobal == null ? Visibility.Collapsed : Visibility.Visible;
        ResetButton.Visibility = _serviceEditor == null ? Visibility.Visible : Visibility.Collapsed;
        ParameterBar.Visibility = HasParameters ? Visibility.Visible : Visibility.Collapsed;
        ToolHint.Visibility = !HasParameters && action != null ? Visibility.Visible : Visibility.Collapsed;
        ToolHint.Text = Service && IsSpecialized ? Get("服务读取原图文件。请在服务算法窗口中选择模板并计算。")
            : IsSpecialized ? Get("此算法需要在专用工具中完成设置。") : Get("无需设置参数，可直接运行。");
        ShowParameters();
        PreviewButton.Visibility = Processing && _draft != null ? Visibility.Visible : Visibility.Collapsed;
        bool optionalRectangle = _session == _analysis && _draft is IAlgorithmParameters &&
            action?.Provider is AlgorithmsContextMenu menu && menu.GetWorkbenchDescriptor(action.Id)?.SupportsRectangleRoi == true;
        SelectRegionButton.Visibility = optionalRectangle ? Visibility.Visible : Visibility.Collapsed;
        PoiRunButton.Visibility = optionalRectangle && _draft is TrailingWidthParameters ? Visibility.Visible : Visibility.Collapsed;
        RunLabel.Text = Service && IsSpecialized ? Get("打开服务算法") : IsSpecialized ? Get("打开专用工具") : Processing ? Get("应用") : _extension != null ? Get("保存并运行")
            : optionalRectangle ? Get("全图运行")
            : action != null && AnalysisWorkbenchSession.Selection(action.Id) != null ? Get("选区并运行") : Get("运行");
        ShowResult();
        RenderLibrary();
        UpdateStatus();
    }

    private void ShowParameters()
    {
        var tone = _draft is BasicAdjustmentParameters parameters ? new WorkbenchToneEditor(parameters) : null;
        Parameters.Content = _serviceEditor != null ? _serviceEditor.View
            : !HasParameters ? null : PropertyEditorHelper.GenPropertyEditorControl(tone ?? _draft!,
                advancedOptions: new PropertyEditorAdvancedOptions(_ => false) { ShowFirstCategoryHeader = false, PropertyLabelWidth = tone == null ? 120 : 96 });
        if (tone != null) tone.PropertyChanged += PreviewAdjustment;
        ParametersScroll.ScrollToTop();
    }

    private bool CanAnalyze => !_closed && !_busy && !_editor.ProcessingContext.IsDisposed &&
        _editor.DrawCanvas.IsVisible && _editor.DrawCanvas.HasImage && _editor.ViewBitmapSource is BitmapSource;

    private string EmptyLibraryMessage() => !_editor.DrawCanvas.HasImage ? Get("请先打开待分析图像。")
        : !Service ? Get("暂无可用算法")
        : string.IsNullOrWhiteSpace(_editor.Config.FilePath) ? Get("请先打开图像文件。")
        : Get("暂无可用的服务算法。");

    private void UpdateStatus()
    {
        var bitmap = _editor.ViewBitmapSource as BitmapSource;
        string path = _editor.Config.FilePath;
        string source = string.IsNullOrWhiteSpace(path) ? Get("当前图像") : System.IO.Path.GetFileName(path);
        SourceText.Text = bitmap == null ? Get("请先打开待分析图像。") : $"{source}    ·    {bitmap.PixelWidth} × {bitmap.PixelHeight} px";
        SourceText.ToolTip = string.IsNullOrWhiteSpace(path) ? SourceText.Text : path;
        if (Service && _selected != null)
        {
            // The caption can be truncated. Keep the actual service input visible when switching images.
            ScopeText.Text = source;
            ScopeText.ToolTip = path;
            ScopeText.Visibility = Visibility.Visible;
        }
        var view = _editor.ImageView;
        bool canReload = bitmap != null && view.ImageOpenCompletion.IsCompletedSuccessfully && view.CanRestoreOriginalImage;
        bool hidden = _editor.DrawCanvas.MarksHidden;
        ToggleMarksButton.IsEnabled = ClearMarksButton.IsEnabled = CanAnalyze;
        ToggleMarksText.Text = Get(hidden ? "显示标记" : "隐藏标记");
        ToggleMarksIcon.Text = hidden ? "\uED1A" : "\uE7B3";
        ToggleMarksButton.ToolTip = ToggleMarksText.Text;
        AutomationProperties.SetName(ToggleMarksButton, ToggleMarksText.Text);
        ToggleMarksButton.SetResourceReference(ForegroundProperty, hidden ? "PrimaryBrush" : "GlobalTextBrush");
        ReloadButton.IsEnabled = CanAnalyze && canReload;
        ReloadButton.ToolTip = canReload ? Get("重载原图，清空分析标记和读数，放弃预览和已应用的图像处理。") : Get("当前图像没有可重载的源文件。");
        ClearMarksButton.SetResourceReference(ForegroundProperty, Processing ? "GlobalTextBrush" : "PrimaryBrush");
        ReloadButton.SetResourceReference(ForegroundProperty, Processing ? "PrimaryBrush" : "GlobalTextBrush");
        bool inResults = _selected?.Matches(SearchBox.Text) == true;
        RunButton.IsEnabled = CanAnalyze && inResults && _selected?.CanExecute() == true && _serviceEditor?.CanRun != false;
        PreviewButton.IsEnabled = RunButton.IsEnabled;
        PreviewButton.Content = _imageProcessing.IsPreviewing || _tonePreview != null ? Get("取消预览") : Get("预览");
        ResetButton.IsEnabled = GlobalButton.IsEnabled = Parameters.IsEnabled = !_busy && HasParameters && inResults;
        Catalog.IsEnabled = AnalysisModeButton.IsEnabled = ProcessingModeButton.IsEnabled = ServiceModeButton.IsEnabled = !_busy;
        StatusText.Text = _selection != null ? Get("在原图上选区，Esc 取消。")
            : _busy && _serviceEditor != null ? Get("等待服务返回…")
            : _busy ? Get(Processing ? "处理中…" : Service ? "打开服务算法" : "分析中…")
            : bitmap == null ? Get("请先打开待分析图像。")
            : _actions.Count == 0 ? EmptyLibraryMessage()
            : _selected == null || !inResults ? Get("请选择算法")
            : _serviceEditor != null ? Get("使用原图文件")
            : IsSpecialized ? _selected.Group
            : Processing ? (_imageProcessing.IsPreviewing ? Get("预览中 · Esc 取消") : "")
            : _draft is StripeMtfParameters ? Get("测量全部矩形，无矩形时使用全图。")
            : AnalysisWorkbenchSession.Selection(_selected.Id) != null ? Get("点击运行后在原图上选区，Esc 取消。")
            : SelectRegionButton.Visibility == Visibility.Visible ? ""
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
        if (_firstMatch == null) AddHeading(_actions.Count == 0 ? EmptyLibraryMessage() : Get("未找到匹配的算法"));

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
        bool favorite = _session.Favorites.Contains(item.Id);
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
        var previous = _session.Favorites;
        _session.Favorites = previous.Contains(id) ? previous.Where(x => x != id).ToArray() : [.. previous, id];
        if (!SavePreferences()) _session.Favorites = previous;
    }

    private bool SavePreferences()
    {
        try
        {
            ImageViewPreferences.Flush();
            return true;
        }
        catch (Exception error)
        {
            StatusText.Text = error.Message;
            return false;
        }
    }

    private void UpdateSearchHint()
    {
        bool empty = SearchBox.Text.Length == 0;
        Placeholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearSearch.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        UpdateSearchHint();
        if (_selected?.Matches(SearchBox.Text) != true) StopPreview();
        if (!_busy && (string.IsNullOrWhiteSpace(SearchBox.Text) || _selected?.Matches(SearchBox.Text) != true) &&
            PreferredAction() is { } match && !SameAction(match, _selected))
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
        else if (e.Key == Key.Escape && (_imageProcessing.IsPreviewing || _tonePreview != null)) CancelPreview();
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
        var action = _menus.GetAnalysisActions(_session.Mode).FirstOrDefault(a => a.Id == id);
        if (action == null) { Refresh(); return; }
        Select(action);
        _preferences.Choose(_session.Mode, id);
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
        bool preview = sender == PreviewButton;
        if (preview && (_imageProcessing.IsPreviewing || _tonePreview != null)) { CancelPreview(); return; }
        if (_compact && _catalogVisible) ToggleLibrary(this, e);
        RunButton.Focus();
        if (HasInvalidInput(Parameters))
        {
            StatusText.Text = Get("请检查标红的参数。");
            return;
        }
        if (_tonePreview != null) StopToneUpdates();

        var current = _menus.GetAnalysisActions(_session.Mode).FirstOrDefault(a => a.Id == _selected.Id);
        if (current == null || !SameAction(current, _selected) || !current.CanExecute() || _extension?.IsCurrent() == false || _serviceEditor?.IsCurrent == false)
        {
            Refresh();
            return;
        }
        var service = _serviceEditor;
        if (service?.CanRun == false) return;
        // A new analysis may ask for a region on the canvas before it draws results.
        if (_session == _analysis) _editor.DrawCanvas.MarksHidden = false;
        _busy = true;
        UpdateStatus();
        var image = _editor.ProcessingContext;
        long revision = image.ImageRevision;
        var extension = _extension;
        string? imageFile = _editor.Config.FilePath;
        void Present(AlgorithmResult result, Func<AlgorithmResult, Window> create)
        {
            if (_closed || image.IsDisposed || !image.IsCurrentImageRevision(revision)) { result.Dispose(); return; }
            try
            {
                var text = AnalysisWorkbenchMeasurement.Summary(result);
                var measurement = new AnalysisWorkbenchMeasurement(_editor, result, create);
                _session.Record(current, text, false, measurement.ShowDetails, measurement, WorkbenchCsv.Collect(result), imageFile);
            }
            catch { result.Dispose(); throw; }
            if (SameAction(current, _selected)) ShowResult();
        }

        void Report(string text, bool warning, Action? details, IReadOnlyList<AnalysisWorkbenchMetric>? metrics)
        {
            if (_closed || image.IsDisposed || !image.IsCurrentImageRevision(revision) || extension?.IsCurrent() == false) return;
            if (service != null && (service != _serviceEditor || !service.IsCurrent || _serviceWait?.IsCancellationRequested == true)) return;
            _session.Record(current, text, warning, details, metrics: metrics, imageFile: imageFile);
            if (SameAction(current, _selected)) ShowResult();
        }

        try
        {
            if (!preview) _preferences.Choose(_session.Mode, current.Id);
            if (service != null)
            {
                _session.Remember(current.Id);
                _session.ClearResult(current);
                ShowResult();
                using var wait = _serviceWait = new CancellationTokenSource();
                try { await service.RunAsync(Report, wait.Token); }
                catch (OperationCanceledException) when (wait.IsCancellationRequested) { }
                finally { _serviceWait = null; }
                return;
            }
            if (IsSpecialized)
            {
                _session.Remember(current.Id);
                current.Execute();
                return;
            }
            if (Processing && _draft is IAlgorithmParameters parameters)
            {
                if (!await _imageProcessing.RunAsync(image, current, parameters, apply: !preview)
                    || _closed || image.IsDisposed) return;
                if (preview) _processing.ClearWarning(current);
                else
                {
                    _local.Commit(parameters, current.Id);
                    _processing.Remember(current.Id);
                    _processing.Record(current, Get("已应用到当前图像。"), false, null);
                    ScheduleRefresh();
                }
                if (Processing && SameAction(current, _selected)) ShowResult();
                return;
            }
            if (extension != null)
            {
                _session.Remember(current.Id);
                if (extension.RunWithMetricsAsync != null) await extension.RunWithMetricsAsync(Report);
                else await extension.RunAsync((text, warning, details) => Report(text, warning, details, null));
                return;
            }

            object? snapshot = _draft switch
            {
                TrailingWidthParameters trailing when sender == PoiRunButton => DisplayMetrologyEditorTool.WithCanvasPois(_editor, trailing),
                IAlgorithmParameters when current.Provider is AlgorithmsContextMenu => _draft,
                null => null,
                _ => PropertyEditSession.Create(_draft, PropertyEditorEditMode.Transactional).EditableObject
            };
            SelectResult? selection = null;
            var selectionShape = sender == SelectRegionButton ? SelectShapeType.Rectangle : AnalysisWorkbenchSession.Selection(current.Id);
            if (selectionShape is { } shape)
            {
                var workbench = Window.GetWindow(this) as AnalysisWorkbenchWindow;
                _selection = new TransientRoiSelectionSession(_editor.DrawEditorContext, shape);
                UpdateStatus();
                try
                {
                    workbench?.SetSelecting(true);
                    _editor.DrawCanvas.Focus();
                    selection = await _selection.Start();
                }
                finally
                {
                    _selection = null;
                    workbench?.SetSelecting(false);
                }
                if (_closed || selection?.SourceScope is not { } scope ||
                    !TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope)) return;
                UpdateStatus();
            }
            _session.Remember(current.Id);
            await AnalysisWorkbenchSession.RunAsync(_editor, current, snapshot, selection, Report, Present);
        }
        catch (Exception error) { Report(error.Message, true, null, null); }
        finally
        {
            _busy = false;
            Refresh();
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
        StopPreview();
        _serviceWait?.Cancel();
        _editor.DrawCanvas.MarksHidden = false;
        ClearResults();
        if (Results.Visibility == Visibility.Visible) ShowResult();
        UpdateStatus();
    }

    private void ClearResults()
    {
        _analysis.ClearResults();
        _processing.ClearResults();
        _service.ClearResults();
    }

    private void SizeParameterArea()
    {
        bool hasReading = Results.Visibility == Visibility.Visible;
        ParameterRow.Height = hasReading ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        ParametersScroll.MaxHeight = hasReading ? Math.Max(70, (Inspector.ActualHeight - 156) * .53) : double.PositiveInfinity;
    }

    private void ShowResult()
    {
        var result = _session.ResultFor(_selected);
        Results.Visibility = result == null ? Visibility.Collapsed : Visibility.Visible;
        ResultRow.Height = result == null ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        ParametersScroll.Visibility = HasParameters ? Visibility.Visible : Visibility.Collapsed;
        SizeParameterArea();
        ResultText.Text = result?.Text ?? "";
        ResultText.ScrollToHome();
        DetailsButton.Visibility = result?.Details == null ? Visibility.Collapsed : Visibility.Visible;
        ExportCsvButton.Visibility = result?.Csv == null ? Visibility.Collapsed : Visibility.Visible;
        ResultTitle.Text = result == null ? "" :
            (result.Warning ? Get("运行结果 · 需复核") : Get("运行结果")) + $"   {result.Time:HH:mm:ss}";
    }

    private void ShowDetails(object sender, RoutedEventArgs e)
    {
        try { _session.ResultFor(_selected)?.Details?.Invoke(); }
        catch (Exception error) { StatusText.Text = error.Message; }
    }

    private void ExportCsv(object sender, RoutedEventArgs e) => _session.ResultFor(_selected)?.Csv?.Save(Window.GetWindow(this));

    private void CopyResult(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(ResultText.Text); }
        catch (System.Runtime.InteropServices.ExternalException error) { StatusText.Text = error.Message; }
    }
}
