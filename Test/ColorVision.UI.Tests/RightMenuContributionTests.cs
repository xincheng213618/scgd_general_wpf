using ColorVision.Common.MVVM;
using ColorVision.UI.Menus;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class RightMenuContributionTests
{
    [Fact]
    public void BrokenIteratorAndInvalidIconCannotPreventOtherButtonsFromLoading()
    {
        WpfTestHost.Invoke(() =>
        {
            var panel = new StackPanel();
            var icon = new TextBlock { Text = "1" };
            var usedIcon = new Border { Child = icon };
            var command = new RelayCommand(_ => { });
            var popup = new ContextMenu();
            MainWindow.PopulateRightMenu(panel, [
                new Provider(() => throw new InvalidOperationException("GetMenuItems")),
                new Provider(ThrowsAfterFirst),
                new Provider(() => null!),
                new Provider(() => [
                    new() { Header = "last", Order = 2, ContextMenu = popup },
                    null!,
                    new() { Header = "hidden", Visibility = Visibility.Collapsed },
                    new() { Header = "first", Command = command },
                    new() { Header = "already parented", Icon = icon },
                    new() { Header = "same order", Command = command }
                ])
            ]);

            Button[] buttons = panel.Children.Cast<Button>().ToArray();
            Assert.Equal(["first", "same order", "last"], buttons.Select(button => (string)button.ToolTip));
            Assert.Same(command, buttons[0].Command);
            Assert.Same(popup, buttons[^1].ContextMenu);
            Assert.Same(icon, usedIcon.Child);
        });
    }

    private static IEnumerable<MenuItemMetadata> ThrowsAfterFirst()
    {
        yield return new MenuItemMetadata { Header = "partial" };
        throw new InvalidOperationException("MoveNext");
    }

    private sealed class Provider(Func<IEnumerable<MenuItemMetadata>> create) : IRightMenuItemProvider
    {
        public IEnumerable<MenuItemMetadata> GetMenuItems() => create();
    }
}
