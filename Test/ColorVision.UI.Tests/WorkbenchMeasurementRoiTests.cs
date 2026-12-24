using ColorVision.Core;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms.Mtf;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.Mtf;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.SFR;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FocusMenu = ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.DVRectangleDVContextMenu;

namespace ColorVision.UI.Tests;

public sealed class WorkbenchMeasurementRoiTests
{
    [Fact]
    public Task ExplicitPixelRegionOverridesTheCanvasForStripeMtfAndLimitsFocus() => WithView(async view =>
    {
        // The left stripes have a 40–200 range. The right ones range from 90 to 110.
        var bitmap = new WriteableBitmap(64, 24, 192, 96, PixelFormats.Gray8, null);
        byte[] pixels = Enumerable.Range(0, 64 * 24)
            .Select(i => (byte)(i % 64 < 32 ? (i % 2 == 0 ? 40 : 200) : (i % 2 == 0 ? 90 : 110))).ToArray();
        bitmap.WritePixels(new Int32Rect(0, 0, 64, 24), pixels, 64, 0);
        view.SetImageSource(bitmap, false, false);
        var left = new DVRectangle(new RectangleProperties { Rect = new Rect(0, 0, 16, 24) });
        view.ImageShow.AddVisual(left);
        var focusMenu = new FocusMenu(view.EditorContext.ProcessingContext);
        Assert.Single(focusMenu.GetContextMenuItems(left));
        Assert.Empty(focusMenu.GetContextMenuItems(new DVRectangle(new RectangleProperties { Rect = new Rect(33, 0, 8, 24) })));
        var right = new RoiRect(32, 0, 32, 24);
        List<double?> values = [];
        void Read(string text, bool error, Action? details, IReadOnlyList<AnalysisWorkbenchMetric>? metrics)
        {
            Assert.False(error, text);
            values.Add(Assert.Single(metrics!).Value);
        }

        var options = new StripeMtfParameters { Pattern = StripeMtfPattern.Vertical };
        await StripeMtfImageViewRunner.RunCurrentAsync(view.EditorContext, options, Read, right);
        await StripeMtfImageViewRunner.RunCurrentAsync(view.EditorContext, options, Read);
        await new ArtculationEditorTool(view.EditorContext.ProcessingContext)
            .ExecuteAsync(new() { FocusAlgorithm = FocusAlgorithm.Variance }, Read, right);
        Assert.Equal(3, values.Count);
        Assert.Equal(0.1, values[0]!.Value, 6);
        Assert.Equal(2d / 3, values[1]!.Value, 6);
        Assert.Equal(100, values[2]!.Value, 6);
        Assert.Same(left, Assert.Single(view.EditorContext.DrawEditorContext.DrawingVisualLists));
    });

    [Fact]
    public Task FourEdgeSearchIsTransientAndOffersReadingsWithoutOpeningADialog() => WithView(async view =>
    {
        const int size = 320;
        double angle = 5 * Math.PI / 180;
        byte[] pixels = new byte[size * size];
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            double u = (x - 160) * Math.Cos(angle) + (y - 160) * Math.Sin(angle);
            double v = (y - 160) * Math.Cos(angle) - (x - 160) * Math.Sin(angle);
            pixels[y * size + x] = (byte)Math.Round(120 + 80 * Math.Tanh(u / 1.5) * Math.Tanh(v / 1.5));
        }
        var bitmap = new WriteableBitmap(size, size, 96, 96, PixelFormats.Gray8, null);
        bitmap.WritePixels(new Int32Rect(0, 0, size, size), pixels, size, 0);
        view.SetImageSource(bitmap, false, false);
        var settings = new BmwSfrRoiSettings { ChartType = SfrChartType.Checkerboard };
        Action? showDetails = null;
        IReadOnlyList<AnalysisWorkbenchMetric>? readings = null;
        string? message = null;
        await BmwDrawingAnalysisRunner.RunCurrentAsync(view.EditorContext, settings, (text, _, details, metrics) =>
        {
            (message, showDetails, readings) = (text, details, metrics);
        }, new RoiRect(40, 40, 240, 240));

        Assert.True(readings?.Count == 8, message);
        Assert.All(readings, m => Assert.Equal("cycles/pixel", m.Unit));
        Assert.NotNull(showDetails);
        Assert.Empty(Application.Current.Windows.OfType<BmwSfrResultWindow>());
        Assert.Empty(view.EditorContext.DrawEditorContext.DrawingVisualLists);
        var image = view.EditorContext.ProcessingContext;
        Assert.Single(image.AlgorithmOverlays.Snapshot());
        image.NotifySourcePixelsChanged();
        Assert.Empty(image.AlgorithmOverlays.Snapshot());
        showDetails();
        Assert.Empty(Application.Current.Windows.OfType<BmwSfrResultWindow>());
    });

    private static Task WithView(Func<ImageView, Task> run) => WpfTestHost.Invoke<Task>(async () =>
    {
        var previous = ConfigService.Instance;
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            using var view = CalibratedRawDisplayTests.CreateView();
            await run(view);
        }
        finally { TestEnvironment.SetConfig(previous); }
    });
}
