using Conoscope.Core;
using Conoscope.Presentation;
using ScottPlot.Plottables;
using System.Windows;
using System.Windows.Media;

namespace Conoscope.Tests;

[Collection("Conoscope view export")]
public sealed class ConoscopeReferencePlotPanelTests
{
    [Theory]
    [InlineData(ConoscopeCoordinateReferenceMode.FixedHorizontal, "V (°)")]
    [InlineData(ConoscopeCoordinateReferenceMode.FixedVertical, "H (°)")]
    public Task FixedSectionReplacesPolarCurveAndLocksCartesianMode(ConoscopeCoordinateReferenceMode mode, string axis) =>
        WithPanel(panel =>
        {
            var toggle = panel.tglReferencePolarMode;
            var chart = panel.wpfPlotReference;
            panel.SetHeader(ConoscopeCoordinateReferenceMode.PolarCircle, "θ=15°");
            panel.SetSeries(new(ExportChannel.Y, [0, 90, 180, 270], [8, 4, 2, 1], "Ring", "°", IsClosed: true));
            toggle.IsChecked = true;
            Assert.Equal(Visibility.Collapsed, chart.Visibility);
            Assert.Equal(Visibility.Visible, panel.polarPlotReference.Visibility);

            panel.SetHeader(mode, "0°");
            panel.SetSeries(new(ExportChannel.Y, [-30, 0, 30], [5, 9, 7], "Section", axis, CrossSectionLimit: 60));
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
            panel.SetHeader(ConoscopeCoordinateReferenceMode.AzimuthLine, "0°");
            panel.SetSeries(new(ExportChannel.Y, [-60, 0, 60], [1, 10, 3], "Diameter", "°"));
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

    private static Task WithPanel(Action<ConoscopeReferencePlotPanel> check) =>
        ConoscopeSta.Run(() =>
        {
            ConoscopeReferencePlotPanel panel = new();
            panel.Resources["CV.Surface.Window"] = Brushes.White;
            panel.Initialize(60);
            check(panel);
        });
}
