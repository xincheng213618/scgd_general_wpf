using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Start;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class FlowGraphContainerTests
{
    [Fact]
    public void ContainerLoadsAndExecutesExistingStnBytes()
    {
        StaTest.Run(() =>
        {
            byte[] canvas = CreateCanvas();
            using var container = new CVNodeContainer();
            var nodeManager = new FlowNodeManager();
            using var control = new FlowEngineControl(
                container,
                isAutoStartName: false,
                nodeManager);

            control.Load(canvas, waitReady: false);
            var run = control.StartAsync("FixtureStart", "SN-CONTAINER").GetAwaiter().GetResult();

            Assert.True(run.Started);
            Assert.True(run.Completion.IsCompletedSuccessfully);
            var completed = run.Completion.GetAwaiter().GetResult();
            Assert.Equal("SN-CONTAINER", completed.SerialNumber);
            Assert.Equal(FlowStatus.Completed, completed.Status);
            Assert.False(control.IsRunning);
            Assert.Equal(2, container.Nodes.Count);
        });
    }

    [Fact]
    public void CorruptReplacementPreservesReadyGraph()
    {
        StaTest.Run(() =>
        {
            byte[] canvas = CreateCanvas();
            byte[] corrupt = (byte[])canvas.Clone();
            corrupt[^1] ^= 0x5a;
            using var container = new CVNodeContainer();
            using var control = new FlowEngineControl(
                container,
                isAutoStartName: false,
                new FlowNodeManager());
            control.Load(canvas, waitReady: false);

            Assert.ThrowsAny<Exception>(() => control.Load(corrupt, waitReady: false));

            Assert.Equal(new[] { "FixtureStart" }, control.GetStartNodeNames());
            Assert.Equal(2, container.Nodes.Count);
            var run = control.StartAsync("FixtureStart", "SN-AFTER-FAILURE").GetAwaiter().GetResult();
            Assert.True(run.Started);
            var result = run.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            Assert.Equal("SN-AFTER-FAILURE", result.SerialNumber);
            Assert.Equal(FlowStatus.Completed, result.Status);
        });
    }

    [Fact]
    public void ContainerLoadsExistingStnFileThroughPublicApi()
    {
        StaTest.Run(() =>
        {
            string filePath = Path.Combine(
                Path.GetTempPath(),
                $"flow-{Guid.NewGuid():N}.stn");
            try
            {
                File.WriteAllBytes(filePath, CreateCanvas());
                using var container = new CVNodeContainer();
                using var control = new FlowEngineControl(
                    container,
                    isAutoStartName: false,
                    new FlowNodeManager());

                control.LoadFromFile(filePath);

                Assert.Equal(new[] { "FixtureStart" }, control.GetStartNodeNames());
                Assert.Equal(2, container.Nodes.Count);
            }
            finally
            {
                File.Delete(filePath);
            }
        });
    }

    [Fact]
    public void ContainerClearDisconnectsDetachedNodesAndPublishesRemoval()
    {
        StaTest.Run(() =>
        {
            using var container = new CVNodeContainer();
            container.LoadCanvas(CreateCanvas());
            var start = Assert.IsType<FlowGraphTestStartNode>(container.Nodes[0]);
            var end = Assert.IsType<CVEndNode>(container.Nodes[1]);
            int removed = 0;
            container.NodeRemoved += (_, _) => removed++;

            Assert.Equal(1, start.m_op_start.ConnectionCount);
            Assert.Single(end.m_in_start.GetConnectedOption());

            container.Clear();

            Assert.Equal(0, start.m_op_start.ConnectionCount);
            Assert.Equal(0, end.m_in_start.ConnectionCount);
            Assert.Equal(2, removed);
            Assert.Equal(0, container.Nodes.Count);
        });
    }

    [Fact]
    public void EditorAndContainerDecodeEquivalentRuntimeGraphs()
    {
        StaTest.Run(() =>
        {
            byte[] canvas = CreateCanvas();
            using var editor = new STNodeEditor();
            using var container = new CVNodeContainer();

            editor.LoadCanvas(canvas);
            container.LoadCanvas(canvas);

            Assert.Equal(editor.Nodes.Count, container.Nodes.Count);
            Assert.Equal(
                editor.Nodes.Cast<STNode>().Select(node => node.GetType()),
                container.Nodes.Cast<STNode>().Select(node => node.GetType()));
            Assert.Equal(
                editor.Nodes.Cast<STNode>().Sum(node =>
                    node.GetAllOutputOptions().Sum(option => option.ConnectionCount)),
                container.Nodes.Cast<STNode>().Sum(node =>
                    node.GetAllOutputOptions().Sum(option => option.ConnectionCount)));
        });
    }

    private static byte[] CreateCanvas()
    {
        using var editor = new STNodeEditor();
        var start = new FlowGraphTestStartNode();
        var end = new CVEndNode();
        start.Create();
        end.Create();
        editor.Nodes.Add(start);
        editor.Nodes.Add(end);
        Assert.Equal(
            ConnectionStatus.Connected,
            start.m_op_start.ConnectOption(end.m_in_start));
        return editor.GetCanvasData();
    }
}

public sealed class FlowGraphTestStartNode : BaseStartNode
{
    public FlowGraphTestStartNode()
        : base("Fixture start")
    {
        NodeName = "FixtureStart";
    }
}
