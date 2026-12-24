using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace ColorVision.Engine.Services.Results;

internal static class ResultRowContextMenu
{
    // Resolve the row on demand so scrolling through recycled containers never builds menus.
    internal static void OnOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not ListView list || e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(list, source) is not ListViewItem row)
            return;

        ContextMenu menu;
        switch (row.DataContext)
        {
            case ViewResultImage image:
                menu = image.ContextMenu;
                break;
            case ViewResultAlg algorithm:
                AlgorithmResultDataSaver.EnsureContextMenu(algorithm);
                menu = algorithm.ContextMenu;
                break;
            default:
                return;
        }

        menu.PlacementTarget = row;
        menu.Placement = e.CursorLeft == -1 && e.CursorTop == -1 ? PlacementMode.Center : PlacementMode.MousePoint;
        menu.IsOpen = true;
        e.Handled = true;
    }
}
