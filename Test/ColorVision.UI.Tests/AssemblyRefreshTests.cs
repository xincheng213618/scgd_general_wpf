using System.IO;
using System.Reflection;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class AssemblyRefreshTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyPartialSnapshotsAreRetriedWhenDependenciesBecomeAvailable(bool registerAnotherAssembly)
    {
        var handler = new AssemblyHandler(registeredAssembliesOnly: true);
        var complete = new TestModule("complete", () => [typeof(First)]);
        bool available = false;
        var partial = new TestModule("partial", () => available
            ? [typeof(Second), typeof(Recovered)]
            : throw new ReflectionTypeLoadException([typeof(Second), null!], [new FileNotFoundException()]));
        handler.RegisterAssembly(complete);
        handler.RegisterAssembly(partial);
        var first = handler.GetImplementationTypes(typeof(IExtension));
        Assert.Equal([typeof(First), typeof(Second)], first);
        Assert.Same(first, handler.GetImplementationTypes(typeof(IExtension)));
        Assert.Same(handler.GetTypes(partial), handler.GetTypes(partial));
        long version = handler.DiscoveryVersion;
        int changes = 0;
        handler.AssembliesChanged += (_, _) => changes++;

        available = true;
        if (registerAnotherAssembly)
            handler.RegisterAssembly(new TestModule("dependency", () => []));
        else
            handler.RefreshAssemblies();

        Assert.Equal([typeof(First), typeof(Second), typeof(Recovered)], handler.GetImplementationTypes(typeof(IExtension)));
        Assert.Equal(1, complete.Reads);
        Assert.Equal(2, partial.Reads);
        Assert.True(handler.DiscoveryVersion > version);
        Assert.Equal(1, changes);
        handler.RefreshAssemblies();
        Assert.Equal(1, changes);
        Assert.Equal(2, partial.Reads);
    }

    [Fact]
    public void ThrowingSubscriberDoesNotSplitCatalogAndServiceOrBlockLaterSubscribers()
    {
        var handler = new AssemblyHandler(registeredAssembliesOnly: true);
        var catalog = new ModuleCatalog(handler);
        Assert.Empty(handler.GetAssemblies());
        int changes = 0;
        handler.AssembliesChanged += (_, _) => throw new InvalidOperationException("synthetic extension");
        handler.AssembliesChanged += (_, _) => changes++;
        var plugin = new TestModule("plugin", () => [typeof(First)]);
        catalog.AddPlugin("plugin", plugin);
        catalog.AddPlugin("plugin", plugin);
        Assert.Equal(1, changes);
        Assert.Same(plugin, Assert.Single(catalog.Registrations).Assembly);
        Assert.Same(plugin, Assert.Single(handler.GetAssemblies()));
        handler.ClearCaches();
        Assert.Equal(2, changes);
        Assert.Same(plugin, Assert.Single(handler.GetAssemblies()));
    }

    private interface IExtension { }
    private sealed class First : IExtension { }
    private sealed class Second : IExtension { }
    private sealed class Recovered : IExtension { }
}

internal sealed class TestModule(string name, Func<Type[]> read) : Assembly
{
    public int Reads { get; private set; }
    public override string FullName => name;
    public override string Location => Path.Combine(AppContext.BaseDirectory, name + ".dll");
    public override AssemblyName GetName(bool copiedName) => new(name);
    public override Type[] GetTypes()
    {
        Reads++;
        return read();
    }
}
