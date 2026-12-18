using ColorVision.Common.MVVM;
using ColorVision.UI.Menus;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class MenuActionTests
{
    private const string RootId = "Fixture.Root";
    private const string Target = MenuItemConstants.MainWindowTarget;

    [Fact]
    public void ActionsUseLiveMenuCommandsWithTheirDeclaringTypesAndDoNotConstructAnotherProvider()
    {
        WpfTestHost.Invoke(() =>
        {
            Provider<int>.Calls = 0;
            Direct<int>.CommandReads = 0;
            LazyAction<int>.Constructed = 0;
            var manager = CreateManager(typeof(Root<int>), typeof(Provider<int>), typeof(LazyAction<int>),
                typeof(Direct<int>), typeof(EmptyGroup<int>), typeof(InvalidOrder<int>), typeof(AmbiguousAction<int>));
            var menu = new Menu();
            var window = new Window { Content = menu };
            try
            {
                manager.LoadMenuForWindow(Target, menu);
                var root = Assert.IsType<MenuItem>(Assert.Single(menu.Items));
                var control = root.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Performance"));
                control.CommandParameter = "parameter";
                control.CommandTarget = window;
                var actions = manager.GetVisibleActions(typeof(MenuActionTests).Assembly, Target, window);
                Assert.Equal(3, actions.Count);
                var action = Assert.Single(actions, item => item.SourceType == typeof(Provider<int>));
                Assert.Equal("Performance", action.Title);
                Assert.Equal("Ctrl+7", action.InputGestureText);
                Assert.Same(control.Command, action.Command);
                Assert.Equal("parameter", action.CommandParameter);
                Assert.Same(window, action.CommandTarget);
                Assert.False(action.Command.CanExecute(action.CommandParameter));
                Assert.Contains(actions, item => item.SourceType == typeof(Direct<int>) && item.Title == "Direct");
                Assert.Contains(actions, item => item.SourceType == typeof(LazyAction<int>) && item.Title == "Lazy");
                Assert.Empty(manager.GetVisibleActions(typeof(MenuItemMetadata).Assembly, Target));
                Assert.Empty(manager.GetVisibleActions(typeof(MenuActionTests).Assembly, "Other"));
                Assert.Equal(1, Provider<int>.Calls);
                Assert.Equal(1, Direct<int>.CommandReads);
                Assert.Equal(0, LazyAction<int>.Constructed);

                long before = manager.Revision;
                manager.RefreshMenuItemsByGuid(RootId);
                Assert.True(manager.Revision > before);
                Assert.Equal(2, Provider<int>.Calls);
                var refreshed = Assert.Single(manager.GetVisibleActions(typeof(MenuActionTests).Assembly, Target),
                    item => item.SourceType == typeof(Provider<int>));
                Assert.NotSame(action.Command, refreshed.Command);
                root.Visibility = Visibility.Collapsed;
                Assert.Empty(manager.GetVisibleActions(typeof(MenuActionTests).Assembly, Target));
                manager.UnregisterMenu(menu);
                Assert.Empty(manager.GetVisibleActions(typeof(MenuActionTests).Assembly, Target));
            }
            finally
            {
                manager.UnregisterMenu(menu);
                window.Close();
            }
        });
    }

    [Fact]
    public void ProviderDefaultsAreStableAndDistinctAndFollowScopedParentOverrides()
    {
        WpfTestHost.Invoke(() =>
        {
            var manager = CreateManager(typeof(Root<int>), typeof(Anonymous<int>));
            var menu = new Menu();
            try
            {
                manager.LoadMenuForWindow(Target, menu);
                var before = GetIds(menu);
                Assert.Equal(2, before.Distinct().Count());
                Assert.DoesNotContain(Guid.Empty.ToString(), before);
                manager.RefreshMenuItemsByGuid(RootId);
                Assert.Equal(before, GetIds(menu));
                manager.ScopedFilteredItems.Add(new(Target, before[0]));
                manager.RebuildAllMenus();
                var remaining = Assert.Single(manager.GetVisibleActions(typeof(MenuActionTests).Assembly, Target));
                Assert.Equal("Second", remaining.Title);

                manager.ScopedFilteredItems.Clear();
                manager.ScopedOwnerGuidOverrides[new(Target, before[1])] = "Missing";
                manager.RebuildAllMenus();
                Assert.Equal("First", Assert.Single(manager.GetVisibleActions(typeof(MenuActionTests).Assembly, Target)).Title);
                manager.FilteredGuids.Add(RootId);
                manager.RebuildAllMenus();
                Assert.Empty(menu.Items);
                Assert.Empty(manager.GetVisibleActions(typeof(MenuActionTests).Assembly, Target));
            }
            finally { manager.UnregisterMenu(menu); }
        });

        static string[] GetIds(Menu menu) => Assert.IsType<MenuItem>(Assert.Single(menu.Items)).Items
            .OfType<MenuItem>().Select(item => Assert.IsType<MenuItemMetadata>(item.Tag).GuidId!).ToArray();
    }

    private static MenuManager CreateManager(params Type[] types)
    {
        var assemblies = new AssemblyHandler(registeredAssembliesOnly: true);
        assemblies.RegisterAssembly(new TestModule("menu-fixture", () => types));
        return new MenuManager(assemblies);
    }

    public sealed class Root<T> : MenuItemBase
    {
        public override string GuidId => RootId;
        public override string Header => "Tools";
        public override ICommand Command => new RelayCommand(_ => { });
    }

    public sealed class Provider<T> : IMenuItemProvider
    {
        internal static int Calls { get; set; }
        public IEnumerable<MenuItemMetadata> GetMenuItems()
        {
            Calls++;
            yield return new() { OwnerGuid = RootId, GuidId = "test", Header = "Performance", InputGestureText = "Ctrl+7",
                Command = new RelayCommand(_ => { }, _ => false) };
            yield return new() { OwnerGuid = RootId, GuidId = "hidden", Header = "Hidden", Command = ApplicationCommands.Copy, Visibility = Visibility.Collapsed };
            yield return new() { OwnerGuid = RootId, TargetName = "Other", Header = "Other", Command = ApplicationCommands.Copy };
            throw new InvalidOperationException("Late provider failure");
        }
    }

    public sealed class Anonymous<T> : IMenuItemProvider
    {
        public IEnumerable<MenuItemMetadata> GetMenuItems() =>
        [
            new() { OwnerGuid = RootId, Header = "First", Command = ApplicationCommands.Open },
            new() { OwnerGuid = RootId, Header = "Second", Command = ApplicationCommands.Copy },
        ];
    }

    public sealed class Direct<T> : MenuItemBase
    {
        public override string OwnerGuid => RootId;
        public override string Header => "_Direct";
        internal static int CommandReads { get; set; }
        public override ICommand Command
        {
            get { CommandReads++; return ApplicationCommands.Open; }
        }
    }

    public sealed class EmptyGroup<T> : MenuItemBase
    {
        public override string OwnerGuid => RootId;
        public override string Header => "Empty";
    }

    public sealed class InvalidOrder<T> : MenuItemBase
    {
        public override string OwnerGuid => RootId;
        public override string Header => "Broken";
        public override int Order => throw new InvalidOperationException("Invalid ordering");
    }

    [MenuItemAttribute("Lazy", OwnerGuid = RootId)]
    public sealed class LazyAction<T>
    {
        internal static int Constructed { get; set; }
        public LazyAction() => Constructed++;
        public void Execute() { }
    }

    [MenuItemAttribute("Ambiguous", OwnerGuid = RootId)]
    public sealed class AmbiguousAction<T>
    {
        public void Execute() { }
        public void Execute<TValue>() { }
    }
}
