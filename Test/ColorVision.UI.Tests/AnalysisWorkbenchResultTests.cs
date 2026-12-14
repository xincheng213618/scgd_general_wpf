using ColorVision.Core;
using ColorVision.ImageEditor.Algorithms.Mtf;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.DistortionP9;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.GridDistortion;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.Mtf;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class AnalysisWorkbenchResultTests
{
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

    [Fact]
    public void ReplacingNinePointOverlayLeavesAnnotationsAlone() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        view.SetImageSource(new WriteableBitmap(200, 200, 96, 96, PixelFormats.Gray8, null), false, false);
        var editor = view.EditorContext;
        var original = view.ImageShow.Visuals.ToArray();
        var result = new DistortionP9NativeResult
        {
            Success = true,
            Points = Enumerable.Range(0, 9).Select(i => new DistortionP9Point
            {
                Id = i, Row = i / 3, Col = i % 3, X = 40 + 60 * (i % 3), Y = 40 + 60 * (i / 3)
            }).ToList()
        };

        DistortionP9AnalysisRunner.RenderWorkbenchOverlay(editor.ProcessingContext, editor.DrawEditorContext, result);
        var first = Assert.Single(view.ImageShow.Visuals.Except(original));
        DistortionP9AnalysisRunner.RenderWorkbenchOverlay(editor.ProcessingContext, editor.DrawEditorContext, result);
        var second = Assert.IsType<DrawingVisual>(Assert.Single(view.ImageShow.Visuals.Except(original)));
        Assert.NotSame(first, second);
        Assert.Equal(15, second.Children.Count);
        Assert.Empty(editor.DrawingVisualLists);
        editor.ProcessingContext.NotifySourcePixelsChanged();
        Assert.Empty(view.ImageShow.Visuals.Except(original));
    });

    [Fact]
    public Task InvalidGridSettingsReportInlineWithoutAcquiringPixels() => WpfTestHost.Invoke<Task>(async () =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var editor = view.EditorContext;
        GridDistortionOptions options = new() { ExpectedRows = 4 };
        Assert.False(options.TryValidate(out string expected));
        List<(string Text, bool Error, Action? Details)> reports = [];
        await GridDistortionImageViewRunner.RunAsync(editor.ProcessingContext, editor.DrawEditorContext, default, options,
            (text, error, details, metrics) =>
            {
                Assert.Null(metrics);
                reports.Add((text, error, details));
            });
        var report = Assert.Single(reports);
        Assert.True(report.Error);
        Assert.Equal(expected, report.Text);
        Assert.Null(report.Details);
    });
}
