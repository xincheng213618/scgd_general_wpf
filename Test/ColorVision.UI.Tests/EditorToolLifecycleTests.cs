using ColorVision.Engine.Media;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Cie;
using ColorVision.ImageEditor.Draw.Special;
using ColorVision.ImageEditor.EditorTools;
using ColorVision.ImageEditor.EditorTools.AppCommand;
using ColorVision.ImageEditor.EditorTools.Zoom;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class EditorToolLifecycleTests
{
    [Theory]
    [InlineData("id")]
    [InlineData("descriptor")]
    [InlineData("order")]
    [InlineData("empty")]
    [InlineData("create")]
    public void ReplacingContentFromAnExtensionLeavesOnlyTheAcceptedButtons(string boundary) => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        SetFrame(view);
        var keep = new ImageSettingsEditorTool(view.EditorContext);
        factory.IEditorTools.Add(keep);
        var current = new Button();
        var replacement = new Content(new CustomTool<int>("current", () => current));
        var stale = new CustomTool<int>("stale", () => new Button());
        var first = new Content(stale);
        stale.Callback = step =>
        {
            if (step != boundary) return;
            stale.Callback = null;
            view.AttachImageContentCapability(replacement);
        };

        Assert.Throws<OperationCanceledException>(() => view.AttachImageContentCapability(first));
        Assert.Same(replacement, view.ImageContentCapability);
        Assert.Equal(0, first.Activations);
        Assert.Equal(1, replacement.Activations);
        Assert.Equal(boundary == "id" ? 0 : 1, stale.DescriptorReads);
        Assert.Equal(["current", keep.GuidId], factory.GetEffectiveEditorTools().Select(t => t.GuidId));
        Assert.Same(current, Assert.Single(view.GetRegionToolBar(ToolBarLocal.Right)!.Items.Cast<object>()));
        Assert.Same(keep.Command, Assert.Single(view.GetRegionToolBar(ToolBarLocal.Left)!.Items.OfType<Button>()).Command);
    });

    [Fact]
    public void RefreshFromControlCreationCannotReenterTheSameBuild() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        int calls = 0;
        factory.IEditorTools.Add(new CustomTool<int>("nested", () =>
        {
            // Keep the callback bounded even if the guard regresses.
            if (++calls < 4) factory.RefreshToolBars();
            return new Button();
        }));
        factory.RefreshToolBars();
        Assert.Equal(1, calls);
        factory.ApplyImageOpenTools(null);
        Assert.Equal(2, calls);
        Assert.Single(view.GetRegionToolBar(ToolBarLocal.Right)!.Items.Cast<object>());
    });

    [Fact]
    public void RepositioningACachedControlReleasesOnlyHostOwnedSpacing() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        var cached = new Button();
        factory.IEditorTools = [new CustomTool<int>("first", () => new Button()), new CustomTool<int>("move", () => cached)];
        factory.RefreshToolBars();
        Assert.IsType<Thickness>(cached.ReadLocalValue(FrameworkElement.MarginProperty));
        var layout = new Dictionary<string, EditorToolPlacement> { ["move"] = new(ToolBarLocal.Top, 0) };
        factory.SetToolbarLayout(layout);
        Assert.Same(view.GetRegionToolBar(ToolBarLocal.Top), cached.Parent);
        Assert.Same(DependencyProperty.UnsetValue, cached.ReadLocalValue(FrameworkElement.MarginProperty));
        factory.SetToolbarLayout(null);
        cached.Margin = new Thickness(8);
        factory.SetToolbarLayout(layout);
        Assert.Equal(new Thickness(8), cached.Margin);
    });

    [Fact]
    public void FactoryDisposalDuringCreationCannotRestartTheToolbar() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        factory.IEditorTools.Add(new CustomTool<int>("dispose", () =>
        {
            factory.Dispose();
            return new Button();
        }));
        factory.RefreshToolBars();
        factory.RefreshToolBars();
        factory.ApplyImageOpenTools(null);
        Assert.Empty(view.GetRegionToolBar(ToolBarLocal.Right)!.Items);
        Assert.Empty(factory.GetEffectiveEditorTools());
    });

    [Theory]
    [InlineData(NotifyCollectionChangedAction.Add)]
    [InlineData(NotifyCollectionChangedAction.Remove)]
    public void ToolbarItemCallbacksCannotLeaveAnObsoleteAttachment(NotifyCollectionChangedAction action) => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        var right = view.GetRegionToolBar(ToolBarLocal.Right)!;
        var events = (INotifyCollectionChanged)right.Items;
        var finalButton = new Button();
        var latest = new Content(new CustomTool<int>("latest", () => finalButton));
        var intermediate = new Content(new CustomTool<int>("intermediate", () => new Button()));
        factory.ApplyImageContentTools(new Content(new CustomTool<int>("initial", () => new Button())));
        bool replaced = false;
        events.CollectionChanged += Replace;
        try { Assert.False(factory.ApplyImageContentTools(intermediate)); }
        finally { events.CollectionChanged -= Replace; }
        Assert.True(replaced);
        Assert.Equal(0, intermediate.Activations);
        Assert.Equal(1, latest.Activations);
        Assert.Same(finalButton, Assert.Single(right.Items.Cast<object>()));
        Assert.Equal("latest", Assert.Single(factory.GetEffectiveEditorTools()).GuidId);

        void Replace(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action != action || replaced) return;
            replaced = true;
            factory.ApplyImageContentTools(latest);
        }
    });

    [Fact]
    public void ToggleRetirementCompletesEvenWhenTheFirstNotificationReplacesTheContent() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        var first = new MouseMagnifierManager(view.EditorContext.DrawEditorContext);
        var second = new MouseMagnifierManager(view.EditorContext.DrawEditorContext);
        var final = new MouseMagnifierManager(view.EditorContext.DrawEditorContext);
        factory.ApplyImageContentTools(new Content(first, second));
        first.IsChecked = second.IsChecked = true;
        first.PropertyChanged += (_, _) => factory.ApplyImageContentTools(new Content(final));
        factory.ApplyImageOpenTools(null);
        Assert.False(first.IsChecked);
        Assert.False(second.IsChecked);
        Assert.Same(final, Assert.Single(factory.GetEffectiveEditorTools()));
        final.IsChecked = true;
        factory.Dispose();
        Assert.False(final.IsChecked);
    });

    [Fact]
    public void EditingModeNotifiesOnceAndFactoryShutdownDoesNotWriteTheViewPreference() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var mode = new ImageEditModeEditorTool(view.EditorContext);
        var factory = view.IEditorToolFactory;
        factory.IEditorTools.Add(mode);
        factory.RefreshToolBars();
        int updates = 0;
        mode.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(mode.IsChecked)) updates++; };
        mode.IsChecked = true;
        Assert.Equal(1, updates);
        Assert.True(view.Config.IsToolBarDrawVisible);
        factory.Dispose();
        Assert.True(view.Config.IsToolBarDrawVisible);
        Assert.Equal(1, updates);
    });

    [Fact]
    public void GatingACustomControlKeepsItsOwnTwoWayConditionsAndToolbarParent() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        SetFrame(view);
        var factory = view.IEditorToolFactory;
        var right = view.GetRegionToolBar(ToolBarLocal.Right)!;
        var button = new Button();
        var source = new Button { IsEnabled = false, Visibility = Visibility.Hidden };
        var enabled = new Binding(nameof(UIElement.IsEnabled)) { Source = source, Mode = BindingMode.TwoWay };
        var visible = new Binding(nameof(UIElement.Visibility)) { Source = source, Mode = BindingMode.TwoWay };
        button.SetBinding(UIElement.IsEnabledProperty, enabled);
        button.SetBinding(UIElement.VisibilityProperty, visible);
        factory.IEditorTools.Add(new CustomTool<int>("custom", () => button) { Behavior = EmptyViewBehavior.Hidden });
        factory.RefreshToolBars();

        Assert.Same(button, Assert.Single(right.Items.Cast<object>()));
        Assert.Same(right, button.Parent);
        Assert.False(button.IsEnabled);
        Assert.Equal(Visibility.Hidden, button.Visibility);
        source.IsEnabled = true;
        source.Visibility = Visibility.Visible;
        Assert.True(button.IsEnabled);
        Assert.Equal(Visibility.Visible, button.Visibility);
        view.Clear();
        Assert.False(button.IsEnabled);
        Assert.Equal(Visibility.Collapsed, button.Visibility);
        Assert.True(source.IsEnabled);
        Assert.Equal(Visibility.Visible, source.Visibility);
        source.IsEnabled = false;
        source.Visibility = Visibility.Hidden;
        SetFrame(view);
        Assert.False(button.IsEnabled);
        Assert.Equal(Visibility.Hidden, button.Visibility);
        Assert.Same(enabled, BindingOperations.GetBinding(button, UIElement.IsEnabledProperty));
        Assert.Same(visible, BindingOperations.GetBinding(button, UIElement.VisibilityProperty));

        view.Clear();
        factory.IEditorTools.Clear();
        factory.RefreshToolBars();
        Assert.Null(button.Parent);
        Assert.Same(enabled, BindingOperations.GetBinding(button, UIElement.IsEnabledProperty));
        Assert.Same(visible, BindingOperations.GetBinding(button, UIElement.VisibilityProperty));
        Assert.Equal(Visibility.Hidden, button.Visibility);
    });

    [Fact]
    public void CalibratedSwitchReplacesOnlyTwoControlsAndBothMagnifiersNotify() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        var context = view.EditorContext;
        var original = new MouseMagnifierManager(context.DrawEditorContext);
        var ratio = new ZoomRatioEditorTool(context.DrawEditorContext);
        var settings = new ImageSettingsEditorTool(context);
        var zoom = new ZoomInEditorTool(context.DrawEditorContext);
        foreach (var item in new IEditorTool[] { original, ratio, settings, zoom, new CieDiagramEditorTool(context) })
            factory.IEditorTools.Add(item);
        factory.RefreshToolBars();
        SetFrame(view);
        var top = view.GetRegionToolBar(ToolBarLocal.Top)!;
        var right = view.GetRegionToolBar(ToolBarLocal.Right)!;
        var left = view.GetRegionToolBar(ToolBarLocal.Left)!;
        var oldToggle = Assert.Single(top.Items.OfType<ToggleButton>());
        var field = Assert.Single(top.Items.OfType<TextBox>());
        var oldCie = Assert.Single(right.Items.OfType<Button>());
        var fileButton = Assert.Single(left.Items.OfType<Button>());
        var zoomButton = Assert.Single(top.Items.OfType<Button>());
        field.SelectAll();
        int selected = field.SelectionLength;
        Assert.True(selected > 0);
        factory.ApplyImageOpenTools(null);
        Assert.Same(field, Assert.Single(top.Items.OfType<TextBox>()));
        Assert.Equal(selected, field.SelectionLength);
        original.IsChecked = true;
        Assert.True(oldToggle.IsChecked);

        var calibrated = new CalibratedImageCapability(context);
        view.Config.SetOpenerRuntime("HasCieMeasurements", true, nameof(EditorToolLifecycleTests));
        view.AttachImageContentCapability(calibrated);
        var current = Assert.Single(top.Items.OfType<ToggleButton>());
        Assert.NotSame(oldToggle, current);
        Assert.False(original.IsChecked);
        Assert.NotSame(oldCie, Assert.Single(right.Items.OfType<Button>()));
        Assert.Same(field, Assert.Single(top.Items.OfType<TextBox>()));
        Assert.Equal(selected, field.SelectionLength);
        Assert.Same(fileButton, Assert.Single(left.Items.OfType<Button>()));
        Assert.Same(zoomButton, Assert.Single(top.Items.OfType<Button>()));
        var probe = Assert.IsType<CvcieMouseMagnifierManager>(current.DataContext);
        Assert.Same(probe, factory.GetToolById("calibrated.magnifier"));
        Assert.Same(probe, factory.GetToolBySlot(EditorToolSlots.Magnifier));
        Assert.Same(factory.GetToolById("calibrated.cie1931"), factory.GetToolBySlot(EditorToolSlots.CieDiagram));
        probe.IsChecked = true;
        Assert.True(current.IsChecked);
        current.IsChecked = false;
        Assert.False(probe.IsChecked);
        probe.IsChecked = true;
        view.AttachImageContentCapability(null);
        Assert.False(probe.IsChecked);
        Assert.Same(original, Assert.Single(top.Items.OfType<ToggleButton>()).DataContext);
        Assert.Null(factory.GetToolById("calibrated.magnifier"));
        Assert.Same(original, factory.GetToolBySlot(EditorToolSlots.Magnifier));
        Assert.Same(field, Assert.Single(top.Items.OfType<TextBox>()));
        Assert.Single(top.Items.OfType<Separator>());

        factory.RefreshToolBars();
        Assert.NotSame(field, Assert.Single(top.Items.OfType<TextBox>()));
        Assert.False(BindingOperations.IsDataBound(field, TextBox.TextProperty));
        Assert.False(BindingOperations.IsDataBound(oldToggle, ToggleButton.IsCheckedProperty));
    });

    [Fact]
    public void StandaloneAndMountedEntriesUseTheSamePresentationWithoutSharingAVisual() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        var zoom = new ZoomInEditorTool(view.EditorContext.DrawEditorContext);
        var settings = new ImageSettingsEditorTool(view.EditorContext);
        factory.IEditorTools.Add(zoom);
        factory.IEditorTools.Add(settings);
        factory.RefreshToolBars();
        foreach (var tool in new IEditorTool[] { zoom, settings })
        {
            var mounted = Assert.Single(view.GetRegionToolBar(tool.ToolBarLocal)!.Items.OfType<Button>());
            var extra = Assert.IsType<Button>(IEditorToolFactory.GenIEditorTool(tool));
            Assert.NotSame(mounted, extra);
            Assert.NotNull(extra.ContentTemplate);
            Assert.Same(tool.Command, extra.Command);
            Assert.Equal(AutomationProperties.GetName(mounted), AutomationProperties.GetName(extra));
            Assert.Equal(mounted.ToolTip, extra.ToolTip);
            Assert.NotNull(mounted.ContentTemplate);
        }
        Assert.Null(Assert.IsType<Image>(zoom.Icon).Parent);
    });

    private static void SetFrame(ImageView view) =>
        view.SetImageSource(new WriteableBitmap(32, 24, 96, 96, PixelFormats.Bgr24, null), false, false);

    private sealed class Content(params IEditorTool[] items) : IImageContentCapability
    {
        public int Activations { get; private set; }
        public void Activate() { }
        public IEnumerable<IEditorTool> GetEditorTools() => items;
        public void OnEditorToolsActivated(EditorContext context) => Activations++;
        public void OnEditorToolsDeactivated(EditorContext context) { }
        public void Dispose() { }
    }

    private sealed class CustomTool<T>(string id, Func<FrameworkElement> create) : IEditorCustomControlTool, IDescribedEditorTool
    {
        public Action<string>? Callback { get; set; }
        public EmptyViewBehavior Behavior { get; init; } = EmptyViewBehavior.Disabled;
        public ToolBarLocal ToolBarLocal => ToolBarLocal.Right;
        public string GuidId { get { Callback?.Invoke("id"); return id; } }
        public int DescriptorReads { get; private set; }
        public EditorToolDescriptor Descriptor { get { DescriptorReads++; Callback?.Invoke("descriptor"); return new(id); } }
        public int Order { get { Callback?.Invoke("order"); return 0; } }
        public EmptyViewBehavior EmptyViewBehavior { get { Callback?.Invoke("empty"); return Behavior; } }
        public FrameworkElement CreateToolControl()
        {
            Callback?.Invoke("create");
            return create();
        }
    }
}
