using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.Nodes;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Logical;
using FlowEngineLib.Node.OLED;
using FlowEngineLib.Start;
using ST.Library.UI.NodeEditor;

namespace ColorVision.UI.Tests;

public sealed class FlowListEditingTests
{
    [Fact]
    public void CreatingAndInsertingStepsWritesTheRealCanvasAndUndoesEachOperationTogether()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true };
            var start = Create(new MQTTStartNode());
            var capture = Create(new LocalPoiNode());
            var distortion = Create(new LocalPoiNode());
            var end = Create(new CVEndNode());

            Assert.True(FlowListEditing.TryInsertFirst(editor, start, capture, end));
            Assert.True(FlowListEditing.TryInsertAfter(editor, capture, distortion));
            Assert.Equal(2, editor.UndoHistory.Count);
            Assert.Equal(3, editor.GetConnectionInfo().Length);
            AssertEdge(start, capture);
            AssertEdge(capture, distortion);
            AssertEdge(distortion, end);

            editor.Undo();
            Assert.False(editor.Nodes.Contains(distortion));
            Assert.Equal(2, editor.GetConnectionInfo().Length);
            AssertEdge(capture, end);
            editor.Undo();
            Assert.Empty(editor.Nodes);
            Assert.False(editor.IsModified);

            editor.Redo();
            editor.Redo();
            Assert.Equal(3, editor.GetConnectionInfo().Length);
            AssertEdge(start, capture);
            AssertEdge(capture, distortion);
            AssertEdge(distortion, end);
        });
    }

    [Fact]
    public void SingleInputLogicalAndAllowsInsertionAfterItAndReconnectsWhenDeleted()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true };
            var start = Add(editor, new MQTTStartNode());
            var measurement = Add(editor, new LocalPoiNode());
            var logicalAnd = Add(editor, new LogicalANDNode());
            var end = Add(editor, new CVEndNode());
            Assert.Equal(ConnectionStatus.Connected, Output(start).ConnectOption(Input(measurement)));
            ConnectLogical(measurement, logicalAnd);
            Assert.Equal(ConnectionStatus.Connected, Output(logicalAnd).ConnectOption(Input(end)));
            editor.ClearHistory();

            var added = Create(new LocalPoiNode());
            Assert.True(FlowListEditing.CanInsertAfter(editor, logicalAnd));
            Assert.True(FlowListEditing.TryInsertAfter(editor, logicalAnd, added));
            AssertEdge(logicalAnd, added);
            AssertEdge(added, end);
            editor.Undo();

            Assert.False(FlowListEditing.CanDeleteStep(editor, start));
            Assert.False(FlowListEditing.CanDeleteStep(editor, end));
            editor.EnableEdit = false;
            Assert.False(FlowListEditing.TryDeleteStep(editor, logicalAnd));
            editor.EnableEdit = true;
            Assert.True(FlowListEditing.TryDeleteStep(editor, logicalAnd));
            Assert.DoesNotContain(logicalAnd, editor.Nodes.Cast<STNode>());
            AssertEdge(start, measurement);
            AssertEdge(measurement, end);
            Assert.Single(editor.UndoHistory);

            editor.Undo();
            AssertEdge(measurement, logicalAnd);
            AssertEdge(logicalAnd, end);
            editor.Redo();
            AssertEdge(measurement, end);
        });
    }

    [Fact]
    public void DeletingFromTwoPathLogicalAndDoesNotGuessAReplacementForEitherPath()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true };
            var start = Add(editor, new MQTTStartNode());
            var camera = Add(editor, new LocalPoiNode());
            var fieldOfView = Add(editor, new LocalPoiNode());
            var luminousArea = Add(editor, new LocalPoiNode());
            var logicalAnd = Add(editor, new LogicalANDNode());
            var end = Add(editor, new CVEndNode());
            Assert.Equal(ConnectionStatus.Connected, Output(start).ConnectOption(Input(camera)));
            Assert.Equal(ConnectionStatus.Connected, Output(camera).ConnectOption(Input(fieldOfView)));
            Assert.Equal(ConnectionStatus.Connected, Output(camera).ConnectOption(Input(luminousArea)));
            STNodeOption firstInput = ConnectLogical(fieldOfView, logicalAnd);
            STNodeOption secondInput = ConnectLogical(luminousArea, logicalAnd);
            Assert.Equal(ConnectionStatus.Connected, Output(logicalAnd).ConnectOption(Input(end)));
            ConnectionInfo[] originalConnections = editor.GetConnections();
            editor.ClearHistory();

            Assert.True(FlowListEditing.TryDeleteStep(editor, fieldOfView));
            Assert.Same(Input(luminousArea), Assert.Single(Output(camera).ConnectedOption));
            Assert.Same(secondInput, Assert.Single(Output(luminousArea).ConnectedOption));
            Assert.DoesNotContain(firstInput, logicalAnd.GetAllInputOptions());
            AssertEdge(logicalAnd, end);
            editor.Undo();
            Assert.Equal(originalConnections, editor.GetConnections());
            AssertRestoredHub();
            editor.Redo();
            Assert.Same(secondInput, Assert.Single(Output(luminousArea).ConnectedOption));
            Assert.Equal(2, logicalAnd.GetAllInputOptions().Length);
            editor.Undo();
            Assert.Equal(originalConnections, editor.GetConnections());
            AssertRestoredHub();

            Assert.True(FlowListEditing.TryDeleteStep(editor, logicalAnd));
            Assert.Empty(Input(end).ConnectedOption);
            Assert.Empty(Output(fieldOfView).ConnectedOption);
            Assert.Empty(Output(luminousArea).ConnectedOption);
            Assert.Equal(2, Output(camera).ConnectedOption.Count);
            Assert.Single(editor.UndoHistory);
            editor.Undo();
            Assert.Equal(originalConnections, editor.GetConnections());
            AssertRestoredHub();

            void AssertRestoredHub()
            {
                Assert.Collection(logicalAnd.GetAllInputOptions(),
                    input => Assert.Same(firstInput, input),
                    input => Assert.Same(secondInput, input),
                    input =>
                    {
                        Assert.Equal(typeof(object), input.DataType);
                        Assert.Empty(input.ConnectedOption);
                    });
            }
        });
    }

    [Fact]
    public void RejectedDeletionBridgeRestoresTheNodeAndItsConnections()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true };
            var start = Add(editor, new MQTTStartNode());
            var step = Add(editor, new LocalPoiNode());
            var end = Add(editor, new CVEndNode());
            Assert.Equal(ConnectionStatus.Connected, Output(start).ConnectOption(Input(step)));
            Assert.Equal(ConnectionStatus.Connected, Output(step).ConnectOption(Input(end)));
            editor.ClearHistory();
            editor.OptionConnecting += (_, args) => args.Continue = false;

            Assert.False(FlowListEditing.TryDeleteStep(editor, step));
            Assert.Same(editor, step.Owner);
            AssertEdge(start, step);
            AssertEdge(step, end);
            Assert.Empty(editor.UndoHistory);
            Assert.False(editor.IsModified);
        });
    }

    [Fact]
    public void InsertionAtAJoinPreservesItsInputsAndRejectsAmbiguousPredecessors()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true };
            var camera = Add(editor, new LocalPoiNode());
            var poi = Add(editor, new LocalPoiNode());
            var algorithm = Add(editor, new Algorithm2InNode());
            var end = Add(editor, new CVEndNode());
            STNodeOption imageInput = algorithm.GetAllInputOptions().Single(input => input.Text == "IN_IMG");
            STNodeOption roiInput = algorithm.GetAllInputOptions().Single(input => input.Text == "IN_ROI");
            Assert.Equal(ConnectionStatus.Connected, Output(camera).ConnectOption(Input(poi)));
            Assert.Equal(ConnectionStatus.Connected, Output(camera).ConnectOption(imageInput));
            Assert.Equal(ConnectionStatus.Connected, Output(poi).ConnectOption(roiInput));
            Assert.Equal(ConnectionStatus.Connected, Output(algorithm).ConnectOption(Input(end)));
            editor.ClearHistory();

            Assert.False(FlowListEditing.CanInsertAfter(editor, camera));
            Assert.False(FlowListEditing.CanInsertAfter(editor, poi));
            Assert.True(FlowListEditing.CanInsertAfter(editor, algorithm));
            Assert.False(FlowListEditing.TryInsertAfter(editor, camera, Create(new LocalPoiNode())));
            Assert.False(FlowListEditing.TryInsertAfter(editor, poi, Create(new LocalPoiNode())));
            Assert.Same(Output(camera), Assert.Single(imageInput.ConnectedOption));
            Assert.Same(Output(poi), Assert.Single(roiInput.ConnectedOption));
            Assert.Empty(editor.UndoHistory);
        });
    }

    [Fact]
    public void FailedSecondConnectionRestoresTheOriginalEdgeAndSavedState()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true };
            var start = Add(editor, new MQTTStartNode());
            var end = Add(editor, new CVEndNode());
            var step = Create(new LocalPoiNode());
            Assert.Equal(ConnectionStatus.Connected, Output(start).ConnectOption(Input(end)));
            editor.ClearHistory();
            Input(end).Connected += (_, args) =>
            {
                if (ReferenceEquals(args.TargetOption.Owner, step))
                    throw new InvalidOperationException("Step rejected by input callback");
            };

            Assert.Throws<InvalidOperationException>(() => FlowListEditing.TryInsertAfter(editor, start, step));
            AssertEdge(start, end);
            Assert.Single(editor.GetConnectionInfo());
            Assert.Empty(Input(step).ConnectedOption);
            Assert.Empty(Output(step).ConnectedOption);
            Assert.False(editor.Nodes.Contains(step));
            Assert.Empty(editor.UndoHistory);
            Assert.False(editor.IsModified);
        });
    }

    private static void AssertEdge(STNode from, STNode to)
    {
        Assert.Contains(Input(to), Output(from).ConnectedOption);
        Assert.Contains(Output(from), Input(to).ConnectedOption);
    }

    private static STNodeOption ConnectLogical(STNode source, LogicalANDNode target)
    {
        STNodeOption input = target.GetAllInputOptions().Single(port => port.DataType == typeof(object));
        Assert.Equal(ConnectionStatus.Connected, Output(source).ConnectOption(input));
        return input;
    }

    private static STNodeOption Input(STNode node)
        => node.GetAllInputOptions().Single(option => option.DataType == typeof(CVStartCFC));

    private static STNodeOption Output(STNode node)
        => node.GetAllOutputOptions().Single(option => option.DataType == typeof(CVStartCFC));

    private static T Create<T>(T node) where T : STNode
    {
        node.Create();
        return node;
    }

    private static T Add<T>(STNodeEditor editor, T node) where T : STNode
    {
        editor.Nodes.Add(Create(node));
        return node;
    }
}
