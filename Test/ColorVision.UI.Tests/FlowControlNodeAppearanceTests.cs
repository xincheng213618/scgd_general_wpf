using FlowEngineLib;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Logical;
using FlowEngineLib.Start;
using ST.Library.UI.NodeEditor;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using FlowTimer = FlowEngineLib.simulator.Timer;

namespace ColorVision.UI.Tests;

public sealed class FlowControlNodeAppearanceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProgressChangesOnlyTheOrdinaryNodeHeader(bool dark)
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
            STNode[] controls = [start, new LogicalANDNode(), new CVEndNode(), new ManualConfirmNode(),
                new FlowTimer(), new ManualBranchNode(), new ConditionBranchNode(), new FlowTerminationNode()];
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
    [InlineData(true)]
    [InlineData(false)]
    public void DynamicControlPortsKeepTheirRowsAcrossResizeAndReload(bool timer)
    {
        WpfTestHost.Invoke(() =>
        {
            using var editor = new STNodeEditor();
            STNode hub = timer ? new FlowTimer() : new ManualConfirmNode();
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

    [Fact]
    public void AndKeepsCustomTitlesAndCanBeFoundByItsEarlierNames()
    {
        WpfTestHost.Invoke(() =>
        {
            using var catalog = new STNodeTreeView();
            catalog.AddNode(typeof(LogicalANDNode));
            foreach (string title in new[] { "逻辑与", "邏輯與", "LogicalAND", "AND", "自定义汇合" })
            {
                var original = new LogicalANDNode { Title = title };
                original.Create();
                var saved = STNodeSavedState.Parse(original.GetSaveData()).Properties;
                var copy = new LogicalANDNode();
                copy.Create();
                string expected = title == "自定义汇合" ? title : "AND";
                Assert.Equal(expected, copy.CapturePreviewAppearance(saved).Title);
                copy.OnLoadNode(saved);
                Assert.Equal(expected, copy.Title);
                if (expected == "AND")
                {
                    catalog.Search(title);
                    Assert.Contains(typeof(LogicalANDNode), catalog.GetVisibleTypes());
                }
            }
        });
    }
}
