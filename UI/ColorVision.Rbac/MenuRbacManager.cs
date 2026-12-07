using ColorVision.Common.MVVM;
using ColorVision.Solution.Properties;
using ColorVision.UI.Menus;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ColorVision.Rbac;

public class MenuRbacManager : IRightMenuItemProvider
{
    public IEnumerable<MenuItemMetadata> GetMenuItems()
    {
        var icon = new TextBlock { FontFamily = new FontFamily("Segoe MDL2 Assets"), Text = "\uE77B" };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "GlobalTextBrush");

        yield return new MenuItemMetadata
        {
            Header = Resources.UserCenter,
            Order = 300,
            Icon = icon,
            Command = new RelayCommand(_ => OpenUserCenter(Application.Current.GetActiveWindow())),
            ContextMenu = new AccountMenu()
        };
    }

    internal static void OpenUserCenter(Window? owner) =>
        new RbacManagerWindow { Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
}
