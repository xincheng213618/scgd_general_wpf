using ColorVision.Common.MVVM;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools;
using ColorVision.ImageEditor.EditorTools.Filters;
using ColorVision.ImageEditor.EditorTools.Zoom;
using ColorVision.ImageEditor.Settings;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace ColorVision.UI.Tests;

public sealed class EditorToolRegistrationTests
{
    [Fact]
    public void ToolbarAndMenuShareZoomCommandsOnlyWithinTheirOwnView() => WpfTestHost.Invoke(() =>
    {
        using var first = CalibratedRawDisplayTests.CreateView();
        using var second = CalibratedRawDisplayTests.CreateView();
        var draw = first.EditorContext.DrawEditorContext;
        var menu = new ZoomEditorToolContextMenu(draw);
        var actions = menu.GetContextMenuItems();
        var next = menu.GetContextMenuItems();
        var other = new ZoomEditorToolContextMenu(second.EditorContext.DrawEditorContext).GetContextMenuItems();
        foreach (var tool in new IEditorTool[] { new ZoomInEditorTool(draw), new ZoomOutEditorTool(draw), new ZoomUniformEditorTool(draw) })
        {
            Assert.Same(tool.Command, Assert.Single(actions, item => item.GuidId == tool.GuidId).Command);
            Assert.Same(tool.Command, Assert.Single(next, item => item.GuidId == tool.GuidId).Command);
            Assert.NotSame(tool.Command, Assert.Single(other, item => item.GuidId == tool.GuidId).Command);
        }
    });

    [Fact]
    public void PoiContinuousModeTargetsOnlyTheRequestedShapeSlots() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var draw = view.EditorContext.DrawEditorContext;
        var circle = new CircleManager(draw);
        var rectangle = new RectangleManager(draw);
        var factory = view.IEditorToolFactory;
        factory.IEditorTools = [circle, rectangle];
        Assert.IsAssignableFrom<IContinuousDrawingTool>(factory.GetToolBySlot(EditorToolSlots.Circle)).IsContinuous = true;
        Assert.True(circle.Config.IsContinuous);
        Assert.False(rectangle.Config.IsContinuous);
        Assert.IsAssignableFrom<IContinuousDrawingTool>(factory.GetToolBySlot(EditorToolSlots.Rectangle)).IsContinuous = true;
        Assert.True(rectangle.Config.IsContinuous);
    });

    [Fact]
    public void ShaderSettingsAndExternalOwnershipSurviveToolbarReplacement() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        var shader = view.EditorContext.ProcessingContext.DisplayEffects.Shader;
        var original = new DisplayShaderFilterEditorTool(view.EditorContext);
        factory.IEditorTools.Add(original);
        int saves = 0;
        original.AttachPersistence(new(), () => { });
        original.AttachPersistence(new(), () =>
        {
            if (++saves == 1) original.Dispose();
        });
        factory.ApplyImageOpenTools(new Tools(new Custom<int>(nameof(DisplayShaderFilterEditorTool), false)));
        Assert.Null(factory.GetExactTool<DisplayShaderFilterEditorTool>());
        var page = Assert.Single(ImageSettingsCatalog.Create(view), e => e.Id == "shader");
        Assert.Same(shader.State, page.Source);
        Assert.Equal(SettingsText.ExternalHint, page.Description);
        Assert.Equal(2, page.Actions.Count);
        original.Dispose();
        Assert.Equal(1, saves);
        Assert.False(original.HasExternalPersistence);
        Assert.Equal(SettingsText.CurrentOnly, Assert.Single(ImageSettingsCatalog.Create(view), e => e.Id == "shader").Description);
    });

    [Fact]
    public void ExplicitSlotReplacementIsIndependentOfLegacyIdAndDescription() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        var original = new ZoomInEditorTool(view.EditorContext.DrawEditorContext);
        factory.IEditorTools.Add(original);
        factory.RefreshToolBars();
        var substitute = new ActionTool<int>("old-plugin-id", new("plugin.zoom", "ZoomIn")
        {
            Label = "Inspect",
            AllowControlReuse = true
        });
        var opener = new Tools(substitute);
        var top = view.GetRegionToolBar(ToolBarLocal.Top)!;

        factory.ApplyImageOpenTools(opener);
        var first = Assert.Single(top.Items.OfType<Button>());
        Assert.Same(substitute, factory.GetToolBySlot("ZoomIn"));
        Assert.Same(substitute, factory.GetToolById("plugin.zoom"));
        Assert.Same(substitute, factory.GetIEditorTool("old-plugin-id"));
        Assert.Null(factory.GetToolById("ZoomIn"));
        Assert.Null(factory.GetToolBySlot("zoomin"));
        Assert.Equal("Inspect", AutomationProperties.GetName(first));
        Assert.Same(substitute.Command, first.Command);
        Assert.NotNull(first.ContentTemplate);
        factory.ApplyImageOpenTools(opener);
        Assert.Same(first, Assert.Single(top.Items.OfType<Button>()));
        Assert.Equal(2, opener.Activations);
        Assert.Equal(1, opener.Deactivations);

        substitute.Descriptor = substitute.Descriptor with { Label = "Changed" };
        factory.ApplyImageOpenTools(opener);
        var changed = Assert.Single(top.Items.OfType<Button>());
        Assert.Equal("Changed", changed.ToolTip);
        Assert.Null(first.Command);
        substitute.Command = new EquivalentCommand();
        factory.ApplyImageOpenTools(opener);
        substitute.Command = new EquivalentCommand();
        factory.ApplyImageOpenTools(opener);
        Assert.Same(substitute.Command, Assert.Single(top.Items.OfType<Button>()).Command);
        factory.ApplyImageOpenTools(null);
        Assert.Same(original, factory.GetToolBySlot("ZoomIn"));
        Assert.Same(original.Command, Assert.Single(top.Items.OfType<Button>()).Command);
    });

    [Fact]
    public void LegacyDuplicatesAndEmptyKeysKeepTheirOrderButNewLookupsRejectAmbiguity() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        var first = new Toggle<int>("case");
        var second = new Toggle<int>("case");
        var upper = new Toggle<int>("Case");
        var withoutId = new Toggle<int>(null);
        var empty = new Toggle<int>(" ");
        var shadowed = new Toggle<int>("case");
        factory.IEditorTools = [shadowed, upper, withoutId];
        factory.RefreshToolBars();
        shadowed.IsChecked = true;
        factory.ApplyImageOpenTools(new Tools(first, second, empty));

        Assert.False(shadowed.IsChecked);
        Assert.Equal([first, second, empty, upper, withoutId], factory.GetEffectiveEditorTools());
        Assert.Same(first, factory.GetIEditorTool("case"));
        Assert.Same(upper, factory.GetToolBySlot("Case"));
        Assert.Null(factory.GetIEditorTool(" "));
        Assert.Null(factory.GetToolById("case"));
        Assert.Null(factory.GetToolBySlot("case"));
        Assert.Null(factory.GetExactTool<Toggle<int>>());
        var buttons = view.GetRegionToolBar(ToolBarLocal.Top)!.Items.OfType<ToggleButton>().ToArray();
        Assert.Equal(5, buttons.Length);
        Assert.Same(first, buttons[0].DataContext);
        Assert.Same(second, buttons[1].DataContext);
        first.IsChecked = true;
        Assert.True(buttons[0].IsChecked);
        factory.ApplyImageOpenTools(null);
        Assert.False(first.IsChecked);
        Assert.False(shadowed.IsChecked);
        Assert.Same(shadowed, factory.GetToolBySlot("case"));
    });

    [Fact]
    public void ExactLookupDoesNotPickTheFirstDerivedDrawingTool() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var draw = view.EditorContext.DrawEditorContext;
        var factory = view.IEditorToolFactory;
        var line = new LineManager(draw);
        var arrow = new ArrowManager(draw);
        var polygon = new PolygonManager(draw);
        var lasso = new LassoManager(draw);
        factory.IEditorTools = [arrow, lasso, line, polygon];

        Assert.Same(arrow, factory.GetIEditorTool<LineManager>());
        Assert.Same(lasso, factory.GetIEditorTool<PolygonManager>());
        Assert.Same(line, factory.GetExactTool<LineManager>());
        Assert.Same(polygon, factory.GetExactTool<PolygonManager>());
        factory.RefreshToolBars();
        Assert.Same(line, factory.GetToolBySlot(nameof(LineManager)));
        Assert.Same(polygon, factory.GetToolById(nameof(PolygonManager)));
        var changes = new List<IDrawEditorToggleTool?>();
        draw.DrawEditorManager.CurrentChanged += (_, _) => changes.Add(draw.DrawEditorManager.Current);
        line.IsChecked = true;
        polygon.IsChecked = true;
        Assert.False(line.IsChecked);
        Assert.True(polygon.IsChecked);
        Assert.Same(polygon, draw.DrawEditorManager.Current);
        Assert.Equal([line, polygon], changes);
        polygon.IsChecked = false;
        Assert.Equal([line, polygon, null], changes);
    });

    [Fact]
    public void PhysicalHostsOrderAliasesTogetherAndKeepForeignItems() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        var host = view.GetRegionToolBar(ToolBarLocal.Left)!;
        var foreign = new Button();
        host.Items.Add(foreign);
        var later = new Toggle<int>("later") { ToolBarLocal = ToolBarLocal.Left, Order = 3 };
        var early = new Toggle<int>("early") { ToolBarLocal = ToolBarLocal.LeftTop, Order = -1 };
        factory.IEditorTools = [later, early];
        factory.RefreshToolBars();
        Assert.Equal([early, later], host.Items.OfType<ToggleButton>().Select(b => b.DataContext));
        factory.Dispose();
        Assert.Same(foreign, Assert.Single(host.Items.Cast<object>()));
    });

    [Fact]
    public void LayoutFollowsAReplacementSlotAndDoesNotChangeTheActiveSetOrOtherViews() => WpfTestHost.Invoke(() =>
    {
        using var first = CalibratedRawDisplayTests.CreateView();
        using var second = CalibratedRawDisplayTests.CreateView();
        var factory = first.IEditorToolFactory;
        var original = new ZoomInEditorTool(first.EditorContext.DrawEditorContext);
        var field = new ZoomRatioEditorTool(first.EditorContext.DrawEditorContext);
        var next = new ZoomInEditorTool(second.EditorContext.DrawEditorContext);
        factory.IEditorTools = [original, field];
        second.IEditorToolFactory.IEditorTools.Add(next);
        second.IEditorToolFactory.RefreshToolBars();
        var substitute = new ActionTool<int>("legacy", new("plugin.zoom", "ZoomIn") { Label = "Zoom" });
        var content = new Tools(substitute);
        factory.ApplyImageOpenTools(content);
        var top = first.GetRegionToolBar(ToolBarLocal.Top)!;
        var left = first.GetRegionToolBar(ToolBarLocal.Left)!;
        Dictionary<string, EditorToolPlacement> layout = new()
        {
            ["ZoomIn"] = new(ToolBarLocal.Left, -1),
            ["ZoomRatio"] = new(ToolBarLocal.None, 0)
        };
        factory.SetToolbarLayout(layout);
        layout.Clear();
        Assert.Empty(top.Items);
        Assert.Same(field, factory.GetToolBySlot("ZoomRatio"));
        Assert.Same(substitute.Command, Assert.Single(left.Items.OfType<Button>()).Command);
        Assert.Same(next.Command, Assert.Single(second.GetRegionToolBar(ToolBarLocal.Top)!.Items.OfType<Button>()).Command);
        Assert.Equal(1, content.Activations);
        Assert.Equal(0, content.Deactivations);
        factory.ApplyImageOpenTools(null);
        Assert.Same(original.Command, Assert.Single(left.Items.OfType<Button>()).Command);
        Assert.Empty(top.Items);
        factory.SetToolbarLayout(null);
        Assert.Empty(left.Items);
        Assert.Same(original.Command, Assert.Single(top.Items.OfType<Button>()).Command);
        Assert.Same(field, Assert.Single(top.Items.OfType<TextBox>()).DataContext);
    });

    [Fact]
    public void ExternalControlsAreRecreatedUnlessTheyOptInAndAForcedRefreshStillRuns() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        var custom = new Custom<int>("dynamic", false);
        var reusable = new Custom<int>("stable", true);
        factory.IEditorTools = [custom, reusable];
        factory.RefreshToolBars();
        factory.ApplyImageOpenTools(null);
        Assert.Equal(2, custom.Calls);
        Assert.Equal(1, reusable.Calls);
        factory.RefreshToolBars();
        Assert.Equal(3, custom.Calls);
        Assert.Equal(2, reusable.Calls);
    });

    private sealed class Tools(params IEditorTool[] tools) : IImageOpen, IImageOpenEditorToolProvider, IImageOpenEditorToolLifecycle
    {
        public int Activations { get; private set; }
        public int Deactivations { get; private set; }
        public void OpenImage(EditorContext context, string? filePath) { }
        public IEnumerable<IEditorTool> GetEditorTools() => tools;
        public void OnEditorToolsActivated(EditorContext context) => Activations++;
        public void OnEditorToolsDeactivated(EditorContext context) => Deactivations++;
    }

    private sealed class Toggle<T>(string? id) : IEditorToggleToolBase
    {
        public override string? GuidId => id;
        public override ToolBarLocal ToolBarLocal { get; set; } = ToolBarLocal.Top;
    }

    // Two equivalent commands still have independent handlers and CanExecuteChanged subscriptions.
    private sealed record EquivalentCommand : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) { }
    }

    private sealed class ActionTool<T>(string legacyId, EditorToolDescriptor descriptor) : IDescribedEditorTool
    {
        public string GuidId => legacyId;
        public EditorToolDescriptor Descriptor { get; set; } = descriptor;
        public ToolBarLocal ToolBarLocal => ToolBarLocal.Top;
        public int Order => 0;
        public object? Icon => throw new InvalidOperationException("The slot supplies the template");
        public ICommand Command { get; set; } = new RelayCommand(_ => { });
    }

    private sealed class Custom<T>(string id, bool reusable) : IEditorCustomControlTool, IDescribedEditorTool
    {
        public EditorToolDescriptor Descriptor { get; } = new(id) { AllowControlReuse = reusable };
        public string GuidId => Descriptor.ToolId;
        public ToolBarLocal ToolBarLocal => ToolBarLocal.Left;
        public int Order => 2;
        public int Calls { get; private set; }
        public FrameworkElement CreateToolControl() => new Button { Tag = ++Calls };
    }
}
