using ColorVision.Algorithms;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tif;
using ColorVision.ImageEditor.Tooling;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class WorkbenchImageProcessingTests
{
    [Fact]
    public void ProcessingDraftsFollowTheExistingMenuDefaults() => WpfTestHost.Invoke(() =>
    {
        using var view = CreateView();
        var actions = new ImageContextMenuComposer(view.EditorContext).GetAnalysisActions(WorkbenchMode.Processing).ToDictionary(a => a.Id);
        var session = new AnalysisWorkbenchSession(WorkbenchMode.Processing);
        object? Draft(string id) => session.GetDraft(actions[id]);

        var tone = Assert.IsType<BasicAdjustmentParameters>(Draft("BasicAdjustment"));
        tone.Exposure = 1.2;
        Assert.IsType<WhiteBalanceParameters>(Draft("WhiteBalance"));
        Assert.True(Assert.IsType<ThresholdParameters>(Draft("Threshold")).UseNominalRange);
        Assert.IsType<CannyParameters>(Draft("EdgeDetection"));
        Assert.IsType<GaussianBlurParameters>(Draft("GaussianBlur"));
        Assert.IsType<MedianBlurParameters>(Draft("MedianBlur"));
        Assert.Equal(StandardMorphologyOperation.Erode, Assert.IsType<MorphologyParameters>(Draft("Erode")).Operation);
        Assert.Equal(StandardMorphologyOperation.Dilate, Assert.IsType<MorphologyParameters>(Draft("Dilate")).Operation);
        Assert.Equal(StandardMorphologyOperation.Open, Assert.IsType<MorphologyParameters>(Draft("MorphologyEx")).Operation);
        Assert.Equal(StandardDenoiseOperation.MeanBlur, Assert.IsType<DenoiseParameters>(Draft("Blur")).Operation);
        var bilateral = Assert.IsType<DenoiseParameters>(Draft("BilateralFilter"));
        Assert.Equal(1.5, bilateral.SigmaSpace);
        Assert.Equal(StandardDenoiseOperation.Bilateral, bilateral.Operation);
        foreach (string id in new[] { "InvertImage", "AutoLevelsAdjust", "HistogramEqualization", "Sharpen", "RemoveMoire" })
            Assert.IsType<NoAlgorithmParameters>(Draft(id));
        Assert.Null(Draft("BatchImageProcessing"));
        Assert.Null(Draft("GeometricTransform"));
        Assert.Same(tone, Draft("BasicAdjustment"));
        Assert.Equal(0, Assert.IsType<BasicAdjustmentParameters>(session.GetDraft(actions["BasicAdjustment"], true)).Exposure);
    });

    [Fact]
    public Task PreviewCanBeCancelledAndApplyUsesTheLatestValidParameters() => WpfTestHost.Invoke(async () =>
    {
        using var view = CreateView();
        using var processing = new WorkbenchImageProcessing();
        var image = view.EditorContext.ProcessingContext;
        var actions = new ImageContextMenuComposer(view.EditorContext).GetAnalysisActions(WorkbenchMode.Processing);
        var tone = actions.Single(a => a.Id == "BasicAdjustment");
        var draft = new BasicAdjustmentParameters { Brightness = 10 };
        var source = view.ViewBitmapSource;
        long revision = view.ImageRevision;
        Assert.True(await processing.RunAsync(image, tone, draft, false));
        Assert.True(processing.IsPreviewing);
        Assert.Same(source, view.ViewBitmapSource);
        Assert.NotSame(source, view.ImageShow.Source);
        processing.Cancel();
        Assert.Same(source, view.ImageShow.Source);
        Assert.Equal(revision, view.ImageRevision);
        draft.Gamma = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => processing.RunAsync(image, tone, draft, true));
        Assert.Equal(revision, view.ImageRevision);
        draft.Gamma = 1;
        Assert.True(await processing.RunAsync(image, tone, draft, false));
        draft.Brightness = 100;
        Assert.True(await processing.RunAsync(image, tone, draft, true));
        Assert.False(processing.IsPreviewing);
        Assert.NotEqual(revision, view.ImageRevision);
        Assert.NotSame(source, view.ViewBitmapSource);
        Assert.Equal(255, FirstPixel(view.ViewBitmapSource));
    });

    [Fact]
    public Task BothModesShareOnePanelButOnlyApplyInvalidatesTheOtherModesReadings() => WpfTestHost.Invoke(async () =>
    {
        using var view = CreateView();
        using var host = new HwndSource(new HwndSourceParameters("Workbench", 1000, 700)
        {
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x08000080
        }) { RootVisual = view };
        view.Measure(new Size(1000, 700));
        view.Arrange(new Rect(0, 0, 1000, 700));
        view.UpdateLayout();
        var source = view.ViewBitmapSource;
        var session = new AnalysisWorkbenchSession { SelectedId = "FindLuminousAreaCorner" };
        var measurement = new ImageContextMenuComposer(view.EditorContext).GetAnalysisActions().Single(a => a.Id == session.SelectedId);
        session.Record(measurement, "42", false, null, metrics: [new("CenterX", 42, "px")]);
        using var panel = new AnalysisWorkbenchPanel(view.EditorContext, session);
        panel.SearchBox.Text = measurement.Id;
        var draw = view.EditorContext.DrawEditorContext;
        var image = view.EditorContext.ProcessingContext;
        AlgorithmResultOverlay.AddLine(draw, new(1, 1), new(4, 4), new Pen(Brushes.Gray, 1), "other");
        var keep = draw.DrawCanvas.Visuals.ToArray();
        AlgorithmResultOverlay.AddLine(draw, new(4, 4), new(8, 8), new Pen(Brushes.Red, 1), AlgorithmResultOverlay.GridDistortionTag);
        var visual = new DrawingVisual();
        var clip = new RectangleGeometry(new Rect(1, 1, 20, 20));
        visual.Clip = clip;
        using (var dc = visual.RenderOpen()) dc.DrawRectangle(Brushes.Red, null, new Rect(1, 1, 20, 20));
        using var overlay = AlgorithmOverlayRenderer.RegisterVisual(image, new AlgorithmOverlayArtifact("test", AlgorithmOverlayLifetime.Transient, []), visual);
        Assert.True(image.ImageShow.ContainsVisual(visual));
        Assert.False(panel.ReloadButton.IsEnabled);
        var canvas = draw.DrawCanvas;
        var point = new Point(8, 8);
        Assert.Same(visual, canvas.GetVisual<DrawingVisual>(point));
        await Click(panel.ToggleMarksButton);
        Assert.True(canvas.MarksHidden);
        Assert.NotSame(visual, canvas.GetVisual<DrawingVisual>(point));
        Assert.Same(source, view.ImageShow.Source);
        Assert.Single(image.AlgorithmOverlays.Snapshot());
        Assert.Equal("42", panel.ResultText.Text);
        await Click(panel.ToggleMarksButton);
        Assert.Same(clip, visual.Clip);
        Assert.Same(visual, canvas.GetVisual<DrawingVisual>(point));
        await Click(panel.ToggleMarksButton);
        await Click(panel.ClearMarksButton);
        Assert.Equal(Visibility.Visible, panel.ExportCsvButton.Visibility);
        Assert.Equal(42d, Assert.Single(session.ResultFor(measurement)!.Csv!.Metrics).Value);
        Assert.False(canvas.MarksHidden);
        Assert.Same(clip, visual.Clip);
        Assert.Equal(keep, draw.DrawCanvas.Visuals.ToArray());
        Assert.False(image.ImageShow.ContainsVisual(visual));
        Assert.Equal("42", panel.ResultText.Text);
        Assert.Same(source, view.ViewBitmapSource);
        panel.ProcessingModeButton.IsChecked = true;
        Assert.Equal(Visibility.Collapsed, panel.ExportCsvButton.Visibility);
        Assert.True(panel.ClearMarksButton.IsEnabled);
        Assert.False(panel.ReloadButton.IsEnabled);
        Assert.Empty(panel.SearchBox.Text);
        Assert.Empty(panel.ResultText.Text);
        panel.SearchBox.Text = "InvertImage";
        Assert.Null(panel.Parameters.Content);
        Assert.Equal(Visibility.Visible, panel.PreviewButton.Visibility);
        await Click(panel.PreviewButton);
        Assert.Same(source, view.ViewBitmapSource);
        Assert.Equal(255, FirstPixel(view.ImageShow.Source));
        panel.AnalysisModeButton.IsChecked = true;
        Assert.Same(source, view.ImageShow.Source);
        Assert.Equal(measurement.Id, panel.SearchBox.Text);
        Assert.Equal("42", panel.ResultText.Text);
        Assert.Equal(Visibility.Collapsed, panel.PreviewButton.Visibility);
        panel.ProcessingModeButton.IsChecked = true;
        Assert.Equal("InvertImage", panel.SearchBox.Text);
        await Click(panel.PreviewButton);
        var preview = view.ImageShow.Source;
        await Click(panel.RunButton);
        Assert.Same(preview, view.ViewBitmapSource);
        Assert.Equal(255, FirstPixel(view.ViewBitmapSource));
        Assert.NotEmpty(panel.ResultText.Text);
        panel.AnalysisModeButton.IsChecked = true;
        Assert.Null(session.ResultFor(measurement));
        Assert.Empty(panel.ResultText.Text);
        Assert.Empty(session.Recent);

        async Task Click(Button button)
        {
            Assert.True(button.IsEnabled);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!panel.Catalog.IsEnabled) await Task.Delay(5, timeout.Token);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
    });

    [Fact]
    public Task SlidersPreviewWithoutCommitAndReloadResetsPixelsMarksAndReadings() => WpfTestHost.Invoke(async () =>
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.png");
        try
        {
            using var view = CreateView();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create((BitmapSource)view.ViewBitmapSource));
            using (var stream = File.Create(path)) encoder.Save(stream);
            byte[] original = File.ReadAllBytes(path);
            view.IEditorToolFactory.IImageOpens[".png"] = new CommonImageOpen(view.EditorContext);
            view.OpenImage(path);
            await view.ImageOpenCompletion;
            var root = new Grid();
            root.Children.Add(view);
            using var host = new HwndSource(new HwndSourceParameters("Tone", 1000, 700)
            {
                WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x08000080
            }) { RootVisual = root };
            var session = new AnalysisWorkbenchSession { SelectedId = "FindLuminousAreaCorner" };
            using var panel = new AnalysisWorkbenchPanel(view.EditorContext, session) { Width = 573 };
            root.Children.Add(panel);
            root.Measure(new Size(1000, 700));
            root.Arrange(new Rect(0, 0, 1000, 700));
            root.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(panel.ReloadButton.IsEnabled);
            panel.ToggleMarksButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(view.ImageShow.MarksHidden);
            root.Children.Remove(panel);
            Assert.False(view.ImageShow.MarksHidden);
            panel.Refresh();
            root.Children.Add(panel);
            panel.ProcessingModeButton.IsChecked = true;
            panel.SearchBox.Text = "BasicAdjustment";
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var sliders = Descendants<Slider>(panel.Parameters).ToArray();
            Assert.Equal(4, sliders.Length);
            var brightness = sliders.Single(s => s.GetBindingExpression(RangeBase.ValueProperty)?.ParentBinding.Path.Path == "Brightness");
            var input = Descendants<TextBox>(panel.Parameters).Single(s => s.GetBindingExpression(TextBox.TextProperty)?.ParentBinding.Path.Path == "Brightness");
            var source = view.ViewBitmapSource;
            brightness.SetCurrentValue(RangeBase.ValueProperty, 25d);
            Assert.Equal(25, double.Parse(input.Text, System.Globalization.CultureInfo.InvariantCulture));
            input.SetCurrentValue(TextBox.TextProperty, "100");
            input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            Assert.Equal(100, brightness.Value);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (ReferenceEquals(source, view.ImageShow.Source)) await Task.Delay(10, timeout.Token);
            Assert.Same(source, view.ViewBitmapSource);
            Assert.Equal(255, FirstPixel(view.ImageShow.Source));
            var brightFrame = view.ImageShow.Source;
            brightness.SetCurrentValue(RangeBase.ValueProperty, 50d);
            Assert.Same(brightFrame, view.ImageShow.Source);
            while (ReferenceEquals(brightFrame, view.ImageShow.Source)) await Task.Delay(5, timeout.Token);
            Assert.InRange(FirstPixel(view.ImageShow.Source), (byte)127, (byte)128);
            brightness.SetCurrentValue(RangeBase.ValueProperty, 100d);
            Assert.NotSame(source, view.ImageShow.Source);
            panel.RunButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (!panel.Catalog.IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.Equal(255, FirstPixel(view.ViewBitmapSource));

            var action = new ImageContextMenuComposer(view.EditorContext).GetAnalysisActions().Single(a => a.Id == session.SelectedId);
            session.Record(action, "42", false, null);
            var draw = view.EditorContext.DrawEditorContext;
            AlgorithmResultOverlay.AddLine(draw, new(1, 1), new(5, 5), new Pen(Brushes.Red, 1), AlgorithmResultOverlay.GridDistortionTag);
            var image = view.EditorContext.ProcessingContext;
            var visual = new DrawingVisual();
            using var overlay = AlgorithmOverlayRenderer.RegisterVisual(image, new AlgorithmOverlayArtifact("test", AlgorithmOverlayLifetime.Transient, []), visual);
            brightness.SetCurrentValue(RangeBase.ValueProperty, 50d);
            panel.ToggleMarksButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(draw.DrawCanvas.MarksHidden);
            Assert.True(panel.ReloadButton.IsEnabled);
            panel.ReloadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await view.ImageOpenCompletion;
            while (!panel.Catalog.IsEnabled) await Task.Delay(10, timeout.Token);
            await Task.Delay(350, timeout.Token);
            Assert.Equal(0, FirstPixel(view.ViewBitmapSource));
            Assert.Same(view.ViewBitmapSource, view.ImageShow.Source);
            Assert.False(draw.DrawCanvas.MarksHidden);
            Assert.False(image.ImageShow.ContainsVisual(visual));
            Assert.DoesNotContain(draw.DrawCanvas.Visuals.OfType<ColorVision.ImageEditor.Draw.DrawingVisualBase>(),
                v => Equals(v.BaseAttribute?.Tag, AlgorithmResultOverlay.GridDistortionTag));
            Assert.Null(session.ResultFor(action));
            Assert.Empty(panel.ResultText.Text);
            Assert.Equal(original, File.ReadAllBytes(path));
        }
        finally { File.Delete(path); }
    });

    [Fact]
    public Task ExposureDragKeepsPreviousFrameAndAppliesOnlyFullResolutionLatestValues() => WpfTestHost.Invoke(async () =>
    {
        using var view = CreateView();
        const int width = 2048, height = 1024;
        var pixels = new byte[width * height];
        Array.Fill(pixels, (byte)32);
        var original = new WriteableBitmap(width, height, 96, 96, PixelFormats.Gray8, null);
        original.WritePixels(new Int32Rect(0, 0, width, height), pixels, width, 0);
        view.SetImageSource(original, false, false);
        var root = new Grid();
        root.Children.Add(view);
        using var host = new HwndSource(new HwndSourceParameters("Exposure", 1000, 700)
        {
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x08000080
        }) { RootVisual = root };
        using var panel = new AnalysisWorkbenchPanel(view.EditorContext, new AnalysisWorkbenchSession()) { Width = 573 };
        root.Children.Add(panel);
        root.Measure(new Size(1000, 700));
        root.Arrange(new Rect(0, 0, 1000, 700));
        root.UpdateLayout();
        panel.ProcessingModeButton.IsChecked = true;
        panel.SearchBox.Text = "BasicAdjustment";
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var slider = Descendants<Slider>(panel.Parameters).Single(s =>
            s.GetBindingExpression(RangeBase.ValueProperty)?.ParentBinding.Path.Path == "Exposure");
        var canvas = view.ImageShow;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task WaitFor(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(5, timeout.Token);
        }
        void SetExposure(double ev) => slider.SetCurrentValue(RangeBase.ValueProperty, ev);

        SetExposure(1);
        await WaitFor(() => canvas.ActiveRenderProxy == null && FirstPixel(canvas.Source) == 64);
        var previous = canvas.Source;
        SetExposure(1.5);
        Assert.Same(previous, canvas.Source);
        await WaitFor(() => canvas.ActiveRenderProxy != null);
        var frame = canvas.ActiveRenderProxy!;
        Assert.True(frame.PixelWidth < width && frame.PixelHeight < height);
        Assert.InRange(FirstPixel(frame), (byte)90, (byte)91);
        Assert.Same(previous, canvas.Source);
        SetExposure(-1);
        SetExposure(2);
        Assert.Same(frame, canvas.ActiveRenderProxy);
        await WaitFor(() => canvas.ActiveRenderProxy is { } proxy && FirstPixel(proxy) == 128);
        Assert.Same(previous, canvas.Source);
        Assert.Same(original, view.ViewBitmapSource);
        await WaitFor(() => canvas.ActiveRenderProxy == null && FirstPixel(canvas.Source) == 128);
        Assert.Equal(width, ((BitmapSource)canvas.Source).PixelWidth);

        SetExposure(1);
        await WaitFor(() => canvas.ActiveRenderProxy != null);
        panel.PreviewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Null(canvas.ActiveRenderProxy);
        Assert.Same(original, canvas.Source);

        SetExposure(2);
        await WaitFor(() => canvas.ActiveRenderProxy != null);
        SetExposure(-1);
        panel.RunButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitFor(() => panel.Catalog.IsEnabled);
        await Task.Delay(240, timeout.Token);
        Assert.Null(canvas.ActiveRenderProxy);
        Assert.Same(view.ViewBitmapSource, canvas.Source);
        Assert.Equal(width, ((BitmapSource)canvas.Source).PixelWidth);
        Assert.Equal(height, ((BitmapSource)canvas.Source).PixelHeight);
        Assert.Equal(16, FirstPixel(canvas.Source));
        Assert.Equal(32, FirstPixel(original));
    });

    private static IEnumerable<T> Descendants<T>(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); ++i)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static ImageView CreateView()
    {
        var view = CalibratedRawDisplayTests.CreateView();
        Application.Current.Resources["GlobalTextBrush"] = Brushes.Black;
        view.SetImageSource(new WriteableBitmap(32, 24, 96, 96, PixelFormats.Bgr24, null), false, false);
        return view;
    }

    private static byte FirstPixel(ImageSource source)
    {
        byte[] pixel = new byte[4];
        Assert.IsAssignableFrom<BitmapSource>(source).CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
        return pixel[0];
    }
}
