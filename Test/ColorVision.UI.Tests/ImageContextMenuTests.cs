using ColorVision.Common.MVVM;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools;
using ColorVision.ImageEditor.EditorTools.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.EditorTools.AppCommand;
using ColorVision.ImageEditor.Tooling;
using ColorVision.UI.Menus;
using System.Runtime.CompilerServices;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class ImageContextMenuTests
{
    [Fact]
    public void CanvasOffersBatchWhenEmptyAndOneWorkbenchCommandWhenLoaded() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var editor = view.EditorContext;
        using var workbench = new AnalysisWorkbenchTool(editor);
        view.IEditorToolFactory.IEditorTools.Add(workbench);
        var extension = new MixedExtension<int>();
        view.IEditorToolFactory.IIEditorToolContextMenus =
        [
            new AlgorithmsContextMenu(editor.ProcessingContext),
            new BitmapScalingEditorToolContextMenu(editor.DrawEditorContext),
            new ImageViewSettingsEditorToolContextMenu(editor),
            extension
        ];

        string?[] OpenMenu()
        {
            // WPF has no public ContextMenuEventArgs constructor. Raise the real event without moving the mouse.
            var opening = (ContextMenuEventArgs)RuntimeHelpers.GetUninitializedObject(typeof(ContextMenuEventArgs));
            opening.RoutedEvent = ContextMenuService.ContextMenuOpeningEvent;
            editor.Zoombox.RaiseEvent(opening);
            return editor.ContextMenu.Items.OfType<MenuItem>().Select(item => Assert.IsType<MenuItemMetadata>(item.Tag).GuidId).ToArray();
        }

        var empty = OpenMenu();
        Assert.Contains("BatchImageProcessing", empty);
        Assert.Contains("ImageViewSettings", empty);
        Assert.DoesNotContain("AnalysisWorkbench", empty);
        Assert.DoesNotContain("Extension.Action", empty);
        view.SetImageSource(new WriteableBitmap(16, 16, 96, 96, PixelFormats.Gray8, null), false, false);
        var loaded = OpenMenu();
        Assert.Contains("Extension.Action", loaded);
        Assert.Contains("BitmapScalingMode", loaded);
        Assert.Contains("AnalysisWorkbench", loaded);
        Assert.Contains("GrayGainCurve", loaded);
        Assert.Contains("ImageViewSettings", loaded);
        Assert.DoesNotContain("BatchImageProcessing", loaded);
        Assert.DoesNotContain("Extension.Measure", loaded);
        Assert.DoesNotContain("Extension.Probe", loaded);
        var shortcut = Assert.Single(editor.ContextMenu.Items.OfType<MenuItem>(), item => item.Command == workbench.Command);
        Assert.Equal(DisplayText.Get("算法工作台"), shortcut.Header);
        Assert.False(shortcut.HasItems);

        var catalog = new ImageContextMenuComposer(editor);
        Assert.Contains(catalog.GetAnalysisActions(WorkbenchMode.Processing), action => action.Id == "BatchImageProcessing");
        Assert.Contains(catalog.GetAnalysisActions(), action => action.Provider == extension && action.Id == "Extension.Measure");
        var service = Assert.Single(catalog.GetAnalysisActions(WorkbenchMode.Service), action => action.Provider == extension);
        Assert.True(service.Matches("service probe"));
        Assert.True(service.CanExecute());
        service.Execute();
        Assert.True(extension.Ran);

        view.IEditorToolFactory.IEditorTools.Remove(workbench);
        Assert.DoesNotContain("AnalysisWorkbench", OpenMenu());
    });

    // Use a closed generic here so automatic extension discovery in other tests cannot load this provider.
    private sealed class MixedExtension<T> : IIEditorToolContextMenu
    {
        internal bool Ran { get; private set; }

        public List<MenuItemMetadata> GetContextMenuItems() =>
        [
            new() { GuidId = "Extension.Action", Header = "Extension", Command = new RelayCommand(_ => { }) },
            new() { OwnerGuid = AlgorithmMenuGroups.Localization.Id, GuidId = "Extension.Measure", Header = "Measure", Command = new RelayCommand(_ => { }) },
            new() { GuidId = AlgorithmMenuGroups.ServiceRootId, Header = "Service" },
            new() { OwnerGuid = AlgorithmMenuGroups.ServiceRootId, GuidId = "Extension.Probe", Header = "Service probe", Command = new RelayCommand(_ => Ran = true) }
        ];
    }
}
