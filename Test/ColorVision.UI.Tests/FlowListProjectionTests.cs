using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing.Editor;
using FlowEngineLib;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Logical;
using FlowEngineLib.Node.Algorithm;
using FlowEngineLib.Node.OLED;
using FlowEngineLib.Node.POI;
using FlowEngineLib.Start;
using ST.Library.UI.NodeEditor;
using TimerNode = FlowEngineLib.simulator.Timer;

namespace ColorVision.UI.Tests;

public sealed class FlowListProjectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CalibrationAndPoiUseOneJoinEvenWithWhite1sLogicalAndTail(bool addLogicalTail)
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var start = Add(editor, new TestStart());
            var camera = Add(editor, new LVCameraNode());
            var calibration = Add(editor, new CalibrationNode());
            var points = Add(editor, new BuildPOINode());
            var measurement = Add(editor, new RealPOINode());
            var end = Add(editor, new CVEndNode());
            Connect(start, camera);
            Connect(camera, calibration);
            Connect(camera, points);
            STNodeOption cie = Connect(calibration, measurement, "IN_CIE");
            STNodeOption poi = Connect(points, measurement, "IN_POI");
            var logicalAnd = addLogicalTail ? Add(editor, new LogicalANDNode()) : null;
            if (logicalAnd != null)
            {
                ConnectLogicalAndInput(measurement, logicalAnd);
                Connect(logicalAnd, end);
            }
            else
            {
                Connect(measurement, end);
            }

            FlowListProjection list = FlowListProjection.Build(editor);
            Assert.True(list.CanShowList);
            Assert.True(list.PreferListByDefault);
            Assert.True(list.IsComplete);
            Assert.Equal(4, list.Rows.Count);
            Assert.Collection(list.Rows[3].Inputs,
                edge => AssertInput(edge, calibration, list.Rows.Single(row => row.Node == calibration).Number, cie, "IN_CIE"),
                edge => AssertInput(edge, points, list.Rows.Single(row => row.Node == points).Number, poi, "IN_POI"));
            if (logicalAnd != null)
            {
                Assert.Same(logicalAnd, list.LastStep);
                Assert.DoesNotContain(list.Rows, row => ReferenceEquals(row.Node, logicalAnd));
                Assert.Same(measurement, Assert.Single(editor.GetConnections(), edge => edge.Input.Owner == logicalAnd).Output.Owner);
            }
        });
    }

#pragma warning disable CS0618 // Use the legacy luminous-area node saved by White51_Test.
    [Fact]
    public void White51LogicalAndKeepsBothRealInputsAndTheirOriginalOrderAfterLoading()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var start = Add(editor, new MQTTStartNode());
            var camera = Add(editor, new LVCameraNode());
            var fov = Add(editor, new AlgorithmNode());
            var luminousArea = Add(editor, new AlgorithmFindLightAreaNode());
            var logicalAnd = Add(editor, new LogicalANDNode());
            var end = Add(editor, new CVEndNode());
            Connect(start, camera);
            Connect(camera, fov);
            Connect(camera, luminousArea);
            ConnectLogicalAndInput(fov, logicalAnd);
            ConnectLogicalAndInput(luminousArea, logicalAnd);
            Connect(logicalAnd, end);

            using var restored = new STNodeEditor();
            restored.LoadCanvas(editor.GetCanvasData());
            ConnectionInfo[] connections = restored.GetConnections();
            FlowListProjection list = FlowListProjection.Build(restored);

            Assert.True(list.CanShowList);
            Assert.True(list.PreferListByDefault);
            Assert.True(list.IsComplete);
            Assert.Equal([1, 2, 3], list.Rows.Select(row => row.Number));
            var join = Assert.IsType<LogicalANDNode>(list.LastStep);
            Assert.DoesNotContain(list.Rows, row => ReferenceEquals(row.Node, join));
            STNodeOption[] ports = join.GetAllInputOptions();
            Assert.IsType<AlgorithmNode>(Assert.Single(ports[0].ConnectedOption).Owner);
            Assert.IsType<AlgorithmFindLightAreaNode>(Assert.Single(ports[1].ConnectedOption).Owner);
            Assert.Equal(typeof(object), ports[2].DataType);
            Assert.Equal(connections, restored.GetConnections());

            var thirdSource = Add(editor, new LocalPoiNode());
            ConnectLogicalAndInput(thirdSource, logicalAnd);
            Assert.False(FlowListProjection.Build(editor).CanShowList);
        });
    }
#pragma warning restore CS0618

    [Fact]
    public void SavedTimerProjectsOneFlowPairAndKeepsAdditionalChannelsInTheGraph()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var start = Add(editor, new MQTTStartNode());
            var timer = Add(editor, new TimerNode { Time = 350 });
            var end = Add(editor, new CVEndNode());
            Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(timer.GetAllInputOptions()[0]));
            Connect(timer, end);

            using var restored = new STNodeEditor();
            restored.LoadCanvas(editor.GetCanvasData());
            var connections = restored.GetConnections();
            FlowListProjection list = FlowListProjection.Build(restored);
            Assert.True(list.CanShowList);
            Assert.True(list.PreferListByDefault);
            Assert.True(list.IsComplete);
            FlowListRow row = Assert.Single(list.Rows);
            var savedTimer = Assert.IsType<TimerNode>(row.Node);
            Assert.Equal(350, savedTimer.Time);
            Assert.Equal("350 ms", row.Summary);
            Assert.Single(row.InputPorts);
            Assert.Single(savedTimer.GetAllInputOptions());
            Assert.Single(savedTimer.GetAllOutputOptions());
            Assert.Equal(connections, restored.GetConnections());

            var otherSource = Add(editor, new LocalPoiNode());
            Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(otherSource.GetAllInputOptions()[0]));
            // A legacy two-channel timer also saved a trailing spare.
            timer.OnLoadNode(new() { ["count"] = BitConverter.GetBytes(3) });
            Assert.Equal(ConnectionStatus.Connected, otherSource.GetAllOutputOptions()[0].ConnectOption(timer.GetAllInputOptions()[1]));
            restored.LoadCanvas(editor.GetCanvasData());
            Assert.Equal(2, restored.Nodes.Cast<STNode>().OfType<TimerNode>().Single().InputOptionsCount);
            Assert.False(FlowListProjection.Build(restored).CanShowList);
        });
    }

    [Fact]
    public void EmptyCanvasCanStartInListMode()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            FlowListProjection result = FlowListProjection.Build(editor);

            Assert.True(result.CanShowList);
            Assert.True(result.PreferListByDefault);
            Assert.Empty(result.Rows);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StartAndEndAloneOpenInListWithoutRows(bool connectBoundaries)
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var start = Add(editor, new TestStart());
            var end = Add(editor, new CVEndNode());
            if (connectBoundaries)
                Connect(start, end);

            FlowListProjection result = FlowListProjection.Build(editor);

            Assert.True(result.CanShowList);
            Assert.True(result.PreferListByDefault);
            Assert.Equal(connectBoundaries, result.IsComplete);
            Assert.Empty(result.Rows);
        });
    }

    [Fact]
    public void AnIsolatedRegularStepOpensInListAsAnIncompleteDraft()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var camera = Add(editor, new LVCameraNode());

            FlowListProjection result = FlowListProjection.Build(editor);

            Assert.True(result.CanShowList);
            Assert.True(result.PreferListByDefault);
            Assert.False(result.IsComplete);
            Assert.False(result.SupportsInputEditing);
            Assert.Same(camera, Assert.Single(result.Rows).Node);
            Assert.Empty(editor.GetConnections());
        });
    }

    [Fact]
    public void DistortionUsesNumberedStepsInConnectionOrderWithoutChangingTheCanvas()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var start = Add(editor, new TestStart());
            var algorithm = Add(editor, new AlgorithmNode());
            algorithm.TempName = "TV_Distortion";
            var camera = Add(editor, new LVCameraNode());
            camera.ExpTime = 93.96f;
            var end = Add(editor, new CVEndNode());
            Connect(start, camera);
            Connect(camera, algorithm);
            Connect(algorithm, end);
            editor.SetActiveNode(end);

            STNode[] nodes = editor.Nodes.Cast<STNode>().ToArray();
            ConnectionInfo[] connections = editor.GetConnections();
            bool modified = editor.IsModified;
            FlowListProjection result = FlowListProjection.Build(editor);

            Assert.True(result.CanShowList);
            Assert.True(result.PreferListByDefault);
            Assert.True(result.IsLinear);
            Assert.True(result.SupportsLinearEditing);
            Assert.True(result.SupportsInputEditing);
            Assert.True(result.IsComplete);
            Assert.Same(start, result.Start);
            Assert.Same(end, result.End);
            Assert.Equal(new STNode[] { camera, algorithm }, result.Rows.Select(row => row.Node));
            Assert.Equal(new[] { 1, 2 }, result.Rows.Select(row => row.Number));
            Assert.Contains($"{camera.ExpTime:0.###} ms", result.Rows[0].Summary);
            Assert.Equal("TV_Distortion", result.Rows[1].Summary);
            Assert.Same(start, Assert.Single(result.Rows[0].Inputs).SourceNode);
            Assert.Same(camera, Assert.Single(result.Rows[1].Inputs).SourceNode);
            Assert.Equal("OUT_START", Assert.Single(result.Rows[0].Inputs).SourcePort);
            Assert.Equal(nodes, editor.Nodes.Cast<STNode>());
            Assert.Equal(connections, editor.GetConnections());
            Assert.Equal(modified, editor.IsModified);
        });
    }

    [Fact]
    public void MtfShowsTheTwoExactSourceConnectionsUnderOneAlgorithmRow()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var start = Add(editor, new TestStart());
            var algorithm = Add(editor, new Algorithm2InNode());
            var poi = Add(editor, new BuildPOINode());
            poi.TemplateName = "W_Adapt_POI";
            var camera = Add(editor, new LVCameraNode());
            var end = Add(editor, new CVEndNode());
            Connect(start, camera);
            Connect(camera, poi);
            STNodeOption roi = Connect(poi, algorithm, "IN_ROI");
            STNodeOption image = Connect(camera, algorithm, "IN_IMG");
            Connect(algorithm, end);

            FlowListProjection result = FlowListProjection.Build(editor);

            Assert.True(result.CanShowList);
            Assert.False(result.IsLinear);
            Assert.True(result.IsComplete);
            Assert.True(result.PreferListByDefault);
            Assert.False(result.SupportsLinearEditing);
            Assert.True(result.SupportsInputEditing);
            Assert.Equal(new STNode[] { camera, poi, algorithm }, result.Rows.Select(row => row.Node));
            Assert.Equal("W_Adapt_POI", result.Rows[1].Summary);
            FlowListRow algorithmRow = result.Rows[2];
            Assert.Equal(EngineLocalization.Get("测量 MTF"), algorithmRow.Title);
            algorithm.Title = "MTF_Horizontal";
            Assert.Equal("MTF_Horizontal", FlowListProjection.GetStepTitle(algorithm));
            Assert.Equal(new[] { image, roi }, algorithmRow.InputPorts);
            Assert.Collection(algorithmRow.Inputs,
                edge => AssertInput(edge, camera, 1, image, "IN_IMG"),
                edge => AssertInput(edge, poi, 2, roi, "IN_ROI"));

            Assert.Equal(ConnectionStatus.DisConnected, roi.ConnectedOption.Single().DisConnectOption(roi));
            FlowListProjection incomplete = FlowListProjection.Build(editor);
            FlowListRow incompleteAlgorithm = incomplete.Rows.Single(row => ReferenceEquals(algorithm, row.Node));
            Assert.True(incomplete.CanShowList);
            Assert.False(incomplete.IsComplete);
            Assert.False(incomplete.PreferListByDefault);
            Assert.True(incomplete.SupportsInputEditing);
            Assert.Equal(new[] { image, roi }, incompleteAlgorithm.InputPorts);
            Assert.Same(image, Assert.Single(incompleteAlgorithm.Inputs).Input);
        });
    }

    [Fact]
    public void AConnectedConditionalArmRequiresTheGraphView()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var start = Add(editor, new TestStart());
            var branch = Add(editor, new ConditionBranchNode());
            var step = Add(editor, new LocalPoiNode());
            var end = Add(editor, new CVEndNode());
            Connect(start, branch);
            Assert.Equal(ConnectionStatus.Connected, branch.GetAllOutputOptions().Single(port => port.Text == "OUT_FALSE")
                .ConnectOption(step.GetAllInputOptions().Single()));
            Connect(step, end);

            FlowListProjection result = FlowListProjection.Build(editor);

            Assert.False(result.CanShowList);
            Assert.Empty(result.Rows);
        });
    }

    [Fact]
    public void RepeatMetadataRequiresTheGraphViewEvenWhenTheConnectionsAreLinear()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var start = Add(editor, new TestStart());
            var step = Add(editor, new LocalPoiNode());
            var end = Add(editor, new CVEndNode());
            Connect(start, step);
            Connect(step, end);
            step.SetRepeatRegion(Guid.NewGuid().ToString(), 3, 1);

            FlowListProjection result = FlowListProjection.Build(editor);

            Assert.False(result.CanShowList);
            Assert.Empty(result.Rows);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MoreThanTwoPathsRequireTheGraphView(bool useSecondSplit)
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var start = Add(editor, new TestStart());
            var first = Add(editor, new LocalPoiNode());
            var second = Add(editor, new LocalPoiNode());
            var third = Add(editor, new LocalPoiNode());
            var end = Add(editor, new CVEndNode());
            Connect(start, first);
            Connect(start, second);

            if (useSecondSplit)
            {
                Connect(first, third);
                Connect(first, end);
            }
            else
            {
                Connect(start, third);
                Connect(first, end);
            }

            FlowListProjection result = FlowListProjection.Build(editor);

            Assert.False(result.CanShowList);
            Assert.False(result.PreferListByDefault);
            Assert.Empty(result.Rows);
        });
    }

    [Fact]
    public void ASecondDeclaredMergeRequiresTheGraphViewEvenWithUnconnectedInputs()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var start = Add(editor, new TestStart());
            var first = Add(editor, new Algorithm2InNode());
            var second = Add(editor, new Algorithm2InNode());
            var end = Add(editor, new CVEndNode());
            Connect(start, first, "IN_IMG");
            Connect(first, second, "IN_IMG");
            Connect(second, end);

            FlowListProjection result = FlowListProjection.Build(editor);

            Assert.False(result.CanShowList);
            Assert.Empty(result.Rows);
        });
    }

    private static T Add<T>(STNodeEditor editor, T node) where T : STNode
    {
        node.Create();
        editor.Nodes.Add(node);
        return node;
    }

    private static STNodeOption Connect(STNode source, STNode target, string? inputName = null)
    {
        STNodeOption output = source.GetAllOutputOptions().Single(port => port.DataType == typeof(CVStartCFC));
        STNodeOption input = target.GetAllInputOptions().Single(port => port.DataType == typeof(CVStartCFC)
            && (inputName == null || port.Text == inputName));
        Assert.Equal(ConnectionStatus.Connected, output.ConnectOption(input));
        return input;
    }

    private static void ConnectLogicalAndInput(STNode source, LogicalANDNode target)
    {
        STNodeOption output = source.GetAllOutputOptions().Single(port => port.DataType == typeof(CVStartCFC));
        STNodeOption spare = target.GetAllInputOptions().Single(port => port.DataType == typeof(object));
        Assert.Equal(ConnectionStatus.Connected, output.ConnectOption(spare));
    }

    private static void AssertInput(FlowListInput edge, STNode source, int sourceNumber, STNodeOption target,
        string targetName)
    {
        Assert.Same(source, edge.SourceNode);
        Assert.Equal(sourceNumber, edge.SourceNumber);
        Assert.Same(source.GetAllOutputOptions().Single(port => port.DataType == typeof(CVStartCFC)), edge.Output);
        Assert.Same(target, edge.Input);
        Assert.Equal("OUT", edge.SourcePort);
        Assert.Equal(targetName, edge.TargetPort);
    }

    private sealed class TestStart() : BaseStartNode("Test start");
}
