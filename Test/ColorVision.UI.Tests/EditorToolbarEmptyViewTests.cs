using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Cie;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.EditorTools.Filters;
using ColorVision.ImageEditor.EditorTools.Histogram;
using ColorVision.ImageEditor.EditorTools.PseudoColor;
using ColorVision.ImageEditor.EditorTools.ThreeD;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class EditorToolbarEmptyViewTests
{
    [Fact]
    public void FirstColorFrameAfterToolbarRefreshMeasuresCachedPseudoColorWithoutReopening() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        var editor = view.EditorContext;
        factory.IEditorTools.Add(new CieDiagramEditorTool(editor));
        factory.IEditorTools.Add(new HistogramEditorTool(editor.DrawEditorContext));
        factory.IEditorTools.Add(new AnalysisWorkbenchTool(editor));
        factory.IEditorTools.Add(new View3DEditorTool(editor.DrawEditorContext));
        factory.IEditorTools.Add(new DisplayShaderFilterEditorTool(editor));
        factory.IEditorTools.Add(new PseudoColorEditorTool(editor));
        factory.RefreshToolBars();
        var toolbar = view.GetRegionToolBar(ToolBarLocal.Right)!;
        using var host = new HwndSource(new HwndSourceParameters("First frame toolbar", 900, 620)
        {
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x08000080
        }) { RootVisual = view };
        Layout(620);
        var control = Assert.Single(toolbar.Items.OfType<PseudoColorToolControl>());
        Assert.Equal(Visibility.Collapsed, control.Visibility);

        // Match the camera preview. The first frame arrives before the refreshed toolbar is laid out.
        factory.ApplyImageOpenTools(null);
        view.SetImageSource(new WriteableBitmap(360, 240, 96, 96, PixelFormats.Bgr24, null), false, false);
        Layout(620);
        Assert.Same(control, Assert.Single(toolbar.Items.OfType<PseudoColorToolControl>()));
        Assert.False(toolbar.HasOverflowItems);
        Assert.Equal(Visibility.Visible, control.Visibility);
        Assert.True(control.DesiredSize.Height > 0 && control.ActualHeight > 0);

        Layout(180);
        Assert.True(toolbar.HasOverflowItems);
        Assert.True(ToolBar.GetIsOverflowItem(control));
        Layout(620);
        Assert.False(ToolBar.GetIsOverflowItem(control));
        Assert.True(control.ActualHeight > 0);

        void Layout(double height)
        {
            view.Measure(new Size(900, height));
            view.Arrange(new Rect(0, 0, 900, height));
            view.UpdateLayout();
            view.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            view.UpdateLayout();
        }
    });

    [Fact]
    public void RightToolbarFollowsImageChangesAndKeepsExistingEmptyViewRules() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        var editor = view.EditorContext;
        var cie = new CieDiagramEditorTool(editor);
        var histogram = new HistogramEditorTool(editor.DrawEditorContext);
        var analysis = new AnalysisWorkbenchTool(editor);
        var pseudo = new PseudoColorEditorTool(editor);
        foreach (var tool in new IEditorTool[] { cie, histogram, analysis, pseudo }) factory.IEditorTools.Add(tool);
        factory.RefreshToolBars();
        var toolbar = view.GetRegionToolBar(ToolBarLocal.Right)!;

        Check(hasImage: false);
        view.SetImageSource(new WriteableBitmap(32, 24, 96, 96, PixelFormats.Gray8, null), false, false);
        Check(hasImage: true);
        view.Clear();
        Check(hasImage: false);

        Button ButtonFor(IEditorTool tool) => toolbar.Items.OfType<Button>().Single(b => b.Command == tool.Command);
        void Check(bool hasImage)
        {
            Assert.True(ButtonFor(cie).IsEnabled);
            Assert.Equal(Visibility.Visible, ButtonFor(cie).Visibility);
            Assert.Equal(hasImage, ButtonFor(histogram).IsEnabled);
            Assert.Equal(Visibility.Visible, ButtonFor(histogram).Visibility);
            var pseudoControl = Assert.Single(toolbar.Items.OfType<PseudoColorToolControl>());
            foreach (var control in new UIElement[] { ButtonFor(analysis), pseudoControl })
            {
                Assert.Equal(hasImage, control.IsEnabled);
                Assert.Equal(hasImage ? Visibility.Visible : Visibility.Collapsed, control.Visibility);
            }
        }
    });

    [Fact]
    public void RefreshDetachesOnlyTheBindingsItInstalled() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        using var analysis = new AnalysisWorkbenchTool(view.EditorContext);
        using var pseudo = new PseudoColorEditorTool(view.EditorContext);
        var factory = view.IEditorToolFactory;
        factory.IEditorTools.Add(analysis);
        factory.IEditorTools.Add(pseudo);
        factory.RefreshToolBars();
        var toolbar = view.GetRegionToolBar(ToolBarLocal.Right)!;
        var button = Assert.Single(toolbar.Items.OfType<Button>());
        var control = Assert.Single(toolbar.Items.OfType<PseudoColorToolControl>());
        var visibility = new Binding(nameof(UIElement.Visibility)) { Source = view.ImageShow };
        var enabled = new Binding(nameof(UIElement.IsEnabled)) { Source = view.ImageShow };
        control.SetBinding(UIElement.VisibilityProperty, visibility);
        control.SetBinding(UIElement.IsEnabledProperty, enabled);

        factory.IEditorTools.Clear();
        factory.RefreshToolBars();
        Assert.False(BindingOperations.IsDataBound(button, UIElement.VisibilityProperty));
        Assert.False(BindingOperations.IsDataBound(button, UIElement.IsEnabledProperty));
        Assert.Same(visibility, BindingOperations.GetBinding(control, UIElement.VisibilityProperty));
        Assert.Same(enabled, BindingOperations.GetBinding(control, UIElement.IsEnabledProperty));
    });
}
