using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.ImageEditor.Algorithms.Mtf;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.Mtf;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class AnalysisWorkbenchResultTests
{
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
