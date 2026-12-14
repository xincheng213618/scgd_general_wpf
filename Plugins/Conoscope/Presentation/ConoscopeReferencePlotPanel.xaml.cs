using Conoscope.Core;
using Conoscope.Presentation.Formatters;
using System;
using System.Windows;
using System.Windows.Controls;

namespace Conoscope.Presentation;

public partial class ConoscopeReferencePlotPanel : UserControl
{
    // A theme or display-mode switch can redraw these samples without reading the document again.
    internal ConoscopeReferenceSeries? Current { get; private set; }

    public event RoutedEventHandler? CaptureRequested;
    public event RoutedEventHandler? SnapshotsRequested;
    public event RoutedEventHandler? ExportRequested;

    public ConoscopeReferencePlotPanel() => InitializeComponent();

    private void Capture_Click(object sender, RoutedEventArgs e) => CaptureRequested?.Invoke(this, e);
    private void Snapshots_Click(object sender, RoutedEventArgs e) => SnapshotsRequested?.Invoke(this, e);
    private void Export_Click(object sender, RoutedEventArgs e) => ExportRequested?.Invoke(this, e);

    internal void Initialize(double maxAngle)
    {
        var plot = wpfPlotReference.Plot;
        plot.Title(Properties.Resources.ReferenceCurve);
        plot.XLabel("Degrees");
        plot.YLabel(ConoscopeChannelDisplayFormatter.GetAxisLabel(ExportChannel.Y));
        plot.Legend.FontName = ScottPlot.Fonts.Detect("中文");
        string font = ScottPlot.Fonts.Detect("中文 Luminance Voltage");
        plot.Axes.Title.Label.FontName = font;
        plot.Axes.Left.Label.FontName = font;
        plot.Axes.Bottom.Label.FontName = font;
        plot.Axes.SetLimits(-maxAngle, maxAngle, 0, 600);
        ConoscopePlotTheme.ApplyCartesian(wpfPlotReference, this);
    }

    internal void SetHeader(ConoscopeCoordinateReferenceMode mode, string value)
    {
        tbReferenceMode.Text = ConoscopeReferenceSeries.GetModeLabel(mode);
        tbReferenceValue.Text = value;
        bool fixedAxis = mode is ConoscopeCoordinateReferenceMode.FixedHorizontal or ConoscopeCoordinateReferenceMode.FixedVertical;
        tglReferencePolarMode.IsEnabled = !fixedAxis;
        if (fixedAxis) tglReferencePolarMode.IsChecked = false;
    }

    internal void SetLimits(ConoscopeCoordinateReferenceMode mode, double maxAngle)
    {
        if (mode == ConoscopeCoordinateReferenceMode.PolarCircle)
            wpfPlotReference.Plot.Axes.SetLimitsX(0, 360);
        else
            wpfPlotReference.Plot.Axes.SetLimitsX(-maxAngle, maxAngle);
    }

    private void PolarModeChanged(object sender, RoutedEventArgs e)
    {
        bool polar = tglReferencePolarMode.IsChecked == true;
        wpfPlotReference.Visibility = polar ? Visibility.Collapsed : Visibility.Visible;
        polarPlotReference.Visibility = polar ? Visibility.Visible : Visibility.Collapsed;
        // Switching to a fixed H/V section unchecks this toggle before replacing the old series.
        if (tglReferencePolarMode.IsEnabled) DrawSeries();
    }

    internal void RefreshTheme()
    {
        var limits = wpfPlotReference.Plot.Axes.GetLimits();
        ConoscopePlotTheme.ApplyCartesian(wpfPlotReference, this);
        polarPlotReference.RefreshTheme();
        DrawSeries();
        wpfPlotReference.Plot.Axes.SetLimits(limits);
        wpfPlotReference.Refresh();
    }

    internal void Clear()
    {
        Current = null;
        wpfPlotReference.Plot.Clear();
        wpfPlotReference.Refresh();
        polarPlotReference.Clear();
    }

    internal void SetSeries(ConoscopeReferenceSeries data)
    {
        SetHeader(data.Section.Mode, ConoscopeReferenceSeries.ValueText(data.Section));
        Current = data;
        DrawSeries();
    }

    private void DrawSeries()
    {
        if (Current is not { } data) return;
        var brush = ConoscopePlotTheme.GetChannelBrush(data.Channel, this);
        string yLabel = ConoscopeChannelDisplayFormatter.GetAxisLabel(data.Channel);
        if (tglReferencePolarMode.IsChecked == true && !data.Section.IsFixed)
        {
            var points = new PolarPlotPoint[data.Positions.Length];
            double maximum = double.IsFinite(data.ScaleMaximum) ? Math.Max(0, data.ScaleMaximum) : 0;
            for (int index = 0; index < points.Length; index++)
            {
                double angle = (data.Section.IsCircle ? 90 - data.Positions[index] : data.Positions[index]) % 360;
                double radius = data.Values[index];
                points[index] = new PolarPlotPoint(angle < 0 ? angle + 360 : angle, radius);
                if (double.IsFinite(radius)) maximum = Math.Max(maximum, radius);
            }
            polarPlotReference.UpdatePlot(points, brush, CompositeFormatCache.Format(Properties.Resources.RadiusFormat, yLabel),
                ConoscopePolarPlot.GetNiceRadialMaximum(maximum), data.Section.IsCircle);
            return;
        }

        var plot = wpfPlotReference.Plot;
        plot.Clear();
        if (data.Positions.Length > 0)
        {
            var scatter = plot.Add.Scatter(data.Positions, data.Values);
            var color = brush.Color;
            scatter.Color = new ScottPlot.Color(color.R, color.G, color.B, color.A);
            scatter.LineWidth = data.Section.IsFixed ? 1.6f : 2;
            scatter.MarkerSize = 0;
            scatter.LegendText = ConoscopeChannelDisplayFormatter.GetLabel(data.Channel);
            plot.Axes.AutoScale();
        }
        plot.Title(data.Title);
        plot.XLabel(data.AxisLabel);
        plot.YLabel(yLabel);
        plot.Legend.IsVisible = data.Positions.Length > 0;
        if (data.Section.IsFixed) polarPlotReference.Clear();
        SetLimits(data.Section.Mode, data.Geometry.MaxAngle);
        wpfPlotReference.Refresh();
    }
}
