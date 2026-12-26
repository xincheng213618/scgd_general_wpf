using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Templates.Jsons.FOV2;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.Engine.Templates.POI;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Algorithms.Mtf;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.FindCross;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.Mtf;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using ColorVision.Themes;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class AnalysisWorkbenchModeTests
{
    [Fact]
    public void TrailingWidthOffersOptionalSelectionAlongsideFullImageRun() => WpfTestHost.Invoke(() =>
    {
        var previous = ConfigService.Instance;
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            foreach (var resource in theme) Application.Current.Resources.MergedDictionaries.Add(resource);
            using var view = CalibratedRawDisplayTests.CreateView();
            view.SetImageSource(new WriteableBitmap(160, 100, 144, 144, PixelFormats.Bgr24, null), false, false);
            view.IEditorToolFactory.IIEditorToolContextMenus = [new AlgorithmsContextMenu(view.EditorContext.ProcessingContext)];
            using var panel = new AnalysisWorkbenchPanel(view.EditorContext, new());
            panel.AnalysisModeButton.IsChecked = true;
            panel.SearchBox.Text = DisplayMetrologyIds.TrailingWidth.Value;
            Assert.Equal(Visibility.Visible, panel.SelectRegionButton.Visibility);
            Assert.Equal(Visibility.Visible, panel.PoiRunButton.Visibility);
            Assert.Equal(DisplayText.Get("全图运行"), panel.RunLabel.Text);
            panel.SearchBox.Text = DisplayMetrologyIds.Dust.Value;
            Assert.Equal(Visibility.Visible, panel.SelectRegionButton.Visibility);
            Assert.Equal(Visibility.Collapsed, panel.PoiRunButton.Visibility);
            Assert.Equal(DisplayText.Get("全图运行"), panel.RunLabel.Text);
            panel.SearchBox.Text = DisplayMetrologyIds.Eyebox.Value;
            Assert.Equal(Visibility.Collapsed, panel.SelectRegionButton.Visibility);
            Assert.Equal(Visibility.Collapsed, panel.PoiRunButton.Visibility);
            Assert.Equal(DisplayText.Get("运行"), panel.RunLabel.Text);
        }
        finally
        {
            foreach (var resource in theme) Application.Current.Resources.MergedDictionaries.Remove(resource);
            TestEnvironment.SetConfig(previous);
        }
    });

    [Fact]
    public void TrailingWidthUsesCurrentDrawingsInOrderWithoutSavingPointsOrReadingOverlays() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        view.SetImageSource(new WriteableBitmap(180, 120, 144, 192, PixelFormats.Gray8, null), false, false);
        var draft = new TrailingWidthParameters { LowRatio = 0.2, HighRatio = 0.9 };
        view.ImageShow.AddOverlayVisual(new DVRectangle(new RectangleProperties { Rect = new Rect(1, 1, 5, 5) }));
        Assert.Throws<InvalidOperationException>(() => DisplayMetrologyEditorTool.WithCanvasPois(view.EditorContext, draft));
        view.ImageShow.AddVisual(new DVRectangle(new RectangleProperties { Rect = new Rect(54, 14, 12, 8), Name = "R" }));
        var circle = new DVCircle(new CircleProperties { Center = new Point(14, 30), Name = "C" });
        view.ImageShow.AddVisual(circle);
        var snapshot = DisplayMetrologyEditorTool.WithCanvasPois(view.EditorContext, draft);
        Assert.Equal(new[] { new TrailingWidthPoi(90, 36, "R"), new TrailingWidthPoi(21, 60, "C") }, snapshot.PoiPoints);
        Assert.Equal((0.2, 0.9), (snapshot.LowRatio, snapshot.HighRatio));
        Assert.Null(draft.PoiPoints);
        Assert.Null(LocalAlgorithmPreferences.Snapshot(snapshot)[nameof(TrailingWidthParameters.PoiPoints)]);
        circle.Center = new Point(30, 35);
        Assert.Equal(new TrailingWidthPoi(45, 70, "C"), DisplayMetrologyEditorTool.WithCanvasPois(view.EditorContext, draft).PoiPoints![1]);
        Assert.Equal(21, snapshot.PoiPoints![1].X);
    });

    [Fact]
    public void TrailingWidthCanRemeasureJustTheSelectedRectangleWithoutRemovingOtherPoints() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        view.SetImageSource(new WriteableBitmap(180, 120, 144, 192, PixelFormats.Gray8, null), false, false);
        var selected = new DVRectangle(new RectangleProperties { Rect = new Rect(54, 14, 12, 8), Name = "R" });
        view.ImageShow.AddVisual(new DVCircle(new CircleProperties { Center = new Point(14, 30), Name = "C" }));
        view.ImageShow.AddVisual(selected);
        var selection = view.EditorContext.DrawEditorContext.SelectionVisual;
        selection.SetRender(selected);
        var snapshot = DisplayMetrologyEditorTool.WithCanvasPois(view.EditorContext, new());
        Assert.Equal(new TrailingWidthPoi(90, 36, "R"), Assert.Single(snapshot.PoiPoints!));
        selection.ClearRender();
        Assert.Equal(2, DisplayMetrologyEditorTool.WithCanvasPois(view.EditorContext, new()).PoiPoints!.Length);
    });

    [Fact]
    public void TrailingWidthReadsNamedTemplatePointAndLeftTopRectangleCenters() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        view.SetImageSource(new WriteableBitmap(180, 120, 96, 96, PixelFormats.Gray8, null), false, false);
        PoiOverlayRenderer.Add(view, new PoiPoint(4, 0, "Point A", PoiShape.Point, 80, 30, 0, 0));
        PoiOverlayRenderer.Add(view, new PoiPoint(2, 0, "Block B", PoiShape.LeftTopRect, 15, 55, 10, 20));
        var snapshot = DisplayMetrologyEditorTool.WithCanvasPois(view.EditorContext, new());
        Assert.Equal(new[] { new TrailingWidthPoi(80, 30, "Point A"), new TrailingWidthPoi(20, 65, "Block B") }, snapshot.PoiPoints);
    });

    [Fact]
    public void CrossDetectionSharesPatternSettingsButKeepsEachViewsCalibration() => WpfTestHost.Invoke(() =>
    {
        var previous = ConfigService.Instance;
        try
        {
            var settings = new ConfigHandler { IsAutoSave = false };
            TestEnvironment.SetConfig(settings);
            using var view = CalibratedRawDisplayTests.CreateView();
            view.SetImageSource(new WriteableBitmap(20, 20, 96, 96, PixelFormats.Gray8, null), false, false);
            var context = view.EditorContext;
            view.IEditorToolFactory.IIEditorToolContextMenus =
                [new AlgorithmsContextMenu(context.ProcessingContext), new CMFindCrossLocal(context.ProcessingContext, context.DrawEditorContext)];
            var action = new ImageContextMenuComposer(context).GetAnalysisActions().Single(a => a.Provider is CMFindCrossLocal);
            var session = new AnalysisWorkbenchSession();
            FindCrossImageViewOptions Options() => Assert.IsType<FindCrossImageViewOptions>(session.GetDraft(action));
            Options().FocusLengthMillimeters = 18;
            LocalAlgorithmPreferences.Current.Commit(new FindCrossImageViewOptions
            {
                AngleToleranceDegrees = 6, FocusLengthMillimeters = 50, DistortionFxPixels = 2000
            });
            Assert.Equal(6, Options().AngleToleranceDegrees);
            Assert.Equal(18, Options().FocusLengthMillimeters);
            ImageViewPreferences.Flush();
            settings.LoadConfigs();
            var reopened = Assert.IsType<FindCrossImageViewOptions>(new AnalysisWorkbenchSession().GetDraft(action));
            Assert.Equal(6, reopened.AngleToleranceDegrees);
            Assert.Equal(new FindCrossImageViewOptions().FocusLengthMillimeters, reopened.FocusLengthMillimeters);
            Assert.Equal(0, reopened.DistortionFxPixels);
        }
        finally { TestEnvironment.SetConfig(previous); }
    });

    [Fact]
    public void PickingAnAlgorithmSynchronizesOpenViewsButAutomaticSearchMatchesStayLocal() => WpfTestHost.Invoke(() =>
    {
        var previous = ConfigService.Instance;
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        try
        {
            var settings = new ConfigHandler { IsAutoSave = false };
            TestEnvironment.SetConfig(settings);
            foreach (var resource in theme) Application.Current.Resources.MergedDictionaries.Add(resource);
            using var first = CalibratedRawDisplayTests.CreateView();
            using var second = CalibratedRawDisplayTests.CreateView();
            first.ConfigurationCode = "Camera:A";
            foreach (var view in new[] { first, second })
            {
                view.IEditorToolFactory.IIEditorToolContextMenus = [new AlgorithmsContextMenu(view.EditorContext.ProcessingContext)];
                view.SetImageSource(new WriteableBitmap(20, 20, 96, 96, PixelFormats.Gray8, null), false, false);
            }
            using var a = new AnalysisWorkbenchPanel(first.EditorContext, new());
            using var b = new AnalysisWorkbenchPanel(second.EditorContext, new());
            a.ProcessingModeButton.IsChecked = true;
            Assert.True(b.ProcessingModeButton.IsChecked);
            var row = a.Library.Children.OfType<DockPanel>().Single(r => r.Children.OfType<Button>().Any(x => x.Tag as string == "Threshold"));
            row.Children.OfType<Button>().Single(x => x.Tag as string == "Threshold").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var chosen = a.AlgorithmTitle.Text;
            Assert.Equal(chosen, b.AlgorithmTitle.Text);
            a.SearchBox.Text = "GaussianBlur";
            Assert.NotEqual(chosen, a.AlgorithmTitle.Text);
            Assert.Equal(chosen, b.AlgorithmTitle.Text);
            a.SearchBox.Clear();
            Assert.Equal(chosen, a.AlgorithmTitle.Text);
            b.AnalysisModeButton.IsChecked = true;
            Assert.True(a.AnalysisModeButton.IsChecked);
            b.ProcessingModeButton.IsChecked = true;
            settings.LoadConfigs();
            using var reopened = new AnalysisWorkbenchPanel(first.EditorContext, new());
            Assert.Equal(chosen, reopened.AlgorithmTitle.Text);
        }
        finally
        {
            foreach (var resource in theme) Application.Current.Resources.MergedDictionaries.Remove(resource);
            TestEnvironment.SetConfig(previous);
        }
    });

    [Fact]
    public Task ConfirmedStripeParametersRestoreWithoutReplacingAnotherViewsEdits() => WpfTestHost.Invoke<Task>(async () =>
    {
        var previous = ConfigService.Instance;
        try
        {
            var settings = new ConfigHandler { IsAutoSave = false };
            TestEnvironment.SetConfig(settings);
            using var view = CalibratedRawDisplayTests.CreateView();
            var bitmap = new WriteableBitmap(32, 24, 96, 96, PixelFormats.Gray8, null);
            bitmap.WritePixels(new Int32Rect(0, 0, 32, 24), Enumerable.Range(0, 32 * 24).Select(i => (byte)(i % 2 == 0 ? 40 : 200)).ToArray(), 32, 0);
            view.SetImageSource(bitmap, false, false);
            var context = view.EditorContext;
            view.IEditorToolFactory.IIEditorToolContextMenus = [new AlgorithmsContextMenu(context.ProcessingContext), new CMStripeMtf(context)];
            var stripe = new ImageContextMenuComposer(context).GetAnalysisActions().Single(a => a.Provider is CMStripeMtf);
            StripeMtfParameters Options(AnalysisWorkbenchSession session) => Assert.IsType<StripeMtfParameters>(session.GetDraft(stripe));
            var idle = new AnalysisWorkbenchSession();
            var editing = new AnalysisWorkbenchSession();
            Assert.Equal(StripeMtfMethod.PeriodProfile, Options(idle).Method);
            Options(editing).Method = StripeMtfMethod.TrimmedExtrema;
            await StripeMtfImageViewRunner.RunCurrentAsync(context, new StripeMtfParameters
            {
                Pattern = StripeMtfPattern.Vertical, Method = StripeMtfMethod.TailMean, TailRatio = 0.2
            }, (text, error, _, _) => Assert.False(error, text));
            Assert.Equal(StripeMtfMethod.TrimmedExtrema, Options(editing).Method);
            Assert.Equal(StripeMtfMethod.TailMean, Options(idle).Method);
            ImageViewPreferences.Flush();
            settings.LoadConfigs();
            var reopened = Options(new());
            Assert.Equal(StripeMtfPattern.Vertical, reopened.Pattern);
            Assert.Equal(0.2, reopened.TailRatio);
            Assert.Equal(StripeMtfMethod.TailMean, reopened.Method);
        }
        finally { TestEnvironment.SetConfig(previous); }
    });

    [Fact]
    public void NewWorkbenchesStartInAnalysisAndRestoreTheLastSelectedModeAndSeparateFavorites() => WpfTestHost.Invoke(() =>
    {
        var previous = ConfigService.Instance;
        try
        {
            var settings = new ConfigHandler { IsAutoSave = false };
            TestEnvironment.SetConfig(settings);
            using var view = CalibratedRawDisplayTests.CreateView();
            var advanced = new AnalysisWorkbenchSession { Favorites = ["SFR"] };
            new AnalysisWorkbenchSession(WorkbenchMode.Processing).Favorites = ["Threshold"];
            new AnalysisWorkbenchSession(WorkbenchMode.Service).Favorites = ["service-item"];
            using (var panel = new AnalysisWorkbenchPanel(view.EditorContext, advanced))
            {
                Assert.True(panel.AnalysisModeButton.IsChecked);
                panel.ProcessingModeButton.IsChecked = true;
                panel.SearchBox.Text = "threshold";
                panel.ServiceModeButton.IsChecked = true;
                Assert.Empty(panel.SearchBox.Text);
                panel.SearchBox.Text = "MTF";
                panel.ProcessingModeButton.IsChecked = true;
                Assert.Equal("threshold", panel.SearchBox.Text);
                panel.ServiceModeButton.IsChecked = true;
                Assert.Equal("MTF", panel.SearchBox.Text);
            }

            // No application-wide save here. Switching the mode must persist the selection itself.
            settings.LoadConfigs();
            using (var panel = new AnalysisWorkbenchPanel(view.EditorContext, new()))
            {
                Assert.True(panel.ServiceModeButton.IsChecked);
                Assert.Equal("SFR", Assert.Single(new AnalysisWorkbenchSession().Favorites));
                Assert.Equal("Threshold", Assert.Single(new AnalysisWorkbenchSession(WorkbenchMode.Processing).Favorites));
                Assert.Equal("service-item", Assert.Single(new AnalysisWorkbenchSession(WorkbenchMode.Service).Favorites));
                panel.ProcessingModeButton.IsChecked = true;
            }
            settings.LoadConfigs();
            using var reopened = new AnalysisWorkbenchPanel(view.EditorContext, new());
            Assert.True(reopened.ProcessingModeButton.IsChecked);
        }
        finally
        {
            TestEnvironment.SetConfig(previous);
        }
    });

    private sealed class PendingOpen : IAsyncImageOpen
    {
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long? GetCachedFileLength(string filePath) => 1;
        public void OpenImage(EditorContext context, string? filePath) => throw new NotSupportedException();
        public Task OpenImageAsync(EditorContext context, string? filePath, CancellationToken cancellationToken = default) => Completion.Task;
    }

    [Fact]
    public Task PendingOrFailedReplacementCannotPairTheNewFileWithPreviousPixels() => WpfTestHost.Invoke<Task>(async () =>
    {
        var previous = ConfigService.Instance;
        var host = new Window { ShowActivated = false, ShowInTaskbar = false, Opacity = 0, Width = 600, Height = 640 };
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            foreach (var resource in theme) Application.Current.Resources.MergedDictionaries.Add(resource);
            using var view = CalibratedRawDisplayTests.CreateView();
            var original = new WriteableBitmap(48, 32, 120, 96, PixelFormats.Gray8, null);
            view.SetImageSource(original, false, false);
            var context = view.EditorContext;
            var service = new DisplayAlgorithmImageContextMenu(context);
            var fov = new CMFovV2(context);
            view.IEditorToolFactory.IIEditorToolContextMenus = [new AlgorithmsContextMenu(context.ProcessingContext), service, fov];
            using var panel = new AnalysisWorkbenchPanel(context, new());
            host.Content = new Grid { Children = { view, panel } };
            host.Show();
            host.UpdateLayout();
            panel.AnalysisModeButton.IsChecked = true;
            var action = new ImageContextMenuComposer(context).GetAnalysisActions(WorkbenchMode.Analysis).First(a => a.CanExecute());
            Assert.True(panel.RunButton.IsEnabled);
            var before = fov.CreateWorkbenchEditor("FOV2.Local")!;
            var opener = new PendingOpen();
            view.IEditorToolFactory.IImageOpens[".hold"] = opener;
            Assert.True(view.TryOpenImage(Path.Combine(Path.GetTempPath(), "not-ready.hold")));
            Assert.Same(original, view.ViewBitmapSource);
            Assert.Same(opener, context.IImageOpen);
            Assert.EndsWith("not-ready.hold", context.Config.FilePath);
            bool hasCommandsWhilePending = service.GetContextMenuItems().Count != 0;
            bool canUseOldCalibration = before.IsCurrent();
            bool canRunWhilePending = panel.RunButton.IsEnabled || action.CanExecute();
            string pendingHint = panel.StatusText.Text;
            opener.Completion.SetException(new InvalidDataException("Test decode failed."));
            await Assert.ThrowsAsync<InvalidDataException>(() => view.ImageOpenCompletion);
            Assert.False(hasCommandsWhilePending);
            Assert.False(canUseOldCalibration);
            Assert.False(canRunWhilePending);
            Assert.False(panel.RunButton.IsEnabled);
            Assert.DoesNotContain("not-ready.hold", panel.SourceText.Text);
            Assert.Equal(ColorVision.ImageEditor.Properties.Resources.ResourceManager.GetString("新图尚未载入，仍显示上一张。"), pendingHint);
            Assert.Empty(service.GetContextMenuItems());
            Assert.False(fov.CreateWorkbenchEditor("FOV2.Local")!.IsCurrent());
            view.ReleaseImageContent();
            view.SetImageSource(new WriteableBitmap(64, 64, 96, 96, PixelFormats.Gray8, null), false, false);
            panel.Refresh();
            Assert.True(panel.RunButton.IsEnabled);
            Assert.Contains("64 × 64", panel.SourceText.Text);
            Assert.True(fov.CreateWorkbenchEditor("FOV2.Local")!.IsCurrent());
        }
        finally
        {
            host.Close();
            foreach (var resource in theme) Application.Current.Resources.MergedDictionaries.Remove(resource);
            TestEnvironment.SetConfig(previous);
        }
    });

    [Fact]
    public Task ServiceCommandsFollowTheOpenFileAndStayOutOfBothLocalCatalogs() => WpfTestHost.Invoke<Task>(async () =>
    {
        string first = Path.Combine(Path.GetTempPath(), $"workbench-{Guid.NewGuid():N}.png");
        string second = Path.ChangeExtension(first, "next.png");
        var previous = ConfigService.Instance;
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            foreach (var resource in theme) Application.Current.Resources.MergedDictionaries.Add(resource);
            using var view = CalibratedRawDisplayTests.CreateView();
            var context = view.EditorContext;
            var service = new DisplayAlgorithmImageContextMenu(context);
            view.IEditorToolFactory.IIEditorToolContextMenus = [new AlgorithmsContextMenu(context.ProcessingContext), service];
            var menus = new ImageContextMenuComposer(context);
            var bitmap = new WriteableBitmap(12, 8, 96, 96, PixelFormats.Gray8, null);
            view.SetImageSource(bitmap, false, false);
            Assert.Empty(menus.GetAnalysisActions(WorkbenchMode.Service));

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(first)) encoder.Save(stream);
            File.Copy(first, second);
            Assert.True(view.TryOpenImage(first));
            await view.ImageOpenCompletion;
            using var panel = new AnalysisWorkbenchPanel(context, new());
            panel.ServiceModeButton.IsChecked = true;
            Assert.Equal(Path.GetFileName(first), panel.ScopeText.Text);

            var mtf = Assert.Single(DisplayAlgorithmManager.GetInstance().AlgorithmMetas, m => m.Type == typeof(AlgorithmMTF2));
            var commands = menus.GetAnalysisActions(WorkbenchMode.Service);
            var old = Assert.Single(commands, action => action.Title == mtf.DisplayName && action.Group == mtf.Group);
            Assert.True(old.CanExecute());
            Assert.All(commands, action => Assert.Same(service, action.Provider));
            foreach (var mode in new[] { WorkbenchMode.Processing, WorkbenchMode.Analysis })
            {
                var local = menus.GetAnalysisActions(mode);
                Assert.NotEmpty(local);
                Assert.DoesNotContain(local, action => action.Provider == service);
            }

            Assert.True(view.TryOpenImage(second));
            await view.ImageOpenCompletion;
            panel.Refresh();
            Assert.Equal(Path.GetFileName(second), panel.ScopeText.Text);
            Assert.False(old.CanExecute());
            var current = Assert.Single(menus.GetAnalysisActions(WorkbenchMode.Service), action => action.Id == old.Id);
            Assert.True(current.CanExecute());
        }
        finally
        {
            foreach (var resource in theme) Application.Current.Resources.MergedDictionaries.Remove(resource);
            TestEnvironment.SetConfig(previous);
            File.Delete(first);
            File.Delete(second);
        }
    });
}
