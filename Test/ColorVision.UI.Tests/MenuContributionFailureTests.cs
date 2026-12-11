using ColorVision.UI.Menus;
using System.IO;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class MenuContributionFailureTests
{
    private static Func<string>? _readBrokenHeader;

    [Fact]
    public void FailedPluginHeadersDoNotStopWindowMenuOrSubmenuRefresh()
    {
        WpfTestHost.Invoke(() =>
        {
            var manager = MenuManager.GetInstance();
            var menu = new Menu();
            AssemblyHandler.GetInstance().RegisterAssembly(typeof(MenuContributionFailureTests).Assembly);
            int failedHeaderReads = 0;
            _readBrokenHeader = () =>
            {
                failedHeaderReads++;
                throw new FileNotFoundException("Plugin menu dependency could not load.", "PluginDependency.dll");
            };
            try
            {
                manager.LoadMenuForWindow(TestMenu.WindowTarget, menu, type => typeof(TestMenu).IsAssignableFrom(type));
                Assert.True(failedHeaderReads > 0);
                var root = Assert.IsType<MenuItem>(Assert.Single(menu.Items.Cast<object>()));
                Assert.Equal("Available menu", root.Header);
                AssertHealthyChild(root);

                int failuresBeforeRefresh = failedHeaderReads;
                manager.RefreshMenuItemsByGuid(nameof(HealthyRoot));
                Assert.True(failedHeaderReads > failuresBeforeRefresh);
                AssertHealthyChild(root);
            }
            finally
            {
                _readBrokenHeader = null;
                manager.UnregisterMenu(menu);
            }
        });
    }

    private static void AssertHealthyChild(MenuItem root)
    {
        var child = Assert.IsType<MenuItem>(Assert.Single(root.Items.Cast<object>()));
        Assert.Equal("Available action", child.Header);
    }

    public abstract class TestMenu : MenuItemBase
    {
        internal const string WindowTarget = "MenuContributionFailureTest";
        public override string TargetName => WindowTarget;
        public override ICommand Command => ApplicationCommands.Open;
    }

    public sealed class HealthyRoot : TestMenu
    {
        public override string Header => "Available menu";
        public override int Order => 10;
    }

    public sealed class HealthyChild : TestMenu
    {
        public override string OwnerGuid => nameof(HealthyRoot);
        public override string Header => "Available action";
        public override int Order => 10;
    }

    public class BrokenRoot : TestMenu
    {
        public override string Header => _readBrokenHeader?.Invoke() ?? "Test menu";
    }

    public sealed class BrokenChild : BrokenRoot
    {
        public override string OwnerGuid => nameof(HealthyRoot);
    }
}
