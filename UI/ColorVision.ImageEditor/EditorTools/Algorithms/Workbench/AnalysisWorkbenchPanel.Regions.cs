using ColorVision.Core;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Algorithms.Mtf;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.P2;
using ColorVision.ImageEditor.Tooling;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using static ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

internal partial class AnalysisWorkbenchPanel
{
    private enum RegionMode { Default, Rectangle, Poi }

    // A region is a snapshot for this operation on this revision, never a global preference.
    private readonly Dictionary<string, SelectResult> _regions = new();
    private readonly Dictionary<(SelectShapeType Shape, bool Path), SelectResult> _recentRegions = new();
    private readonly Dictionary<string, RegionMode> _regionModes = new();
    private bool _settingRegions;
    private bool _optionalRectangle;
    private SelectShapeType? _shape;
    private IDisposable? _regionPreview;

    private void ClearRegionPreview()
    {
        _regionPreview?.Dispose();
        _regionPreview = null;
    }

    private void PreviewRegion(SelectResult? selection = null)
    {
        if (_regionPreview == null && !_closed && IsVisible && _selected != null && (selection ?? CurrentRegion) is { } region)
            _regionPreview = WorkbenchRegion.Preview(_editor, _selected, region, _draft is ImageProfileParameters { ClosePath: true });
    }

    private string SelectionHint()
    {
        if (_selected?.Id == DisplayMetrologyIds.Binocular.Value || _selected?.Provider is CMStereoBinocularLocalAnalysis)
            return Get("左右图使用同一像素选区。");
        return _draft switch
        {
            FieldSfrParameters or RgbRegistrationParameters => Get("行列数按选区内的图案设置。"),
            RingGhostMeasurementParameters => Get("请框住完整主环和周围背景。"),
            GhostMeasurementParameters => Get("主像坐标相对选区归一化。"),
            _ => CurrentRegion == null ? Get("运行时选区，Esc 取消。") : Get("使用当前选区")
        };
    }

    private bool UsePois => _optionalRectangle && _draft is TrailingWidthParameters && PoiRunButton.IsChecked == true;

    private bool RangeChanged(AnalysisWorkbenchSession.Reading reading)
    {
        if (_session != _analysis) return false;
        if (reading.ByPoi != UsePois || (_shape != null) != (reading.Selection != null)) return true;
        if (reading.Selection is not { } previous) return false;
        return CurrentRegion is not { } current || (previous != current &&
            (previous.Rect != current.Rect || previous.Center != current.Center || previous.Radius != current.Radius ||
             !previous.Points.SequenceEqual(current.Points)));
    }

    private SelectResult? CurrentRegion => _selected != null && _shape != null &&
        _regions.TryGetValue(_selected.Id, out var region) && region.ShapeType == _shape &&
        region.SourceScope is { } scope && TransientRoiSelectionSession.IsSourceScopeCurrent(_editor.ProcessingContext, scope)
        ? region : null;

    private static (SelectShapeType, bool) RegionKey(AnalysisAction action, SelectShapeType shape) =>
        (shape, shape == SelectShapeType.Polygon && WorkbenchRegion.IsPath(action));

    // Keep the receiving algorithm's own draft and full-image default until the user opts in.
    private SelectResult? ReusableRegion()
    {
        var shape = _optionalRectangle ? SelectShapeType.Rectangle : _shape;
        if (shape == null || _selected == null || _session != _analysis || UsePois ||
            !_recentRegions.TryGetValue(RegionKey(_selected, shape.Value), out var recent) ||
            _regions.GetValueOrDefault(_selected.Id) == recent || recent.SourceScope is not { } scope ||
            !TransientRoiSelectionSession.IsSourceScopeCurrent(_editor.ProcessingContext, scope)) return null;
        return recent;
    }

    private void ReuseRegionClicked(object sender, RoutedEventArgs e)
    {
        if (!CanAnalyze || _selected == null || ReusableRegion() is not { } recent) return;
        if (_optionalRectangle) SelectRegionButton.IsChecked = true;
        RememberRegion(_selected, recent);
    }

    private void ConfigureRegions()
    {
        _settingRegions = true;
        try
        {
            _optionalRectangle = _session == _analysis && WorkbenchRegion.HasOptionalRectangle(_selected, _draft, _extension);
            bool variants = _session == _analysis && _selected != null && WorkbenchRegion.HasVariants(_selected);
            RegionChoices.Visibility = _optionalRectangle || variants ? Visibility.Visible : Visibility.Collapsed;
            DefaultRegionButton.Visibility = SelectRegionButton.Visibility = _optionalRectangle ? Visibility.Visible : Visibility.Collapsed;
            PoiRunButton.Visibility = _optionalRectangle && _draft is TrailingWidthParameters ? Visibility.Visible : Visibility.Collapsed;
            DefaultRegionButton.Content = _draft is BmwSfrRoiSettings or StripeMtfParameters ? Get("画布矩形") : Get("全图");
            int firstVariant = RegionModes.Children.IndexOf(PoiRunButton) + 1;
            if (RegionModes.Children.Count > firstVariant)
                RegionModes.Children.RemoveRange(firstVariant, RegionModes.Children.Count - firstVariant);
            if (_optionalRectangle)
            {
                var chosen = _regionModes.GetValueOrDefault(_selected!.Id) switch
                {
                    RegionMode.Poi when _draft is TrailingWidthParameters => PoiRunButton,
                    RegionMode.Rectangle => SelectRegionButton,
                    _ => DefaultRegionButton
                };
                chosen.IsChecked = true;
            }
            if (variants)
            {
                foreach (var action in _actions.Where(a => ReferenceEquals(a.Provider, _selected!.Provider)))
                {
                    var choice = new RadioButton
                    {
                        Content = WorkbenchRegion.VariantLabel(action), ToolTip = action.Title,
                        Style = (Style)FindResource("RegionChoice"), IsChecked = action.Id == _selected!.Id
                    };
                    choice.Checked += (_, _) => ChooseVariant(action);
                    RegionModes.Children.Add(choice);
                }
            }
        }
        finally { _settingRegions = false; }
        UpdateRegion();
    }

    private void ChooseVariant(AnalysisAction action)
    {
        if (_settingRegions || _busy || _closed || _selected?.Id == action.Id) return;
        if (!action.Matches(SearchBox.Text))
        {
            SearchBox.TextChanged -= SearchChanged;
            SearchBox.Clear();
            SearchBox.TextChanged += SearchChanged;
            UpdateSearchHint();
        }
        Choose(action.Id);
    }

    private void RegionModeChanged(object sender, RoutedEventArgs e)
    {
        if (_settingRegions || !_optionalRectangle || _selected == null || _busy) return;
        _regionModes[_selected.Id] = sender == SelectRegionButton ? RegionMode.Rectangle :
            sender == PoiRunButton ? RegionMode.Poi : RegionMode.Default;
        UpdateRegion();
        UpdateStatus();
    }

    private void UpdateRegion()
    {
        ClearRegionPreview();
        _shape = _selected == null || _session != _analysis ? null :
            _optionalRectangle ? SelectRegionButton.IsChecked == true ? SelectShapeType.Rectangle : null
            : WorkbenchRegion.Shape(_selected);
        RegionBar.Visibility = _shape == null && RegionChoices.Visibility != Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        RegionDetails.Visibility = _shape == null ? Visibility.Collapsed : Visibility.Visible;
        var recent = ReusableRegion();
        ReuseRegionButton.Visibility = recent != null ? Visibility.Visible : Visibility.Collapsed;
        ReuseRegionButton.ToolTip = recent == null ? null : WorkbenchRegion.Describe(recent, _selected!);
        bool hasChoices = RegionChoices.Visibility == Visibility.Visible;
        Grid.SetRow(ReuseRegionButton, hasChoices ? 0 : 1);
        Grid.SetColumnSpan(RegionChoices, hasChoices ? 1 : 2);
        Grid.SetColumnSpan(RegionDetails, hasChoices ? 2 : 1);
        var region = CurrentRegion;
        if (_shape is { } shape && _selected != null)
        {
            RegionText.Text = region != null ? WorkbenchRegion.Describe(region, _selected) : Get(shape switch
            {
                SelectShapeType.Circle => "在图上拖出圆形",
                SelectShapeType.Polygon => "逐点单击，Enter 完成",
                _ => "在图上拖出矩形"
            });
            DrawRegionText.Text = region == null ? Get("选区") : Get("重选");
            AutomationProperties.SetName(DrawRegionButton, DrawRegionText.Text);
            CanvasSelectionChanged(null, EventArgs.Empty);
        }
        RunLabel.Text = Service && IsSpecialized ? Get("打开服务算法") : IsBatch ? Get("打开批量处理") : IsSpecialized ? Get("打开专用工具")
            : Processing ? _draft is WorkbenchToolEditor { ReplacesImage: false } ? Get("运行") : Properties.Resources.Algorithm_Apply
            : _shape != null && region == null ? Get("选区并运行")
            : _extension != null ? Get("保存并运行")
            : UsePois ? Get("按 POI 运行")
            : _optionalRectangle && _shape == null && _draft is not (StripeMtfParameters or BmwSfrRoiSettings)
                ? Get("全图运行") : Get("运行");
        AutomationProperties.SetName(RunButton, RunLabel.Text);
        UpdateResultTitle(_session.ResultFor(_selected));
    }

    private SelectResult? SelectedDrawing() => _shape is { } shape && _selected != null
        ? WorkbenchRegion.FromDrawing(_editor, shape, WorkbenchRegion.IsPath(_selected)) : null;

    private void CanvasSelectionChanged(object? sender, EventArgs e)
    {
        UseDrawingButton.Visibility = SelectedDrawing() == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UseDrawingClicked(object sender, RoutedEventArgs e)
    {
        if (!CanAnalyze || _selected == null || SelectedDrawing() is not { } drawing) return;
        try { RememberRegion(_selected, drawing); }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void RememberRegion(AnalysisAction action, SelectResult region)
    {
        if (region.ShapeType == SelectShapeType.Rectangle) WorkbenchRun.PixelRectangle(region);
        _regions[action.Id] = region;
        _recentRegions[RegionKey(action, region.ShapeType)] = region;
        UpdateRegion();
        UpdateStatus();
    }

    private async void DrawRegionClicked(object sender, RoutedEventArgs e)
    {
        if (!CanAnalyze || _selected == null || _shape is not { } shape) return;
        _busy = true;
        try
        {
            if (await DrawRegionAsync(_selected, shape) != null) PreviewRegion();
        }
        catch (Exception ex) { _session.Record(_selected, ex.Message, true, null); ShowResult(); }
        finally
        {
            _busy = false;
            Refresh();
        }
    }

    private async Task<SelectResult?> DrawRegionAsync(AnalysisAction action, SelectShapeType shape)
    {
        var workbench = Window.GetWindow(this) as AnalysisWorkbenchWindow;
        _selection = new TransientRoiSelectionSession(_editor.DrawEditorContext, shape,
            openPath: _draft is ImageProfileParameters { ClosePath: false } or LineFitParameters or SubpixelEdgeParameters);
        _editor.DrawCanvas.MarksHidden = false;
        UpdateStatus();
        SelectResult? selection;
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
        if (_closed || !SameAction(action, _selected) || selection?.SourceScope is not { } scope ||
            !TransientRoiSelectionSession.IsSourceScopeCurrent(_editor.ProcessingContext, scope)) return null;
        RememberRegion(action, selection);
        return selection;
    }
}
