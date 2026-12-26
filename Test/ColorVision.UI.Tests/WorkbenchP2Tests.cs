using ColorVision.Core;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.EditorTools.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.P2;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.Themes;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class WorkbenchP2Tests
{
    [Fact]
    public Task MatchingUsesTheSameRecipeAsTheFlowNodeAndSearchesOnlyTheSelectedPixels() => WithView(async view =>
    {
        var source = new byte[100 * 80];
        new Random(721).NextBytes(source);
        for (int y = 0; y < 11; y++) Array.Copy(source, (y + 8) * 100 + 6, source, (y + 30) * 100 + 58, 13);
        var bitmap = new WriteableBitmap(100, 80, 192, 192, PixelFormats.Gray8, null);
        bitmap.WritePixels(new Int32Rect(0, 0, 100, 80), source, 100, 0);
        view.SetImageSource(bitmap, false, false);
        var context = view.EditorContext;
        var image = context.ProcessingContext;
        using var panel = new AnalysisWorkbenchPanel(context, new());
        panel.AnalysisModeButton.IsChecked = true;
        panel.SearchBox.Text = "P2RotatedTemplateLocalAnalysis";
        var tool = Assert.IsAssignableFrom<WorkbenchToolEditor>(panel.Parameters.Content);
        Assert.Equal(Visibility.Visible, panel.SelectRegionButton.Visibility);
        var editor = Assert.Single(tool.Children.OfType<TemplateMatchingEditor>());
        Assert.Equal(Visibility.Visible, editor.CaptureButton.Visibility);
        Assert.Throws<InvalidOperationException>(tool.ValidateInput);

        var reference = new RoiRect(6, 8, 13, 11);
        using (var lease = image.AcquireImageFrame()!)
            RotatedTemplateSessionStore.Get(context.DrawEditorContext).SetTemplate(TemplateMatchingImage.Capture(lease.Image, reference), reference);
        var document = editor.Snapshot();
        document.Options = new()
        {
            AngleMin = 0, AngleMax = 0, ScaleMin = 1, ScaleMax = 1, FeatureMode = TemplateMatchingFeature.Intensity,
            OcclusionTolerance = 0, PyramidLevels = 1, Subpixel = false, ScoreThreshold = 0.99
        };
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".cvtm");
        try
        {
            TemplateMatchingFile.Save(file, document);
            editor.LoadTemplate(file);
        }
        finally { File.Delete(file); }
        var node = TemplateMatchingWindow.ForNode(editor.Snapshot().ToJson());
        try
        {
            var form = Assert.IsType<TemplateMatchingEditor>(node.EditorScroll.Content);
            Assert.Equal(Visibility.Collapsed, form.CaptureButton.Visibility);
            Assert.Equal(document.Fingerprint(), form.Snapshot().Fingerprint());
            Assert.Empty(node.ResultJson);
        }
        finally { node.Close(); }

        var selected = new SelectResult
        {
            ShapeType = SelectShapeType.Rectangle, Rect = new Rect(25, 10, 20, 20),
            SourceScope = TransientRoiSelectionSession.CaptureSourceScope(image)
        };
        var result = await Run(tool, selected);
        Assert.Equal(1, result["MatchCount"]);
        Assert.InRange(result["Match1_CenterX"], 63, 65);
        Assert.InRange(result["Match1_CenterY"], 34, 36);
        Assert.Empty(Application.Current.Windows.OfType<TemplateMatchingWindow>());
        Assert.Empty(context.DrawEditorContext.DrawingVisualLists);
        Assert.Single(image.AlgorithmOverlays.Snapshot());
        Assert.Equal(2, (await Run(tool, null))["MatchCount"]);
        Assert.Single(image.AlgorithmOverlays.Snapshot());
        panel.ResetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var reset = Assert.Single(Assert.IsAssignableFrom<WorkbenchToolEditor>(panel.Parameters.Content).Children.OfType<TemplateMatchingEditor>()).Snapshot();
        Assert.Equal(document.Image.Pixels, reset.Image.Pixels);
        Assert.Equal(new TemplateMatchingOptions().FeatureMode, reset.Options.FeatureMode);
        image.NotifySourcePixelsChanged();
        Assert.Empty(image.AlgorithmOverlays.Snapshot());
    });

    [Fact]
    public Task StereoKeepsImportedCalibrationWhenChoosingTheRightImageAndTriangulatesInFullFrameCoordinates() => WithView(async view =>
    {
        view.SetImageSource(Crosses(0), false, false);
        var context = view.EditorContext;
        using var panel = new AnalysisWorkbenchPanel(context, new());
        panel.AnalysisModeButton.IsChecked = true;
        panel.SearchBox.Text = "P2StereoBinocularLocalAnalysis";
        var tool = Assert.IsAssignableFrom<WorkbenchToolEditor>(panel.Parameters.Content);
        Assert.Equal(Visibility.Visible, panel.SelectRegionButton.Visibility);
        Assert.Throws<InvalidOperationException>(tool.ValidateInput);
        var editor = Assert.Single(tool.Children.OfType<StereoFusionEditor>());
        var rows = editor.Children.OfType<WorkbenchFileRow>().ToArray();
        var calibration = (JObject)JObject.Parse(editor.Configuration)["calibration"]!;
        calibration["leftCameraMatrix"] = calibration["rightCameraMatrix"] = new JArray(600, 0, 320, 0, 600, 240, 0, 0, 1);
        calibration["translation"] = new JArray(-80, 0, 0);
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(file + ".json", calibration.ToString());
            Drop(rows[1], file + ".json");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(Crosses(-40)));
            using (var output = File.Create(file + ".png")) encoder.Save(output);
            Drop(rows[0], file + ".png");
            Assert.True(JToken.DeepEquals(calibration, JObject.Parse(editor.Configuration)["calibration"]));
            Assert.NotNull(JObject.Parse(editor.Configuration)["leftDetection"]);
            var text = Assert.Single(editor.Children.OfType<TextBox>());
            var edited = JObject.Parse(text.Text);
            edited["leftDetection"]!["threshold"] = 254;
            text.Text = edited.ToString();
            panel.ResetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            tool = Assert.IsAssignableFrom<WorkbenchToolEditor>(panel.Parameters.Content);
            var reset = Assert.Single(tool.Children.OfType<StereoFusionEditor>()).Snapshot();
            Assert.Equal(file + ".png", reset.RightFile);
            Assert.Equal(-1, JObject.Parse(reset.Configuration)["leftDetection"]!.Value<double>("threshold"));
            Assert.True(JToken.DeepEquals(calibration, JObject.Parse(reset.Configuration)["calibration"]));
        }
        finally
        {
            File.Delete(file + ".png");
            File.Delete(file + ".json");
        }
        var result = await Run(tool, null);
        Assert.Equal(5, result["ValidPointCount"]);
        Assert.InRange(result["MeanDepth"], 1195, 1205);
        Assert.InRange(result["MeanReprojectionError"], 0, 0.25);
        var selection = new SelectResult
        {
            ShapeType = SelectShapeType.Rectangle, Rect = new Rect(120, 90, 160, 150),
            SourceScope = TransientRoiSelectionSession.CaptureSourceScope(context.ProcessingContext)
        };
        var local = await Run(tool, selection);
        Assert.Equal(5, local["ValidPointCount"]);
        Assert.Equal(result["MeanDepth"], local["MeanDepth"], 5);
        // The same DIP coordinates map to original pixels on both cameras, even if their image DPI differs.
        var measured = await editor.Snapshot().RunAsync(context.ProcessingContext, WorkbenchRun.PixelRectangle(selection));
        foreach (string side in new[] { "left", "right" })
        {
            var search = measured.Json[side]!["searchRoi"]!;
            Assert.Equal(180, search.Value<int>("x"));
            Assert.Equal(135, search.Value<int>("y"));
            Assert.Equal(240, search.Value<int>("width"));
            Assert.Equal(225, search.Value<int>("height"));
        }
        Assert.Contains(measured.Json["points"]!, point => Math.Abs(point["leftPoint"]!.Value<double>("x") - 320) < 0.1
            && Math.Abs(point["rightPoint"]!.Value<double>("x") - 280) < 0.1);
        var smaller = editor.Snapshot() with { RightImage = new CroppedBitmap(editor.RightImage!, new Int32Rect(0, 0, 390, 480)) };
        await Assert.ThrowsAsync<InvalidOperationException>(() => smaller.RunAsync(context.ProcessingContext, WorkbenchRun.PixelRectangle(selection)));
        selection.Rect = new Rect(10, 10, 50, 50);
        var outside = await Run(tool, selection);
        Assert.Equal(0, outside["ValidPointCount"]);
        Assert.Empty(context.ProcessingContext.AlgorithmOverlays.Snapshot());
        await Run(tool, null);
        Assert.Single(context.ProcessingContext.AlgorithmOverlays.Snapshot());
        Assert.Empty(Application.Current.Windows.OfType<StereoFusionDebugWindow>());
    });

    private static async Task<Dictionary<string, double>> Run(WorkbenchToolEditor tool, SelectResult? selected)
    {
        tool.ValidateInput();
        IReadOnlyList<AnalysisWorkbenchMetric>? output = null;
        string? message = null;
        Action? show = null;
        await tool.RunAsync(new WorkbenchRun(selected, (text, _, details, metrics) => (message, show, output) = (text, details, metrics),
            (_, _) => throw new InvalidOperationException()));
        Assert.True(output != null, message);
        Assert.NotNull(show);
        return output.ToDictionary(x => x.Name, x => x.Value ?? double.NaN);
    }

    private static WriteableBitmap Crosses(int shift)
    {
        byte[] pixels = new byte[640 * 480];
        foreach (var (x, y) in new[] { (320, 240), (320, 180), (320, 300), (260, 240), (380, 240) })
            for (int i = -11; i <= 11; i++)
            for (int j = -2; j <= 2; j++)
                pixels[(y + i) * 640 + x + shift + j] = pixels[(y + j) * 640 + x + shift + i] = 255;
        var bitmap = new WriteableBitmap(640, 480, 144, 144, PixelFormats.Gray8, null);
        bitmap.WritePixels(new Int32Rect(0, 0, 640, 480), pixels, 640, 0);
        return bitmap;
    }

    private static void Drop(WorkbenchFileRow row, string path)
    {
        // WPF creates file-drop events internally. Raise the same event without opening a system picker.
        var data = new DataObject(DataFormats.FileDrop, new[] { path });
        var args = (DragEventArgs)Activator.CreateInstance(typeof(DragEventArgs), BindingFlags.Instance | BindingFlags.NonPublic, null,
            [data, DragDropKeyStates.None, DragDropEffects.Copy, row, new Point()], null)!;
        args.RoutedEvent = UIElement.DropEvent;
        row.RaiseEvent(args);
        Assert.Equal(path, row.FilePath);
    }

    private static Task WithView(Func<ImageView, Task> run) => WpfTestHost.Invoke<Task>(async () =>
    {
        var previous = ConfigService.Instance;
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            foreach (var resource in theme) Application.Current.Resources.MergedDictionaries.Add(resource);
            using var view = CalibratedRawDisplayTests.CreateView();
            var c = view.EditorContext;
            view.IEditorToolFactory.IIEditorToolContextMenus = [new AlgorithmsContextMenu(c.ProcessingContext),
                new CMRotatedTemplateLocalAnalysis(c.ProcessingContext, c.DrawEditorContext, c.Config),
                new CMStereoBinocularLocalAnalysis(c.ProcessingContext, c.DrawEditorContext, c.Config)];
            await run(view);
        }
        finally
        {
            foreach (var resource in theme) Application.Current.Resources.MergedDictionaries.Remove(resource);
            TestEnvironment.SetConfig(previous);
        }
    });
}
