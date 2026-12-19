using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.Templates.Flow;
using FlowEngineLib;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Logical;
using FlowEngineLib.Node.Algorithm;
using FlowEngineLib.Start;
using ST.Library.UI.NodeEditor;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using FlowTimer = FlowEngineLib.simulator.Timer;

namespace ColorVision.UI.Tests;

public sealed class FlowControlNodeAppearanceTests
{
    [Fact]
    public void LongTitlesKeepCompactLayoutAndAllFourInputRowsAfterReload() => WpfTestHost.Invoke(() =>
    {
        using var editor = new STNodeEditor();
        using var start = new MQTTStartNode();
        var merge = new OLEDCombineQuaterImages_4In1Node();
        var end = new CVEndNode();
        STNode[] nodes = [start, merge, end];
        foreach (var node in nodes)
        {
            node.Create();
            editor.Nodes.Add(node);
        }
        foreach (var input in merge.GetAllInputOptions())
            Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(input));
        Assert.Equal(ConnectionStatus.Connected, merge.GetAllOutputOptions()[0].ConnectOption(end.m_in_start));
        var layout = new FlowGraphLayoutService(editor);
        layout.Apply();
        var bounds = nodes.Select(node => node.Rectangle).ToArray();
        Assert.Equal(new[] { 96, 160, 96 }, nodes.Select(node => node.Width));
        Assert.Equal(4, merge.GetAllInputOptions().Select(port => port.DotTop).Distinct().Count());
        Assert.All(merge.GetAllInputOptions(), port => Assert.True(port.DotTop + port.DotSize <= merge.Bottom));

        foreach (var node in nodes) node.Title += " · AOIRegisterPixels 超出宽度的自定义标题";
        layout.Apply();
        Assert.Equal(bounds, nodes.Select(node => node.Rectangle));
        var style = new FlowTemplateCoverStyle(STNodeVisualTheme.Light, true, 10, 0.3f);
        byte[] expected = FlowTemplateCoverRenderer.Render(editor.GetCanvasData(), style);
        merge.SetFixedWidth(340);
        byte[] legacy = editor.GetCanvasData();
        Assert.Equal(expected, FlowTemplateCoverRenderer.Render(legacy, style));
        using var copy = new STNodeEditor();
        copy.LoadCanvas(legacy);
        Assert.Equal(bounds, copy.Nodes.Cast<STNode>().Select(node => node.Rectangle));
        Assert.Equal(nodes.Select(node => node.Title), copy.Nodes.Cast<STNode>().Select(node => node.Title));
        Assert.Equal(5, copy.GetConnections().Length);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StaticControlNodesIgnoreProgressAndOrdinaryHeadersStillShowIt(bool dark)
    {
        WpfTestHost.Invoke(() =>
        {
            using var editor = new STNodeEditor
            {
                VisualTheme = dark ? STNodeVisualTheme.Dark : STNodeVisualTheme.Light,
                ShowGrid = false, ShowNodeShadow = false, ShowLocation = false
            };
            using var start = new MQTTStartNode();
            var ordinary = new CalibrationNode();
            STNode[] controls = [start, new LogicalANDNode(), new AnyPathMergeNode(), new CVEndNode(), new ManualConfirmNode(),
                new ManualBranchNode(), new ConditionBranchNode(), new FlowTerminationNode()];
            int left = 20;
            foreach (var node in controls.Append(ordinary))
            {
                node.Create();
                editor.Nodes.Add(node);
                node.Location = new Point(left, 20);
                left = node.Right + 30;
            }
            byte[] Pixels(STNode node)
            {
                using var bitmap = editor.GetCanvasImage(node.Rectangle);
                using var data = new MemoryStream();
                bitmap.Save(data, ImageFormat.Png);
                return data.ToArray();
            }
            foreach (STNode control in controls)
            {
                var info = control.CapturePreviewAppearance(new Dictionary<string, byte[]>());
                Assert.NotNull(info.EndCap);
                Assert.Equal(start.TitleColor, control.TitleColor);
                Assert.Equal("Segoe UI", info.FontName);
                control.TitleProgress = 0f;
                byte[] before = Pixels(control);
                control.TitleProgress = 0.63f;
                Assert.Equal(before, Pixels(control));
            }
            byte[] header = Pixels(ordinary);
            ordinary.TitleProgress = 0.63f;
            Assert.NotEqual(header, Pixels(ordinary));
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void TimerFillsLeftToRightInsideItsRoundedOutlineAndClearsOnReset(bool dark, bool legacyRows)
    {
        WpfTestHost.Invoke(() =>
        {
            using var editor = new STNodeEditor
            {
                VisualTheme = dark ? STNodeVisualTheme.Dark : STNodeVisualTheme.Light,
                ShowGrid = false, ShowNodeShadow = false, ShowLocation = false
            };
            var timer = new FlowTimer { Location = new Point(300, 100), Time = 2000 };
            timer.Create();
            editor.Nodes.Add(timer);
            if (legacyRows)
            {
                timer.OnLoadNode(new() { ["count"] = BitConverter.GetBytes(3) });
                for (int i = 0; i < 3; i++)
                {
                    var source = new CalibrationNode { Location = new Point(30, 25 + i * 150) };
                    source.Create();
                    editor.Nodes.Add(source);
                    Assert.Equal(ConnectionStatus.Connected, source.GetAllOutputOptions()[0].ConnectOption(timer.GetAllInputOptions()[i]));
                }
                Assert.True(timer.Height > timer.TitleHeight);
            }
            Rectangle bounds = timer.Rectangle;
            Bitmap Frame(float progress)
            {
                timer.TitleProgress = progress;
                return (Bitmap)editor.GetCanvasImage(bounds);
            }
            using var idle = Frame(0f);
            using var halfway = Frame(0.5f);
            using var later = Frame(0.8f);
            using var cleared = Frame(-1f);
            Assert.Equal(idle.GetPixel(2, 2), halfway.GetPixel(2, 2));
            foreach (int y in new[] { 10, bounds.Height - 10 })
            {
                int left = bounds.Width / 4, right = bounds.Width * 3 / 4;
                Assert.NotEqual(idle.GetPixel(left, y), halfway.GetPixel(left, y));
                Assert.Equal(idle.GetPixel(right, y), halfway.GetPixel(right, y));
                Assert.Equal(halfway.GetPixel(left, y), later.GetPixel(right, y));
                Assert.Equal(idle.GetPixel(left, y), cleared.GetPixel(left, y));
                Assert.Equal(idle.GetPixel(right, y), cleared.GetPixel(right, y));
            }
            Assert.Equal(bounds, timer.Rectangle);
            Assert.Equal("2000 ms", timer.GetCompactSummary());
        });
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public void LegacyTimerCoverMatchesReloadedGraphWithOnlyItsWiredRows(int inputs, int outputs)
    {
        WpfTestHost.Invoke(() =>
        {
            using var editor = new STNodeEditor();
            var branch = new ManualBranchNode { Location = new Point(20, 20) };
            var timer = new FlowTimer { Location = new Point(250, 20) };
            var merge = new AnyPathMergeNode { Location = new Point(480, 20), Title = "任一路汇合" };
            foreach (var node in new STNode[] { branch, timer, merge })
            {
                node.Create();
                editor.Nodes.Add(node);
            }
            timer.OnLoadNode(new() { ["count"] = BitConverter.GetBytes(3) });
            for (int i = 0; i < inputs; i++)
                Assert.Equal(ConnectionStatus.Connected, branch.GetAllOutputOptions()[i].ConnectOption(timer.GetAllInputOptions()[i]));
            for (int i = 0; i < outputs; i++)
                Assert.Equal(ConnectionStatus.Connected, timer.GetAllOutputOptions()[i].ConnectOption(merge.GetAllInputOptions()[i]));

            var style = new FlowTemplateCoverStyle(STNodeVisualTheme.Light, true, 10, 0.3f);
            byte[] data = editor.GetCanvasData();
            byte[] legacyCover = FlowTemplateCoverRenderer.Render(data, style);
            using var copy = new STNodeEditor();
            copy.LoadCanvas(data);
            Assert.Equal(Math.Max(inputs, outputs), copy.Nodes.OfType<FlowTimer>().Single().InputOptionsCount);
            Assert.Equal("OR", copy.Nodes.OfType<AnyPathMergeNode>().Single().Title);
            Assert.Equal(inputs + outputs, copy.GetConnections().Length);
            Assert.Equal(legacyCover, FlowTemplateCoverRenderer.Render(copy.GetCanvasData(), style));
        });
    }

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

    [Fact]
    public void PreviewShowsSavedSettingsWithoutRestoringTheNode()
    {
        var timer = new FlowTimer { Time = 375 };
        var branch = new ManualBranchNode { SelectedPath = ManualBranchPath.B };
        var exit = new FlowTerminationNode { TerminationStatus = FlowTerminationStatus.Canceled };
        foreach (STNode node in new STNode[] { timer, branch, exit }) node.Create();
        var timerState = STNodeSavedState.Parse(timer.GetSaveData()).Properties;
        var branchState = STNodeSavedState.Parse(branch.GetSaveData()).Properties;
        var exitState = STNodeSavedState.Parse(exit.GetSaveData()).Properties;
        timer.Time = 2000;
        branch.SelectedPath = ManualBranchPath.A;
        exit.TerminationStatus = FlowTerminationStatus.Completed;
        Assert.Equal("375 ms", timer.CapturePreviewAppearance(timerState).Detail);
        Assert.Equal("B", branch.CapturePreviewAppearance(branchState).Detail);
        Assert.Equal("Canceled", exit.CapturePreviewAppearance(exitState).Detail);
        Assert.Equal(2000, timer.Time);
        Assert.Equal(ManualBranchPath.A, branch.SelectedPath);
        Assert.Equal(FlowTerminationStatus.Completed, exit.TerminationStatus);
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
