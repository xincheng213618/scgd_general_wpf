using ColorVision.ImageEditor.Algorithms.Mtf;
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

}
