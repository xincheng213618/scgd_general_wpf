using ColorVision.Common.MVVM;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Tooling;
using ColorVision.UI.Menus;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class AnalysisActionTests
{
    [Fact]
    public void StandardProjectionIncludesDedicatedAndCatalogToolsWithoutTouchingTheOpenMenu()
    {
        WpfTestHost.Invoke(() =>
        {
            using ImageView view = CalibratedRawDisplayTests.CreateView();
            ImageContextMenuComposer composer = new(view.EditorContext);
            Assert.Empty(composer.GetAnalysisActions());
            Assert.Empty(composer.GetAnalysisActions(WorkbenchMode.Processing));
            LoadImage(view);
            object existingItem = new();
            view.EditorContext.ContextMenu.Items.Add(existingItem);

            var actions = composer.GetAnalysisActions();
            Assert.Contains(actions, item => item.Id == "FindCrossLocal");
            Assert.Contains(actions, item => item.Id == "FindLuminousAreaCorner");
            Assert.Contains(actions, item => item.Id == "StripeMtf.Local");
            Assert.Contains(actions, item => item.Id == "RoiStatisticsRectangle");
            Assert.DoesNotContain(actions, item => item.Id is "RoiStatistics" or "FrequencySpectrum" or "MoireAnalysis"
                or "InvertImage" or "BatchImageProcessing" or "OpenImage");
            var processing = composer.GetAnalysisActions(WorkbenchMode.Processing);
            Assert.Contains(processing, item => item.Id == "BatchImageProcessing");
            Assert.Contains(processing, item => item.Id == "InvertImage");
            Assert.DoesNotContain(processing, item => item.Id is "WhiteBalance" or "FindCrossLocal" or "RoiStatisticsRectangle");
            Assert.Equal(actions.Select(a => a.Id), composer.GetAnalysisActions(WorkbenchMode.Analysis).Select(a => a.Id));
            Assert.Same(existingItem, Assert.Single(view.EditorContext.ContextMenu.Items.Cast<object>()));

            view.SetImageSource(new WriteableBitmap(8, 8, 96, 96, PixelFormats.Bgr24, null), false, false);
            var colorActions = composer.GetAnalysisActions(WorkbenchMode.Processing);
            Assert.Contains(colorActions, item => item.Id == "WhiteBalance");
            view.Clear();
            Assert.Empty(composer.GetAnalysisActions(WorkbenchMode.Processing));
            Assert.All(colorActions, item => Assert.False(item.CanExecute()));
        });
    }

    [Fact]
    public void ProcessingPreservesTheActiveOpenersCommandsAndSkipsChecksInTheOtherMode() => WpfTestHost.Invoke(() =>
    {
        using ImageView view = CalibratedRawDisplayTests.CreateView();
        LoadImage(view);
        int runs = 0;
        var opener = new ProcessingOpener(new RelayCommand(_ => runs++));
        view.EditorContext.IImageOpen = opener;
        var providers = view.IEditorToolFactory.IIEditorToolContextMenus;
        providers.Clear();
        providers.Add(opener);
        providers.Add(new Contribution(
        [
            new() { GuidId = "AlgorithmsCall", Header = "分析测量" },
            new() { GuidId = "Probe", OwnerGuid = "AlgorithmsCall", Command = new RelayCommand(_ => { }, _ => throw new InvalidOperationException()) },
            new() { GuidId = "Algorithms", Header = "图像处理" },
            new() { GuidId = "Filters", OwnerGuid = "Algorithms", Header = "滤波" },
            new() { GuidId = "Hidden", OwnerGuid = "Filters", Command = new RelayCommand(_ => runs++), Visibility = Visibility.Collapsed },
            new() { GuidId = "Disabled", OwnerGuid = "Filters", Command = new RelayCommand(_ => runs++, _ => false) },
            new() { GuidId = "Later", OwnerGuid = "Filters", Order = 2, Header = "后处理", Command = new RelayCommand(_ => runs++) }
        ]));

        var actions = new ImageContextMenuComposer(view.EditorContext).GetAnalysisActions(WorkbenchMode.Processing);
        Assert.Equal(new[] { "opener.filter", "Later" }, actions.Select(a => a.Id));
        Assert.Same(opener, actions[0].Provider);
        Assert.Equal("滤波", actions[0].Group);
        Assert.Equal(0, runs);
        actions[0].Execute();
        Assert.Equal(1, runs);
    });

    [Fact]
    public void NestedActionsFollowVisibleMenuOrderAndRecheckCommandsAgainstTheirImageView()
    {
        WpfTestHost.Invoke(() =>
        {
            using ImageView view = CalibratedRawDisplayTests.CreateView();
            LoadImage(view);
            bool enabled = true;
            int runs = 0;
            RelayCommand command = new(_ => runs++, _ => enabled);
            RoutedCommand routed = new();
            view.CommandBindings.Add(new CommandBinding(routed, (_, _) => runs++, (_, e) => e.CanExecute = enabled));
            var providers = view.IEditorToolFactory.IIEditorToolContextMenus;
            providers.Clear();
            providers.Add(new Contribution(
            [
                new() { GuidId = "Unrelated", Command = new RelayCommand(_ => { }, _ => throw new InvalidOperationException()) },
                new() { GuidId = "AlgorithmsCall", Header = "分析测量" },
                new() { GuidId = "Stats", OwnerGuid = "AlgorithmsCall", Header = "灰度与统计" },
                new() { GuidId = "Roi", OwnerGuid = "Stats", Header = "ROI 统计…" },
                new() { GuidId = "Circle", OwnerGuid = "Roi", Header = "圆形 ROI…", Order = 2, Command = routed },
                new() { GuidId = "Rect", OwnerGuid = "Roi", Header = "矩形 ROI...", Order = 1, Command = command },
                new() { GuidId = "Hidden", OwnerGuid = "Stats", Visibility = Visibility.Collapsed },
                new() { GuidId = "Child", OwnerGuid = "Hidden", Command = command },
                new() { GuidId = "Disabled", OwnerGuid = "Stats", Command = new RelayCommand(_ => { }, _ => false) }
            ]));
            ImageContextMenuComposer composer = new(view.EditorContext);
            var actions = composer.GetAnalysisActions();
            Assert.Equal(new[] { "Rect", "Circle" }, actions.Select(item => item.Id));
            Assert.Equal("ROI 统计 · 矩形 ROI", actions[0].Title);
            Assert.Equal("灰度与统计", actions[0].Group);
            Assert.True(actions[0].Matches("矩形 rOi"));
            Assert.True(actions[0].Matches("灰度 与统 计"));
            Assert.True(actions[0].Matches("RE ct"));
            Assert.True(actions[0].Matches("  "));
            Assert.False(actions[0].Matches("圆形"));

            Assert.Equal(0, runs);
            foreach (var action in actions) action.Execute();
            Assert.Equal(2, runs);
            enabled = false;
            Assert.Empty(composer.GetAnalysisActions());
            foreach (var action in actions) action.Execute();
            Assert.Equal(2, runs);
            enabled = true;
            view.Clear();
            Assert.Empty(composer.GetAnalysisActions());
            Assert.All(actions, action => Assert.False(action.CanExecute()));
        });
    }

    private static void LoadImage(ImageView view) => view.SetImageSource(
        new WriteableBitmap(8, 8, 96, 96, PixelFormats.Gray8, null),
        enableEditorImageServices: false, configureDefaultLayerController: false);

    private sealed class Contribution(List<MenuItemMetadata> entries) : IIEditorToolContextMenu
    {
        public List<MenuItemMetadata> GetContextMenuItems() => entries;
    }

    private sealed class ProcessingOpener(ICommand command) : IImageOpen, IIEditorToolContextMenu
    {
        public void OpenImage(EditorContext context, string? filePath) => throw new InvalidOperationException();
        public List<MenuItemMetadata> GetContextMenuItems() =>
            [new() { GuidId = "opener.filter", OwnerGuid = "Filters", Header = "自定义滤波", Command = command }];
    }
}
