using ColorVision.Common.MVVM;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Tooling;
using ColorVision.UI.Menus;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class ImageEditorExtensionTests
{
    [Fact]
    public void AllViewExtensionsUseOneDiscoveryScopeAndRetainConstructorRules() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var assemblies = new AssemblyHandler(registeredAssembliesOnly: true);
        assemblies.RegisterAssembly(new TestModule("editor-test", () =>
        [
            typeof(BadConstructor<int>), typeof(DefaultDrawing<int>), typeof(Healthy<int>),
            typeof(NoContext<int>), typeof(FailingComponent<int>), typeof(Component<int>),
        ]));
        using var factory = new IEditorToolFactory(view, view.EditorContext, assemblies);
        Assert.IsType<DefaultDrawing<int>>(Assert.Single(factory.ContextMenuProviders));
        var tool = Assert.IsType<Healthy<int>>(Assert.Single(factory.IEditorTools));
        Assert.Same(view.EditorContext, tool.Context);
        Assert.IsType<Healthy<int>>(Assert.Single(factory.IIEditorToolContextMenus));
        Assert.Same(view.EditorContext, Assert.IsType<Healthy<int>>(factory.IImageOpens[".fixture"]).Context);
        Assert.Single(factory.IImageOpens);
        Assert.Equal(2, factory.IImageComponents.Count);
        factory.ExecuteComponents();
        Assert.Same(view, factory.IImageComponents.OfType<Component<int>>().Single().AttachedView);
    });

    [Fact]
    public void ToolbarKeepsOtherControlsAndDoesNotTakeOverAParentedControl() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        var factory = view.IEditorToolFactory;
        var toolbar = view.GetRegionToolBar(ToolBarLocal.Right)!;
        var foreignParent = new StackPanel();
        var foreignButton = new Button { Margin = new Thickness(21) };
        foreignParent.Children.Add(foreignButton);
        var good = new Button();
        var survivor = new Probe<int>(good);
        factory.IEditorTools.Add(new Probe<int>(new Button(), "identity"));
        factory.IEditorTools.Add(new Probe<int>(new Button(), "order"));
        factory.IEditorTools.Add(new Probe<int>(new Button(), "control"));
        factory.IEditorTools.Add(new Probe<int>(foreignButton));
        factory.IEditorTools.Add(survivor);
        factory.RefreshToolBars();
        factory.RefreshToolBars();
        Assert.Same(survivor, factory.GetIEditorTool("good"));
        Assert.Single(toolbar.Items.Cast<object>(), item => ReferenceEquals(item, good));
        Assert.Same(foreignParent, foreignButton.Parent);
        Assert.Equal(new Thickness(21), foreignButton.Margin);
        Assert.True(foreignButton.IsEnabled);
        factory.Dispose();
        Assert.True(survivor.Disposed);
        Assert.DoesNotContain(good, toolbar.Items.Cast<object>());
        Assert.Same(foreignParent, foreignButton.Parent);
    });

    [Fact]
    public void BadDrawingAndAnalysisProvidersDoNotSuppressHealthyItems() => WpfTestHost.Invoke(() =>
    {
        using var view = CalibratedRawDisplayTests.CreateView();
        view.SetImageSource(new WriteableBitmap(8, 8, 96, 96, PixelFormats.Gray8, null), false, false);
        var factory = view.IEditorToolFactory;
        factory.ContextMenuProviders.Clear();
        factory.IIEditorToolContextMenus.Clear();
        var broken = new BrokenMenu<int>();
        factory.ContextMenuProviders.Add(broken);
        factory.ContextMenuProviders.Add(new DefaultDrawing<int>());
        factory.IIEditorToolContextMenus.Add(broken);
        view.EditorContext.IImageOpen = new Healthy<int>(view.EditorContext);
        var composer = new ImageContextMenuComposer(view.EditorContext);
        composer.AddDrawingItems(new object());
        Assert.Equal("available", Assert.IsType<MenuItem>(Assert.Single(view.EditorContext.ContextMenu.Items)).Header);
        Assert.Equal("healthy", Assert.Single(composer.GetAnalysisActions()).Id);
    });

    // Only closed fixture types explicitly registered by these tests are discoverable.
    private sealed class DefaultDrawing<T> : IDVContextMenu
    {
        public Type ContextType => typeof(object);
        public IEnumerable<MenuItem> GetContextMenuItems(object obj) => [new MenuItem { Header = "available" }];
    }

    private sealed class BrokenMenu<T> : IDVContextMenu, IIEditorToolContextMenu
    {
        public Type ContextType => throw new InvalidOperationException();
        public IEnumerable<MenuItem> GetContextMenuItems(object obj) => throw new InvalidOperationException();
        public List<MenuItemMetadata> GetContextMenuItems() => throw new InvalidOperationException();
    }

    private sealed class BadConstructor<T> : IEditorToggleToolBase, IIEditorToolContextMenu, IDVContextMenu
    {
        public BadConstructor(EditorContext context) => throw new InvalidOperationException();
        public Type ContextType => typeof(object);
        public IEnumerable<MenuItem> GetContextMenuItems(object obj) => [];
        public List<MenuItemMetadata> GetContextMenuItems() => [];
    }

    private sealed class NoContext<T> : IEditorToggleToolBase, IIEditorToolContextMenu
    {
        public List<MenuItemMetadata> GetContextMenuItems() => [];
    }

    [FileExtension(".fixture")]
    private sealed class Healthy<T>(EditorContext context) : IEditorToggleToolBase, IIEditorToolContextMenu, IImageOpen
    {
        public EditorContext Context { get; } = context;
        public override ToolBarLocal ToolBarLocal => ToolBarLocal.None;
        public void OpenImage(EditorContext context, string? filePath) { }
        public List<MenuItemMetadata> GetContextMenuItems() =>
        [
            new() { GuidId = "AlgorithmsCall", Header = "Analysis" },
            new() { GuidId = "broken", OwnerGuid = "AlgorithmsCall", Header = "Invalid", Command = new RelayCommand(_ => { }, _ => throw new InvalidOperationException()) },
            new() { GuidId = "healthy", OwnerGuid = "AlgorithmsCall", Header = "Available", Command = new RelayCommand(_ => { }) },
        ];
    }

    private sealed class FailingComponent<T> : IImageComponent
    {
        public void Execute(ImageView imageView) => throw new InvalidOperationException();
    }

    private sealed class Component<T> : IImageComponent
    {
        public ImageView? AttachedView { get; private set; }
        public void Execute(ImageView imageView) => AttachedView = imageView;
    }

    private sealed class Probe<T>(Button button, string? failure = null) : IEditorCustomControlTool, IDisposable
    {
        public ToolBarLocal ToolBarLocal => ToolBarLocal.Right;
        public string GuidId => failure == "identity" ? throw new InvalidOperationException() : failure ?? (button.Parent is StackPanel ? "foreign" : "good");
        public int Order => failure == "order" ? throw new InvalidOperationException() : 1;
        public object? Icon => null;
        public ICommand? Command => null;
        public FrameworkElement CreateToolControl() => failure == "control" ? throw new InvalidOperationException() : button;
        public bool Disposed { get; private set; }
        public void Dispose()
        {
            Disposed = true;
            if (failure == "control") throw new InvalidOperationException();
        }
    }
}
