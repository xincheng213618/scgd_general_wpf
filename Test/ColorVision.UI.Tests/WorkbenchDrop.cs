using ColorVision.ImageEditor;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

internal static class WorkbenchDrop
{
    internal static WorkbenchFileRow FileRow(DependencyObject editor, string label) =>
        Assert.Single(editor.LogicalDescendants<WorkbenchFileRow>(), row =>
            row.LogicalDescendants<Button>().Any(button => AutomationProperties.GetName(button) == DisplayText.Get(label)));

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
