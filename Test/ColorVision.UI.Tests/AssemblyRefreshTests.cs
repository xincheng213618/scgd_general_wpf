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

    [Fact]
    public void ApplicationCatalogIsTheOnlyWriterEvenThroughLegacyServiceAndCacheResets()
    {
        var handler = new AssemblyHandler(registeredAssembliesOnly: true);
        var standalone = new TestModule("standalone", () => [typeof(Recovered)]);
        handler.RegisterAssembly(standalone);
        Assert.Single(handler.GetImplementationTypes(typeof(IExtension)));

        var builtIn = new TestModule("built-in", () => [typeof(First)]);
        var plugin = new TestModule("plugin", () => [typeof(Second)]);
        var catalog = handler.CreateHostCatalog(modules => modules.AddBuiltIn("host", builtIn));
        Assert.Equal([typeof(First)], handler.GetImplementationTypes(typeof(IExtension)));
        IAssemblyService legacy = handler;
        Assert.Throws<InvalidOperationException>(() => legacy.RegisterAssembly(plugin));
        Assert.Throws<InvalidOperationException>(() => handler.CreateHostCatalog(_ => { }));
        Assert.Throws<InvalidOperationException>(() => new ModuleCatalog(legacy).AddPlugin("other", plugin));

        catalog.AddPlugin("external", plugin);
        catalog.Seal();
        legacy.RegisterAssembly(plugin); // Existing registrations remain idempotent.
        Assert.Throws<InvalidOperationException>(() => catalog.AddPlugin("late", standalone));
        Assert.Throws<InvalidOperationException>(() => legacy.RegisterAssembly(standalone));
        handler.ClearCaches();
        Assert.Equal([builtIn, plugin], handler.RefreshAssemblies());
        Assert.Equal(handler.GetAssemblies(), catalog.Registrations.Select(item => item.Assembly));
        Assert.Equal([typeof(First), typeof(Second)], handler.GetImplementationTypes(typeof(IExtension)));
    }

    [Fact]
    public void RegistrationObserversSeeBothStoresCommittedAndNeitherLockHeld()
    {
        var handler = new AssemblyHandler(registeredAssembliesOnly: true);
        var catalog = handler.CreateHostCatalog(_ => { });
        Assert.Empty(handler.GetAssemblies());
        bool observed = false;
        handler.AssembliesChanged += (_, _) =>
        {
            var read = Task.Run(() => catalog.Registrations.Single().Assembly == handler.GetAssemblies().Single());
            observed = read.Wait(TimeSpan.FromSeconds(5)) && read.Result;
        };
        catalog.AddPlugin("extension", new TestModule("extension", () => [typeof(Second)]));
        Assert.True(observed);
    }

    [Fact]
    public void FailedRegistrationCanBeRetriedAndConsumersCannotAlterPublishedSnapshots()
    {
        var handler = new AssemblyHandler(registeredAssembliesOnly: true);
        var catalog = handler.CreateHostCatalog(_ => { });
        Assert.Empty(handler.GetAssemblies());
        var failed = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("fixture-" + Guid.NewGuid().ToString("N")), System.Reflection.Emit.AssemblyBuilderAccess.Run);
        Assert.Throws<ArgumentException>(() => catalog.AddPlugin("extension", failed));
        Assert.Empty(catalog.Registrations);
        var valid = new TestModule("valid", () => [typeof(First)]);
        catalog.AddPlugin("extension", valid);
        var unexpected = new TestModule("unexpected", () => [typeof(Second)]);
        handler.GetAssemblies()[0] = unexpected;
        Assert.Same(valid, Assert.Single(handler.GetAssemblies()));
        handler.RefreshAssemblies()[0] = unexpected;
        Assert.Same(valid, Assert.Single(handler.GetAssemblies()));

        var types = Assert.IsAssignableFrom<IList<Type>>(handler.GetTypes(valid));
        var implementations = Assert.IsAssignableFrom<IList<Type>>(handler.GetImplementationTypes(typeof(IExtension)));
        Assert.Throws<NotSupportedException>(() => types[0] = typeof(Second));
        Assert.Throws<NotSupportedException>(() => implementations[0] = typeof(Second));
        Assert.Equal([typeof(First)], handler.GetImplementationTypes(typeof(IExtension)));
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
