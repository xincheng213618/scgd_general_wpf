using ColorVision.Engine;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImageComparison;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImageProfile;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.RoiStatistics;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using ColorVision.Themes;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class WorkbenchRegionTests
{
    [Fact]
    public Task RgbCrossMeasuresTheSelectedPixelsInPlaceAndNeverSharesTheJudgmentLimit() => InWorkbench(async (view, panel) =>
    {
        panel.SearchBox.Text = DisplayMetrologyIds.RgbCrossRegistration.Value;
        var form = Assert.IsType<RgbCrossConfigurationEditor>(panel.Parameters.Content);
        form.JsonMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        form.JsonText.Text = """{"Rows":1,"Columns":1,"MaximumEdgeSeparationPixels":8}""";
        panel.SelectRegionButton.IsChecked = true;
        var drawing = new DVRectangle(new RectangleProperties { Rect = new Rect(40, 30, 160, 120) });
        view.ImageShow.AddVisual(drawing);
        view.EditorContext.DrawEditorContext.SelectionVisual.SetRender(drawing);
        Assert.True(panel.UseDrawingButton.IsVisible);
        Click(panel.UseDrawingButton);
        Assert.Contains("(60, 60)", panel.RegionText.Text);
        Assert.Contains("240 × 240", panel.RegionText.Text);
        var overlays = view.EditorContext.ProcessingContext.AlgorithmOverlays;
        panel.RegionText.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
        Assert.Single(overlays.Snapshot());
        Assert.Same(drawing, Assert.Single(view.EditorContext.DrawEditorContext.DrawingVisualLists));
        panel.RegionText.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent });
        Assert.Empty(overlays.Snapshot());

        await Run(panel);
        Assert.StartsWith(DisplayText.Get("十字边缘最大 RGB 分离"), panel.ResultText.Text);
        Assert.Contains("4 px", panel.ResultText.Text);
        Assert.Contains("OK", panel.ResultText.Text);
        Assert.DoesNotContain("threshold_configured", panel.ResultText.Text);
        Assert.True(panel.DetailsButton.IsVisible);
        Assert.True(panel.ExportCsvButton.IsVisible);
        Assert.Empty(Application.Current.Windows.OfType<RgbCrossConfigurationWindow>());
        Assert.Empty(Application.Current.Windows.OfType<DisplayMetrologyResultWindow>());
        var restored = LocalAlgorithmPreferences.Current.Create<RgbCrossRegistrationParameters>();
        Assert.Equal(1, restored.Rows);
        Assert.Null(restored.MaximumEdgeSeparationPixels);
        panel.DefaultRegionButton.IsChecked = true;
        Assert.StartsWith(DisplayText.Get("上次结果"), panel.ResultTitle.Text);
        Assert.Contains("240 × 240", Assert.IsType<string>(panel.ResultTitle.ToolTip));
        Assert.Equal(DisplayText.Get("范围已变，请重新运行。"), panel.StatusText.Text);
        panel.SelectRegionButton.IsChecked = true;
        Assert.StartsWith(DisplayText.Get("运行结果"), panel.ResultTitle.Text);

        var host = Window.GetWindow(panel);
        host.Height = 370;
        host.UpdateLayout();
        Assert.False(panel.ParametersScroll.IsVisible);
        Assert.True(panel.ResultText.ActualHeight >= 48);
        Click(panel.ParameterToggle);
        host.UpdateLayout();
        Assert.True(panel.ParametersScroll.IsVisible);
        Assert.Same(form, panel.Parameters.Content);
        host.Height = 540;
        host.UpdateLayout();

        panel.SearchBox.Text = DisplayMetrologyIds.Eyebox.Value;
        Assert.False(panel.RegionBar.IsVisible);
        panel.SearchBox.Text = DisplayMetrologyIds.Dust.Value;
        Assert.True(panel.DefaultRegionButton.IsChecked);
        Assert.True(panel.ReuseRegionButton.IsVisible);
        Click(panel.ReuseRegionButton);
        Assert.True(panel.SelectRegionButton.IsChecked);
        Assert.Contains("240 × 240", panel.RegionText.Text);
        Assert.False(panel.ReuseRegionButton.IsVisible);
        panel.SearchBox.Text = DisplayMetrologyIds.RgbCrossRegistration.Value;
        Assert.True(panel.SelectRegionButton.IsChecked);
        Assert.Contains("240 × 240", panel.RegionText.Text);
        Click(panel.DrawRegionButton);
        Assert.NotNull(view.ImageShow.ActiveRoiSelection);
        panel.CancelSelection();
        await Ready(panel);
        Assert.Contains("240 × 240", panel.RegionText.Text);
        view.EditorContext.ProcessingContext.NotifySourcePixelsChanged();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.False(panel.Results.IsVisible);
        Assert.True(panel.DefaultRegionButton.IsChecked);
        Assert.False(panel.ReuseRegionButton.IsVisible);
        panel.SelectRegionButton.IsChecked = true;
        Assert.DoesNotContain("240 × 240", panel.RegionText.Text);
        Assert.Equal(DisplayText.Get("选区并运行"), panel.RunLabel.Text);
    });

    [Fact]
    public Task FractionalDpiRightEdgeMatchesThePreviewWithoutClippingAnOversizedRequest() => InWorkbench(async (view, panel) =>
    {
        var original = Assert.IsAssignableFrom<BitmapSource>(view.EditorContext.ProcessingContext.ViewBitmapSource);
        byte[] pixels = new byte[480 * 360 * 3];
        original.CopyPixels(pixels, 480 * 3, 0);
        var source = new WriteableBitmap(512, 360, 120, 144, PixelFormats.Bgr24, null);
        source.WritePixels(new Int32Rect(0, 0, 480, 360), pixels, 480 * 3, 0);
        view.SetImageSource(source, false, false);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var scope = TransientRoiSelectionSession.CaptureSourceScope(view.EditorContext.ProcessingContext)!;
        var bounds = new Rect(66.4, 0, scope.CanvasWidth - 66.4, scope.CanvasHeight);
        panel.OpenAction(WorkbenchMode.Analysis, DisplayMetrologyIds.RgbCrossRegistration.Value, WorkbenchRegion.Rectangle(bounds, scope), null);
        var form = Assert.IsType<RgbCrossConfigurationEditor>(panel.Parameters.Content);
        form.JsonMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        form.JsonText.Text = """{"Rows":1,"Columns":1}""";
        Assert.Contains("429 × 360", panel.RegionText.Text);
        await Run(panel);
        Assert.Contains("4 px", panel.ResultText.Text);

        bounds.Width += 1;
        panel.OpenAction(WorkbenchMode.Analysis, DisplayMetrologyIds.RgbCrossRegistration.Value, WorkbenchRegion.Rectangle(bounds, scope), null);
        Assert.Contains("431 × 360", panel.RegionText.Text);
        Assert.Contains("越界", panel.RegionText.Text);
        Assert.Equal(DisplayText.Get("请在图像内选择有效的区域。"), panel.StatusText.Text);
        await Run(panel);
        Assert.Contains("搜索区域必须完全位于原图内", panel.ResultText.Text);
    });

    [Fact]
    public Task ShapeCommandsShareOneLibraryRowAndComparisonUsesTheSelectedCircle() => InWorkbench(async (view, panel) =>
    {
        panel.SearchBox.Text = "ImageComparison";
        Assert.Single(panel.Library.Children.OfType<DockPanel>());
        var input = Assert.IsType<WorkbenchImageInputEditor>(panel.Parameters.Content);
        var picker = Assert.Single(input.Children.OfType<WorkbenchFileRow>());
        string file = Path.Combine(Path.GetTempPath(), $"comparison-{Guid.NewGuid():N}.png");
        try
        {
            var image = new WriteableBitmap(480, 360, 144, 192, PixelFormats.Bgr24, null);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var stream = File.Create(file)) encoder.Save(stream);
            WorkbenchDrop.Raise(picker, file);
            Assert.Equal(file, picker.FilePath);
            var choice = panel.RegionModes.Children.OfType<RadioButton>().Single(x => Equals(x.Content, DisplayText.Get("圆形")));
            choice.IsChecked = true;
            Assert.Same(input, panel.Parameters.Content);
            var drawing = new DVCircle(new CircleProperties { Center = new Point(25, 20), Radius = 10 });
            view.ImageShow.AddVisual(drawing);
            view.EditorContext.DrawEditorContext.SelectionVisual.SetRender(drawing);
            Click(panel.UseDrawingButton);
            await Run(panel);
            Assert.Contains("RMSE   0 ", panel.ResultText.Text);
            Assert.True(panel.DetailsButton.IsVisible);
            Assert.Single(panel.Library.Children.OfType<DockPanel>());
            ChooseShape(panel, "全图");
            Assert.False(panel.Results.IsVisible);
            await Run(panel);
            Assert.True(panel.DetailsButton.IsVisible);
            ChooseShape(panel, "圆形");
            Assert.False(panel.Results.IsVisible);
            Assert.Contains("R 15 × 20 px", panel.RegionText.Text);
            Assert.Equal(file, picker.FilePath);
        }
        finally { File.Delete(file); }
    });

    [Fact]
    public Task TwoPointProfilesReuseTheLineAndReportOutOfBoundsInPlace() => InWorkbench(async (view, panel) =>
    {
        panel.SearchBox.Text = "ImageProfilePolyline";
        var path = new List<Point> { new(16, 10), new(96, 10) };
        Assert.True(TransientRoiSelectionSession.IsValidPolyline(path));
        Assert.False(TransientRoiSelectionSession.IsValidPolygon(path));
        Assert.False(TransientRoiSelectionSession.IsValidPolyline([path[0], path[0]]));
        var line = new DVLine(new LineProperties { Points = path });
        view.ImageShow.AddVisual(line);
        view.EditorContext.DrawEditorContext.SelectionVisual.SetRender(line);
        Click(panel.UseDrawingButton);
        await Run(panel);
        Assert.Contains(DisplayText.Get("采样点数"), panel.ResultText.Text);
        Assert.Contains("121", panel.ResultText.Text);
        Assert.True(panel.DetailsButton.IsVisible);

        line.Points[0] = new Point(-10, 10);
        Click(panel.UseDrawingButton);
        await Run(panel);
        Assert.False(panel.DetailsButton.IsVisible);
        Assert.NotEmpty(panel.ResultText.Text);
        Assert.Contains(DisplayText.Get("运行结果 · 需复核"), panel.ResultTitle.Text);
    });

    [Fact]
    public Task RoiShapeChangePreservesUnsubmittedHistogramEdits() => InWorkbench((_, panel) =>
    {
        panel.SearchBox.Text = "RoiStatistics";
        var original = HistogramBins(panel);
        original.Text = "128";
        original.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        ChooseShape(panel, "多边形");
        Assert.Equal("128", HistogramBins(panel).Text);
        return Task.CompletedTask;

        static TextBox HistogramBins(AnalysisWorkbenchPanel workbench)
        {
            workbench.UpdateLayout();
            return Descendants(workbench.Parameters).OfType<TextBox>()
                .Single(box => box.GetBindingExpression(TextBox.TextProperty)?.ResolvedSourcePropertyName == nameof(RoiStatisticsParameters.HistogramBins));
        }
        static IEnumerable<DependencyObject> Descendants(DependencyObject element)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            {
                var child = VisualTreeHelper.GetChild(element, i);
                yield return child;
                foreach (var nested in Descendants(child)) yield return nested;
            }
        }
    });

    private static void ChooseShape(AnalysisWorkbenchPanel panel, string name) =>
        panel.RegionModes.Children.OfType<RadioButton>().Single(x => x.IsVisible && Equals(x.Content, DisplayText.Get(name))).IsChecked = true;

    [Fact]
    public Task NarrowWindowKeepsCurrentMeasurementAndRestoresTheWideCatalogChoice() => InWorkbench((view, panel) =>
    {
        var scope = TransientRoiSelectionSession.CaptureSourceScope(view.EditorContext.ProcessingContext)!;
        panel.OpenAction(WorkbenchMode.Analysis, DisplayMetrologyIds.RgbRegistration.Value,
            WorkbenchRegion.Rectangle(new Rect(40, 30, 160, 120), scope), null);
        var form = panel.Parameters.Content;
        var host = Window.GetWindow(panel);
        void Resize(int width)
        {
            host.Width = width;
            host.UpdateLayout();
            Assert.True(panel.Inspector.IsVisible);
            Assert.Same(form, panel.Parameters.Content);
            Assert.Contains("240 × 240", panel.RegionText.Text);
        }
        Assert.True(panel.Catalog.IsVisible);
        Resize(375);
        Assert.False(panel.Catalog.IsVisible);
        Click(panel.LibraryToggle);
        Assert.True(panel.Catalog.IsVisible);
        Click(panel.LibraryToggle);
        Resize(590);
        Assert.True(panel.Catalog.IsVisible);
        Click(panel.LibraryToggle);
        Resize(375);
        Resize(590);
        Assert.False(panel.Catalog.IsVisible);
        return Task.CompletedTask;
    });

    [Fact]
    public Task EmptyOrOffImageSelectionsCannotTurnIntoFullImageRuns() => InWorkbench((view, panel) =>
    {
        var scope = TransientRoiSelectionSession.CaptureSourceScope(view.EditorContext.ProcessingContext);
        foreach (var bad in new[] { new Rect(.25, .25, 0, 10), new Rect(500, 480, 5, 8), Rect.Empty })
            Assert.Throws<InvalidOperationException>(() => WorkbenchRun.PixelRectangle(new SelectResult { Rect = bad, SourceScope = scope }));
        panel.SearchBox.Text = "RoiStatistics";
        Assert.Single(panel.Library.Children.OfType<DockPanel>());
        Assert.Equal(3, panel.RegionModes.Children.OfType<RadioButton>().Count(button => button.IsVisible));
        return Task.CompletedTask;
    });

    private static void Click(Button button)
    {
        Assert.True(button.IsEnabled && button.IsVisible);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static async Task Run(AnalysisWorkbenchPanel panel)
    {
        Click(panel.RunButton);
        await Ready(panel);
        Assert.True(panel.Results.IsVisible, panel.StatusText.Text);
    }

    private static async Task Ready(AnalysisWorkbenchPanel panel)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!panel.RunButton.IsEnabled) await Task.Delay(10, limit.Token);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    private static Task InWorkbench(Func<ImageView, AnalysisWorkbenchPanel, Task> exercise) => WpfTestHost.Invoke<Task>(async () =>
    {
        var previous = ConfigService.Instance;
        var resources = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        var host = new Window { Width = 590, Height = 540, ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            foreach (var resource in resources) Application.Current.Resources.MergedDictionaries.Add(resource);
            using var view = CalibratedRawDisplayTests.CreateView();
            var image = new WriteableBitmap(480, 360, 144, 192, PixelFormats.Bgr24, null);
            byte[] pixels = new byte[480 * 360 * 3];
            for (int y = 100; y <= 260; y++)
            for (int x = 90; x <= 270; x++)
            for (int c = 0; c < 3; c++)
            {
                int dx = Math.Abs(x - 180 - (c - 1) * 2);
                if (dx <= 5 || (dx <= 80 && Math.Abs(y - 180) <= 5))
                    pixels[(y * 480 + x) * 3 + c] = 220;
            }
            image.WritePixels(new Int32Rect(0, 0, 480, 360), pixels, 480 * 3, 0);
            view.SetImageSource(image, false, false);
            var context = view.EditorContext;
            view.IEditorToolFactory.IIEditorToolContextMenus =
            [
                new AlgorithmsContextMenu(context.ProcessingContext, context.DrawEditorContext),
                new ImageProfileContextMenu(context.ProcessingContext, context.DrawEditorContext),
                new RoiStatisticsContextMenu(context.ProcessingContext, context.DrawEditorContext),
                new ImageComparisonContextMenu(context.ProcessingContext, context.DrawEditorContext)
            ];
            using var panel = new AnalysisWorkbenchPanel(context, new());
            host.Content = new Grid { Children = { view, panel } };
            host.Show();
            panel.AnalysisModeButton.IsChecked = true;
            await exercise(view, panel);
        }
        finally
        {
            host.Close();
            foreach (var resource in resources) Application.Current.Resources.MergedDictionaries.Remove(resource);
            TestEnvironment.SetConfig(previous);
        }
    });
}
