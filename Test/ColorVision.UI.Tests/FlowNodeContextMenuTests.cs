using ColorVision.Engine.FlowProcessing.Editor;
using FlowEngineLib.Base;
using ST.Library.UI.NodeEditor;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class FlowNodeContextMenuTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EditMenusCannotChangeDisabledEditorIncludingAlreadyOpenedMenus(bool disabledBeforeOpening)
    {
        WpfTestHost.Invoke(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true };
            var node = new FlowMenuTestNode();
            node.Create();
            editor.Nodes.Add(node);
            editor.ClearHistory();
            editor.EnableEdit = !disabledBeforeOpening;
            using var menus = new FlowNodeContextMenuService(editor, new FlowExecutionNavigator(editor));

            MenuItem[] edits = CreateEditItems(menus, node, out MenuItem history);
            Assert.True(history.IsEnabled);
            Assert.All(edits, item => Assert.Equal(!disabledBeforeOpening, item.IsEnabled));
            editor.EnableEdit = false;

            foreach (MenuItem item in edits)
            {
                // Raise the callback directly as well: a menu may have opened before editing was disabled.
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Same(node, Assert.Single(editor.Nodes.Cast<STNode>()));
                Assert.False(node.LockOption);
                Assert.False(node.LockLocation);
                Assert.False(editor.CanUndo);
                Assert.False(editor.IsModified);
            }

            Assert.True(history.IsEnabled);
        });
    }

    private static MenuItem[] CreateEditItems(FlowNodeContextMenuService menus, STNode node, out MenuItem history)
    {
        var nodeMenu = new ContextMenu();
        Invoke(menus, "AddNodeMenuItems", nodeMenu.Items, node);
        MenuItem historyItem = nodeMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, ColorVision.Engine.Properties.Resources.Flow_NodeExecutionDetails));
        history = historyItem;
        MenuItem[] nodeEdits = nodeMenu.Items.OfType<MenuItem>()
            .Where(item => !ReferenceEquals(item, historyItem) && !Equals(item.Header, FlowEngineLib.Repeat.FlowRepeatRegion.Text("重复执行…")))
            .ToArray();
        Assert.Equal(4, nodeEdits.Length);

        var creationMenu = new ContextMenu();
        Invoke(menus, "AddNodeCreationMenuItems", creationMenu.Items);
        MenuItem create = Descendants(creationMenu.Items).Single(item => Equals(item.Header, FlowMenuTestNode.MenuTitle));
        return [.. nodeEdits, create];
    }

    private static IEnumerable<MenuItem> Descendants(ItemCollection items)
    {
        foreach (MenuItem item in items.OfType<MenuItem>())
        {
            yield return item;
            foreach (MenuItem descendant in Descendants(item.Items))
                yield return descendant;
        }
    }

    private static void Invoke(FlowNodeContextMenuService menus, string name, params object[] args)
        => typeof(FlowNodeContextMenuService).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(menus, args);
}

[STNode("Editor menu test")]
public sealed class FlowMenuTestNode : CVCommonNode
{
    public const string MenuTitle = "Context menu test node";

    public FlowMenuTestNode() : base(MenuTitle, nameof(FlowMenuTestNode), MenuTitle) { }

    protected override void OnCreate()
    {
        base.OnCreate();
        InputOptions.Add("IN", typeof(string), true);
        OutputOptions.Add("OUT", typeof(string), false);
    }
}
