using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.Nodes;
using FlowEngineLib.Base;
using ST.Library.UI.NodeEditor;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class FlowNodeContextMenuTests
{
    [Fact]
    public void DeviceCreationMenusKeepWorkflowOrderAndPgSubmenu()
    {
        WpfTestHost.Invoke(() =>
        {
            CultureInfo previousCulture = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
                using var editor = new STNodeEditor();
                using var menus = new FlowNodeContextMenuService(editor, new FlowExecutionNavigator(editor));
                var creationMenu = new ContextMenu();
                Invoke(menus, "AddNodeCreationMenuItems", creationMenu.Items);
                MenuItem camera = Assert.Single(creationMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, "相机"));

                Assert.Equal(new[]
                {
                    "校正", "L/BV相机", "CV相机", "通用相机", "相机取图"
                }, camera.Items.Cast<object>().Select(item => item is Separator ? "---" : Assert.IsType<MenuItem>(item).Header));

                MenuItem sensor = Assert.Single(creationMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, "传感器"));
                MenuItem pg = Assert.Single(sensor.Items.OfType<MenuItem>(), item => Equals(item.Header, "PG"));
                Assert.Equal(4, pg.Items.OfType<MenuItem>().Count());
                Assert.DoesNotContain(creationMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, "PG"));
                Assert.Contains(typeof(FlowEngineLib.TempCommonSensorNode), FlowNodeContextMenuService.GetNodeCreationMenuPaths().Keys);
            }
            finally { CultureInfo.CurrentUICulture = previousCulture; }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OtherIsLastAndCanAddTheCombinedAoiNode(bool listView)
    {
        WpfTestHost.Invoke(() =>
        {
            CultureInfo previousCulture = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
                using var editor = new STNodeEditor();
                using var menus = new FlowNodeContextMenuService(editor, new FlowExecutionNavigator(editor));
                Type? selectedStep = null;
                var removeStep = new MenuItem { Header = "删除步骤" };
                ContextMenu creationMenu;
                if (listView)
                    creationMenu = menus.CreateStepMenu(type => selectedStep = type, null, menu => menu.Items.Add(removeStep));
                else
                {
                    creationMenu = new ContextMenu();
                    Invoke(menus, "AddNodeCreationMenuItems", creationMenu.Items);
                }

                MenuItem other = Assert.Single(creationMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, "其他"));
                Assert.Same(other, creationMenu.Items[creationMenu.Items.Count - 1]);
                MenuItem combined = Assert.Single(Descendants(creationMenu.Items), item => Equals(item.Header, "AOI 定位+提取相机"));
                Assert.Contains(combined, other.Items.OfType<MenuItem>());

                combined.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                if (listView)
                {
                    Assert.Same(removeStep, creationMenu.Items[creationMenu.Items.Count - 2]);
                    Assert.Equal(typeof(FlowEngineLib.AOILocAndRegPixelsCameraNode), selectedStep);
                    Assert.DoesNotContain(other.Items.OfType<MenuItem>(), item => Equals(item.Header, "AOI 提取相机（参数）"));
                }
                else
                    Assert.IsType<FlowEngineLib.AOILocAndRegPixelsCameraNode>(Assert.Single(editor.Nodes.Cast<STNode>()));
            }
            finally { CultureInfo.CurrentUICulture = previousCulture; }
        });
    }

    [Fact]
    public void LuminousAreaCreationMenusAddLocalAndLegacyNodesFromTheirOwnCategories()
    {
        WpfTestHost.Invoke(() =>
        {
            CultureInfo previousCulture = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
                using var editor = new STNodeEditor();
                using var menus = new FlowNodeContextMenuService(editor, new FlowExecutionNavigator(editor));
                var creationMenu = new ContextMenu();
                Invoke(menus, "AddNodeCreationMenuItems", creationMenu.Items);

                MenuItem algorithm = Assert.Single(creationMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, "算法"));
                MenuItem other = Assert.Single(creationMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, "其他"));
                MenuItem local = Assert.Single(algorithm.Items.OfType<MenuItem>(), item => Equals(item.Header, "发光区定位"));
                MenuItem legacy = Assert.Single(other.Items.OfType<MenuItem>(), item => Equals(item.Header, "发光区定位"));

                local.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                legacy.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Collection(editor.Nodes.Cast<STNode>(),
                    node => Assert.IsType<LocalFindLuminousAreaNode>(node),
                    node => Assert.IsType<FlowEngineLib.Node.Algorithm.AlgorithmFindLightAreaNode>(node));
            }
            finally { CultureInfo.CurrentUICulture = previousCulture; }
        });
    }

    [Theory]
    [InlineData(typeof(FlowEngineLib.RealCommonSensorNode))]
    [InlineData(typeof(FlowEngineLib.CommonSensorNode))]
    [InlineData(typeof(FlowEngineLib.Start.ManualFlowStartNode))]
    [InlineData(typeof(FlowEngineLib.Node.Algorithm.AlgorithmGhostV2Node))]
    [InlineData(typeof(FlowEngineLib.Node.Algorithm.AlgorithmFindLightAreaNode))]
    [InlineData(typeof(FlowEngineLib.Node.Algorithm.AlgorithmBlackMuraNode))]
    [InlineData(typeof(FlowEngineLib.Node.POI.POIAnalysisNode))]
    [InlineData(typeof(FlowEngineLib.AlgorithmEQENode))]
    [InlineData(typeof(FlowEngineLib.Node.Camera.CVAOICameraNode))]
    [InlineData(typeof(FlowEngineLib.Node.Camera.CVAOI2CameraNode))]
    [InlineData(typeof(FlowEngineLib.AOILocatePixelsCameraNode))]
    [InlineData(typeof(FlowEngineLib.AOIRegisterPixelsCameraNode))]
    [InlineData(typeof(FlowEngineLib.AOILocAndRegPixelsCameraNode))]
    public void DeprecatedNodesAreListedUnderOtherAndPreserveExistingFlowData(Type type) => WpfTestHost.Invoke(() =>
    {
        Assert.Equal(FlowNodeContextMenuService.LocalizeNodeMenuPath("其他"), FlowNodeContextMenuService.GetNodeCreationMenuPaths()[type]);
        using var original = new STNodeEditor();
        var node = (STNode)Activator.CreateInstance(type)!;
        node.Create();
        node.Title = "已有流程节点";
        ((CVCommonNode)node).NodeName = "legacy-hidden-node";
        ((IFlowDeviceNode)node).DeviceCode = "legacy-device";
        if (node is FlowEngineLib.RealCommonSensorNode sensor)
        {
            sensor.CmdSend = "514D";
            sensor.CmdReceive = "4F4B";
            sensor.CmdTimeout = 456;
        }
        if (node is FlowEngineLib.Node.Algorithm.AlgorithmFindLightAreaNode luminous)
        {
            luminous.TempName = "legacy-aa-template";
            luminous.SavePOITempName = "legacy-poi-template";
            luminous.OIndex = "[3,2,1,0]";
        }
        original.Nodes.Add(node);
        using var restored = new STNodeEditor();
        restored.LoadCanvas(original.GetCanvasData());
        STNode restoredNode = Assert.Single(restored.Nodes.Cast<STNode>());
        Assert.Equal(type, restoredNode.GetType());
        Assert.Equal(node.GetSaveData(), restoredNode.GetSaveData());
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CopyAndDeleteTargetSelectionOnlyWhenClickedNodeIsSelected(bool clickedSelection)
    {
        WpfTestHost.Invoke(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true };
            var nodes = Enumerable.Range(0, 3).Select(index => new FlowMenuTestNode { Left = index * 220 }).ToArray();
            foreach (FlowMenuTestNode node in nodes) { node.Create(); editor.Nodes.Add(node); }
            nodes[0].GetAllOutputOptions().Single().ConnectOption(nodes[1].GetAllInputOptions().Single());
            nodes[0].SetSelected(true, false);
            nodes[1].SetSelected(true, false);
            editor.ClearHistory();
            using var menus = new FlowNodeContextMenuService(editor, new FlowExecutionNavigator(editor));
            MenuItem[] edits = CreateEditItems(menus, nodes[clickedSelection ? 0 : 2], out _);

            edits[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            STNode[] copies = editor.Nodes.Cast<STNode>().Except(nodes).OrderBy(node => node.Left).ToArray();
            Assert.Equal(clickedSelection ? 2 : 1, copies.Length);
            Assert.Equal(clickedSelection ? new[] { 30, 250 } : new[] { 470 }, copies.Select(node => node.Left));
            Assert.Equal(clickedSelection ? 2 : 1, editor.GetConnectionInfo().Length);
            editor.Undo();
            Assert.Equal(nodes, editor.Nodes.Cast<STNode>());
            Assert.Single(editor.GetConnectionInfo());
            Assert.False(editor.CanUndo);

            edits[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(clickedSelection ? new[] { nodes[2] } : nodes.Take(2), editor.Nodes.Cast<STNode>());
            editor.Undo();
            Assert.Equal(nodes, editor.Nodes.Cast<STNode>());
            Assert.Single(editor.GetConnectionInfo());
            Assert.False(editor.CanUndo);
            Assert.False(editor.IsModified);
        });
    }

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

    [Fact]
    public void EnabledEditMenusStillCreateCopyDeleteAndUndo()
    {
        WpfTestHost.Invoke(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true };
            var node = new FlowMenuTestNode();
            node.Create();
            editor.Nodes.Add(node);
            editor.ClearHistory();
            using var menus = new FlowNodeContextMenuService(editor, new FlowExecutionNavigator(editor));

            MenuItem[] edits = CreateEditItems(menus, node, out _);
            edits[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(2, editor.Nodes.Count);
            editor.Undo();
            Assert.Same(node, Assert.Single(editor.Nodes.Cast<STNode>()));

            edits[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Empty(editor.Nodes.Cast<STNode>());
            editor.Undo();
            Assert.Same(node, Assert.Single(editor.Nodes.Cast<STNode>()));

            edits[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.True(node.LockOption);
            editor.Undo();
            Assert.False(node.LockOption);

            edits[3].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.True(node.LockLocation);
            editor.Undo();
            Assert.False(node.LockLocation);

            edits[4].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(2, editor.Nodes.Count);
            Assert.All(editor.Nodes.Cast<STNode>(), item => Assert.IsType<FlowMenuTestNode>(item));
            editor.Undo();
            Assert.Same(node, Assert.Single(editor.Nodes.Cast<STNode>()));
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
