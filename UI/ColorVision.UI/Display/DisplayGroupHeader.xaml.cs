using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace ColorVision.UI;

internal partial class DisplayGroupHeader : UserControl
{
    internal DisplayGroupHeader(DisPlayManager manager, DisPlayGroupConfig group, int count)
    {
        InitializeComponent();
        DataContext = group;
        string itemCount = string.Format(Properties.Resources.DisplayControlItemCount, count);
        ExpandButton.ToolTip = $"{group.DisplayName} · {itemCount}";
        AutomationProperties.SetHelpText(ExpandButton, itemCount);
        ExpandButton.Click += (_, _) => manager.SetGroupExpanded(group, ExpandButton.IsChecked == true);
        if (DisPlayManager.IsDefaultGroup(group.Id))
            RenameButton.Visibility = Visibility.Collapsed;
        else
            RenameButton.Click += (_, _) => manager.RenameGroup(group);
    }

    private void OpenMenu_Click(object sender, RoutedEventArgs e)
    {
        ContextMenu.PlacementTarget = (Button)sender;
        ContextMenu.Placement = PlacementMode.Bottom;
        ContextMenu.IsOpen = true;
    }
}
