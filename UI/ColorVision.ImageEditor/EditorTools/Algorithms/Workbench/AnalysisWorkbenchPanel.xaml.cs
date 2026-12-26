using ColorVision.Algorithms;
using ColorVision.Core;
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
    private readonly Dictionary<(IIEditorToolContextMenu Provider, string Id), WorkbenchToolEditor> _toolEditors = new();
    private (RgbCrossRegistrationParameters Draft, RgbCrossConfigurationEditor Editor)? _rgb;
    private IServiceWorkbenchEditor? _serviceEditor;
    private CancellationTokenSource? _serviceWait;
    private bool _suspended;
    private object? _draft;
    private string? _firstMatch;
    private bool _closed;
    private bool _busy;
    private TransientRoiSelectionSession? _selection;
    private bool _refreshPending;
    private bool _wideCatalogVisible = true;
    private bool _compactCatalogVisible = true;
    private bool _compact = true;
    private bool CatalogVisible => _compact ? _compactCatalogVisible : _wideCatalogVisible;
    private bool? _parametersExpanded;
    private bool IsSpecialized => _selected != null && _serviceEditor == null && _draft == null && (_session != _analysis || !AnalysisWorkbenchSession.Parameterless(_selected));
    private bool IsBatch => Processing && _selected is { Id: "BatchImageProcessing", Provider: AlgorithmsContextMenu };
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
        RegionText.MouseEnter += (_, _) => { if (!_busy) PreviewRegion(); };
        RegionText.MouseLeave += (_, _) => ClearRegionPreview();
        ReuseRegionButton.MouseEnter += (_, _) => { if (!_busy && ReusableRegion() is { } region) PreviewRegion(region); };
        ReuseRegionButton.MouseLeave += (_, _) => ClearRegionPreview();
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
            ClearRegionPreview();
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
        InspectorHeader.SizeChanged += (_, _) => SizeParameterArea();
        InspectorFooter.SizeChanged += (_, _) => SizeParameterArea();
        ResultText.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (e.ExtentHeightChange != 0) SizeParameterArea();
        }));
        SizeChanged += (_, e) => { if (e.WidthChanged) LayoutPanel(); };
        editor.DrawCanvas.IsVisibleChanged += CanvasVisibilityChanged;
        editor.DrawEditorContext.SelectionVisual.SelectionChanged += CanvasSelectionChanged;
        editor.ImageView.ImageSourceLoaded += ImageLoaded;
        editor.Config.Cleared += SourceMetadataCleared;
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
        ClearRegionPreview();
        ClearToolEditors();
        _editor.DrawEditorContext.SelectionVisual.SelectionChanged -= CanvasSelectionChanged;
        _editor.DrawCanvas.IsVisibleChanged -= CanvasVisibilityChanged;
        _editor.ImageView.ImageSourceLoaded -= ImageLoaded;
        _editor.Config.Cleared -= SourceMetadataCleared;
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
        if (!CatalogVisible) ToggleLibrary(this, e);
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
        ClearRegionPreview();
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
        if (_compact) _compactCatalogVisible = !_compactCatalogVisible;
        else _wideCatalogVisible = !_wideCatalogVisible;
        LayoutPanel();
    }

    private void LayoutPanel()
    {
        if (ActualWidth <= 0) return;
        bool compact = ActualWidth < 522;
        // A narrow catalog replaces the inspector. Keep an active form or reading in view on resize.
        if (compact && !_compact) _compactCatalogVisible = _selected == null || SearchBox.IsKeyboardFocusWithin;
        _compact = compact;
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
        bool listOnly = _compact && CatalogVisible;
        LibraryColumn.Width = new GridLength(CatalogVisible && !_compact ? 206 : 0);
        Grid.SetColumnSpan(Catalog, listOnly ? 2 : 1);
        Catalog.Visibility = CatalogVisible ? Visibility.Visible : Visibility.Collapsed;
        Inspector.Visibility = listOnly ? Visibility.Collapsed : Visibility.Visible;
        ShortcutText.Visibility = ActualWidth - LibraryColumn.Width.Value < 346 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void CanvasVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateStatus();

    private void ImageLoaded(object? sender, ImageViewImageSourceLoadedEventArgs e) => ScheduleRefresh();

    private void ImageCleared(object? sender, EventArgs e) => ScheduleRefresh();

    private void SourceMetadataCleared(object? sender, EventArgs e)
    {
        // A file request may fail without ever publishing a new frame or advancing the pixel revision.
        if (!_closed && _editor.ImageView.IsDisplayingPreviousImage) InvalidateResult(sender, e);
    }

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

    private bool DraftChanged(AnalysisAction action) => _draft is WorkbenchToolEditor tool ? !_toolEditors.ContainsValue(tool) :
        _extension == null && _draft != null && !Parameters.IsKeyboardFocusWithin && !HasInvalidInput(Parameters) &&
        !ReferenceEquals(_draft, _session.GetDraft(action));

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

    private WorkbenchToolEditor? GetToolEditor(AnalysisAction action, bool reset)
    {
        if (Service || action.Provider == null) return null;
        var key = (action.Provider, WorkbenchRegion.DraftId(action));
        if (_toolEditors.TryGetValue(key, out var existing))
        {
            if (!reset || existing.TryResetParameters()) return existing;
            _toolEditors.Remove(key);
            existing.Dispose();
        }
        WorkbenchToolEditor? editor = Processing ? WorkbenchCorrectionEditor.Create(_editor, action) :
            WorkbenchImageInputEditor.Create(_editor, action) ??
            WorkbenchDefectEditor.Create(_editor, action) ??
            WorkbenchP2Editor.Create(_editor, action);
        if (editor != null) _toolEditors.Add(key, editor);
        return editor;
    }

    private void ClearToolEditors()
    {
        foreach (var editor in _toolEditors.Values) editor.Dispose();
        _toolEditors.Clear();
    }

    private void Select(AnalysisAction? action, bool reset = false)
    {
        StopPreview();
        ReleaseServiceEditor();
        if (!SameAction(action, _selected)) _parametersExpanded = null;
        _selected = action;
        if (Service && !_suspended && action?.Provider is IServiceWorkbenchProvider provider)
        {
            _serviceEditor = provider.CreateServiceEditor(action.Id);
            if (_serviceEditor != null) _serviceEditor.CanRunChanged += ServiceStatusChanged;
        }
        _extension = action != null && _session == _analysis ? _session.GetExtension(action, reset) : null;
        _draft = _extension?.Parameters ?? (action == null ? null : GetToolEditor(action, reset) ?? _session.GetDraft(action, reset));
        AlgorithmTitle.Text = action == null ? Get("请选择算法") : WorkbenchRegion.Title(action);
        ScopeText.Text = (_draft as WorkbenchToolEditor)?.Scope ?? (Processing && _draft != null
            ? Get("应用会替换当前图像并清除旧测量结果，原文件不变。") : _extension?.Scope);
        ScopeText.ToolTip = ScopeText.Text;
        ScopeText.Visibility = string.IsNullOrEmpty(ScopeText.Text) ? Visibility.Collapsed : Visibility.Visible;
        ParameterBar.Visibility = HasParameters ? Visibility.Visible : Visibility.Collapsed;
        ToolHint.Visibility = !HasParameters && action != null ? Visibility.Visible : Visibility.Collapsed;
        ToolHint.Text = Service && IsSpecialized ? Get("服务读取原图文件。请在服务算法窗口中选择模板并计算。")
            : IsBatch ? Get("在批量处理窗口中添加多张图像，设置处理步骤和输出目录。")
            : IsSpecialized ? Get("此算法需要在专用工具中完成设置。") : Get("无需设置参数，可直接运行。");
        ShowParameters();
        PreviewButton.Visibility = Processing && _draft is IAlgorithmParameters ? Visibility.Visible : Visibility.Collapsed;
        ConfigureRegions();
        ShowResult();
        RenderLibrary();
        UpdateStatus();
    }

    private void ShowParameters()
    {
        var tone = _draft is BasicAdjustmentParameters parameters ? new WorkbenchToneEditor(parameters) : null;
        Parameters.Content = _serviceEditor?.View ?? (_draft switch
        {
            null or NoAlgorithmParameters => null,
            WorkbenchToolEditor tool => tool,
            RgbCrossRegistrationParameters rgb => GetRgbEditor(rgb),
            _ => WorkbenchToolEditor.ParameterForm(tone ?? _draft)
        });
        if (tone != null) tone.PropertyChanged += PreviewAdjustment;
        ParametersScroll.ScrollToTop();
    }

    private RgbCrossConfigurationEditor GetRgbEditor(RgbCrossRegistrationParameters draft)
    {
        if (_rgb is { } saved && ReferenceEquals(saved.Draft, draft)) return saved.Editor;
        var editor = new RgbCrossConfigurationEditor(draft);
        _rgb = (draft, editor);
        return editor;
    }

    private bool CanAnalyze => !_closed && !_busy && !_editor.ProcessingContext.IsDisposed && !_editor.ImageView.IsDisplayingPreviousImage &&
        _editor.DrawCanvas.IsVisible && _editor.DrawCanvas.HasImage && _editor.ViewBitmapSource is BitmapSource;

    private string EmptyLibraryMessage() => _editor.ImageView.IsDisplayingPreviousImage ? Get("新图尚未载入，仍显示上一张。")
        : !_editor.DrawCanvas.HasImage ? Get("请先打开待分析图像。")
        : !Service ? Get("暂无可用算法")
        : string.IsNullOrWhiteSpace(_editor.Config.FilePath) ? Get("请先打开图像文件。")
        : Get("暂无可用的服务算法。");

    private void UpdateStatus()
    {
        var bitmap = _editor.ViewBitmapSource as BitmapSource;
        var view = _editor.ImageView;
        string path = view.IsDisplayingPreviousImage ? "" : _editor.Config.FilePath;
        string source = view.IsDisplayingPreviousImage ? Get("上一张图像")
            : string.IsNullOrWhiteSpace(path) ? Get("当前图像") : System.IO.Path.GetFileName(path);
        SourceText.Text = bitmap == null ? Get("请先打开待分析图像。") : $"{source}    ·    {bitmap.PixelWidth} × {bitmap.PixelHeight} px";
        SourceText.ToolTip = string.IsNullOrWhiteSpace(path) ? SourceText.Text : path;
        if (Service && _selected != null)
        {
            // The caption can be truncated. Keep the actual service input visible when switching images.
            ScopeText.Text = source;
            ScopeText.ToolTip = path;
            ScopeText.Visibility = Visibility.Visible;
        }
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
        RegionBar.IsEnabled = CanAnalyze && inResults;
        PreviewButton.Content = _imageProcessing.IsPreviewing || _tonePreview != null ? Get("取消预览") : Get("预览");
        ResetButton.IsEnabled = GlobalButton.IsEnabled = Parameters.IsEnabled = !_busy && HasParameters && inResults;
        Catalog.IsEnabled = AnalysisModeButton.IsEnabled = ProcessingModeButton.IsEnabled = ServiceModeButton.IsEnabled = !_busy;
        bool outside = WorkbenchRegion.IsOutsideSearchArea(_selected, CurrentRegion, out _);
        RegionText.SetResourceReference(ForegroundProperty, outside ? "DangerBrush" : "SecondaryTextBrush");
        StatusText.Text = _selection != null ? Get("在原图上选区，Esc 取消。")
            : _busy && _serviceEditor != null ? Get("等待服务返回…")
            : _busy ? Get(Processing ? "处理中…" : Service ? "打开服务算法" : "分析中…")
            : bitmap == null ? Get("请先打开待分析图像。")
            : view.IsDisplayingPreviousImage || _actions.Count == 0 ? EmptyLibraryMessage()
            : _selected == null || !inResults ? Get("请选择算法")
            : _serviceEditor != null ? Get("使用原图文件")
            : IsSpecialized ? _selected.Group
            : Processing ? (_imageProcessing.IsPreviewing ? Get("预览中 · Esc 取消") : "")
            : outside ? Get("请在图像内选择有效的区域。")
            : _session.ResultFor(_selected) is { Warning: false } last && RangeChanged(last) ? Get("范围已变，请重新运行。")
            : _shape != null ? SelectionHint()
            : UsePois ? Get("按 POI 运行时只测选中的点、圆心或矩形中心。取消选择可测量全部 POI。")
            : _draft is StripeMtfParameters ? Get("测量全部矩形，无矩形时使用全图。")
            : _draft is BmwSfrRoiSettings ? Get("测量选中的矩形，未选择时测量全部矩形。")
            : _optionalRectangle ? ""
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
                if (!item.Matches(query)) continue;
                bool variants = WorkbenchRegion.HasVariants(item);
                if (!seen.Add(variants ? item.Provider!.GetType().FullName! : item.Id)) continue;
                if (first) AddHeading(title);
                first = false;
                var representative = variants && _selected != null && ReferenceEquals(item.Provider, _selected.Provider)
                    && _selected.Matches(query) ? _selected : item;
                _firstMatch ??= representative.Id;
                AddRow(representative);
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
        string title = WorkbenchRegion.Title(item);
        bool favorite = RelatedIds(item).Any(_session.Favorites.Contains);
        bool active = _selected?.Id == item.Id;
        var star = new Button
        {
            Content = favorite ? "\uE735" : "\uE734", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13,
            Style = (Style)FindResource("Flat"), ToolTip = favorite ? Get("移出常用") : Get("加入常用"),
            Opacity = favorite ? 1 : .55, Padding = new Thickness(4, 6, 4, 6)
        };
        star.SetResourceReference(ForegroundProperty, favorite ? "PrimaryBrush" : "SecondaryTextBrush");
        AutomationProperties.SetName(star, $"{star.ToolTip} {title}");
        string id = item.Id;
        star.Click += (_, _) => ToggleFavorite(item);
        DockPanel.SetDock(star, Dock.Right);
        row.Children.Add(star);

        var label = new DockPanel();
        label.Children.Add(new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal });
        var button = new Button
        {
            Tag = id, Content = label, Style = (Style)FindResource("Flat"), Padding = new Thickness(7, 6, 2, 6),
            ToolTip = $"{item.Title} · {item.Group}"
        };
        AutomationProperties.SetName(button, title);
        button.Click += (_, _) => Choose(id);
        if (active)
        {
            // Running an algorithm moves it into Recent. Reveal its new row after the list has been laid out.
            row.Loaded += (_, _) => { if (row.IsVisible && SearchBox.Text.Length == 0) row.BringIntoView(); };
            var accent = new Border { Width = 3, Margin = new Thickness(0, 5, 0, 5), CornerRadius = new CornerRadius(2) };
            accent.SetResourceReference(BackgroundProperty, "PrimaryBrush");
            row.Children.Add(accent);
            button.SetResourceReference(BackgroundProperty, "GlobalBorderBrush");
        }
        row.Children.Add(button);
        Library.Children.Add(row);
    }

    private IEnumerable<string> RelatedIds(AnalysisAction action) => WorkbenchRegion.HasVariants(action)
        ? _actions.Where(a => ReferenceEquals(a.Provider, action.Provider)).Select(a => a.Id) : [action.Id];

    private void ToggleFavorite(AnalysisAction action)
    {
        var previous = _session.Favorites;
        var related = RelatedIds(action).ToHashSet();
        _session.Favorites = previous.Any(related.Contains) ? previous.Where(x => !related.Contains(x)).ToArray() : [.. previous, action.Id];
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
            if (!CatalogVisible) ToggleLibrary(this, e);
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
        if (_compact && CatalogVisible) ToggleLibrary(this, new RoutedEventArgs());
        RunButton.Focus();
    }

    internal void OpenAction(WorkbenchMode mode, string id, SelectResult? selection, bool? closePath)
    {
        if (_closed || _busy) return;
        var button = mode switch
        {
            WorkbenchMode.Processing => ProcessingModeButton,
            WorkbenchMode.Service => ServiceModeButton,
            _ => AnalysisModeButton
        };
        button.IsChecked = true;
        if (!_actions.Any(a => a.Id == id && a.Matches(SearchBox.Text))) SearchBox.Clear();
        Choose(id);
        if (_selected?.Id != id) return;
        if (closePath is bool closed && _draft is ImageProfileParameters profile && profile.ClosePath != closed)
        {
            profile.ClosePath = closed;
            ShowParameters();
        }
        if (selection?.SourceScope is { HasPixels: true } scope &&
            TransientRoiSelectionSession.IsSourceScopeCurrent(_editor.ProcessingContext, scope))
        {
            if (_optionalRectangle && selection.ShapeType == SelectShapeType.Rectangle) SelectRegionButton.IsChecked = true;
            if (_shape != selection.ShapeType) return;
            try
            {
                RememberRegion(_selected, selection);
            }
            catch (InvalidOperationException error)
            {
                _regions.Remove(id);
                UpdateRegion();
                UpdateStatus();
                StatusText.Text = error.Message;
            }
        }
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
        if (_compact && CatalogVisible) ToggleLibrary(this, e);
        RunButton.Focus();
        if ((Parameters.Content is RgbCrossConfigurationEditor rgb && !rgb.TryApply()) || HasInvalidInput(Parameters))
        {
            _parametersExpanded = true;
            SizeParameterArea();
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
        var tool = _draft as WorkbenchToolEditor;
        try { tool?.ValidateInput(); }
        catch (Exception error)
        {
            _session.Record(current, error.Message, true, null);
            ShowResult();
            return;
        }
        // A new analysis may ask for a region on the canvas before it draws results.
        ClearRegionPreview();
        if (_session == _analysis) _editor.DrawCanvas.MarksHidden = false;
        _busy = true;
        UpdateStatus();
        var image = _editor.ProcessingContext;
        long revision = image.ImageRevision;
        var extension = _extension;
        string? imageFile = _editor.Config.FilePath;
        var selection = CurrentRegion;
        bool byPoi = UsePois;
        bool IsCurrentInput() => !_closed && !image.IsDisposed && !_editor.ImageView.IsDisplayingPreviousImage && image.IsCurrentImageRevision(revision);

        void Present(AlgorithmResult result, Func<AlgorithmResult, Window> create)
        {
            if (!IsCurrentInput()) { result.Dispose(); return; }
            try
            {
                var text = AnalysisWorkbenchMeasurement.Summary(result);
                var measurement = new AnalysisWorkbenchMeasurement(_editor, result, create);
                _session.Record(current, text, false, measurement.ShowDetails, measurement, WorkbenchCsv.Collect(result), imageFile, selection, byPoi);
            }
            catch { result.Dispose(); throw; }
            if (SameAction(current, _selected)) ShowResult();
        }

        void Report(string text, bool warning, Action? details, IReadOnlyList<AnalysisWorkbenchMetric>? metrics)
        {
            if (!IsCurrentInput() || extension?.IsCurrent() == false) return;
            if (service != null && (service != _serviceEditor || !service.IsCurrent || _serviceWait?.IsCancellationRequested == true)) return;
            _session.Record(current, text, warning, details, metrics: metrics, imageFile: imageFile, selection: selection, byPoi: byPoi);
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
                    || _closed || image.IsDisposed || _editor.ImageView.IsDisplayingPreviousImage) return;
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
            if (_shape is { } shape && selection == null)
            {
                selection = await DrawRegionAsync(current, shape);
                if (selection == null || !IsCurrentInput() || extension?.IsCurrent() == false) return;
            }
            var run = new WorkbenchRun(selection, Report, Present);
            _session.Remember(current.Id);
            if (tool != null)
            {
                await tool.RunAsync(run);
                return;
            }
            if (extension != null)
            {
                if (run.Rectangle is { } roi && extension.RunWithRectangleAsync != null)
                    await extension.RunWithRectangleAsync(roi, Report);
                else if (extension.RunWithMetricsAsync != null) await extension.RunWithMetricsAsync(Report);
                else await extension.RunAsync((text, warning, details) => Report(text, warning, details, null));
                return;
            }

            object? snapshot = _draft switch
            {
                TrailingWidthParameters trailing when byPoi => DisplayMetrologyEditorTool.WithCanvasPois(_editor, trailing),
                IAlgorithmParameters when current.Provider is AlgorithmsContextMenu => _draft,
                null => null,
                _ => PropertyEditSession.Create(_draft, PropertyEditorEditMode.Transactional).EditableObject
            };
            await AnalysisWorkbenchSession.RunAsync(_editor, current, snapshot, run);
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
        _selection?.Cancel();
        _regions.Clear();
        _recentRegions.Clear();
        _regionModes.Clear();
        ClearToolEditors();
        _editor.DrawCanvas.MarksHidden = false;
        ClearResults();
        if (Results.Visibility == Visibility.Visible) ShowResult();
        ConfigureRegions();
        ScheduleRefresh();
        UpdateStatus();
    }

    private void ClearResults()
    {
        _analysis.ClearResults();
        _processing.ClearResults();
        _service.ClearResults();
    }

    private void ParameterToggleClicked(object sender, RoutedEventArgs e)
    {
        _parametersExpanded = ParametersScroll.Visibility != Visibility.Visible;
        SizeParameterArea();
    }

    private void SizeParameterArea()
    {
        bool hasReading = Results.Visibility == Visibility.Visible;
        ParameterRow.Height = hasReading ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        double available = Inspector.ActualHeight - InspectorHeader.ActualHeight - InspectorHeader.Margin.Top -
            InspectorHeader.Margin.Bottom - InspectorFooter.ActualHeight;
        // Keep a usable reading on a short window. Expanding a form never rebuilds its editors or drops edits.
        bool expanded = !hasReading || (_parametersExpanded ?? (available >= 170 || _session.ResultFor(_selected)?.Warning == true));
        ParameterTitle.Visibility = hasReading ? Visibility.Collapsed : Visibility.Visible;
        ParameterToggle.Visibility = hasReading ? Visibility.Visible : Visibility.Collapsed;
        ParameterArrow.Text = expanded ? "\uE70D" : "\uE76C";
        ParameterToggle.ToolTip = expanded ? Get("收起参数") : Get("展开参数");
        AutomationProperties.SetName(ParameterToggle, (string)ParameterToggle.ToolTip);
        var tools = expanded ? Visibility.Visible : Visibility.Hidden;
        ResetButton.Visibility = _serviceEditor == null ? tools : Visibility.Collapsed;
        GlobalButton.Visibility = _extension?.RestoreGlobal == null ? Visibility.Collapsed : tools;
        ParametersScroll.Visibility = HasParameters && expanded ? Visibility.Visible : Visibility.Collapsed;
        // Short summaries give unused space back to the form. Long readings and long forms scroll independently.
        double readingHeight = available * .47;
        if (ResultText.ExtentHeight > 0 && ResultText.ActualHeight > 0)
            readingHeight = Math.Min(readingHeight, Results.ActualHeight - ResultText.ActualHeight + ResultText.ExtentHeight);
        ParametersScroll.MaxHeight = hasReading ? Math.Max(48, available - Math.Max(80, Math.Ceiling(readingHeight))) : double.PositiveInfinity;
    }

    private void ShowResult()
    {
        var result = _session.ResultFor(_selected);
        Results.Visibility = result == null ? Visibility.Collapsed : Visibility.Visible;
        ResultRow.Height = result == null ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        if (result?.Warning == true) _parametersExpanded = null;
        SizeParameterArea();
        ResultText.Text = result?.Text ?? "";
        ResultText.ScrollToHome();
        DetailsButton.Visibility = result?.Details == null ? Visibility.Collapsed : Visibility.Visible;
        ExportCsvButton.Visibility = result?.Csv == null ? Visibility.Collapsed : Visibility.Visible;
        UpdateResultTitle(result);
    }

    private void UpdateResultTitle(AnalysisWorkbenchSession.Reading? result)
    {
        if (result == null) { ResultTitle.Text = ""; return; }
        var title = result.Warning ? Get("运行结果 · 需复核") : RangeChanged(result) ? Get("上次结果") : Get("运行结果");
        ResultTitle.Text = $"{title}   {result.Time:HH:mm:ss}";
        var scope = result.Selection != null && _selected != null ? WorkbenchRegion.Describe(result.Selection, _selected)
            : result.ByPoi ? Get("画布 POI") : _optionalRectangle ? DefaultRegionButton.Content as string : null;
        ResultTitle.ToolTip = scope == null ? ResultTitle.Text : $"{ResultTitle.Text}\n{Get("范围")}   {scope}";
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
