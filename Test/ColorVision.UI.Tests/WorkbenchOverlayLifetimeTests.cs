using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.FindLightBeads;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class WorkbenchOverlayLifetimeTests
{
    [Fact]
    public void RefreshRetainsTaggedResultsAndInPlaceUpdatesRetireOnlyTheOldMeasurements() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        view.SetImageSource(Bitmap(), false, false);
        var draw = view.EditorContext.DrawEditorContext;
        var canvas = draw.DrawCanvas;
        string[] tags = [AlgorithmResultOverlay.FovTag, AlgorithmResultOverlay.FindCrossTag,
            AlgorithmResultOverlay.FindLuminousAreaTag, AlgorithmResultOverlay.GridDistortionTag];
        AddLine(draw, "unrelated");
        canvas.AddOverlayVisual(new DrawingVisualBase());
        var original = canvas.Visuals.ToArray();
        var requests = tags.ToDictionary(tag => tag, tag => AlgorithmResultOverlay.BeginRequest(draw, tag));
        foreach (string tag in tags) AddLine(draw, tag);

        view.NotifyImageSourceLoaded();
        Assert.Equal(tags.Length, canvas.Visuals.Except(original).Count());
        Assert.All(requests, entry => Assert.True(AlgorithmResultOverlay.IsCurrentRequest(draw, entry.Key, entry.Value)));
        view.NotifySourcePixelsChanged();
        Assert.Empty(canvas.Visuals.Except(original));
        Assert.Empty(original.Except(canvas.Visuals));
        Assert.All(requests, entry => Assert.False(AlgorithmResultOverlay.IsCurrentRequest(draw, entry.Key, entry.Value)));

        // The follow-up load notification refers to the same pixels, even for an external result renderer.
        AddLine(draw, AlgorithmResultOverlay.FovTag);
        view.NotifyImageSourceLoaded();
        Assert.Single(canvas.Visuals.Except(original));
        view.SetImageSource(Bitmap(), false, false);
        Assert.DoesNotContain(canvas.Visuals.OfType<DrawingVisualBase>(),
            visual => Equals(visual.BaseAttribute?.Tag, AlgorithmResultOverlay.FovTag));
    });

    [Fact]
    public Task BeadRerunReplacesOnlyTheWorkbenchLayerAndPreservesRightClickUndo() => WpfTestHost.Invoke<Task>(async () =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        view.SetImageSource(Bitmap(), false, false);
        var editor = view.EditorContext;
        var canvas = editor.DrawCanvas;
        var image = editor.ProcessingContext;
        var beads = new FindLightBeads(image, editor.DrawEditorContext);
        var options = new FindLightBeadsConfig { InspectDefects = false, Radius = 3, Threshold = 20 };
        var initialUndo = canvas.UndoStack.Count;
        List<(string Text, bool Error)> reports = [];
        void Report(string text, bool error, Action? _, IReadOnlyList<AnalysisWorkbenchMetric>? metrics)
        {
            Assert.NotEmpty(metrics!);
            reports.Add((text, error));
        }

        await beads.ExecuteAsync(options, default, Report);
        var firstReport = Assert.Single(reports);
        Assert.False(firstReport.Error, firstReport.Text);
        var first = Assert.Single(canvas.Visuals.OfType<DensePointVisual>());
        Assert.Equal(2, first.PointCount);
        Assert.Equal(initialUndo, canvas.UndoStack.Count);
        await beads.ExecuteAsync(options, default);
        var annotation = Assert.Single(canvas.Visuals.OfType<DensePointVisual>(), layer => layer != first);
        Assert.Equal(initialUndo + 1, canvas.UndoStack.Count);

        options.Threshold = 150;
        await beads.ExecuteAsync(options, default, Report);
        Assert.Equal(2, reports.Count);
        Assert.False(reports[1].Error, reports[1].Text);
        Assert.False(canvas.ContainsVisual(first));
        Assert.True(canvas.ContainsVisual(annotation));
        var replacement = Assert.Single(canvas.Visuals.OfType<DensePointVisual>(), layer => layer != annotation);
        Assert.Equal(1, replacement.PointCount);
        Assert.Equal(FindLightBeads.OverlayName, Assert.Single(image.AlgorithmOverlays.Snapshot()).Name);
        Assert.Equal(initialUndo + 1, canvas.UndoStack.Count);
        image.NotifySourcePixelsChanged();
        Assert.Empty(image.AlgorithmOverlays.Snapshot());
        Assert.Same(annotation, Assert.Single(canvas.Visuals.OfType<DensePointVisual>()));
        canvas.Undo();
        Assert.Empty(canvas.Visuals.OfType<DensePointVisual>());
    });

    private static void AddLine(DrawEditorContext draw, string tag) =>
        AlgorithmResultOverlay.AddLine(draw, new(4, 4), new(24, 24), new Pen(Brushes.Red, 1), tag);

    private static WriteableBitmap Bitmap()
    {
        const int width = 64, height = 32;
        byte[] pixels = new byte[width * height];
        for (int y = 10; y < 20; y++)
        {
            Array.Fill(pixels, (byte)80, y * width + 10, 10);
            Array.Fill(pixels, (byte)220, y * width + 40, 10);
        }
        var image = new WriteableBitmap(width, height, 96, 96, PixelFormats.Gray8, null);
        image.WritePixels(new Int32Rect(0, 0, width, height), pixels, width, 0);
        return image;
    }
}
