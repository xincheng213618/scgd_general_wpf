using log4net;
using System.ComponentModel;
using System.Reflection;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class PropertyEditorDiscoveryTests
{
    [Fact]
    public void StaticRegistrationAppearsOnTheNextLookupEvenAfterAnEarlyEmptyRead()
    {
        var handler = new AssemblyHandler(registeredAssembliesOnly: true);
        var registry = new PropertyEditorRegistry(LogManager.GetLogger(GetType()), handler);
        Destination<int>.Registry = registry;
        Assert.Null(registry.Find(typeof(Option<int>)));
        handler.RegisterAssembly(new TestModule("editors", () => [typeof(Broken<int>), typeof(Late<int>)]));
        Assert.Equal(0, Destination<int>.Count);

        Assert.Equal(typeof(Late<int>), registry.Find(typeof(Option<int>)));
        Assert.Equal([typeof(Late<int>)], registry.FindAll(typeof(Option<int>)));
        Assert.Equal(1, Destination<int>.Count);
        handler.ClearCaches();
        Assert.Equal(typeof(Late<int>), registry.Find(typeof(Option<int>)));
        Assert.Equal(1, Destination<int>.Count);
    }

    [Fact]
    public void ExactOverridesAndOrderedPredicatesStillHaveDifferentPrecedence()
    {
        var registry = new PropertyEditorRegistry(LogManager.GetLogger(GetType()), new AssemblyHandler(true));
        registry.Register<Plain<int>>(_ => true);
        registry.Register<Plain<string>>(_ => true);
        Assert.Equal(typeof(Plain<int>), registry.Find(typeof(bool)));
        registry.Register<Plain<long>>(typeof(bool));
        registry.Register<Plain<byte>>(typeof(bool));
        Assert.Equal(typeof(Plain<byte>), registry.Find(typeof(bool)));
        Assert.Equal([typeof(Plain<byte>), typeof(Plain<int>), typeof(Plain<string>)], registry.FindAll(typeof(bool)));
    }

    private sealed class Option<T> { }
    private static class Destination<T>
    {
        internal static PropertyEditorRegistry Registry { get; set; } = null!;
        internal static int Count;
    }

    private class Plain<T> : IPropertyEditor
    {
        public DockPanel GenProperties(PropertyInfo property, object obj) => throw new NotSupportedException();
    }

    private sealed class Broken<T> : Plain<T>
    {
        static Broken() => throw new InvalidOperationException("synthetic editor failure");
    }

    private sealed class Late<T> : Plain<T>
    {
        static Late()
        {
            Destination<T>.Count++;
            // A lookup initiated from a plugin registration must not recursively scan the catalog.
            _ = Destination<T>.Registry.Find(typeof(string));
            Destination<T>.Registry.Register<Late<T>>(typeof(Option<T>));
        }
    }
}
