using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.Templates.Flow;
using FlowEngineLib;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Logical;
using FlowEngineLib.Node.OLED;
using FlowEngineLib.Node.POI;
using FlowEngineLib.Start;
using ST.Library.UI.NodeEditor;
using System.Drawing;

namespace ColorVision.UI.Tests;

public sealed class SugiyamaLayoutTests
{
    [Fact]
    public void AutoLayoutMinimizesCrossingsWithoutReorderingPortsBasedOnTitle()
    {
        StaTest.Run(() =>
        {
            LayoutNode start = new("Start", 3);
            LayoutNode first = new("First capture", 6);
            LayoutNode second = new("Second capture", 6);
            LayoutNode upper = new("Upper analysis", 6);
            LayoutNode lower = new("Lower analysis", 6);
            LayoutNode merge = new("LogicalAND", 3);
            LayoutNode end = new("End", 2);
            LayoutNode disconnected = new("Disconnected", 2) { Left = 17, Top = 25 };
            foreach (LayoutNode node in new[] { start, first, second, upper, lower, merge, end, disconnected })
                node.Create();

            ConnectionInfo[] connections =
            [
                Connect(second, 5, lower, 4),
                Connect(start, 0, first, 0),
                Connect(start, 1, second, 0),
                Connect(merge, 0, end, 0),
                Connect(second, 0, upper, 2),
                new() { Output = second.DataOut, Input = upper.DataIn },
                Connect(first, 5, upper, 5),
                Connect(lower, 0, merge, 0),
                new() { Output = first.DataOut, Input = lower.DataIn },
                Connect(first, 0, lower, 2),
                Connect(upper, 0, merge, 1),
            ];

            new SugiyamaLayout(connections, 40, 35, 220, 80).Execute(start);

            // With distinct sockets on both ends, this order has five crossings. Reversing both
            // columns adds one at the start and one at the merge. A title never makes ports interchangeable.
            Assert.True(first.Top < second.Top);
            Assert.True(lower.Top < upper.Top);
            Assert.Equal(new[] { merge.Inputs[0], merge.Inputs[1], merge.Inputs[2], merge.DataIn }, merge.GetAllInputOptions());
            Assert.Equal((17, 25), (disconnected.Left, disconnected.Top));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutoLayoutMatchesCieAndPoiSocketsAndIgnoresAndConnectionOrder(bool reverse)
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true, ClientSize = new Size(1700, 780) };
            using var start = new MQTTStartNode();
            var camera = new LVCameraNode();
            var points = new BuildPOINode { Top = 20 };
            var calibration = new CalibrationNode { Top = 240 };
            var measure = new RealPOINode();
#pragma warning disable CS0618 // These two analysis steps belong to the existing POI workflow.
            var first = new POIAnalysisNode { ZIndex = 2 };
            var second = new POIAnalysisNode { ZIndex = 3 };
#pragma warning restore CS0618
            var join = new LogicalANDNode { Title = "分析完成" };
            var end = new CVEndNode();
            STNode[] nodes = [start, camera, points, calibration, measure, first, second, join, end];
            foreach (STNode node in nodes)
            {
                node.Create();
                editor.Nodes.Add(node);
            }
            void Link(STNode source, STNode target, string? port = null)
            {
                var output = source.GetAllOutputOptions().Single(option => option.DataType == typeof(CVStartCFC));
                var input = target.GetAllInputOptions().Single(option => target == join ? option.DataType == typeof(object)
                    : port != null ? option.Text == port : option.DataType == typeof(CVStartCFC));
                Assert.Equal(ConnectionStatus.Connected, output.ConnectOption(input));
            }
            Link(start, camera);
            Link(camera, points);
            Link(camera, calibration);
            Link(points, measure, "IN_POI");
            Link(calibration, measure, "IN_CIE");
            Link(measure, first);
            Link(measure, second);
            Link(reverse ? second : first, join);
            Link(reverse ? first : second, join);
            Link(join, end);
            var inputs = join.GetAllInputOptions();
            var wires = editor.GetConnections().Select(edge => (edge.Output, edge.Input)).ToHashSet();
            var before = nodes.Select(node => node.Location).ToArray();
            editor.ClearHistory();
            var layout = new FlowGraphLayoutService(editor);
            layout.Apply();
            var after = nodes.Select(node => node.Location).ToArray();
            Assert.Equal(calibration.Left, points.Left);
            Assert.True(calibration.Bottom < points.Top);
            Assert.True(first.Bottom < second.Top);
            Assert.Equal(inputs, join.GetAllInputOptions());
            Assert.True(wires.SetEquals(editor.GetConnections().Select(edge => (edge.Output, edge.Input))));
            editor.Undo();
            Assert.Equal(before, nodes.Select(node => node.Location));
            editor.Redo();
            Assert.Equal(after, nodes.Select(node => node.Location));
            layout.Apply();
            Assert.Equal(after, nodes.Select(node => node.Location));
            Assert.Equal(inputs, join.GetAllInputOptions());
        });
    }

    [Fact]
    public void AttachedAutoLayoutUpdatesCanvasBoundsAndRemainsUndoable()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true, ClientSize = new Size(1200, 800) };
            using var start = new LayoutStartNode { Location = new Point(800, 600) };
            var next = new LayoutNode("Capture", 2) { Location = new Point(-450, -300) };
            var disconnected = new LayoutNode("Disconnected", 1) { Location = new Point(300, 200) };
            foreach (STNode node in new STNode[] { start, next, disconnected })
            {
                node.Create();
                editor.Nodes.Add(node);
            }
            Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(next.Inputs[0]));
            editor.ClearHistory();
            Point[] before = editor.Nodes.Cast<STNode>().Select(node => node.Location).ToArray();
            Rectangle boundsBefore = editor.CanvasValidBounds;

            new FlowGraphLayoutService(editor).Apply(40, 35);

            Point[] after = editor.Nodes.Cast<STNode>().Select(node => node.Location).ToArray();
            Rectangle expectedBounds = Rectangle.Union(Rectangle.Union(start.Rectangle, next.Rectangle), disconnected.Rectangle);
            expectedBounds.Inflate(60, 60);
            Assert.Equal(expectedBounds, editor.CanvasValidBounds);
            Assert.NotEqual(boundsBefore, editor.CanvasValidBounds);
            Assert.Equal(before[2], disconnected.Location);
            Assert.Single(editor.GetConnections());

            editor.Undo();
            Assert.Equal(before, editor.Nodes.Cast<STNode>().Select(node => node.Location));
            Assert.Equal(boundsBefore, editor.CanvasValidBounds);
            editor.Redo();
            Assert.Equal(after, editor.Nodes.Cast<STNode>().Select(node => node.Location));
            Assert.Equal(expectedBounds, editor.CanvasValidBounds);
        });
    }

    [Fact]
    public void CameraCaptureKeepsTerminalsLevelAndEquallySpaced()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor { ClientSize = new Size(1200, 800) };
            var preset = Assert.IsType<FlowTemplatePreset>(FlowTemplatePresets.Find("flow-camera-capture"));
            byte[] draft = Convert.FromBase64String(FlowTemplatePresets.CreateDraft(preset).DataBase64);
            using var snapshot = STNodeEditor.ReadCanvasSnapshot(draft);
            Assert.All(snapshot.Nodes, node => Assert.Equal(CVCommonNode.StandardNodeMinHeight, node.Height));
            editor.LoadCanvas(draft);
            var start = Assert.IsType<MQTTStartNode>(editor.Nodes[0]);
            var camera = editor.Nodes[1];
            var end = Assert.IsType<CVEndNode>(editor.Nodes[2]);

            AssertAligned();
            start.Top += 25;
            end.Top += 25;
            new FlowGraphLayoutService(editor).Apply();
            AssertAligned();

            void AssertAligned()
            {
                foreach (var terminal in new CVTerminalNode[] { start, end })
                {
                    Assert.Equal(camera.Top, terminal.Top);
                    Assert.Equal(camera.Bottom, terminal.Bottom);
                    Assert.Equal(96, terminal.Width);
                }
                Assert.True(camera.Left > start.Right);
                Assert.Equal(camera.Left - start.Right, end.Left - camera.Right);
                Assert.All(editor.GetConnections(), link =>
                    Assert.Equal(link.Output.DotTop + link.Output.DotSize / 2, link.Input.DotTop + link.Input.DotSize / 2));
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LogicalGatesKeepOneInputPointAndTerminalHeightAfterLayoutAndReload(bool isOr)
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor { ClientSize = new Size(1200, 800) };
            using var start = new MQTTStartNode();
            var upper = new CalibrationNode { Title = "A" };
            var lower = new CalibrationNode { Title = "B" };
            STNode Gate() => isOr ? new AnyPathMergeNode() : new LogicalANDNode();
            var join = Gate();
            join.Location = new Point(-200, 60);
            var end = new CVEndNode();
            foreach (var node in new STNode[] { start, upper, lower, join, end })
            {
                node.Create();
                editor.Nodes.Add(node);
            }
            foreach (var branch in new[] { upper, lower })
            {
                Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(branch.GetAllInputOptions().Single()));
                var inputs = join.GetAllInputOptions();
                var point = new PointF(join.Left, inputs[0].DotTop + inputs[0].DotSize / 2);
                var hit = editor.FindNodeFromPoint(point).NodeOption;
                Assert.Same(inputs.First(port => port.ConnectionCount == 0), hit);
                Assert.Equal(ConnectionStatus.Connected, branch.GetAllOutputOptions().Single().ConnectOption(hit));
            }
            Assert.Equal(ConnectionStatus.Connected, join.GetAllOutputOptions().Single().ConnectOption(end.m_in_start));
            new FlowGraphLayoutService(editor).Apply();
            AssertAligned(join, end);
            Assert.Equal(join.Left - upper.Right, end.Left - join.Right);

            // Simulate a saved, fixed-size hub from before the full-height title.
            join.Title = isOr ? "任一路汇合" : "逻辑与";
            join.SetFixedSize(CVCommonNode.StandardNodeWidth, 86);
            var detached = Gate();
            detached.Create();
            detached.OnLoadNode(STNodeSavedState.Parse(join.GetSaveData()).Properties);
            AssertAligned(detached, end);
            using var restored = new STNodeEditor();
            restored.LoadCanvas(editor.GetCanvasData());
            using var restoredStart = restored.Nodes.OfType<MQTTStartNode>().Single();
            var restoredJoin = restored.Nodes.Cast<STNode>().Single(n => n.GetType() == join.GetType());
            Assert.Equal(join.Location, restoredJoin.Location);
            Assert.Equal(5, restored.GetConnections().Length);
            Assert.Equal(new[] { "A", "B" }, restoredJoin.GetAllInputOptions().Take(2)
                .Select(port => Assert.Single(port.ConnectedOption).Owner.Title));
            AssertAligned(restoredJoin, restored.Nodes.OfType<CVEndNode>().Single());

            void AssertAligned(STNode hub, CVEndNode end)
            {
                Assert.Equal(end.Size, hub.Size);
                Assert.Equal(isOr ? "OR" : "AND", hub.Title);
                Assert.Equal(end.Top, hub.Top);
                Assert.Equal(hub.Rectangle, hub.TitleRectangle);
                var appearance = hub.CapturePreviewAppearance(new Dictionary<string, byte[]>());
                Assert.Same(STNodeEndCap.Middle, appearance.EndCap);
                var inputs = hub.GetAllInputOptions();
                Assert.Equal(isOr ? 2 : 3, inputs.Length);
                if (isOr) Assert.Equal(0, appearance.Inputs[1].DisplayAnchorIndex);
                Assert.All(inputs, input => Assert.Equal(inputs[0].DotRectangle, input.DotRectangle));
                Assert.Equal(end.m_in_start.DotTop, inputs[0].DotTop);
                Assert.Equal(end.m_in_start.DotTop, hub.GetAllOutputOptions().Single().DotTop);
            }
        });
    }

    [Fact]
    public void AutoLayoutAlignsBothTerminalPortsInTheMtfRoiFlow()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true, ClientSize = new Size(1200, 800) };
            var preset = Assert.IsType<FlowTemplatePreset>(FlowTemplatePresets.Find("flow-camera-mtf-roi"));
            editor.LoadCanvas(Convert.FromBase64String(FlowTemplatePresets.CreateDraft(preset).DataBase64));
            editor.ClearHistory();
            ConnectionInfo[] connections = editor.GetConnections();
            ConnectionInfo first = Assert.Single(connections, link => link.Output.Owner is BaseStartNode);
            ConnectionInfo terminal = Assert.Single(connections, link => link.Output.Owner is Algorithm2InNode && link.Input.Owner is CVEndNode);
            Assert.Equal(first.Output.DotTop + first.Output.DotSize / 2, first.Input.DotTop + first.Input.DotSize / 2);
            Point[] originalLocations = editor.Nodes.Cast<STNode>().Select(node => node.Location).ToArray();

            new FlowGraphLayoutService(editor).Apply();

            Assert.Equal(first.Output.DotTop + first.Output.DotSize / 2, first.Input.DotTop + first.Input.DotSize / 2);
            Assert.Equal(terminal.Output.DotTop + terminal.Output.DotSize / 2, terminal.Input.DotTop + terminal.Input.DotSize / 2);
            Assert.Equal(connections, editor.GetConnections());
            editor.Undo();
            Assert.Equal(originalLocations, editor.Nodes.Cast<STNode>().Select(node => node.Location));
        });
    }

    private sealed class LayoutStartNode() : BaseStartNode("Start") { }

    private static ConnectionInfo Connect(LayoutNode from, int output, LayoutNode to, int input)
        => new() { Output = from.Outputs[output], Input = to.Inputs[input] };

    private sealed class LayoutNode(string title, int portCount) : STNode
    {
        internal List<STNodeOption> Inputs { get; } = [];
        internal List<STNodeOption> Outputs { get; } = [];
        internal STNodeOption DataIn { get; private set; } = null!;
        internal STNodeOption DataOut { get; private set; } = null!;

        protected override void OnCreate()
        {
            base.OnCreate();
            Title = title;
            for (int port = 0; port < portCount; port++)
            {
                Inputs.Add(InputOptions.Add(port == 0 ? "IN" : $"IN_LOOP{port}", typeof(CVStartCFC), false));
                Outputs.Add(OutputOptions.Add(port == 0 ? "OUT" : $"OUT_LOOP{port}", typeof(CVStartCFC), false));
            }

            DataIn = InputOptions.Add("VALUE_IN", typeof(float), false);
            DataOut = OutputOptions.Add("VALUE_OUT", typeof(float), false);
        }
    }
}
