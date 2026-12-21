using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.ImageEditor.EditorTools.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using ColorVision.Themes;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class AnalysisWorkbenchModeTests
{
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
