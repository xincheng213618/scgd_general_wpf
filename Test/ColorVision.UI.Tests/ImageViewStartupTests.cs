using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw.Special;
using ColorVision.ImageEditor.EditorTools.Filters;
using ColorVision.ImageEditor.EditorTools.PseudoColor;
using ColorVision.ImageEditor.Presentation;
using ColorVision.ImageEditor.Presentation.PseudoColor;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class ImageViewStartupTests
{
    [Fact]
    public void ReferenceLineReadsTheCurrentProfileOnFirstUseAndTracksLaterSwitches() => WithView(view =>
    {
        var tool = Assert.IsType<ToolReferenceLine>(view.IEditorToolFactory.GetIEditorTool<ToolReferenceLine>());
        Assert.True(view.TrySaveProfileOptions(ToolReferenceLine.ProfileToolId, new { Angle = 12 }, out string error), error);
        view.ConfigurationCode = "camera-a";
        Assert.True(view.TrySaveProfileOptions(ToolReferenceLine.ProfileToolId, new { Angle = 37 }, out error), error);
        view.SetImageSource(new WriteableBitmap(24, 12, 96, 96, PixelFormats.Gray8, null), false, false);
        tool.IsChecked = true;
        var line = tool.ReferenceLine;
        Assert.Equal(37, line.Attribute.Angle);
        Assert.NotNull(line.EditProfile);
        Assert.True(view.EditorContext.DrawCanvas.ContainsVisual(line));
        line.IsLMouseDown = true;
        view.ConfigurationCode = "camera-b";
        Assert.Same(line, tool.ReferenceLine);
        Assert.Equal(12, line.Attribute.Angle);
        Assert.False(line.IsLMouseDown);
        tool.Dispose();
        Assert.Null(line.EditProfile);
        Assert.False(view.EditorContext.DrawCanvas.ContainsVisual(line));
    });

    [Fact]
    public void FilterMenusPopulateOnceAndBindToTheLatestViewState() => WithView(view =>
    {
        var filter = view.IEditorToolFactory.GetIEditorTool<DisplayShaderFilterEditorTool>()!;
        var pseudo = view.IEditorToolFactory.GetIEditorTool<PseudoColorEditorTool>()!;
        var filterMenu = Assert.IsType<DisplayShaderFilterToolControl>(filter.CreateToolControl()).EffectToggle.ContextMenu!;
        var pseudoMenu = Assert.IsType<PseudoColorToolControl>(pseudo.CreateToolControl()).EffectToggle.ContextMenu!;
        Assert.Empty(filterMenu.Items);
        Assert.Empty(pseudoMenu.Items);
        filter.State.Invert = true;
        pseudo.State.IsAutoSetRange = false;
        for (int i = 0; i < 2; i++)
        {
            filterMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            pseudoMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        }
        Assert.Equal(6, filterMenu.Items.Count);
        Assert.Equal(4, pseudoMenu.Items.Count);
        Assert.Same(filter.OpenSettingsCommand, Assert.IsType<MenuItem>(filterMenu.Items[5]).Command);
        Assert.NotNull(Assert.IsType<MenuItem>(pseudoMenu.Items[3]).Command);
        var channel = Assert.IsType<MenuItem>(filterMenu.Items[0]);
        var red = Assert.Single(channel.Items.OfType<MenuItem>(), item => Equals(item.Tag, DisplayShaderChannelMode.Red));
        red.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal(DisplayShaderChannelMode.Red, filter.State.ChannelMode);
        var invert = Assert.IsType<MenuItem>(filterMenu.Items[1]);
        var auto = Assert.IsType<MenuItem>(pseudoMenu.Items[0]);
        Assert.True(invert.IsChecked);
        Assert.False(auto.IsChecked);
        invert.SetCurrentValue(MenuItem.IsCheckedProperty, false);
        auto.SetCurrentValue(MenuItem.IsCheckedProperty, true);
        Assert.False(filter.State.Invert);
        Assert.True(pseudo.State.IsAutoSetRange);
    });

    [Fact]
    public void PseudoColorRangeUsesTheCurrentValuesOnFirstExpansionAndKeepsItsBindings() => WithView(_ =>
    {
        var state = new PseudoColorState();
        var control = new PseudoColorToolControl { DataContext = state };
        using var host = new HwndSource(new HwndSourceParameters("Pseudo color range", 60, 170)
        {
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x08000080
        }) { RootVisual = control };
        void Layout()
        {
            control.Measure(new Size(60, 170));
            control.Arrange(new Rect(0, 0, 60, 170));
            control.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            control.UpdateLayout();
        }
        Layout();
        var children = Assert.IsType<StackPanel>(control.Content).Children;
        Assert.Empty(children.OfType<Grid>());
        state.SliderMaximum = 28466;
        state.SliderValueStart = 125;
        state.SliderValueEnd = 24000;
        state.IsEnabled = true;
        Layout();
        var panel = Assert.Single(children.OfType<Grid>());
        var slider = Assert.Single(panel.Children.OfType<HandyControl.Controls.RangeSlider>());
        Assert.Equal(120, panel.ActualHeight);
        Assert.Equal(125, slider.ValueStart);
        Assert.Equal(24000, slider.ValueEnd);
        var start = Assert.Single(panel.Children.OfType<TextBox>(), field => Grid.GetRow(field) == 2);
        start.Text = "182";
        Layout();
        Assert.Equal(182, state.SliderValueStart);
        Assert.Equal(182, slider.ValueStart);
        state.IsEnabled = false;
        Layout();
        Assert.Equal(Visibility.Collapsed, panel.Visibility);
        state.SliderValueEnd = 17000;
        state.IsEnabled = true;
        Layout();
        Assert.Same(panel, Assert.Single(children.OfType<Grid>()));
        Assert.Equal(17000, slider.ValueEnd);
    });

    [Fact]
    public void ShaderAppliesDisabledEditsAndRestoresOnlyAnEffectItOwns() => WithView(view =>
    {
        var original = new BlurEffect();
        view.Presentation.SetSceneEffect(original);
        using var shader = new ImageShaderPresentation(view.Presentation);
        shader.State.Brightness = 0.25;
        Assert.Same(original, view.Presentation.SceneEffect);
        shader.State.IsEnabled = true;
        if (!DisplayShaderFilterEnvironment.Current.CanUseShaderFilter)
        {
            Assert.Same(original, view.Presentation.SceneEffect);
            return;
        }
        var effect = Assert.IsType<DisplayShaderFilterEffect>(view.Presentation.SceneEffect);
        Assert.Equal(0.25, effect.Brightness);
        shader.State.IsEnabled = false;
        Assert.Same(original, view.Presentation.SceneEffect);
        shader.State.Brightness = 0.5;
        Assert.Equal(0.25, effect.Brightness);
        shader.State.IsEnabled = true;
        Assert.Same(effect, view.Presentation.SceneEffect);
        Assert.Equal(0.5, effect.Brightness);
        var replacement = new BlurEffect();
        view.Presentation.SetSceneEffect(replacement);
        shader.Dispose();
        Assert.Same(replacement, view.Presentation.SceneEffect);

        DisplayShaderFilterDefaultConfig.Current.State.IsEnabled = true;
        using (var enabled = new ImageShaderPresentation(view.Presentation))
            Assert.IsType<DisplayShaderFilterEffect>(view.Presentation.SceneEffect);
        Assert.Same(replacement, view.Presentation.SceneEffect);
    });

    [Fact]
    public void VariantsShareOnlyFrozenShaderResourcesAcrossViews() => WpfTestHost.Invoke(() =>
    {
        var first = new DisplayShaderFilterEffect();
        var second = new DisplayShaderFilterEffect();
        var pixelShader = typeof(ShaderEffect).GetProperty("PixelShader", BindingFlags.Instance | BindingFlags.NonPublic)!;
        HashSet<Uri> variants = [];
        foreach (var threshold in Enum.GetValues<DisplayShaderThresholdMode>())
        foreach (var pseudo in Enum.GetValues<DisplayShaderPseudoColorMode>())
        {
            var state = new DisplayShaderFilterState { ThresholdMode = threshold, PseudoColorMode = pseudo };
            first.Apply(state);
            second.Apply(state);
            var shader = Assert.IsType<PixelShader>(pixelShader.GetValue(first));
            Assert.True(shader.IsFrozen);
            Assert.Same(shader, pixelShader.GetValue(second));
            variants.Add(shader.UriSource);
        }
        Assert.Equal(13, variants.Count);
        Assert.True(Assert.IsType<ImageBrush>(first.Lut).IsFrozen);
        Assert.Same(first.Lut, second.Lut);
        first.Brightness = 0.3;
        Assert.Equal(0, second.Brightness);
    });

    private static void WithView(Action<ImageView> test) => WpfTestHost.Invoke(() =>
    {
        var previous = ConfigService.Instance;
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            using var view = CalibratedRawDisplayTests.CreateViewWithTools();
            test(view);
        }
        finally { TestEnvironment.SetConfig(previous); }
    });
}
