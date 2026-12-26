using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.Draw.Polygon;
using ColorVision.ImageEditor.EditorTools.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImageProfile;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.Themes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class WorkbenchProfileDrawingTests
{
    [Fact]
    public Task PolygonProfileUsesTheOriginalPointsAndClosureOnEachOpen() => WpfTestHost.Invoke<Task>(async () =>
    {
        var previous = ConfigService.Instance;
        var resources = new ResourceDictionary();
        foreach (var uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
            resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) });
        resources[typeof(AnalysisWorkbenchWindow)] = new Style(typeof(AnalysisWorkbenchWindow))
        {
            Setters = { new Setter(Window.ShowActivatedProperty, false), new Setter(UIElement.OpacityProperty, 0.0) }
        };
        var host = new Window { Width = 590, Height = 540, ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
        try
        {
            Application.Current.Resources.MergedDictionaries.Add(resources);
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            using var view = CalibratedRawDisplayTests.CreateViewWithTools();
            view.SetImageSource(new WriteableBitmap(128, 96, 144, 192, PixelFormats.Gray8, null), false, false);
            var context = view.EditorContext;
            using var tool = view.IEditorToolFactory.IEditorTools.OfType<AnalysisWorkbenchTool>().Any() ? null : new AnalysisWorkbenchTool(context);
            view.IEditorToolFactory.IIEditorToolContextMenus =
            [
                new AlgorithmsContextMenu(context.ProcessingContext),
                new ImageProfileContextMenu(context.ProcessingContext, context.DrawEditorContext)
            ];
            host.Content = view;
            host.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var polygon = new DVPolygon(new PolygonProperties { Points = [new(10, 10), new(30, 10), new(30, 25), new(10, 25)] });
            view.ImageShow.AddVisual(polygon);
            var menu = new DVPolygonDVContextMenu(context.ProcessingContext, context.DrawEditorContext, context.DrawCanvas);
            // Each side is 30 pixels at these unequal DPIs. Only an open path samples both endpoints.
            foreach (var (closed, length, samples) in new[] { (true, 120, 120), (false, 90, 91) })
            {
                polygon.Points[0] = new Point(10, 10);
                polygon.IsComple = closed;
                var profile = Assert.Single(menu.GetContextMenuItems(polygon), item => !item.IsCheckable);
                profile.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var window = Assert.Single(host.OwnedWindows.OfType<AnalysisWorkbenchWindow>());
                var panel = Assert.IsType<AnalysisWorkbenchPanel>(window.Content);
                Assert.True(panel.AnalysisModeButton.IsChecked);
                Assert.Contains("4", panel.RegionText.Text);
                polygon.Points[0] = new Point(25, 10);
                Assert.True(panel.RunButton.IsEnabled, panel.StatusText.Text);
                panel.RunButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (!panel.RunButton.IsEnabled) await Task.Delay(10, limit.Token);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Contains($"{samples} sample", panel.ResultText.Text);
                Assert.Contains($"{length} px", panel.ResultText.Text);
            }
        }
        finally
        {
            host.Close();
            Application.Current.Resources.MergedDictionaries.Remove(resources);
            TestEnvironment.SetConfig(previous);
        }
    });
}
