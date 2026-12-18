using ColorVision.Engine.Templates.POI;
using ColorVision.ImageEditor.Draw;
using Conoscope.ApplicationServices.FocusPoints;
using Conoscope.Core;
using log4net;
using System;
using System.Collections.Generic;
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
    private ConoscopeViewState state = null!;
    private ConoscopeFocusPoints points = null!;
    private bool updatingTemplates;
    private bool referenceInteractionAllowed = true;

    public ConoscopeFocusToolbar() => InitializeComponent();

    internal void Attach(ConoscopeImageHost imageHost, ConoscopeViewport display, ConoscopeViewState viewState, ConoscopeFocusPoints focusPoints)
    {
        host = imageHost;
        viewport = display;
        state = viewState;
        points = focusPoints;
        host.FocusCircleCalculationRequested += CalculateRequested;
        host.FocusCircleEditRequested += EditRequested;
        host.FocusCirclesChanged += CirclesChanged;
        host.FocusCircleSelectionChanged += SelectionChanged;
        Refresh();
    }

    public void Dispose()
    {
        if (host == null) return;
        host.FocusCircleCalculationRequested -= CalculateRequested;
        host.FocusCircleEditRequested -= EditRequested;
        host.FocusCirclesChanged -= CirclesChanged;
        host.FocusCircleSelectionChanged -= SelectionChanged;
        state.CanMeasureFocusPoints = false;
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
        cbFocusPoiTemplate.ItemsSource = null;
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
        cbFocusPoiTemplate.IsEnabled = CanEdit;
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

    internal void SetReferenceInteraction(bool allowed)
    {
        referenceInteractionAllowed = allowed;
        if (host != null) UpdateInteraction();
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
        bool allowReferenceDrag = referenceInteractionAllowed && !editing;
        var axis = state.CoordinateAxis;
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

    internal void RefreshCircles()
    {
        var circles = host.FocusCircles;
        btnSaveFocusPoiTemplate.IsEnabled = CanEdit && circles.Count > 0;
        state.CanMeasureFocusPoints = CanEdit && circles.Count > 0 && points.IsReady;
        btnCalculateFocusCircles.IsEnabled = state.CanMeasureFocusPoints;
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

    // Opening an image does not require the template database. Read the catalogue on demand.
    private readonly FocusPoiTemplateRepository templates = new(PoiTemplateStorage.Default);

    private PoiParam? SelectedTemplate => cbFocusPoiTemplate.SelectedItem is PoiParam { Id: not -1 } item ? item : null;

    private void TemplateListOpened(object? sender, EventArgs e)
    {
        try { ShowTemplates(templates.Load(), SelectedTemplate); }
        catch (Exception ex)
        {
            cbFocusPoiTemplate.IsDropDownOpen = false;
            ReportReadFailure(ex);
        }
    }

    internal void ShowTemplates(IReadOnlyList<PoiParam> catalogue, PoiParam? selected)
    {
        // Reloading the list must not silently rebind the canvas to another editor's update.
        List<PoiParam> entries = [new() { Id = -1, Name = "Empty" }];
        foreach (var entry in catalogue)
            entries.Add(entry.Id == selected?.Id ? selected : entry);
        if (selected != null && !entries.Contains(selected)) entries.Add(selected);
        updatingTemplates = true;
        try
        {
            cbFocusPoiTemplate.ItemsSource = entries;
            cbFocusPoiTemplate.SelectedItem = selected ?? entries[0];
        }
        finally { updatingTemplates = false; }
    }

    private void TemplateSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingTemplates || host == null || !CanEdit || cbFocusPoiTemplate.SelectedItem is not PoiParam template) return;
        if (template.Id == -1)
        {
            host.ClearFocusCircles();
            return;
        }

        try
        {
            FocusPoiTemplateRepository.LoadDetails(template);
            host.ReplaceFocusCirclesFromPoiPoints(template.PoiPoints);
        }
        catch (Exception ex)
        {
            updatingTemplates = true;
            try { cbFocusPoiTemplate.SelectedItem = e.RemovedItems.Count > 0 ? e.RemovedItems[0] : null; }
            finally { updatingTemplates = false; }
            ReportReadFailure(ex);
        }
    }

    private static void ReportReadFailure(Exception ex)
    {
        log.Error("读取 Conoscope 关注点 POI 模板失败", ex);
        MessageBox.Show(Properties.Resources.FocusTemplateReadFailed, Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private bool ChooseSaveTarget(out PoiParam? target)
    {
        target = SelectedTemplate;
        if (target == null) return true;
        bool canReplace = FocusPoiTemplateRepository.CanReplace(target, viewport.Width, viewport.Height);
        string prompt = canReplace ? Properties.Resources.FocusTemplateReplace : Properties.Resources.FocusTemplateCopy;
        var answer = MessageBox.Show(Window.GetWindow(this), CompositeFormatCache.Format(prompt, target.Name), Properties.Resources.TipSaveFocusPoiTemplate,
            canReplace ? MessageBoxButton.YesNoCancel : MessageBoxButton.YesNo, MessageBoxImage.Question,
            canReplace ? MessageBoxResult.Cancel : MessageBoxResult.No);
        if (canReplace && answer == MessageBoxResult.Yes) return true;
        target = null;
        return canReplace ? answer == MessageBoxResult.No : answer == MessageBoxResult.Yes;
    }

    private void SaveTemplateClicked(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || host == null || host.FocusCircles.Count == 0) return;
        var geometry = viewport.Source;
        var selected = SelectedTemplate;
        var circles = host.FocusCircles.ToArray();
        if (!ChooseSaveTarget(out var target)) return;
        if (host == null || !CanEdit || geometry != viewport.Source || SelectedTemplate != selected || !circles.SequenceEqual(host.FocusCircles))
        {
            MessageBox.Show(Properties.Resources.MeasurementSelectionChanged, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        PoiParam saved;
        try { saved = templates.Save(target, viewport.Width, viewport.Height, circles.Select(ToPoiPoint).ToArray()); }
        catch (Exception ex)
        {
            log.Error("保存 Conoscope 关注点 POI 模板失败", ex);
            string message = ex is FocusTemplateChangedException ? ex.Message : Properties.Resources.MsgFocusPoiTemplateSaveFailedCheckLog;
            MessageBox.Show(message, Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        // The write succeeded. A catalogue error must not invite a duplicate submission.
        ShowTemplates([saved], saved);
        try
        {
            FocusPoiTemplateRepository.LoadDetails(saved);
            FocusPoiTemplateRepository.RefreshSharedCatalogue();
        }
        catch (Exception ex)
        {
            log.Error("刷新 Conoscope 关注点 POI 模板失败", ex);
            MessageBox.Show(CompositeFormatCache.Format(Properties.Resources.FocusTemplateRefreshFailed, saved.Name), Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        MessageBox.Show(CompositeFormatCache.Format(Properties.Resources.MsgFocusPoiTemplateSaved, saved.Name), Properties.Resources.TitleSuccess, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    internal static PoiPoint ToPoiPoint(DVCircleText circle) => new()
    {
        Name = ConoscopeFocusPoints.ResolveFocusCircleName(circle),
        PointType = PoiShape.Circle,
        PixX = circle.Attribute.Center.X,
        PixY = circle.Attribute.Center.Y,
        PixWidth = Math.Max(1, 2 * Math.Max(circle.Attribute.Radius, ConoscopeImageHost.MinimumFocusCircleRadius)),
        PixHeight = Math.Max(1, 2 * Math.Max(circle.Attribute.RadiusY, ConoscopeImageHost.MinimumFocusCircleRadius))
    };
}
