using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class StatusBarLifetimeTests
{
    [Fact]
    public void SameTargetWindowsReceiveSeparateVisualsAndCloseIndependently()
    {
        WpfTestHost.Invoke(() =>
        {
            var assemblies = new AssemblyHandler(registeredAssembliesOnly: true);
            assemblies.RegisterAssembly(new TestModule("first", () => [typeof(Provider<int>)]));
            var manager = new StatusBarManager(assemblies);
            var first = CreateWindow();
            var second = CreateWindow();
            var other = CreateWindow();
            try
            {
                var left = manager.Init((Grid)first.Content, "same");
                var right = manager.Init((Grid)second.Content, "same");
                var unrelated = manager.Init((Grid)other.Content, "other");
                Drain();
                Assert.Equal(3, manager.HostCount);
                var firstItem = Assert.Single(Items(left));
                var secondItem = Assert.Single(Items(right));
                Assert.NotSame(firstItem.IconContent, secondItem.IconContent);
                Assert.Empty(Items(unrelated));
                var provider = Provider<int>.Latest;
                Assert.Equal(1, provider.Subscribers);

                provider.Update("after");
                Assert.Equal("after", Assert.Single(Items(left)).Name);
                Assert.Equal("after", Assert.Single(Items(right)).Name);
                first.Close();
                Assert.Equal(2, manager.HostCount);
                Assert.Empty(Items(left));
                provider.Update("new");
                Assert.Empty(Items(left));
                Assert.Equal("new", Assert.Single(Items(right)).Name);

                var replacement = manager.Init((Grid)second.Content, "same");
                Drain();
                Assert.Equal(2, manager.HostCount);
                Assert.Empty(Items(right));
                Assert.Single(Items(replacement));
                second.Close();
                other.Close();
                Assert.Equal(0, manager.HostCount);
            }
            finally { first.Close(); second.Close(); other.Close(); }
        });
    }

    [Fact]
    public void RefreshFindsLateProvidersWithoutReconstructingOrResubscribingExistingInstances()
    {
        WpfTestHost.Invoke(() =>
        {
            var assemblies = new AssemblyHandler(registeredAssembliesOnly: true);
            assemblies.RegisterAssembly(new TestModule("first", () => [typeof(Provider<int>)]));
            var manager = new StatusBarManager(assemblies);
            var grid = new Grid();
            var first = manager.Init(grid, "same");
            var original = Provider<int>.Latest;
            Assert.Single(Items(first));

            assemblies.RegisterAssembly(new TestModule("second", () => [typeof(Provider<byte>)]));
            manager.RefreshAll();
            manager.RefreshAll();
            Assert.Equal(2, Items(first).Count());
            Assert.Same(original, Provider<int>.Latest);
            Assert.Equal(1, original.Subscribers);
            Assert.Equal(1, Provider<byte>.Latest.Subscribers);
            original.Update("preserve");
            original.Fail = true;
            original.Update("unavailable");
            Assert.Contains(Items(first), item => item.Name == "preserve");
            Assert.Equal(2, Items(first).Count());
        });
    }

    [Fact]
    public void DetachedHostRejoinsOnceAndFaultyOrDuplicateItemsCannotRemoveOtherContributions()
    {
        WpfTestHost.Invoke(() =>
        {
            var manager = new StatusBarManager(new AssemblyHandler(registeredAssembliesOnly: true));
            var owner = CreateWindow();
            try
            {
                var grid = (Grid)owner.Content;
                var bar = manager.Init(grid, "same");
                var good = new StatusBarMeta { Id = "good", Name = "good" };
                manager.AddItem(good);
                manager.AddItem(new() { Id = "bad", ContentFactory = () => throw new InvalidOperationException() });
                var document = new Document();
                manager.OnActiveDocumentChanged(document);
                Assert.Equal(1, document.Subscribers);
                Assert.Equal(2, Items(bar).Count());
                manager.OnActiveDocumentChanged(null);
                Assert.Same(good, Assert.Single(Items(bar)));
                Assert.Equal(0, document.Subscribers);

                Drain();
                grid.Children.Remove(bar);
                Drain();
                Assert.Equal(0, manager.HostCount);
                manager.AddItem(new() { Id = "added-while-detached" });
                grid.Children.Add(bar);
                Drain();
                Assert.Equal(1, manager.HostCount);
                Assert.Equal(2, Items(bar).Count());
            }
            finally { owner.Close(); }
        });
    }

    private static IEnumerable<StatusBarMeta> Items(StatusBarControl control) =>
        control.RightItemsPanel.Children.Cast<FrameworkElement>().Select(child => (StatusBarMeta)child.Tag);

    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

    private static Window CreateWindow()
    {
        var window = new Window
        {
            Content = new Grid(), ShowInTaskbar = false, ShowActivated = false, Opacity = 0,
            Width = 200, Height = 80, WindowStyle = WindowStyle.None
        };
        window.Show();
        return window;
    }

    private sealed class Provider<T> : IStatusBarProviderUpdatable
    {
        private string _name = "initial";
        public Provider() => Latest = this;
        public static Provider<T> Latest { get; private set; } = null!;
        internal bool Fail { get; set; }
        public event EventHandler? StatusBarItemsChanged;
        internal int Subscribers => StatusBarItemsChanged?.GetInvocationList().Length ?? 0;
        internal void Update(string name)
        {
            _name = name;
            StatusBarItemsChanged?.Invoke(this, EventArgs.Empty);
        }
        public IEnumerable<StatusBarMeta> GetStatusBarIconMetadata()
        {
            yield return new StatusBarMeta { Id = typeof(T).Name, Name = _name, TargetName = "same", IconContent = new TextBlock { Text = _name } };
            if (Fail) throw new InvalidOperationException("test enumeration");
        }
    }

    private sealed class Document : IActiveDocumentStatusProvider
    {
        public event EventHandler? StatusBarItemsChanged;
        internal int Subscribers => StatusBarItemsChanged?.GetInvocationList().Length ?? 0;
        public IEnumerable<StatusBarMeta> GetActiveStatusBarItems() => [new() { Id = "good" }, new() { Id = "document" }];
    }
}
