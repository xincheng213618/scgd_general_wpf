using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Cie;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.EditorTools.Histogram;
using ColorVision.ImageEditor.EditorTools.PseudoColor;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class EditorToolbarEmptyViewTests
{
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
