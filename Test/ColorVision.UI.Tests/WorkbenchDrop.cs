using System.Reflection;
using System.Windows;

namespace ColorVision.UI.Tests;

internal static class WorkbenchDrop
{
    internal static void Raise(FrameworkElement target, string path)
    {
        // WPF exposes the drop event but reserves its argument constructor for the drag/drop service.
        var data = new DataObject(DataFormats.FileDrop, new[] { path });
        var drop = (DragEventArgs)Activator.CreateInstance(typeof(DragEventArgs), BindingFlags.Instance | BindingFlags.NonPublic,
            null, [data, DragDropKeyStates.None, DragDropEffects.Copy, target, new Point()], null)!;
        drop.RoutedEvent = DragDrop.DropEvent;
        target.RaiseEvent(drop);
    }
}
