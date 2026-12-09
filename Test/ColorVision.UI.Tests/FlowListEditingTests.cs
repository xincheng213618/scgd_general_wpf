using ColorVision.Engine.FlowProcessing.Editor;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Logical;
using FlowEngineLib.Node.OLED;
using FlowEngineLib.Start;
using ST.Library.UI.NodeEditor;
using TimerNode = FlowEngineLib.simulator.Timer;

namespace ColorVision.UI.Tests;

public sealed class FlowListEditingTests
{
    [Fact]
    public void TimerCanBeAddedBeforeAndAfterStepsAndRemovedThroughListEditing()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true };
            var start = Create(new MQTTStartNode());
            var timer = Create(new TimerNode { Time = 350 });
            var end = Create(new CVEndNode());
            Assert.True(FlowListEditing.TryInsertFirst(editor, start, timer, end));
            AssertEdge(start, timer);
            AssertEdge(timer, end);

            var before = Create(new FlowRerouteNode());
            Assert.True(FlowListEditing.TryInsertAfter(editor, start, before));
            AssertEdge(before, timer);
            var after = Create(new TimerNode());
            Assert.True(FlowListEditing.TryInsertAfter(editor, timer, after));
            AssertEdge(timer, after);
            AssertEdge(after, end);
            Assert.True(FlowListProjection.Build(editor).IsComplete);

            editor.Undo();
            AssertEdge(timer, end);
            editor.Redo();
            AssertEdge(timer, after);
            AssertEdge(after, end);
            Assert.Equal(2, after.InputOptionsCount);

            Assert.True(FlowListEditing.TryDeleteStep(editor, timer));
            AssertEdge(before, after);
            editor.Undo();
            AssertEdge(before, timer);
            AssertEdge(timer, after);
            Assert.Equal(2, timer.InputOptionsCount);
            Assert.Equal(350, timer.Time);
            editor.Redo();
            AssertEdge(before, after);
            Assert.True(FlowListProjection.Build(editor).IsComplete);
        });
    }

    [Fact]
    public void CreatingAndInsertingStepsWritesTheRealCanvasAndUndoesEachOperationTogether()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true };
            var start = Create(new MQTTStartNode());
            var capture = Create(new FlowRerouteNode());
            var distortion = Create(new FlowRerouteNode());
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
    public void FirstStepConnectsExistingBoundariesAndUndoPreservesThem()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true };
            var start = Add(editor, new MQTTStartNode());
            var end = Add(editor, new CVEndNode());
            var step = Create(new FlowRerouteNode());
            editor.ClearHistory();

            Assert.True(FlowListEditing.CanInsertFirstBetweenExistingBoundaries(editor, start, end));
            Assert.True(FlowListEditing.TryInsertFirst(editor, start, step, end));
            AssertEdge(start, step);
            AssertEdge(step, end);
            Assert.Single(editor.UndoHistory);

            editor.Undo();
            Assert.Collection(editor.Nodes.Cast<STNode>(), node => Assert.Same(start, node), node => Assert.Same(end, node));
            Assert.Empty(editor.GetConnections());
            Assert.False(editor.IsModified);
            editor.Redo();
            AssertEdge(start, step);
            AssertEdge(step, end);

            editor.Undo();
            Assert.Equal(ConnectionStatus.Connected, Output(start).ConnectOption(Input(end)));
            Assert.False(FlowListEditing.CanInsertFirstBetweenExistingBoundaries(editor, start, end));
            Assert.False(FlowListEditing.TryInsertFirst(editor, start, step, end));
            AssertEdge(start, end);
        });
    }

    [Fact]
    public void SingleInputLogicalAndAllowsInsertionAfterItAndReconnectsWhenDeleted()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true };
            var start = Add(editor, new MQTTStartNode());
            var measurement = Add(editor, new FlowRerouteNode());
            var logicalAnd = Add(editor, new LogicalANDNode());
            var end = Add(editor, new CVEndNode());
            Assert.Equal(ConnectionStatus.Connected, Output(start).ConnectOption(Input(measurement)));
            ConnectLogical(measurement, logicalAnd);
            Assert.Equal(ConnectionStatus.Connected, Output(logicalAnd).ConnectOption(Input(end)));
            editor.ClearHistory();

            var added = Create(new FlowRerouteNode());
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
            var camera = Add(editor, new FlowRerouteNode());
            var fieldOfView = Add(editor, new FlowRerouteNode());
            var luminousArea = Add(editor, new FlowRerouteNode());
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
            var step = Add(editor, new FlowRerouteNode());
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
    public void EditingOneJoinInputKeepsTheOtherInputAndRejectsCycleAndAmbiguousInsertion()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true };
            var camera = Add(editor, new FlowRerouteNode());
            var poi = Add(editor, new FlowRerouteNode());
            var alternatePoi = Add(editor, new FlowRerouteNode());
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
            Assert.False(FlowListEditing.TryInsertAfter(editor, camera, Create(new FlowRerouteNode())));
            Assert.False(FlowListEditing.TryInsertAfter(editor, poi, Create(new FlowRerouteNode())));
            Assert.DoesNotContain(Output(algorithm), FlowListEditing.GetAvailableSources(editor, roiInput));
            Assert.Contains(Output(alternatePoi), FlowListEditing.GetAvailableSources(editor, roiInput));
            Assert.False(FlowListEditing.TrySetInputSource(editor, roiInput, Output(algorithm)));
            Assert.True(FlowListEditing.TrySetInputSource(editor, roiInput, Output(alternatePoi)));
            Assert.Same(Output(camera), Assert.Single(imageInput.ConnectedOption));
            Assert.Same(Output(alternatePoi), Assert.Single(roiInput.ConnectedOption));
            Assert.Single(editor.UndoHistory);

            editor.Undo();
            Assert.Same(Output(camera), Assert.Single(imageInput.ConnectedOption));
            Assert.Same(Output(poi), Assert.Single(roiInput.ConnectedOption));
            editor.EnableEdit = false;
            Assert.Empty(FlowListEditing.GetAvailableSources(editor, roiInput));
            Assert.False(FlowListEditing.TrySetInputSource(editor, roiInput, Output(alternatePoi)));
        });
    }

    [Fact]
    public void ReplacingAnInputMayMoveTheSplitButCannotCreateAThirdPath()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor { EnableHistory = true };
            var camera = Add(editor, new FlowRerouteNode());
            var poi = Add(editor, new FlowRerouteNode());
            var alternate = Add(editor, new FlowRerouteNode());
            var alternateSuccessor = Add(editor, new FlowRerouteNode());
            var algorithm = Add(editor, new Algorithm2InNode());
            STNodeOption image = algorithm.GetAllInputOptions().Single(input => input.Text == "IN_IMG");
            STNodeOption roi = algorithm.GetAllInputOptions().Single(input => input.Text == "IN_ROI");
            Assert.Equal(ConnectionStatus.Connected, Output(camera).ConnectOption(Input(poi)));
            Assert.Equal(ConnectionStatus.Connected, Output(camera).ConnectOption(image));
            Assert.Equal(ConnectionStatus.Connected, Output(poi).ConnectOption(roi));
            Assert.Equal(ConnectionStatus.Connected, Output(alternate).ConnectOption(Input(alternateSuccessor)));

            var roiSources = FlowListEditing.GetAvailableSources(editor, roi);
            Assert.DoesNotContain(Output(camera), roiSources);
            Assert.DoesNotContain(Output(alternate), roiSources);
            Assert.False(FlowListEditing.TrySetInputSource(editor, roi, Output(camera)));
            Assert.False(FlowListEditing.TrySetInputSource(editor, roi, Output(alternate)));
            Assert.Same(Output(poi), Assert.Single(roi.ConnectedOption));

            Assert.Contains(Output(alternate), FlowListEditing.GetAvailableSources(editor, image));
            Assert.True(FlowListEditing.TrySetInputSource(editor, image, Output(alternate)));
            Assert.Same(Output(alternate), Assert.Single(image.ConnectedOption));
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
            var step = Create(new FlowRerouteNode());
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
