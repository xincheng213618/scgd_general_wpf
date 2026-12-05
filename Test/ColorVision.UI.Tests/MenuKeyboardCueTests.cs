using ColorVision.UI.Menus;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class MenuKeyboardCueTests
{
    private const string ActionId = "KeyboardCueTestAction";

    [Fact]
    public void MainWindowHidesCuesInSelectedBranchesAndKeepsNativeMenuAccessKeys()
    {
        WpfTestHost.Invoke(() =>
        {
            var manager = MenuManager.GetInstance();
            var menu = new Menu { VerticalAlignment = VerticalAlignment.Top };
            var secondaryMenu = new Menu();
            MenuManager.SetHideKeyboardCues(menu, true);
            var window = new Window { Content = menu, ShowInTaskbar = false, Left = -10000, Top = -10000 };
            int invocations = 0;
            window.CommandBindings.Add(new CommandBinding(CueProvider.Action, (_, _) => invocations++));
            AssemblyHandler.GetInstance().RegisterAssembly(typeof(CueProvider).Assembly);
            CueProvider.Enabled = true;
            try
            {
                manager.LoadMenuForWindow(MenuItemConstants.MainWindowTarget, menu, type => type == typeof(CueProvider));
                manager.LoadMenuForWindow(MenuItemConstants.MainWindowTarget, secondaryMenu, type => type == typeof(CueProvider));
                Assert.Equal("帮助", Assert.IsAssignableFrom<TextBlock>(Find(menu.Items, MenuItemConstants.Help).Header).Text);
                Assert.Equal("View", Assert.IsAssignableFrom<TextBlock>(Find(menu.Items, MenuItemConstants.View).Header).Text);
                Assert.Equal("工具", Assert.IsAssignableFrom<TextBlock>(Find(menu.Items, MenuItemConstants.Tool).Header).Text);
                Assert.Equal("_File", Find(menu.Items, MenuItemConstants.File).Header);
                Assert.Equal("帮助(_H)", Find(secondaryMenu.Items, MenuItemConstants.Help).Header);
                Assert.Equal("Ctrl+F12", Find(Find(secondaryMenu.Items, MenuItemConstants.Help).Items, ActionId).InputGestureText);

                manager.RefreshMenuItemsByGuid(MenuItemConstants.Help);
                Assert.Equal(string.Empty, Find(Find(menu.Items, MenuItemConstants.Help).Items, ActionId).InputGestureText);
                manager.RebuildAllMenus();
                var help = Find(menu.Items, MenuItemConstants.Help);
                var action = Find(help.Items, ActionId);
                Assert.Equal(string.Empty, action.InputGestureText);
                Assert.Equal("测试", Assert.IsAssignableFrom<TextBlock>(action.Header).Text);
                Assert.Equal("测试(_Q)", Assert.IsAssignableFrom<IMenuItem>(action.Tag).Header);
                Assert.Same(CueProvider.Action, action.Command);

                window.Show();
                Drain(window);
                Assert.Equal("Alt+H", new MenuItemAutomationPeer(help).GetAccessKey());
                // ProcessKey does not press Alt, so WPF resolves the top-level key in the menu scope.
                AccessKeyManager.ProcessKey(menu, "H", false);
                Drain(window);
                Assert.True(help.IsSubmenuOpen);
                AccessKeyManager.ProcessKey(help, "Q", false);
                Drain(window);
                Assert.Equal(1, invocations);
            }
            finally
            {
                CueProvider.Enabled = false;
                manager.UnregisterMenu(menu);
                manager.UnregisterMenu(secondaryMenu);
                window.Close();
            }
        });
    }

    private static MenuItem Find(ItemCollection items, string id) => items.OfType<MenuItem>()
        .Single(item => item.Tag is IMenuItem source && source.GuidId == id);

    private static void Drain(Window window) => window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    public sealed class CueProvider : IMenuItemProvider
    {
        internal static bool Enabled { get; set; }
        internal static RoutedCommand Action { get; } = new(nameof(Action), typeof(CueProvider), new InputGestureCollection
        {
            new KeyGesture(Key.F12, ModifierKeys.Control),
        });

        public IEnumerable<MenuItemMetadata> GetMenuItems()
        {
            if (!Enabled) return [];

            return
            [
                Item(MenuItemConstants.Help, "帮助(_H)"),
                Item(MenuItemConstants.View, "_View"),
                Item(MenuItemConstants.Tool, "工具(_T)"),
                Item(MenuItemConstants.File, "_File"),
                Item(ActionId, "测试(_Q)", MenuItemConstants.Help, "Ctrl+F12"),
            ];
        }

        private static MenuItemMetadata Item(string id, string header, string owner = MenuItemConstants.Menu, string? gesture = null) => new()
        {
            TargetName = MenuItemConstants.GlobalTarget,
            OwnerGuid = owner,
            GuidId = id,
            Header = header,
            InputGestureText = gesture,
            Command = Action,
        };
    }
}
