using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.MQTT;
using FlowEngineLib.Start;
using Newtonsoft.Json;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace ColorVision.UI.Tests;

public sealed class FlowRuntimeCompletionTests
{
    [Fact]
    public void FirstBranchOwnsTheResultAndPublishesOnceAfterNodeCleanup() => StaTest.Run(() =>
    {
        using var start = new RuntimeTestStartNode();
        start.Create();
        var run = new CVStartCFC(start, ActionTypeEnum.Start, "SN-TWO-BRANCHES");
        var first = new CVStartCFC(run);
        var second = new CVStartCFC(run);
        Assert.Same(run.Completion, first.Completion);
        Assert.Same(run.Completion, second.Completion);
        using (run.DeferFlowCompletionNotification())
        {
            Assert.True(first.TryFinish(() => first.Failed("sensor error", "Sensor", DateTime.Now, "sensor-1")));
            Assert.True(run.RuntimeResources.IsDisposed);
            Assert.False(second.TryFinish(() => second.FlowStatus = FlowStatus.Completed));
            Assert.Equal(FlowStatus.Runing, second.FlowStatus);
            Assert.Same(first.TerminalResult, run.TerminalResult);
            Assert.Same(first.TerminalResult, second.TerminalResult);
            Assert.False(run.Completion.IsCompleted);
        }
        Assert.True(run.Completion.IsCompletedSuccessfully);
        var result = run.Completion.GetAwaiter().GetResult();
        Assert.Same(first.TerminalResult, result);
        Assert.Equal(FlowStatus.Failed, result.Status);
        Assert.Equal("sensor error", result.Message);
        Assert.Equal("Sensor", result.ErrorNodeName);
        Assert.Equal("sensor-1", result.ErrorNodeId);
        Assert.Equal(run.RuntimeResources.ExecutionId, result.ExecutionId);
    });

    [Fact]
    public void ResponseRoutingUsesNodeId()
    {
        RunInSta(async () =>
        {
            using var graph = CreateGraph();
            graph.Start.OnPublish = action =>
            {
                CVMQTTRequest request = DecodeRequest(action);
                Assert.Equal(graph.Sensor.NodeID, action.NodeId);
                Assert.Equal(graph.Sensor.NodeID, request.DeviceNodeCode);
                Assert.False(graph.Sensor.DoServerStatusRecv(
                    CreateResponse(request, 0, Guid.NewGuid().ToString())));
                Assert.True(graph.Sensor.DoServerStatusRecv(
                    CreateResponse(request, 0, graph.Sensor.NodeID)));
            };

            FlowRunResult completed = await StartAndWaitAsync(
                graph.Control,
                graph.Start.NodeName,
                "SN-NODE-ID-ROUTING");

            Assert.Equal(FlowStatus.Completed, completed.Status);
            Assert.Equal(1, graph.Start.PublishCount);
        });
    }

    private static async Task<FlowRunResult> StartAndWaitAsync(
        FlowEngineControl control,
        string startNodeName,
        string serialNumber)
    {
        var run = await control.StartAsync(startNodeName, serialNumber);
        Assert.True(run.Started);
        var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(serialNumber, result.SerialNumber);
        return result;
    }

    private static CVMQTTRequest DecodeRequest(MQActionEvent action)
    {
        return JsonConvert.DeserializeObject<CVMQTTRequest>(action.Message)
            ?? throw new InvalidOperationException(
                "Flow test request could not be decoded.");
    }

    private static CVBaseDataFlowResp CreateResponse(
        CVMQTTRequest request,
        int code,
        string deviceNodeCode)
    {
        return new CVBaseDataFlowResp
        {
            Code = code,
            Message = code == 0 ? "ok" : "simulated failure",
            Version = request.Version,
            ServiceName = request.ServiceCode,
            DeviceNodeCode = deviceNodeCode,
            EventName = request.EventName,
            SerialNumber = request.SerialNumber,
            MsgID = request.MsgID,
            Data = null,
            SendTime = DateTime.Now,
            ZIndex = request.ZIndex
        };
    }

    private static RuntimeTestGraph CreateGraph()
    {
        var container = new CVNodeContainer();
        var start = new RuntimeTestStartNode();
        var sensor = new TempCommonSensorNode();
        var normalEnd = new RuntimeTestEndNode();
        start.Create();
        sensor.Create();
        normalEnd.Create();
        container.Nodes.Add(start);
        container.Nodes.Add(sensor);
        container.Nodes.Add(normalEnd);

        STNodeOption sensorInput = sensor
            .GetAllInputOptions()
            .Single(option => option.DataType == typeof(CVStartCFC));
        STNodeOption sensorOutput = sensor
            .GetAllOutputOptions()
            .Single(option => option.DataType == typeof(CVStartCFC));
        Assert.Equal(
            ConnectionStatus.Connected,
            start.m_op_start.ConnectOption(
                sensorInput,
                isOwnerOfOwner: false));
        Assert.Equal(
            ConnectionStatus.Connected,
            sensorOutput.ConnectOption(
                normalEnd.m_in_start,
                isOwnerOfOwner: false));

        var control = new FlowEngineControl(
            container,
            isAutoStartName: false,
            new FlowNodeManager());
        var nodeRuns =
            new ConcurrentQueue<FlowEngineNodeRunEventArgs>();
        var nodeEnds =
            new ConcurrentQueue<FlowEngineNodeEndEventArgs>();
        sensor.nodeRunEvent += (_, args) => nodeRuns.Enqueue(args);
        sensor.nodeEndEvent += (_, args) => nodeEnds.Enqueue(args);
        return new RuntimeTestGraph(
            container,
            control,
            start,
            sensor,
            normalEnd,
            nodeRuns,
            nodeEnds);
    }

    private static void RunInSta(Func<Task> action)
    {
        Exception? exception = null;
        var thread = new Thread(() =>
        {
            try
            {
                action().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                exception = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (exception != null)
            ExceptionDispatchInfo.Capture(exception).Throw();
    }

    private sealed class RuntimeTestGraph : IDisposable
    {
        public RuntimeTestGraph(
            CVNodeContainer container,
            FlowEngineControl control,
            RuntimeTestStartNode start,
            TempCommonSensorNode sensor,
            RuntimeTestEndNode normalEnd,
            ConcurrentQueue<FlowEngineNodeRunEventArgs> nodeRuns,
            ConcurrentQueue<FlowEngineNodeEndEventArgs> nodeEnds)
        {
            Container = container;
            Control = control;
            Start = start;
            Sensor = sensor;
            NormalEnd = normalEnd;
            NodeRuns = nodeRuns;
            NodeEnds = nodeEnds;
        }

        public CVNodeContainer Container { get; }

        public FlowEngineControl Control { get; }

        public RuntimeTestStartNode Start { get; }

        public TempCommonSensorNode Sensor { get; }

        public RuntimeTestEndNode NormalEnd { get; }

        public ConcurrentQueue<FlowEngineNodeRunEventArgs> NodeRuns { get; }

        public ConcurrentQueue<FlowEngineNodeEndEventArgs> NodeEnds { get; }

        public void Dispose()
        {
            Control.Dispose();
            Container.Dispose();
        }
    }
}

public sealed class RuntimeTestStartNode : BaseStartNode
{
    private int publishCount;

    public RuntimeTestStartNode()
        : base("Runtime test start")
    {
        NodeName = "RuntimeTestStart";
    }

    public int PublishCount => Volatile.Read(ref publishCount);
    internal string[] SubscribedTopics => GetTopicSubscriptionsSnapshot().Topics;

    public Action<MQActionEvent>? OnPublish { get; set; }

    public override void DoPublish(MQActionEvent action)
    {
        Interlocked.Increment(ref publishCount);
        OnPublish?.Invoke(action);
    }
}

public sealed class RuntimeTestEndNode : CVEndNode
{
    private int runningCount;

    public int RunningCount => Volatile.Read(ref runningCount);

    protected override void DoNodeEnded(CVStartCFC startAction)
    {
        if (startAction.IsRunning)
            Interlocked.Increment(ref runningCount);
        base.DoNodeEnded(startAction);
    }
}
