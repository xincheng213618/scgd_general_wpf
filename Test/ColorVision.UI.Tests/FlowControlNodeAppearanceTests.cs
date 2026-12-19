using ColorVision.Engine.FlowProcessing.Editor;
using FlowEngineLib;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using FlowEngineLib.Logical;
using ST.Library.UI.NodeEditor;
using System.Drawing;
using System.Text;

namespace ColorVision.UI.Tests;

public sealed class FlowControlNodeAppearanceTests
{
    [Fact]
    public void ManualConfirmationKeepsItsDynamicRowsAcrossResizeAndReload()
    {
        WpfTestHost.Invoke(() =>
        {
            using var editor = new STNodeEditor();
            var hub = new ManualConfirmNode();
            var first = new CalibrationNode { Location = new Point(20, 40) };
            var second = new CalibrationNode { Location = new Point(20, 180) };
            hub.Location = new Point(300, 100);
            foreach (var node in new STNode[] { first, second, hub })
            {
                node.Create();
                editor.Nodes.Add(node);
            }
            CheckRows(hub, 1);
            Assert.Equal(ConnectionStatus.Connected, first.GetAllOutputOptions()[0].ConnectOption(hub.GetAllInputOptions()[0]));
            CheckRows(hub, 2);
            Assert.Equal(ConnectionStatus.Connected, second.GetAllOutputOptions()[0].ConnectOption(hub.GetAllInputOptions()[1]));
            CheckRows(hub, 3);
            using var copy = new STNodeEditor();
            copy.LoadCanvas(editor.GetCanvasData());
            CheckRows(copy.Nodes.Cast<STNode>().Single(n => n.GetType() == hub.GetType()), 3);
            Assert.Equal(ConnectionStatus.DisConnected, first.GetAllOutputOptions()[0].DisConnectOption(hub.GetAllInputOptions()[0]));
            CheckRows(hub, 2);
            Assert.Same(second, Assert.Single(hub.GetAllInputOptions()[0].ConnectedOption).Owner);

            static void CheckRows(STNode node, int count)
            {
                Assert.Equal(count, node.InputOptionsCount);
                Assert.Equal(count, node.OutputOptionsCount);
                Assert.Equal(CVCommonNode.StandardNodeMinHeight + Math.Max(0, count - 2) * node.ItemHeight, node.Height);
                Assert.Equal(node.GetAllInputOptions().Select(p => p.DotTop), node.GetAllOutputOptions().Select(p => p.DotTop));
                Assert.Equal(count, node.GetAllInputOptions().Select(p => p.DotTop).Distinct().Count());
                foreach (var port in node.GetAllInputOptions().Concat(node.GetAllOutputOptions()))
                {
                    var point = new PointF(port.DotLeft + port.DotSize / 2, port.DotTop + port.DotSize / 2);
                    Assert.InRange(point.Y, node.Top, node.Bottom);
                    Assert.Same(port, node.Owner.FindNodeFromPoint(point).NodeOption);
                }
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LogicalGatesKeepCustomTitlesAndCanBeFoundByTheirEarlierNames(bool isOr)
    {
        WpfTestHost.Invoke(() =>
        {
            using var catalog = new STNodeTreeView();
            STNode Gate() => isOr ? new AnyPathMergeNode() : new LogicalANDNode();
            var type = isOr ? typeof(AnyPathMergeNode) : typeof(LogicalANDNode);
            catalog.AddNode(type);
            string[] titles = isOr ? ["任一路汇合", "任一路匯合", "OR"] : ["逻辑与", "邏輯與", "LogicalAND", "AND"];
            foreach (string title in titles.Append("自定义汇合"))
            {
                var original = Gate();
                original.Title = title;
                original.Create();
                var saved = STNodeSavedState.Parse(original.GetSaveData()).Properties;
                var copy = Gate();
                copy.Create();
                string expected = title == "自定义汇合" ? title : isOr ? "OR" : "AND";
                Assert.Equal(expected, copy.CapturePreviewAppearance(saved).Title);
                copy.OnLoadNode(saved);
                Assert.Equal(expected, copy.Title);
                if (title != "自定义汇合")
                {
                    catalog.Search(title);
                    Assert.Contains(type, catalog.GetVisibleTypes());
                }
            }
        });
    }

    [Fact]
    public void OrInspectorKeepsEditableTitleAndDropsLegacyDeviceCode() => WpfTestHost.Invoke(() =>
    {
        var merge = new AnyPathMergeNode();
        merge.Create();
        merge.OnLoadNode(new()
        {
            ["DeviceCode"] = Encoding.UTF8.GetBytes("DEV01"),
            ["Title"] = Encoding.UTF8.GetBytes("任一路汇合")
        });
        var metadata = FlowNodePropertyMetadataProvider.Instance;
        var fields = merge.GetType().GetProperties().Where(metadata.IsPropertyManaged).Where(metadata.IsBrowsable).ToArray();
        Assert.DoesNotContain(fields, field => field.Name == nameof(IFlowDeviceNode.DeviceCode));
        var title = Assert.Single(fields, field => !FlowNodePropertyMetadataProvider.AdvancedOptions.IsAdvancedProperty(field));
        Assert.Equal(nameof(STNode.Title), title.Name);
        Assert.Equal("OR", title.GetValue(merge));
        title.SetValue(merge, "分析汇合");
        var saved = STNodeSavedState.Parse(merge.GetSaveData()).Properties;
        Assert.Equal("分析汇合", Encoding.UTF8.GetString(saved["Title"]));
        Assert.DoesNotContain("DeviceCode", saved.Keys);
    });
}
