using Conoscope.Core;
using Conoscope.Presentation;
using ScottPlot.Plottables;
using System.Windows;
using System.Windows.Media;

namespace Conoscope.Tests;

[Collection("Conoscope view export")]
public sealed class ConoscopeReferencePlotPanelTests
{
    [Fact]
    public Task SnapshotDuringAChannelChangeCannotRelabelTheLastVisibleSeries() =>
        ConoscopeTestWorkspace.WithImage(view =>
        {
            view.RefreshRenderingFromConfig();
            view.SetReferenceMode(ConoscopeCoordinateReferenceMode.AzimuthLine);
            view.SetReferenceValue(0);
            var visible = Assert.IsType<ConoscopeCurveSnapshot>(view.CreateCurrentCurveSnapshot());
            Assert.All(visible.Values, value => Assert.Equal(1d, value));
            // State notifies before the image and plot finish rendering the new channel.
            view.State.DisplayChannel = ExportChannel.X;
            var beforeRedraw = Assert.IsType<ConoscopeCurveSnapshot>(view.CreateCurrentCurveSnapshot());
            Assert.Equal(visible.ChannelLabel, beforeRedraw.ChannelLabel);
            Assert.Equal(visible.Values, beforeRedraw.Values);
            view.RefreshRenderingFromConfig();
            var updated = Assert.IsType<ConoscopeCurveSnapshot>(view.CreateCurrentCurveSnapshot());
            Assert.NotEqual(visible.ChannelLabel, updated.ChannelLabel);
            Assert.Contains(2d, updated.Values);
        });

    [Theory]
    [InlineData(ConoscopeCoordinateReferenceMode.FixedHorizontal, "V (°)")]
    [InlineData(ConoscopeCoordinateReferenceMode.FixedVertical, "H (°)")]
    public Task FixedSectionReplacesPolarCurveAndLocksCartesianMode(ConoscopeCoordinateReferenceMode mode, string axis) =>
        WithPanel(panel =>
        {
            var toggle = panel.tglReferencePolarMode;
            var chart = panel.wpfPlotReference;
            panel.SetSeries(Series(ConoscopeCoordinateReferenceMode.PolarCircle, [0, 90, 180, 270], [8, 4, 2, 1]));
            toggle.IsChecked = true;
            Assert.Equal(Visibility.Collapsed, chart.Visibility);
            Assert.Equal(Visibility.Visible, panel.polarPlotReference.Visibility);

            panel.SetSeries(Series(mode, [-30, 0, 30], [5, 9, 7]));
            Assert.Equal(axis, panel.Current!.AxisLabel);
            Assert.False(toggle.IsEnabled);
            Assert.False(toggle.IsChecked);
            Assert.Equal(Visibility.Visible, chart.Visibility);
            Assert.Equal(Visibility.Collapsed, panel.polarPlotReference.Visibility);
            var limits = chart.Plot.Axes.GetLimits();
            Assert.Equal((-60d, 60d), (limits.Left, limits.Right));
            var points = Assert.Single(chart.Plot.GetPlottables<Scatter>()).Data.GetScatterPoints();
            Assert.Equal(new[] { 5d, 9d, 7d }, points.Select(point => point.Y));

            panel.SetHeader(ConoscopeCoordinateReferenceMode.AzimuthLine, "0°");
            Assert.True(toggle.IsEnabled);
            Assert.False(toggle.IsChecked);
        });

    [Fact]
    public Task ThemeChangeKeepsZoomAndClearedSamplesStayClearedAcrossRedraws() =>
        WithPanel(panel =>
        {
            var plot = panel.wpfPlotReference.Plot;
            panel.SetSeries(Series(ConoscopeCoordinateReferenceMode.AzimuthLine, [-60, 0, 60], [1, 10, 3]));
            var originalColor = Assert.Single(plot.GetPlottables<Scatter>()).Color;
            plot.Axes.SetLimits(-12, 18, 2, 9);
            var zoom = plot.Axes.GetLimits();

            panel.Resources["CV.Surface.Window"] = Brushes.Black;
            panel.RefreshTheme();
            Assert.Equal(zoom, plot.Axes.GetLimits());
            var curve = Assert.Single(plot.GetPlottables<Scatter>());
            Assert.NotEqual(originalColor, curve.Color);
            Assert.Equal(new[] { 1d, 10d, 3d }, curve.Data.GetScatterPoints().Select(point => point.Y));

            panel.tglReferencePolarMode.IsChecked = true;
            panel.Clear();
            panel.RefreshTheme();
            panel.tglReferencePolarMode.IsChecked = false;
            Assert.Empty(plot.GetPlottables());
        });

    private static ConoscopeReferenceSeries Series(ConoscopeCoordinateReferenceMode mode, double[] positions, double[] values) =>
        new(new(ConoscopeCoordinateSystem.HorizontalVertical, mode, 0), new("VA60", new Point(120, 120), 60, 2),
            ExportChannel.Y, positions, values, 0, "test", string.Empty);

    private static Task WithPanel(Action<ConoscopeReferencePlotPanel> check) =>
        ConoscopeSta.Run(() =>
        {
            ConoscopeReferencePlotPanel panel = new();
            panel.Resources["CV.Surface.Window"] = Brushes.White;
            panel.Initialize(60);
            check(panel);
        });
}
