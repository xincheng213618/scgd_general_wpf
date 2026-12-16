using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Start;
using ST.Library.UI.NodeEditor;
using System.Reflection;
using System.Windows.Input;
using Drawing = System.Drawing;

namespace ColorVision.UI.Tests;

public class STNodeConnectionInteractionTests
{
    [Fact]
    public void HoverFindsTheFirstOverlappingConnectionAlongItsDetour()
    {
        WpfTestHost.Invoke(() =>
        {
            using var editor = new ConnectionEditor { EnableEdit = true, LimitCanvasToContentBounds = false };
            var first = new FlowMenuTestNode();
            var second = new FlowMenuTestNode();
            var target = new FlowMenuTestNode();
            foreach (var node in new[] { first, second, target })
                node.Create();
            first.Left = second.Left = 400;
            target.Left = 80;
            first.Top = second.Top = target.Top = 70;
            editor.Nodes.AddRange([first, second, target]);

            var firstOutput = first.GetAllOutputOptions().Single();
            var secondOutput = second.GetAllOutputOptions().Single();
            // Use distinct inputs at identical coordinates so the two curves overlap.
            var otherTarget = new FlowMenuTestNode();
            otherTarget.Create();
            otherTarget.Location = target.Location;
            editor.Nodes.Add(otherTarget);
            var input = target.GetAllInputOptions().Single();
            var otherInput = otherTarget.GetAllInputOptions().Single();
            Assert.Equal(ConnectionStatus.Connected, firstOutput.ConnectOption(input));
            Assert.Equal(ConnectionStatus.Connected, secondOutput.ConnectOption(otherInput));
            editor.DrawConnections();

            var detour = new Drawing.PointF(
                (firstOutput.DotLeft + firstOutput.DotSize + input.DotLeft - 1) / 2f,
                Math.Max(firstOutput.DotTop + firstOutput.DotSize / 2, input.DotTop + input.DotSize / 2) + 70);
            Assert.False(editor.SetHoveredConnection(new Drawing.PointF(-500, -500)));
            Assert.True(editor.SetHoveredConnection(detour));
            Assert.Equal(ConnectionStatus.DisConnected, editor.DisconnectHovered());
            var remaining = Assert.Single(editor.GetConnections());
            Assert.Same(secondOutput, remaining.Output);
        });
    }

    [Fact]
    public void BecomingReadOnlyDuringConnectionDragCancelsTheEditAndLeavesHistoryClean()
    {
        WpfTestHost.Invoke(() =>
        {
            using var editor = new ConnectionEditor { EnableHistory = true, LimitCanvasToContentBounds = false };
            var source = new FlowMenuTestNode();
            var target = new FlowMenuTestNode();
            source.Create(); target.Create();
            source.Left = 100;
            target.Left = 400;
            editor.Nodes.AddRange([source, target]);
            STNodeOption output = source.GetAllOutputOptions().Single();
            STNodeOption input = target.GetAllInputOptions().Single();
            editor.ClearHistory();

            editor.BeginConnection(output);
            editor.EnableEdit = false;
            editor.ReleaseOver(input);

            Assert.Empty(editor.GetConnections());
            Assert.False(editor.IsModified);
            Assert.False(editor.CanUndo);

            editor.EnableEdit = true;
            editor.BeginConnection(output);
            editor.ReleaseOver(input);

            Assert.Single(editor.GetConnections());
            Assert.True(editor.IsModified);
            editor.Undo();
            Assert.Empty(editor.GetConnections());
            Assert.False(editor.CanUndo);
        });
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(10, true)]
    public void TerminalHitTestingAndSelectionFollowTheRoundedOuterEdge(int radius, bool dark)
    {
        WpfTestHost.Invoke(() =>
        {
            var theme = dark ? STNodeVisualTheme.Dark : STNodeVisualTheme.Light;
            using var editor = new STNodeEditor
            {
                VisualTheme = theme, NodeCornerRadius = radius, ShowGrid = false, ShowNodeShadow = false
            };
            using var start = new MQTTStartNode { Location = new Drawing.Point(20, 20) };
            var end = new CVEndNode { Location = new Drawing.Point(200, 20) };
            start.Create();
            end.Create();
            editor.Nodes.AddRange([start, end]);
            editor.AddSelectedNode(start);
            editor.AddSelectedNode(end);
            using var image = (Drawing.Bitmap)editor.GetCanvasImage(new Drawing.Rectangle(0, 0, 340, 130));
            foreach (var node in new CVTerminalNode[] { start, end })
            {
                int outer = node == start ? node.Left + 6 : node.Right - 6;
                int inner = node == start ? node.Right - 6 : node.Left + 6;
                int y = node.Top + 6;
                Assert.Null(editor.FindNodeFromPoint(new Drawing.PointF(outer, y)).Node);
                Assert.Same(node, editor.FindNodeFromPoint(new Drawing.PointF(inner, y)).Node);
                Assert.Same(node, editor.FindNodeFromPoint(new Drawing.PointF(outer, node.Top + node.Height / 2)).Node);
                Assert.Equal(theme.Canvas.ToArgb(), image.GetPixel(outer, y).ToArgb());
                Assert.NotEqual(theme.Canvas.ToArgb(), image.GetPixel(inner, y).ToArgb());
            }
        });
    }

    [Fact]
    public void TerminalLoopPortsShareOneCanvasPointAndRestoreLegacyWires()
    {
        WpfTestHost.Invoke(() =>
        {
            using var original = new STNodeEditor();
            using var start = new MQTTStartNode();
            var end = new CVEndNode();
            var legacyTarget = new LoopNode();
            var legacySource = new LoopNextNode();
            foreach (var node in new STNode[] { start, legacyTarget, legacySource, end }) node.Create();
            start.Location = new Drawing.Point(40, 80);
            legacyTarget.Location = new Drawing.Point(250, 80);
            legacySource.Location = new Drawing.Point(500, 80);
            end.Location = new Drawing.Point(750, 80);
            original.Nodes.AddRange([start, legacyTarget, legacySource, end]);
            Assert.Equal(ConnectionStatus.Connected, start.GetAllOutputOptions()[2].ConnectOption(
                legacyTarget.GetAllInputOptions().Single(option => option.DataType == typeof(CVLoopCFC))));
            Assert.Equal(ConnectionStatus.Connected, legacySource.GetAllOutputOptions()
                .Single(option => option.DataType == typeof(CVLoopCFC)).ConnectOption(end.GetAllInputOptions()[2]));
            start.SetFixedSize(CVCommonNode.StandardNodeWidth, CVCommonNode.StandardNodeMinHeight);
            end.SetFixedSize(112, 44);

            using var restored = new ConnectionEditor { EnableEdit = true, LimitCanvasToContentBounds = false };
            restored.LoadCanvas(original.GetCanvasData());
            using var restoredStart = restored.Nodes.OfType<MQTTStartNode>().Single();
            var restoredEnd = restored.Nodes.OfType<CVEndNode>().Single();
            var outputs = restoredStart.GetAllOutputOptions();
            var inputs = restoredEnd.GetAllInputOptions();
            Assert.Equal(start.Location, restoredStart.Location);
            Assert.Equal(end.Location, restoredEnd.Location);
            foreach (var terminal in new CVDeviceNode[] { restoredStart, restoredEnd })
            {
                Assert.Equal(CVCommonNode.StandardNodeMinHeight, terminal.Height);
                Assert.Equal(96, terminal.Width);
                Assert.Equal(terminal.Rectangle, terminal.TitleRectangle);
                var appearance = terminal.CapturePreviewAppearance(new Dictionary<string, byte[]>());
                Assert.Same(terminal == restoredStart ? STNodeEndCap.Left : STNodeEndCap.Right, appearance.EndCap);
                Assert.Equal("Segoe UI", appearance.FontName);
                Assert.Equal(Drawing.FontStyle.Regular, appearance.FontStyle);
                var ports = terminal == restoredStart ? outputs : inputs;
                for (int row = 0; row < 2; row++)
                {
                    var port = ports[row];
                    int centerY = port.DotTop + port.DotSize / 2;
                    Assert.InRange(centerY, terminal.Top, terminal.Bottom);
                    Assert.Equal(terminal.Top + appearance.OptionRowsTop + row * appearance.ItemHeight + appearance.ItemHeight / 2, centerY);
                    Assert.Same(port, restored.FindNodeFromPoint(new Drawing.PointF(port.DotLeft + port.DotSize / 2, centerY)).NodeOption);
                }
            }
            Assert.Equal(outputs[1].DotRectangle, outputs[2].DotRectangle);
            Assert.Equal(inputs[1].DotRectangle, inputs[2].DotRectangle);
            Assert.NotEqual(outputs[0].DotTop, outputs[1].DotTop);
            Assert.NotEqual(inputs[0].DotTop, inputs[1].DotTop);
            Assert.Single(outputs[2].ConnectedOption);
            Assert.Single(inputs[2].ConnectedOption);

            restoredEnd.Location = new Drawing.Point(800, 100);
            restored.BeginConnection(outputs[0]);
            restored.ReleaseOver(inputs[0]);
            Assert.Same(inputs[0], Assert.Single(outputs[0].ConnectedOption));
            for (int i = 0; i < 2; i++)
            {
                var source = new LoopNextNode { Location = new Drawing.Point(400, 60 + i * 100) };
                source.Create();
                restored.Nodes.Add(source);
                var output = source.GetAllOutputOptions().Single(option => option.DataType == typeof(CVLoopCFC));
                restored.BeginConnection(output);
                restored.ReleaseOver(inputs[1]);
                Assert.Same(inputs[1], Assert.Single(output.ConnectedOption));
            }
            Assert.Equal(2, inputs[1].ConnectionCount);
            Assert.Equal(5, restored.GetConnections().Length);
        });
    }

    private sealed class ConnectionEditor : STNodeEditor
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

        public void DrawConnections()
        {
            using var bitmap = new Drawing.Bitmap(800, 300);
            using var graphics = Drawing.Graphics.FromImage(bitmap);
            OnDrawConnectedLine(new DrawingTools { Graphics = graphics });
        }

        public bool SetHoveredConnection(Drawing.PointF point)
        {
            object? path = typeof(STNodeEditor).GetMethod("FindHoveredConnection", PrivateInstance)!.Invoke(this, [point]);
            typeof(STNodeEditor).GetField("m_gp_hover", PrivateInstance)!.SetValue(this, path);
            return path != null;
        }

        public ConnectionStatus DisconnectHovered()
            => (ConnectionStatus)typeof(STNodeEditor).GetMethod("DisConnectionHover", PrivateInstance)!.Invoke(this, null)!;

        public void BeginConnection(STNodeOption output)
        {
            m_pt_down_in_control = new System.Drawing.Point(-10000, -10000);
            typeof(STNodeEditor).GetMethod("StartConnect", PrivateInstance)!.Invoke(this, [output]);
        }

        public void ReleaseOver(STNodeOption input)
        {
            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left);
            System.Windows.Point pointer = args.GetPosition(this);
            MoveCanvas((float)pointer.X - input.DotLeft - input.DotSize / 2f,
                (float)pointer.Y - input.DotTop - input.DotSize / 2f, false, CanvasMoveArgs.All);
            OnMouseUp(args);
        }
    }
}
