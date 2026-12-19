using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Cie;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.Draw.Special;
using ColorVision.ImageEditor.EditorTools;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.EditorTools.AppCommand;
using ColorVision.ImageEditor.EditorTools.Filters;
using ColorVision.ImageEditor.EditorTools.Histogram;
using ColorVision.ImageEditor.EditorTools.PseudoColor;
using ColorVision.ImageEditor.EditorTools.ThreeD;
using ColorVision.ImageEditor.EditorTools.WindowTools;
using ColorVision.ImageEditor.EditorTools.Zoom;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class EditorToolbarEmptyViewTests
{
    [Fact]
    public void FloatingToolsOnlyTintTheBackgroundAndKeepFullPrecisionWhenEditing() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        using var host = new HwndSource(new HwndSourceParameters("Drawing inspector", 700, 400)
        {
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x08000080
        }) { RootVisual = view };
        view.SetImageSource(new WriteableBitmap(700, 400, 96, 96, PixelFormats.Gray8, null), false, false);
        view.ImageEditMode = true;
        var circle = new DVCircleText();
        circle.Attribute.Text = "Point_1";
        circle.Attribute.FontSize = 98.6597943;
        circle.Attribute.Radius = 780.7087123;
        view.EditorContext.SelectionVisual.SetRender(circle);
        Layout(view, 700, 400);

        var overlay = Assert.IsType<Border>(view.FindName("CompactInspectorOverlay"));
        Assert.Equal(Visibility.Visible, overlay.Visibility);
        Assert.Equal(0.1, Assert.IsType<Grid>(view.FindName("ZoomGrid")).Background.Opacity);
        Assert.Equal(0.85, overlay.Background.Opacity);
        Assert.Equal(1, overlay.Opacity);
        foreach (var region in new[] { ToolBarLocal.Top, ToolBarLocal.Left, ToolBarLocal.Right, ToolBarLocal.Draw })
        {
            var toolbar = view.GetRegionToolBar(region)!;
            Assert.Equal(0.85, toolbar.Background.Opacity);
            Assert.Equal(1, toolbar.Opacity);
        }

        var panel = Assert.IsType<WrapPanel>(overlay.Child);
        var fields = panel.Children.OfType<Border>().Select(b => b.Child).OfType<StackPanel>()
            .SelectMany(p => p.Children.OfType<TextBox>()).ToDictionary(t => t.GetBindingExpression(TextBox.TextProperty)!.ParentBinding.Path.Path);
        Assert.Equal("Point_1", fields[nameof(CircleTextProperties.Text)].Text);
        var radius = fields[nameof(CircleTextProperties.RadiusX)];
        var preview = Assert.IsType<TextBlock>(radius.Template.FindName("PreviewValue", radius));
        Assert.Equal("780.709", preview.Text);
        Assert.Equal("780.7087123", radius.Text);
        Assert.Equal(780.7087123, circle.Attribute.RadiusX);
        Assert.Equal(98.6597943, circle.Attribute.FontSize);
        double initialHeight = overlay.ActualHeight;
        Layout(view, 345, 400);
        Assert.True(overlay.ActualHeight > initialHeight && overlay.ActualWidth <= 345);
        radius.Text = "123.456789";
        Layout(view, 700, 400);
        Assert.Equal(initialHeight, overlay.ActualHeight);
        Assert.Equal(123.456789, circle.Attribute.RadiusX);
        Assert.Equal(780.7087123, circle.Attribute.RadiusY);
        Assert.Equal("123.457", preview.Text);
    });

    [Fact]
    public void SettingsSharesTheFileButtonsLayoutAndRemainsAvailableWithoutAnImage() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var editor = view.EditorContext;
        var settings = new ImageSettingsEditorTool(editor);
        var factory = view.IEditorToolFactory;
        foreach (var tool in new IEditorTool[]
        {
            new OpenImageEditorTool(editor), new SaveAsImageEditorTool(editor), new CloseImageEditorTool(editor), settings
        }) factory.IEditorTools.Add(tool);
        factory.RefreshToolBars();
        var toolbar = view.GetRegionToolBar(ToolBarLocal.Left)!;
        Layout(view, 700, 400);
        var buttons = toolbar.Items.OfType<Button>().ToArray();
        Assert.Equal(4, buttons.Length);
        Assert.Same(settings.Command, buttons[^1].Command);
        Assert.True(buttons[^1].IsEnabled);
        Assert.False(buttons[^2].IsEnabled);
        Assert.True(buttons[0].ActualWidth > 0);
        Assert.All(buttons, button =>
        {
            Assert.Equal(buttons[0].ActualWidth, button.ActualWidth);
            Assert.Equal(buttons[0].ActualHeight, button.ActualHeight);
            Assert.Equal(buttons[0].Padding, button.Padding);
            Assert.Same(buttons[0].Style, button.Style);
            Assert.NotNull(button.ContentTemplate);
            Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(button)));
        });
    });

    [Fact]
    public void TopToolbarKeepsZoomAndModeBindingsAcrossOverflowAndRefresh() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        var editor = view.EditorContext;
        var draw = editor.DrawEditorContext;
        var edit = new ImageEditModeEditorTool(editor);
        var ratio = new ZoomRatioEditorTool(draw);
        var zoomIn = new ZoomInEditorTool(draw);
        foreach (var tool in new IEditorTool[]
        {
            edit, new MouseMagnifierManager(draw), zoomIn, new ZoomOutEditorTool(draw),
            new ZoomUniformEditorTool(draw), ratio, new FullScreenEditorTool(editor), new ToolReferenceLine(draw)
        }) factory.IEditorTools.Add(tool);
        factory.RefreshToolBars();
        var toolbar = view.GetRegionToolBar(ToolBarLocal.Top)!;
        using var host = new HwndSource(new HwndSourceParameters("Image toolbar", 700, 400)
        {
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x08000080
        }) { RootVisual = view };
        Layout(view, 700, 400);
        var field = Assert.Single(toolbar.Items.OfType<TextBox>());
        Assert.False(field.IsEnabled);
        Assert.False(toolbar.HasOverflowItems);
        Assert.All(toolbar.Items.OfType<Control>().Where(c => c is not Separator),
            c => Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(c))));

        view.SetImageSource(new WriteableBitmap(350, 200, 96, 96, PixelFormats.Gray8, null), false, false);
        Layout(view, 700, 400);
        Assert.True(field.IsEnabled);
        double width = toolbar.ActualWidth;
        field.Text = "10";
        Layout(view, 700, 400);
        Assert.Equal(10, ratio.ZoomRatio, 6);
        Assert.Equal(width, toolbar.ActualWidth);
        var zoom = Assert.Single(toolbar.Items.OfType<Button>(), b => b.Command == zoomIn.Command);
        zoom.Command.Execute(null);
        Assert.Equal(12.5, ratio.ZoomRatio, 6);
        var toggle = Assert.Single(toolbar.Items.OfType<ToggleButton>(), b => b.DataContext == edit);
        toggle.IsChecked = true;
        Assert.True(view.ImageEditMode);

        Layout(view, 190, 400);
        Assert.True(toolbar.HasOverflowItems);
        factory.RefreshToolBars();
        Layout(view, 700, 400);
        Assert.False(toolbar.HasOverflowItems);
        Assert.Equal(2, toolbar.Items.OfType<Separator>().Count());
        Assert.True(Assert.Single(toolbar.Items.OfType<ToggleButton>(), b => b.DataContext == edit).IsChecked);
        Assert.Same(ratio, Assert.Single(toolbar.Items.OfType<TextBox>()).DataContext);
        view.Clear();
        Assert.False(Assert.Single(toolbar.Items.OfType<TextBox>()).IsEnabled);
    });

    private static ToolBar PopulateRightToolbar(ImageView view)
    {
        var factory = view.IEditorToolFactory;
        var editor = view.EditorContext;
        factory.IEditorTools.Add(new CieDiagramEditorTool(editor));
        factory.IEditorTools.Add(new HistogramEditorTool(editor.DrawEditorContext));
        factory.IEditorTools.Add(new AnalysisWorkbenchTool(editor));
        factory.IEditorTools.Add(new View3DEditorTool(editor.DrawEditorContext));
        factory.IEditorTools.Add(new DisplayShaderFilterEditorTool(editor));
        factory.IEditorTools.Add(new PseudoColorEditorTool(editor));
        factory.RefreshToolBars();
        return view.GetRegionToolBar(ToolBarLocal.Right)!;
    }

    [Fact]
    public void FirstColorFrameAfterToolbarRefreshMeasuresCachedPseudoColorWithoutReopening() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        var toolbar = PopulateRightToolbar(view);
        using var host = new HwndSource(new HwndSourceParameters("First frame toolbar", 900, 620)
        {
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x08000080
        }) { RootVisual = view };
        Layout(view, 900, 620);
        var control = Assert.Single(toolbar.Items.OfType<PseudoColorToolControl>());
        Assert.Equal(Visibility.Collapsed, control.Visibility);

        // Match the camera preview. The first frame arrives before the refreshed toolbar is laid out.
        factory.ApplyImageOpenTools(null);
        view.SetImageSource(new WriteableBitmap(360, 240, 96, 96, PixelFormats.Bgr24, null), false, false);
        Layout(view, 900, 620);
        Assert.Same(control, Assert.Single(toolbar.Items.OfType<PseudoColorToolControl>()));
        Assert.False(toolbar.HasOverflowItems);
        Assert.Equal(Visibility.Visible, control.Visibility);
        Assert.True(control.DesiredSize.Height > 0 && control.ActualHeight > 0);
        var toggle = Assert.IsType<ToggleButton>(control.FindName("EffectToggle"));
        var template = Assert.IsType<DataTemplate>(toggle.FindResource("ImageToolbar.Icon.PseudoColor"));
        Assert.Same(template, toggle.ContentTemplate);

        Layout(view, 900, 180);
        Assert.True(toolbar.HasOverflowItems);
        Assert.True(ToolBar.GetIsOverflowItem(control));
        Layout(view, 900, 620);
        Assert.False(ToolBar.GetIsOverflowItem(control));
        Assert.True(control.ActualHeight > 0);
        Assert.Same(template, toggle.ContentTemplate);
    });

    [Fact]
    public void WrappedInspectorLeavesTheSideToolbarAccessibleAndReleasesSpaceWhenHidden() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var toolbar = PopulateRightToolbar(view);
        using var host = new HwndSource(new HwndSourceParameters("Inspector and side tools", 900, 380)
        {
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x08000080
        }) { RootVisual = view };
        view.SetImageSource(new WriteableBitmap(360, 240, 96, 96, PixelFormats.Bgr24, null), false, false);
        view.ImageEditMode = true;
        view.EditorContext.SelectionVisual.SetRender(new DVCircleText());
        var inspector = Assert.IsType<Border>(view.FindName("CompactInspectorOverlay"));
        var control = Assert.Single(toolbar.Items.OfType<PseudoColorToolControl>());
        Layout(view, 224, 380);
        Assert.Equal(Visibility.Visible, inspector.Visibility);
        var scroll = Assert.IsType<ScrollViewer>(view.FindName("CompactInspectorScroll"));
        Assert.Equal(0, scroll.ScrollableHeight);
        Assert.True(toolbar.TranslatePoint(new Point(0, toolbar.ActualHeight), view).Y <= scroll.TranslatePoint(new Point(), view).Y);
        Assert.True(toolbar.HasOverflowItems);
        Assert.True(ToolBar.GetIsOverflowItem(control));
        // The test host uses WPF's own template. Check the actual item in the overflow popup
        // independently of the theme's name for the arrow.
        toolbar.IsOverflowOpen = true;
        try
        {
            Layout(view, 224, 380);
            var toggle = Assert.IsType<ToggleButton>(control.FindName("EffectToggle"));
            Assert.True(toggle.IsVisible && toggle.IsEnabled && toggle.ActualHeight > 0);
        }
        finally { toolbar.IsOverflowOpen = false; }

        Layout(view, 160, 260);
        Assert.True(scroll.ScrollableHeight > 0);
        Assert.True(toolbar.TranslatePoint(new Point(0, toolbar.ActualHeight), view).Y <= scroll.TranslatePoint(new Point(), view).Y);
        scroll.ScrollToBottom();
        Layout(view, 160, 260);
        Assert.True(scroll.VerticalOffset > 0);

        // A short but wide canvas has space beside the inspector. Leave the full toolbar there.
        Layout(view, 900, 260);
        Assert.Equal(0, scroll.ScrollableHeight);
        Assert.False(toolbar.HasOverflowItems);
        Assert.False(ToolBar.GetIsOverflowItem(control));
        Assert.Same(control, Assert.Single(toolbar.Items.OfType<PseudoColorToolControl>()));
        Layout(view, 224, 380);
        view.ImageEditMode = false;
        Layout(view, 224, 380);
        Assert.False(toolbar.HasOverflowItems);
        Assert.False(ToolBar.GetIsOverflowItem(control));
    });

    private static void Layout(ImageView view, double width, double height)
    {
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
        view.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        view.UpdateLayout();
    }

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
