using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.P2;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.SurfaceDefect;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using ColorVision.Themes;
using Newtonsoft.Json.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class WorkbenchDefectTests
{
    [Fact]
    public void NativeSettingsRoundTripEvenWhenTheFormDoesNotEditThem() => WpfTestHost.Invoke(() =>
    {
        var ghost = new DefectConfigurationEditor(DefectTool.Ghost,
            """{"brightThreshold":0.8,"opticalCenter":{"x":10.5,"y":20},"brightMinSize":9}""");
        Assert.True(ghost.TryApply());
        Field(ghost, "亮源列数").Text = "2";
        Assert.True(ghost.TryApply());
        var config = JObject.Parse(ghost.ConfigurationJson);
        Assert.Equal(2, config.Value<int>("brightGridCols"));
        Assert.Equal(10.5, config["opticalCenter"]!.Value<double>("x"));
        Assert.Equal(9, config.Value<int>("brightMinSize"));
        Assert.Null(config["brightThresholdMode"]);
        Assert.Null(config["sourceMaskPadding"]);

        ghost.JsonMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        ghost.JsonText.Text = """{"channel":1,"channel":2}""";
        Assert.False(ghost.TryApply());
        ghost.JsonText.Text = """{"brightGridRows":0}""";
        Assert.False(ghost.TryApply());
        ghost.JsonText.Text = """{"brightThresholdMode":"auto","brightThreshold":128}""";
        Assert.True(ghost.TryApply());
        ghost.JsonText.Text = """{"brightThreshold":128}""";
        Assert.False(ghost.TryApply());
        ghost.JsonText.Text = """{"multiScaleFactor":1.8}""";
        ghost.JsonMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.True(ghost.TryApply());
        Assert.Equal(1.8, JObject.Parse(ghost.ConfigurationJson).Value<double>("multiScaleFactor"));

        var surface = new DefectConfigurationEditor(DefectTool.Surface);
        Field(surface, "背景尺度").Text = "31,60,61,15";
        Assert.True(surface.TryApply());
        Assert.Equal(new[] { 15, 31, 61 }, JObject.Parse(surface.ConfigurationJson)["scales"]!.Values<int>());
        Field(surface, "背景尺度").Text = "31,0";
        Assert.False(surface.TryApply());
        Field(surface, "背景尺度").Text = "31,61";
        Field(surface, "暗缺陷阈值(%)").Text = "NaN";
        Assert.False(surface.TryApply());
    });

    private static TextBox Field(DefectConfigurationEditor editor, string key) =>
        editor.BasicForm.Children.OfType<Grid>().SelectMany(row => row.Children.OfType<TextBox>())
            .Single(box => AutomationProperties.GetName(box) == ColorVision.ImageEditor.DisplayText.Get(key));

    private static void WithHiddenWindow<T>(Action action) where T : Window
    {
        var resources = Application.Current.Resources.MergedDictionaries;
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        var windowStyle = new ResourceDictionary
        {
            [typeof(T)] = new Style(typeof(T))
            {
                Setters =
                {
                    new Setter(Window.ShowActivatedProperty, false),
                    new Setter(Window.ShowInTaskbarProperty, false),
                    new Setter(UIElement.OpacityProperty, 0.0)
                }
            }
        };
        try
        {
            foreach (var resource in theme) resources.Add(resource);
            resources.Add(windowStyle);
            action();
        }
        finally
        {
            foreach (var window in Application.Current.Windows.OfType<T>().ToArray()) window.Close();
            resources.Remove(windowStyle);
            foreach (var resource in theme) resources.Remove(resource);
        }
    }

    [Theory]
    [InlineData("P2GhostLocalAnalysis")]
    [InlineData("SurfaceDefectMura")]
    public void RectangleMenusOpenTheCorrectWorkbenchOnTheOriginalImageOnly(string id) => WpfTestHost.Invoke(() =>
        WithHiddenWindow<AnalysisWorkbenchWindow>(() =>
        {
            var previous = ConfigService.Instance;
            try
            {
                TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
                using var view = CalibratedRawDisplayTests.CreateViewWithTools();
                view.SetImageSource(new WriteableBitmap(384, 128, 192, 144, PixelFormats.Gray8, null), false, false);
                var editor = view.EditorContext;
                var image = editor.ProcessingContext;
                using var host = view.IEditorToolFactory.IEditorTools.OfType<AnalysisWorkbenchTool>().Any() ? null : new AnalysisWorkbenchTool(editor);
                view.IEditorToolFactory.IIEditorToolContextMenus =
                [
                    new AlgorithmsContextMenu(image),
                    new CMGhostLocalAnalysis(image, editor.DrawEditorContext, editor.Config),
                    new CMSurfaceDefect(image, editor.DrawEditorContext)
                ];
                IDVContextMenu menu = id == "P2GhostLocalAnalysis"
                    ? new GhostLocalAnalysisIDVContextMenu(image) : new SurfaceDefectIDVContextMenu(image);
                var rectangle = new RectangleProperties { Rect = new Rect(96, 0, 96, 84) };
                var stale = Assert.Single(menu.GetContextMenuItems(rectangle));
                image.NotifySourcePixelsChanged();
                stale.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Empty(Application.Current.Windows.OfType<AnalysisWorkbenchWindow>());

                Assert.Single(menu.GetContextMenuItems(rectangle)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                var window = Assert.Single(Application.Current.Windows.OfType<AnalysisWorkbenchWindow>());
                var panel = Assert.IsType<AnalysisWorkbenchPanel>(window.Content);
                Assert.True(panel.AnalysisModeButton.IsChecked);
                Assert.Equal(new ImageContextMenuComposer(editor).GetAnalysisActions().Single(a => a.Id == id).Title, panel.AlgorithmTitle.Text);
                Assert.IsType<WorkbenchDefectEditor>(panel.Parameters.Content);
                Assert.True(panel.SelectRegionButton.IsChecked);
                Assert.Contains("(192, 0)", panel.RegionText.Text);
                Assert.Contains("192 × 126", panel.RegionText.Text);
                Assert.Empty(Application.Current.Windows.OfType<P2JsonAnalysisWindow>());
            }
            finally { TestEnvironment.SetConfig(previous); }
        }));

    [Theory]
    [InlineData("P2GhostLocalAnalysis", "CandidateCount")]
    [InlineData("SurfaceDefectMura", "DefectCount")]
    public Task NativeDetectionsRespectPixelRoiAndClearOnlyTheirMeasurements(string id, string count) => WpfTestHost.Invoke<Task>(async () =>
    {
        var previous = ConfigService.Instance;
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            using var view = CalibratedRawDisplayTests.CreateView();
            const int width = 384, height = 128;
            byte[] buffer = Enumerable.Repeat((byte)16, width * height).ToArray();
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int u = x % (width / 2);
                if (u is >= 40 and < 60 && y is >= 44 and < 64) buffer[y * width + x] = 255;
                if (u is >= 117 and < 129 && y is >= 48 and < 60) buffer[y * width + x] = 95;
            }
            var bitmap = new WriteableBitmap(width, height, 192, 144, PixelFormats.Gray8, null);
            bitmap.WritePixels(new Int32Rect(0, 0, width, height), buffer, width, 0);
            view.SetImageSource(bitmap, false, false);
            var context = view.EditorContext;
            var image = context.ProcessingContext;
            view.IEditorToolFactory.IIEditorToolContextMenus =
            [
                new AlgorithmsContextMenu(image),
                new CMGhostLocalAnalysis(image, context.DrawEditorContext, context.Config),
                new CMSurfaceDefect(image, context.DrawEditorContext)
            ];
            var action = new ImageContextMenuComposer(context).GetAnalysisActions().Single(a => a.Id == id);
            using var tool = Assert.IsType<WorkbenchDefectEditor>(WorkbenchDefectEditor.Create(context, action));
            Assert.True(tool.SupportsRectangle);
            var options = Assert.Single(tool.Children.OfType<DefectConfigurationEditor>());
            options.JsonMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            options.JsonText.Text = id == "P2GhostLocalAnalysis"
                ? """{"brightThreshold":0.75,"ghostThreshold":0.2,"brightMinArea":100,"ghostMinArea":40}"""
                : """{"scales":[31],"enableDark":false,"brightThreshold":1.5}""";
            tool.ValidateInput();

            Action? showDetails = null;
            double? detections = null;
            void Report(string text, bool warning, Action? details, IReadOnlyList<AnalysisWorkbenchMetric>? metrics)
            {
                Assert.NotNull(metrics);
                detections = metrics.Single(m => m.Name == count).Value;
                showDetails = details;
            }
            var region = new SelectResult
            {
                ShapeType = SelectShapeType.Rectangle, Rect = new Rect(96, 0, 96, 84),
                SourceScope = TransientRoiSelectionSession.CaptureSourceScope(image)
            };
            var run = new WorkbenchRun(region, Report, (_, _) => Assert.Fail("Expected an inline report."));
            await tool.RunAsync(run);
            Assert.True(detections > 0);
            Assert.NotNull(showDetails);
            Assert.Empty(Application.Current.Windows.OfType<P2JsonAnalysisWindow>());
            Assert.Empty(context.DrawEditorContext.DrawingVisualLists);
            Assert.Single(image.AlgorithmOverlays.Snapshot());
            var marks = Assert.Single(context.DrawCanvas.Visuals.OfType<DrawingVisual>(), v => v is P2ResultOverlayVisual or SurfaceDefectOverlayVisual);
            Assert.InRange(marks.ContentBounds.Left, 96, 125);
            WithHiddenWindow<P2JsonAnalysisWindow>(() =>
            {
                showDetails();
                var details = Assert.Single(Application.Current.Windows.OfType<P2JsonAnalysisWindow>());
                Assert.Contains("X=192, Y=0, W=192, H=126", details.InputDescriptionText.Text);
                Assert.True(details.ConfigurationText.IsReadOnly);
                Assert.True(details.ResultText.IsReadOnly);
                Assert.True(JToken.DeepEquals(JObject.Parse(options.ConfigurationJson), JObject.Parse(details.ConfigurationText.Text)));
                Assert.True(JObject.Parse(details.ResultText.Text).Value<bool>("success"));
                Assert.NotEmpty(details.MetricsGrid.Items);
                Assert.Equal(id == "SurfaceDefectMura" ? Visibility.Visible : Visibility.Collapsed, details.DefectsTab.Visibility);
                if (id == "SurfaceDefectMura") Assert.Equal(detections.Value, details.DefectsGrid.Items.Count);
                details.Close();
                Assert.Single(image.AlgorithmOverlays.Snapshot());
                showDetails();
                details = Assert.Single(Application.Current.Windows.OfType<P2JsonAnalysisWindow>());
                details.ClearOverlayButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.False(details.ClearOverlayButton.IsEnabled);
                Assert.Empty(image.AlgorithmOverlays.Snapshot());
            });
            var regionCount = detections;
            await tool.RunAsync(run with { Selection = null });
            Assert.True(detections > regionCount);
            Assert.Single(image.AlgorithmOverlays.Snapshot());

            image.NotifySourcePixelsChanged();
            Assert.Empty(image.AlgorithmOverlays.Snapshot());
            showDetails();
            Assert.Empty(Application.Current.Windows.OfType<P2JsonAnalysisWindow>());
            detections = null;
            await tool.RunAsync(run);
            Assert.Null(detections);
        }
        finally { TestEnvironment.SetConfig(previous); }
    });
}
