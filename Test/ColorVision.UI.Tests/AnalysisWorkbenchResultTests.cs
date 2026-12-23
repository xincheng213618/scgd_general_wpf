using ColorVision.Algorithms;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Algorithms.Mtf;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.Mtf;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class AnalysisWorkbenchResultTests
{
    [Fact]
    public void TrailingWidthDisplaysAndExportsNamedPoiDirectionsAndActualRatios()
    {
        var block = new TrailingWidthBlock(1, 20, 20, 60, 60, 35, 30, 1, 18, 21, 79, 83, "")
        {
            PoiName = "Center", SampleLeft = 35, SampleWidth = 30, VerticalPeak = 1,
            Top30Y = 19, Top80Y = 20, Bottom80Y = 80, Bottom30Y = 82
        };
        var measurement = new TrailingWidthMeasurement(100, 100, 1, 1, [block]) { UsePoi = true, LowRatio = 0.2, HighRatio = 0.9 };
        using var result = new AlgorithmResult
        {
            AlgorithmId = DisplayMetrologyIds.TrailingWidth,
            Status = AlgorithmResultStatus.Succeeded,
            Artifacts = [new AlgorithmStructuredDataArtifact("trailing-measurement", TrailingWidthMeasurement.Schema, AlgorithmJson.ToElement(measurement))]
        };
        string text = AnalysisWorkbenchMeasurement.Summary(result);
        Assert.Contains("20%–90%", text);
        Assert.Contains("P1 (Center)", text);
        Assert.Contains(DisplayText.Format($"上 {1}   下 {2}   左 {3}   右 {4}"), text);
        var metrics = WorkbenchCsv.Collect(result).ToDictionary(m => m.Name, m => m.Value);
        Assert.Equal(0.2, metrics["low_ratio"]);
        Assert.Equal(0.9, metrics["high_ratio"]);
        Assert.Equal(1d, metrics["P1 (Center).top_px"]);
        Assert.Equal(2d, metrics["P1 (Center).bottom_px"]);
        Assert.Equal(3d, metrics["P1 (Center).left_px"]);
        Assert.Equal(4d, metrics["P1 (Center).right_px"]);
    }

    [Fact]
    public void StripeMethodIsVisibleAndProfileComesFirstWithoutRenumberingSavedChoices() => WpfTestHost.Invoke(() =>
    {
        var options = new StripeMtfParameters();
        var panel = PropertyEditorHelper.GenProperties(typeof(StripeMtfParameters).GetProperty(nameof(options.Method))!, options);
        Assert.Equal(Visibility.Visible, panel.Visibility);
        var selector = Assert.Single(panel.Children.OfType<ComboBox>());
        Assert.Equal(0, selector.SelectedIndex);
        Assert.Equal(StripeMtfMethod.PeriodProfile, selector.SelectedValue);
        Assert.Equal(StripeMtfMethod.PeriodProfile, StripeMtfParameters.FromJson(new LocalMtfNode().ParameterJson).Method);
        Assert.Equal(StripeMtfMethod.TailMean, StripeMtfParameters.FromJson("{}").Method);
        foreach (var method in new[] { StripeMtfMethod.TrimmedExtrema, StripeMtfMethod.TailMean, StripeMtfMethod.PeriodProfile })
        {
            selector.SetCurrentValue(ComboBox.SelectedValueProperty, method);
            Assert.Equal(method, StripeMtfParameters.FromJson(options.ToJson().ToString()).Method);
        }
    });

    [Fact]
    public Task StripeProfileUsesRgb48DisplayChannelOrder() => WpfTestHost.Invoke<Task>(async () =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var bitmap = new WriteableBitmap(32, 8, 96, 96, PixelFormats.Rgb48, null);
        // Red bars (gray 9798) alternate with neutral gray (4000).
        ushort[] pixels = Enumerable.Range(0, 32 * 8).SelectMany(i =>
            i % 4 < 2 ? new ushort[] { 32768, 0, 0 } : new ushort[] { 4000, 4000, 4000 }).ToArray();
        bitmap.WritePixels(new Int32Rect(0, 0, 32, 8), pixels, 32 * 6, 0);
        view.SetImageSource(bitmap, false, false);
        double? measured = null;
        await StripeMtfImageViewRunner.RunCurrentAsync(view.EditorContext, new() { Pattern = StripeMtfPattern.Horizontal },
            (text, error, details, metrics) =>
            {
                Assert.False(error, text);
                measured = Assert.Single(metrics!).Value;
            });
        Assert.Equal((9798.0 - 4000) / (9798 + 4000), measured!.Value, 6);
    });

    [Fact]
    public Task StripeResultsRemainOnTheImageWithoutOpeningTheDetailsWindow() => WpfTestHost.Invoke<Task>(async () =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var bitmap = new WriteableBitmap(32, 24, 96, 96, PixelFormats.Gray8, null);
        byte[] stripes = Enumerable.Range(0, 32 * 24).Select(i => (byte)(i % 2 == 0 ? 40 : 200)).ToArray();
        bitmap.WritePixels(new Int32Rect(0, 0, 32, 24), stripes, 32, 0);
        view.SetImageSource(bitmap, false, false);
        var context = view.EditorContext.ProcessingContext;
        var original = view.ImageShow.Visuals.ToArray();
        var options = new StripeMtfParameters { Pattern = StripeMtfPattern.Vertical, PercentageDisplay = true };
        List<(string Text, bool Error, Action? Details)> reports = [];
        await StripeMtfImageViewRunner.RunCurrentAsync(view.EditorContext, options,
            (text, error, details, metrics) =>
            {
                Assert.NotEmpty(metrics!);
                reports.Add((text, error, details));
            });

        var report = Assert.Single(reports);
        Assert.False(report.Error, report.Text);
        Assert.NotNull(report.Details);
        Assert.Contains($"{200.0 / 3:F4}%", report.Text);
        Assert.Empty(Application.Current.Windows.OfType<StripeMtfResultWindow>());
        Assert.Equal(StripeMtfImageViewRunner.OverlayName, Assert.Single(context.AlgorithmOverlays.Snapshot()).Name);
        Assert.Single(view.ImageShow.Visuals.Except(original));
        context.NotifySourcePixelsChanged();
        Assert.Empty(view.ImageShow.Visuals.Except(original));
    });

}
