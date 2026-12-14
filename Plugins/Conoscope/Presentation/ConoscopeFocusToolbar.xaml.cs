using ColorVision.Engine.Templates.POI;
using ColorVision.ImageEditor.Draw;
using Conoscope.ApplicationServices.FocusPoints;
using Conoscope.Core;
using log4net;
using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Conoscope.Presentation;

internal partial class ConoscopeFocusToolbar : UserControl, IDisposable
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ConoscopeFocusToolbar));
    private ConoscopeImageHost host = null!;
    private ConoscopeViewport viewport = null!;
    private ConoscopeCoordinateAxisParam axis = null!;
    private ConoscopeFocusPoints points = null!;
    private bool updatingTemplates;

    public ConoscopeFocusToolbar() => InitializeComponent();

    internal void Attach(ConoscopeImageHost imageHost, ConoscopeViewport display, ConoscopeCoordinateAxisParam coordinateAxis, ConoscopeFocusPoints focusPoints)
    {
        host = imageHost;
        viewport = display;
        axis = coordinateAxis;
        points = focusPoints;
        host.FocusCircleCalculationRequested += CalculateRequested;
        host.FocusCircleEditRequested += EditRequested;
        host.FocusCirclesChanged += CirclesChanged;
        host.FocusCircleSelectionChanged += SelectionChanged;
        LoadTemplates();
        Refresh();
    }

    public void Dispose()
    {
        if (host == null) return;
        host.FocusCircleCalculationRequested -= CalculateRequested;
        host.FocusCircleEditRequested -= EditRequested;
        host.FocusCirclesChanged -= CirclesChanged;
        host.FocusCircleSelectionChanged -= SelectionChanged;
        host = null!;
        points = null!;
        IsEnabled = false;
        cbFocusPoiTemplate.ItemsSource = null;
    }

    internal void ResetDocument()
    {
        tglFocusCircleMode.IsChecked = false;
        tglFocusCircleDrawTool.IsChecked = false;
        tglFocusCircleEraseTool.IsChecked = false;
        // The next document must not inherit the previous file's save target.
        if (cbFocusPoiTemplate.Items.Count > 0) cbFocusPoiTemplate.SelectedIndex = 0;
        Refresh();
    }

    private bool CanEdit => viewport.HasImage && viewport.CoordinateSystem == ConoscopeCoordinateSystem.Polar;

    internal void Refresh()
    {
        btnCircleFit.IsEnabled = viewport.HasImage;
        tglFocusCircleMode.IsEnabled = CanEdit;
        tglFocusCircleMode.ToolTip = viewport.HasImage && !CanEdit
            ? Properties.Resources.TipHorizontalVerticalFocusPointsUnsupported
            : Properties.Resources.TbEditFocusPointTip;
        if (!CanEdit) tglFocusCircleMode.IsChecked = false;
        cbFocusPoiTemplate.IsEnabled = CanEdit && cbFocusPoiTemplate.ItemsSource != null;
        btnSaveFocusPoiTemplate.IsEnabled = cbFocusPoiTemplate.IsEnabled;
        UpdateInteraction();
        RefreshCircles();
    }

    private void ToolChanged(object sender, RoutedEventArgs e)
    {
        if (host == null) return;
        if (sender == tglFocusCircleDrawTool && tglFocusCircleDrawTool.IsChecked == true)
            tglFocusCircleEraseTool.IsChecked = false;
        if (sender == tglFocusCircleEraseTool && tglFocusCircleEraseTool.IsChecked == true)
            tglFocusCircleDrawTool.IsChecked = false;
        UpdateInteraction();
    }

    private void UpdateInteraction()
    {
        bool editing = CanEdit && tglFocusCircleMode.IsChecked == true;
        tglFocusCircleDrawTool.IsEnabled = editing;
        tglFocusCircleEraseTool.IsEnabled = editing;
        var mode = !editing ? FocusCircleInteractionMode.Browse
            : tglFocusCircleDrawTool.IsChecked == true ? FocusCircleInteractionMode.Draw
            : tglFocusCircleEraseTool.IsChecked == true ? FocusCircleInteractionMode.Erase
            : FocusCircleInteractionMode.Select;
        bool allowReferenceDrag = !editing;
        if (axis.IsInteractionEnabled != allowReferenceDrag) axis.IsInteractionEnabled = allowReferenceDrag;
        if (host.InteractionMode != mode) host.InteractionMode = mode;
        host.SetPanModifier(editing ? ModifierKeys.Control : ModifierKeys.None);
        if (!editing) host.ResetInteractionCursor();
    }

    private void FitClicked(object sender, RoutedEventArgs e)
    {
        if (host != null && viewport.HasImage) host.UpdateCircleFit(viewport.CircleBounds, force: true);
    }

    private void CalculateClicked(object sender, RoutedEventArgs e) => points.Calculate(host.FocusCircles);
    private void CalculateRequested(object? sender, ConoscopeFocusCircleCalculationRequestedEventArgs e) => points.Calculate(e.Circles);
    private void EditRequested(object? sender, ConoscopeFocusCircleEditRequestedEventArgs e) => points.Edit(e.Circle);
    private void CirclesChanged(object? sender, EventArgs e) => RefreshCircles();
    private void SelectionChanged(object? sender, EventArgs e) => RefreshSelection();

    private void RefreshCircles()
    {
        var circles = host.FocusCircles;
        btnCalculateFocusCircles.IsEnabled = CanEdit && circles.Count > 0;
        // Imported ellipses still use the horizontal radius for the circular ROI.
        tbCircleSamplingNotice.Visibility = circles.Any(circle =>
            circle.Attribute.RadiusY > 0 && Math.Abs(circle.Attribute.RadiusY - circle.Attribute.Radius) > 1e-6)
            ? Visibility.Visible : Visibility.Collapsed;
        RefreshSelection();
    }

    internal void RefreshSelection()
    {
        var circle = CanEdit ? host.SelectedFocusCircle : null;
        tbSelectedFocusPointInfo.Text = circle == null ? string.Empty : points.Describe(circle);
        tbSelectedFocusPointInfo.Visibility = circle == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void LoadTemplates(int preferredId = -1)
    {
        if (!FocusPoiTemplateRepository.IsAvailable) return;
        updatingTemplates = true;
        try
        {
            var templates = FocusPoiTemplateRepository.Load();
            cbFocusPoiTemplate.ItemsSource = templates;
            cbFocusPoiTemplate.SelectedItem = templates.FirstOrDefault(item => item.Id == preferredId) ?? templates.FirstOrDefault();
        }
        finally { updatingTemplates = false; }
    }

    private void TemplateSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingTemplates || host == null || !CanEdit || cbFocusPoiTemplate.SelectedValue is not PoiParam template) return;
        if (template.Id == -1)
        {
            host.ClearFocusCircles();
            return;
        }

        FocusPoiTemplateRepository.LoadDetails(template);
        host.ReplaceFocusCirclesFromPoiPoints(template.PoiPoints);
    }

    private void SaveTemplateClicked(object sender, RoutedEventArgs e)
    {
        if (!CanEdit) return;
        if (host.FocusCircles.Count == 0)
        {
            MessageBox.Show(Properties.Resources.MsgDrawFocusPointsFirst, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!TryGetFocusPoiTemplateForSave(out PoiParam? poiParam) || poiParam == null || !SaveFocusPoiTemplate(poiParam))
        {
            return;
        }

        LoadTemplates(poiParam.Id);
        MessageBox.Show(Conoscope.Core.CompositeFormatCache.Format(Properties.Resources.MsgFocusPoiTemplateSaved, poiParam.Name), Properties.Resources.TitleSuccess, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private bool TryGetFocusPoiTemplateForSave(out PoiParam? poiParam)
    {
        poiParam = null;
        if (!FocusPoiTemplateRepository.IsAvailable)
        {
            MessageBox.Show(Properties.Resources.MsgFocusPoiTemplateSaveRequiresDatabase, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        string templateName = string.Format(Properties.Resources.Conoscope_FocusPointTemplateName, DateTime.Now.ToString("yyyyMMddHHmmss"));
        poiParam = FocusPoiTemplateRepository.GetOrCreate(cbFocusPoiTemplate.SelectedValue as PoiParam, templateName);
        if (poiParam != null)
        {
            return true;
        }

        MessageBox.Show(Properties.Resources.MsgFocusPoiTemplateCreateFailed, Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private bool SaveFocusPoiTemplate(PoiParam poiParam)
    {
        poiParam.Width = viewport.Width;
        poiParam.Height = viewport.Height;
        poiParam.PoiPoints.Clear();
        foreach (DVCircleText circle in host.FocusCircles)
        {
            double radiusX = Math.Max(circle.Attribute.Radius, ConoscopeImageHost.MinimumFocusCircleRadius);
            double radiusY = Math.Max(circle.Attribute.RadiusY, ConoscopeImageHost.MinimumFocusCircleRadius);
            poiParam.PoiPoints.Add(new PoiPoint
            {
                Id = 0,
                Name = ConoscopeFocusPoints.ResolveFocusCircleName(circle),
                PointType = PoiShape.Circle,
                PixX = circle.Attribute.Center.X,
                PixY = circle.Attribute.Center.Y,
                PixWidth = Math.Max(1, radiusX * 2),
                PixHeight = Math.Max(1, radiusY * 2)
            });
        }
        try
        {
            if (!FocusPoiTemplateRepository.Save(poiParam))
            {
                MessageBox.Show(Properties.Resources.MsgFocusPoiTemplateSaveFailedCheckLog, Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
        }
        catch (Exception ex)
        {
            log.Error("保存 Conoscope 关注点 POI 模板失败", ex);
            MessageBox.Show(Conoscope.Core.CompositeFormatCache.Format(Properties.Resources.MsgFocusPoiTemplateSaveFailedDetail, ex.Message), Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }

        return true;
    }
}
