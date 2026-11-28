using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services.Devices.Camera.Local;
using FlowEngineLib;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Logical;
using FlowEngineLib.MQTT;
using FlowEngineLib.Node.OLED;
using FlowEngineLib.Repeat;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace ColorVision.UI.Tests;

public sealed class FlowRepeatJoinIntegrationTests
{
    [Fact]
    public void LocalNodeDiagnosticsPairOutOfOrderCompletionsWithinTheSameRun()
        => StaTest.Run(() => VerifyLocalNodeDiagnosticsAsync().GetAwaiter().GetResult());

    private static async Task VerifyLocalNodeDiagnosticsAsync()
    {
        const string serialNumber = "local-overlapping-attempts";
        const string firstFailure = "The first invocation failed after the second finished.";
        var join = new LocalJoinProbe(controlled: true, new ConcurrentQueue<(int, int)>());
        join.Create();
        var start = new CVStartCFC(serialNumber) { FlowStatus = StatusTypeEnum.Runing, PersistResults = false };
        var runEvents = new List<FlowEngineNodeRunEventArgs>();
        var endEvents = Channel.CreateUnbounded<FlowEngineNodeEndEventArgs>();
        var updates = new ConcurrentBag<FlowNodeMessage>();
        int nextId = 0;
        using var recorder = new FlowNodeExecutionRecorder((record, message) =>
        {
            record.Id = Interlocked.Increment(ref nextId);
            if (message != null)
            {
                message.Id = record.Id;
                message.NodeRecordId = record.Id;
            }
            return Task.FromResult(record.Id);
        }, (_, message) =>
        {
            if (message != null)
                updates.Add(message);
            return Task.CompletedTask;
        }, _ => true, _ => { });
        recorder.AttachNodes([join]);
        recorder.StartRun(1, serialNumber);
        join.nodeRunEvent += (_, args) => runEvents.Add(args);
        join.nodeEndEvent += (_, args) => endEvents.Writer.TryWrite(args);
        try
        {
            DispatchLocalInputs(join, start, 101, 201);
            ProbeExecution first = await join.Executions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            DispatchLocalInputs(join, start, 102, 202);
            ProbeExecution second = await join.Executions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(101, first.ImageId);
            Assert.Equal(102, second.ImageId);

            second.Continue.SetResult();
            FlowEngineNodeEndEventArgs secondEnd = await endEvents.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            first.Continue.SetException(new InvalidOperationException(firstFailure));
            FlowEngineNodeEndEventArgs firstEnd = await endEvents.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(await recorder.CompleteRunAsync(serialNumber));

            Assert.Equal(2, runEvents.Count);
            Assert.All(runEvents, args => Assert.Equal(serialNumber, args.SerialNumber));
            Assert.NotEqual(runEvents[0].SendMsgId, runEvents[1].SendMsgId);
            Assert.Equal(runEvents[1].SendMsgId, secondEnd.RecvMsgId);
            Assert.Equal(runEvents[0].SendMsgId, firstEnd.RecvMsgId);
            Assert.Equal(2, updates.Count);
            FlowNodeMessage firstMessage = Assert.Single(updates, item => item.MsgId == runEvents[0].SendMsgId);
            Assert.Equal(FlowMessageState.Fail, firstMessage.State);
            Assert.Equal(firstFailure, firstMessage.StatusMessage);
            Assert.Equal(FlowMessageState.Success, Assert.Single(updates, item => item.MsgId == runEvents[1].SendMsgId).State);
        }
        finally
        {
            start.RuntimeResources.Dispose();
            join.ReleasePending();
        }
    }

    [Fact]
    public void OverlappingLocalInvocationsRetainTheirOwnInputSnapshots()
        => StaTest.Run(() => VerifyOverlappingLocalSnapshotsAsync().GetAwaiter().GetResult());

    private static async Task VerifyOverlappingLocalSnapshotsAsync()
    {
        var join = new LocalJoinProbe(controlled: true, new ConcurrentQueue<(int, int)>());
        join.Create();
        var run = new CVStartCFC("overlapping-inputs") { FlowStatus = StatusTypeEnum.Runing, PersistResults = false };
        var ends = Channel.CreateUnbounded<FlowEngineNodeEndEventArgs>();
        join.nodeEndEvent += (_, args) => ends.Writer.TryWrite(args);
        TimeSpan deadline = TimeSpan.FromSeconds(10);
        try
        {
            DispatchLocalInputs(join, run, 101, 201);
            ProbeExecution first = await join.Executions.Reader.ReadAsync().AsTask().WaitAsync(deadline);
            DispatchLocalInputs(join, run, 102, 202);
            ProbeExecution second = await join.Executions.Reader.ReadAsync().AsTask().WaitAsync(deadline);

            first.Continue.SetResult();
            Assert.Equal((101, 201), await first.InputsAfterContinue.Task.WaitAsync(deadline));
            Assert.Equal(0, (await ends.Reader.ReadAsync().AsTask().WaitAsync(deadline)).RecvStatusCode);
            second.Continue.SetResult();
            Assert.Equal((102, 202), await second.InputsAfterContinue.Task.WaitAsync(deadline));
            Assert.Equal(0, (await ends.Reader.ReadAsync().AsTask().WaitAsync(deadline)).RecvStatusCode);
        }
        finally
        {
            run.RuntimeResources.Dispose();
            join.ReleasePending();
        }
    }

    private static void DispatchLocalInputs(LocalJoinProbe join, CVStartCFC run, int imageId, int roiId)
    {
        var image = new CVStartCFC(run);
        image.MasterValue(null!, imageId, 100);
        var roi = new CVStartCFC(run);
        roi.MasterValue(null!, roiId, 25);
        join.GetAllInputOptions()[0].ReceiveData(image);
        join.GetAllInputOptions()[1].ReceiveData(roi);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatExitJoinsTheBypassBranchOutsideTheRegion(bool bypassArrivesLast) => StaTest.Run(() =>
    {
        const string serial = "repeat-then-external-join";
        using var container = new CVNodeContainer();
        var start = new RuntimeTestStartNode();
        var branches = new ControlledBranchNode();
        var repeat = new ResultNode(roi: false);
        var pairs = new ConcurrentQueue<(int, int)>();
        var join = new LocalJoinProbe(controlled: false, pairs);
        var end = new RecordingEndNode();
        foreach (STNode node in new STNode[] { start, branches, repeat, join, end }) { node.Create(); container.Nodes.Add(node); }
        repeat.SetRepeatRegion("external-join-repeat", 2, 1);
        Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(branches.Input, false));
        Assert.Equal(ConnectionStatus.Connected, branches.First.ConnectOption(repeat.Input, false));
        Assert.Equal(ConnectionStatus.Connected, repeat.Output.ConnectOption(join.GetAllInputOptions()[0], false));
        Assert.Equal(ConnectionStatus.Connected, branches.Second.ConnectOption(join.GetAllInputOptions()[1], false));
        Assert.Equal(ConnectionStatus.Connected, join.GetAllOutputOptions().Single().ConnectOption(end.m_in_start, false));
        using var control = new FlowEngineControl(container, false, new FlowNodeManager()) { PersistResults = false };
        var completed = new TaskCompletionSource<FlowEngineEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        control.Finished += (_, result) => completed.TrySetResult(result);
        Assert.True(control.TryStartNode(start.NodeName, serial));
        var active = Assert.IsType<CVStartCFC>(start.GetCFC(serial));
        var input = new CVStartCFC(active);
        var bypass = new CVStartCFC(active);
        bypass.MasterValue(null!, 42, 25);

        if (bypassArrivesLast)
        {
            branches.First.TransferData(input);
            branches.Second.TransferData(bypass);
        }
        else
        {
            branches.Second.TransferData(bypass);
            branches.First.TransferData(input);
        }

        Assert.Equal(2, repeat.Calls);
        CVStartCFC result = Assert.IsType<CVStartCFC>(repeat.Output.Data);
        Assert.Same(bypass.RuntimeResources, result.RuntimeResources);
        Assert.True(result.IsSameExecutionIteration(bypass));
        Assert.Equal(StatusTypeEnum.Completed, completed.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult().Status);
        Assert.Equal((1002, 42), Assert.Single(pairs));
        Assert.Equal(1, end.SuccessfulOutputs);
        Assert.Equal(3002, end.FinalMasterId);
    });

    [Fact]
    public void RepeatEntryDoesNotStampAnotherTargetOfTheSameOutput() => StaTest.Run(() =>
    {
        using var container = new CVNodeContainer();
        var source = new ControlledBranchNode();
        var repeat = new ResultNode(roi: false) { HoldRound = 1 };
        var bypass = new ResultNode(roi: true);
        foreach (STNode node in new STNode[] { source, repeat, bypass }) { node.Create(); container.Nodes.Add(node); }
        repeat.SetRepeatRegion("shared-source-repeat", 2, 1);
        Assert.Equal(ConnectionStatus.Connected, source.First.ConnectOption(repeat.Input, false));
        Assert.Equal(ConnectionStatus.Connected, source.First.ConnectOption(bypass.Input, false));
        var active = new CVStartCFC("same-output-repeat-input") { FlowStatus = StatusTypeEnum.Runing, PersistResults = false };
        using var resources = active.RuntimeResources;
        var input = new CVStartCFC(active);
        input.MasterValue("upstream", 71, 100);

        source.First.TransferData(input);

        CVStartCFC inside = Assert.Single(repeat.Published);
        CVStartCFC outside = Assert.Single(bypass.Published);
        Assert.False(inside.IsSameExecutionIteration(active));
        Assert.True(input.IsSameExecutionIteration(active));
        Assert.True(outside.IsSameExecutionIteration(active));
        Assert.Equal(71, input.Data["MasterId"]);
        Assert.Equal(1, repeat.Calls);
        source.First.TransferData(input);
        Assert.Equal(1, repeat.Calls);

        repeat.Output.TransferData(inside);
        Assert.Equal(2, repeat.Calls);
        CVStartCFC result = Assert.IsType<CVStartCFC>(repeat.Output.Data);
        Assert.True(result.IsSameExecutionIteration(active));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyLoopEntersRepeatAgainAfterALocalNodeCopiesItsOutput(bool replay) => StaTest.Run(() =>
    {
        using var container = new CVNodeContainer();
        var start = new RuntimeTestStartNode();
        var loop = new LoopNode();
        var local = new LocalLoopPassThrough();
        var repeat = new ResultNode(roi: false);
        var loopNext = new LoopNextNode();
        CVStartCFC? firstLocal = null;
        CVStartCFC? lastLocal = null;
        int afterOldReplay = 0, afterSameReplay = 0;
        int replayedAtEnd = 0;
        var end = new RecordingEndNode
        {
            ObserveRunning = _ =>
            {
                if (!replay || firstLocal == null || lastLocal == null || Interlocked.Exchange(ref replayedAtEnd, 1) != 0) return;
                repeat.Input.ReceiveData(new CVStartCFC(firstLocal));
                afterOldReplay = repeat.Calls;
                repeat.Input.ReceiveData(new CVStartCFC(lastLocal));
                afterSameReplay = repeat.Calls;
            },
        };
        local.ObserveExecution = input =>
        {
            if (firstLocal == null) firstLocal = new CVStartCFC(input);
            else lastLocal = new CVStartCFC(input);
        };
        foreach (STNode node in new STNode[] { start, loop, local, repeat, loopNext, end }) { node.Create(); container.Nodes.Add(node); }
        loop.EndVal = 2;
        repeat.SetRepeatRegion("legacy-loop-repeat", 2, 1);
        Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(loop.GetAllInputOptions().Single(port => port.Text == "IN"), false));
        Assert.Equal(ConnectionStatus.Connected, loop.GetAllOutputOptions().Single().ConnectOption(local.GetAllInputOptions().Single(), false));
        Assert.Equal(ConnectionStatus.Connected, local.GetAllOutputOptions().Single().ConnectOption(repeat.Input, false));
        Assert.Equal(ConnectionStatus.Connected, repeat.Output.ConnectOption(loopNext.GetAllInputOptions().Single(), false));
        Assert.Equal(ConnectionStatus.Connected, loopNext.GetAllOutputOptions().Single(port => port.Text == "OUT_LP_NEXT")
            .ConnectOption(end.GetAllInputOptions().First(port => port.DataType == typeof(CVLoopCFC)), false));
        Assert.Equal(ConnectionStatus.Connected, start.GetAllOutputOptions().First(port => port.DataType == typeof(CVLoopCFC))
            .ConnectOption(loop.GetAllInputOptions().Single(port => port.Text == "IN_LP_NEXT"), false));
        Assert.Equal(ConnectionStatus.Connected, loopNext.GetAllOutputOptions().Single(port => port.Text == "OUT").ConnectOption(end.m_in_start, false));
        using var control = new FlowEngineControl(container, false, new FlowNodeManager()) { PersistResults = false };
        var finished = new TaskCompletionSource<FlowEngineEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        control.Finished += (_, args) => finished.TrySetResult(args);

        Assert.True(control.TryStartNode(start.NodeName, "legacy-loop-repeat"));

        Assert.Equal(StatusTypeEnum.Completed, finished.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult().Status);
        Assert.Equal(2, local.Calls);
        Assert.Equal(4, repeat.Calls);
        Assert.Equal(1, end.SuccessfulOutputs);
        Assert.Equal(1004, end.FinalMasterId);
        CVStartCFC[] loopPublications = local.ObservedSources.ToArray();
        Assert.Equal(2, loopPublications.Length);
        Assert.NotSame(loopPublications[0], loopPublications[1]);
        Assert.Same(loopPublications[0].RuntimeResources, loopPublications[1].RuntimeResources);
        var firstVisit = Assert.IsType<LoopDataInfo>(loopPublications[0].Data[loop.NodeName]);
        var secondVisit = Assert.IsType<LoopDataInfo>(loopPublications[1].Data[loop.NodeName]);
        Assert.Equal((1, true), (firstVisit.Step, firstVisit.HasNext));
        Assert.Equal((2, false), (secondVisit.Step, secondVisit.HasNext));
        Assert.Equal(new[] { "HasNext", "Step" }, JObject.FromObject(secondVisit).Properties().Select(property => property.Name).Order());
        if (replay)
        {
            Assert.Equal(4, afterOldReplay);
            Assert.Equal(4, afterSameReplay);
        }
    });

    [Fact]
    public void LegacySmuLoopEntersRepeatAgainAfterItsNextSample() => StaTest.Run(() =>
    {
        using var container = new CVNodeContainer();
        var start = new RuntimeTestStartNode();
        var smu = new RemoteSmuLoopFixture();
        var local = new LocalLoopPassThrough();
        var repeat = new ResultNode(roi: false);
        var loopNext = new LoopNextNode();
        var end = new RecordingEndNode();
        foreach (STNode node in new STNode[] { start, smu, local, repeat, loopNext, end }) { node.Create(); container.Nodes.Add(node); }
        smu.DeviceCode = "offline-repeat-smu";
        smu.BeginVal = 1;
        smu.EndVal = 3;
        smu.PointNum = 2;
        smu.IsCloseOutput = false;
        loopNext.NodeName = smu.LoopName;
        repeat.SetRepeatRegion("legacy-smu-loop-repeat", 2, 1);
        Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(smu.GetAllInputOptions().Single(port => port.DataType == typeof(CVStartCFC)), false));
        Assert.Equal(ConnectionStatus.Connected, smu.GetAllOutputOptions().Single(port => port.DataType == typeof(CVStartCFC)).ConnectOption(local.GetAllInputOptions().Single(), false));
        Assert.Equal(ConnectionStatus.Connected, local.GetAllOutputOptions().Single().ConnectOption(repeat.Input, false));
        Assert.Equal(ConnectionStatus.Connected, repeat.Output.ConnectOption(loopNext.GetAllInputOptions().Single(), false));
        Assert.Equal(ConnectionStatus.Connected, loopNext.GetAllOutputOptions().Single(port => port.DataType == typeof(CVLoopCFC))
            .ConnectOption(end.GetAllInputOptions().First(port => port.DataType == typeof(CVLoopCFC)), false));
        Assert.Equal(ConnectionStatus.Connected, start.GetAllOutputOptions().First(port => port.DataType == typeof(CVLoopCFC))
            .ConnectOption(smu.GetAllInputOptions().Single(port => port.DataType == typeof(CVLoopCFC)), false));
        Assert.Equal(ConnectionStatus.Connected, loopNext.GetAllOutputOptions().Single(port => port.DataType == typeof(CVStartCFC)).ConnectOption(end.m_in_start, false));

        using var control = new FlowEngineControl(container, false, new FlowNodeManager()) { PersistResults = false };
        var finished = new TaskCompletionSource<FlowEngineEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        control.Finished += (_, args) => finished.TrySetResult(args);
        const string serial = "legacy-smu-loop-repeat";
        var requests = Channel.CreateUnbounded<(MQActionEvent Message, int PreparedStep)>();
        start.OnPublish = message => requests.Writer.TryWrite((message, smu.GetPreparedStep(serial)));
        TimeSpan deadline = TimeSpan.FromSeconds(5);

        Assert.True(control.TryStartNode(start.NodeName, serial));
        for (int step = 1; step <= 2; step++)
        {
            (MQActionEvent outbound, int preparedStep) = requests.Reader.ReadAsync().AsTask().WaitAsync(deadline).GetAwaiter().GetResult();
            CVMQTTRequest request = JsonConvert.DeserializeObject<CVMQTTRequest>(outbound.Message)!;
            Assert.Equal("GetData", request.EventName);
            Assert.Equal(step, preparedStep);
            Assert.Equal(step == 1 ? 1d : 3d, Assert.IsType<JObject>(request.Data).Value<double>("MeasureValue"));
            Assert.True(smu.DoServerStatusRecv(new CVBaseDataFlowResp
            {
                Code = 0, MsgID = request.MsgID, DeviceNodeCode = request.DeviceNodeCode, DeviceCode = request.DeviceCode,
                EventName = request.EventName, SerialNumber = request.SerialNumber, ZIndex = request.ZIndex,
                ReceivedTopic = smu.GetRecvTopic(), Data = new JObject { ["V"] = step, ["I"] = 1, ["MasterId"] = 110 + step, ["MasterResultType"] = 7 },
            }));
        }

        Assert.Equal(StatusTypeEnum.Completed, finished.Task.WaitAsync(deadline).GetAwaiter().GetResult().Status);
        Assert.Equal(2, local.Calls);
        Assert.Equal(4, repeat.Calls);
        Assert.Equal(1, end.SuccessfulOutputs);
        Assert.Equal(1004, end.FinalMasterId);
        CVStartCFC[] samples = local.ObservedSources.ToArray();
        Assert.Equal(2, samples.Length);
        Assert.NotSame(samples[0], samples[1]);
        Assert.Same(samples[0].RuntimeResources, samples[1].RuntimeResources);
        var firstVisit = Assert.IsType<LoopDataInfo>(samples[0].Data[smu.LoopName]);
        var secondVisit = Assert.IsType<LoopDataInfo>(samples[1].Data[smu.LoopName]);
        Assert.Equal((1, true), (firstVisit.Step, firstVisit.HasNext));
        Assert.Equal((2, false), (secondVisit.Step, secondVisit.HasNext));
    });

    [Theory]
    [InlineData(false, "pending")]
    [InlineData(true, "pending")]
    [InlineData(false, "terminal")]
    [InlineData(true, "terminal")]
    [InlineData(false, "running")]
    [InlineData(true, "running")]
    [InlineData(false, "reentrant")]
    [InlineData(true, "reentrant")]
    public void SameSerialRetryJoinsOnlyItsOwnBranchInputs(bool merge, string lateDelivery) => StaTest.Run(() =>
    {
        const string serialNumber = "same-serial-join";
        using var container = new CVNodeContainer();
        var start = new RuntimeTestStartNode();
        var branches = new ControlledBranchNode();
        STNode join = merge ? new InputMergeNode() : new LogicalANDNode();
        var end = new RecordingEndNode();
        foreach (STNode node in new[] { start, branches, join, end }) { node.Create(); container.Nodes.Add(node); }
        Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(branches.Input, false));
        Assert.Equal(ConnectionStatus.Connected, branches.First.ConnectOption(join.GetAllInputOptions().Last(), false));
        Assert.Equal(ConnectionStatus.Connected, branches.Second.ConnectOption(join.GetAllInputOptions().Last(), false));
        Assert.Equal(ConnectionStatus.Connected, join.GetAllOutputOptions().Single().ConnectOption(end.m_in_start, false));
        using var control = new FlowEngineControl(container, false, new FlowNodeManager()) { PersistResults = false };

        Assert.True(control.TryStartNode(start.NodeName, serialNumber));
        var retired = new CVStartCFC(start.GetCFC(serialNumber));
        retired.MasterValue(null!, 101, 100);
        if (lateDelivery == "reentrant")
        {
            control.Finished += (_, args) =>
            {
                if (args.Status != StatusTypeEnum.Canceled || !control.TryStartNode(start.NodeName, serialNumber)) return;
                var first = new CVStartCFC(start.GetCFC(serialNumber));
                first.MasterValue(null!, 201, 100);
                branches.First.TransferData(first);
            };
            retired.SetStatusType(StatusTypeEnum.Canceled);
            branches.Second.TransferData(retired);
        }
        else
        {
            if (lateDelivery == "pending") branches.First.TransferData(retired);
            control.StopNode(start.NodeName, serialNumber);
            Assert.True(control.TryStartNode(start.NodeName, serialNumber));
        }
        Assert.True(retired.RuntimeResources.IsDisposed);

        var active = Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber));
        Assert.NotSame(retired.RuntimeResources, active.RuntimeResources);
        var left = new CVStartCFC(active);
        var right = new CVStartCFC(active);
        left.MasterValue(null!, 201, 100);
        right.MasterValue(null!, 202, 100);
        if (lateDelivery == "pending")
        {
            branches.Second.TransferData(right);
            Assert.Equal(0, end.SuccessfulOutputs);
            branches.First.TransferData(left);
        }
        else
        {
            if (lateDelivery != "reentrant")
            {
                branches.First.TransferData(left);
                if (lateDelivery == "terminal") retired.SetStatusType(StatusTypeEnum.Canceled);
                branches.Second.TransferData(retired);
                Assert.Equal(0, end.SuccessfulOutputs);
            }
            branches.Second.TransferData(right);
        }

        Assert.Equal(1, end.SuccessfulOutputs);
        if (merge) Assert.Equal("[201,202]", end.FinalMasterValue);
        else Assert.Equal(201, end.FinalMasterId);
        Assert.Null(start.GetCFC(serialNumber));
    });

    [Theory]
    [InlineData(false, 201, true)]
    [InlineData(true, 201, true)]
    [InlineData(false, 0, true)]
    [InlineData(false, 201, false)]
    [InlineData(true, -7, true)]
    public void LogicalAndKeepsTheSelectedPortsResultAndImageTogether(bool firstPortArrivesLast, int firstId, bool firstHasFrame) => StaTest.Run(() =>
    {
        const string serialNumber = "same-run-joined-image";
        using var container = new CVNodeContainer();
        var start = new RuntimeTestStartNode();
        var branches = new ControlledBranchNode();
        var join = new LogicalANDNode();
        LocalFlowFrame? joinedFrame = null;
        CVStartCFC? joined = null;
        var end = new RecordingEndNode
        {
            ObserveRunning = output =>
            {
                joined = output;
                output.TryGetCurrentFrame(out joinedFrame);
            },
        };
        foreach (STNode node in new STNode[] { start, branches, join, end }) { node.Create(); container.Nodes.Add(node); }
        Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(branches.Input, false));
        Assert.Equal(ConnectionStatus.Connected, branches.First.ConnectOption(join.GetAllInputOptions().Last(), false));
        Assert.Equal(ConnectionStatus.Connected, branches.Second.ConnectOption(join.GetAllInputOptions().Last(), false));
        Assert.Equal(ConnectionStatus.Connected, join.GetAllOutputOptions().Single().ConnectOption(end.m_in_start, false));
        using var control = new FlowEngineControl(container, false, new FlowNodeManager()) { PersistResults = false };
        Assert.True(control.TryStartNode(start.NodeName, serialNumber));
        var active = Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber));
        int firstType = firstId == 0 ? (int)CVCommCore.CVResultType.Algorithm_BuildPOI : (int)CVCommCore.CVResultType.Camera_Img;
        var left = new CVStartCFC(active) { TTL = 300 };
        left.MasterValue("first-port-value", firstId, firstType);
        left.Data["first-provider-result"] = "first";
        LocalFlowFrame? firstFrame = firstHasFrame ? AttachFrame(left, firstId, 2) : null;
        var right = new CVStartCFC(active) { TTL = 400 };
        int secondId = firstId < 0 ? -9 : 202;
        int secondType = (int)CVCommCore.CVResultType.Algorithm_Calibration;
        right.MasterValue("second-port-value", secondId, secondType);
        right.Data["second-provider-result"] = "second";
        LocalFlowFrame secondFrame = AttachFrame(right, secondId, 3);

        if (firstPortArrivesLast)
        {
            branches.Second.TransferData(right);
            Assert.Equal(0, end.SuccessfulOutputs);
            branches.First.TransferData(left);
        }
        else
        {
            branches.First.TransferData(left);
            Assert.Equal(0, end.SuccessfulOutputs);
            branches.Second.TransferData(right);
        }

        Assert.Equal(1, end.SuccessfulOutputs);
        bool selectsFirstPort = firstId >= 0;
        Assert.Equal(selectsFirstPort ? firstId : secondId, end.FinalMasterId);
        Assert.Equal(selectsFirstPort ? "first-port-value" : "second-port-value", end.FinalMasterValue);
        CVStartCFC output = Assert.IsType<CVStartCFC>(joined);
        Assert.Equal(selectsFirstPort ? firstType : secondType, output.Data["MasterResultType"]);
        Assert.Equal(selectsFirstPort ? "first" : "second", output.Data[selectsFirstPort ? "first-provider-result" : "second-provider-result"]);
        Assert.False(output.Data.ContainsKey(selectsFirstPort ? "second-provider-result" : "first-provider-result"));
        Assert.Same(selectsFirstPort ? firstFrame : secondFrame, joinedFrame);
        Assert.NotSame(firstPortArrivesLast ? left : right, output);
        Assert.Equal(firstId, left.Data["MasterId"]);
        Assert.Equal(secondId, right.Data["MasterId"]);
        Assert.Equal("first-port-value", left.Data["MasterValue"]);
        Assert.Equal("second-port-value", right.Data["MasterValue"]);
        Assert.Same(active.RuntimeResources, output.RuntimeResources);
        Assert.Same(start, output.GetStartNode());
        Assert.Equal(firstPortArrivesLast ? 300 : 400, output.TTL);
        Assert.Null(start.GetCFC(serialNumber));

        static LocalFlowFrame AttachFrame(CVStartCFC owner, int id, int width)
        {
            var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
            {
                Width = width, Height = 2, Channels = 1, SourceBpp = 8, PrimaryBufferKind = LocalFrameBufferKind.CvRaw,
            }, width * 2, 0);
            frame.MasterId = id;
            owner.SetCurrentFrame(frame);
            return frame;
        }
    });

    [Theory]
    [InlineData("server", "pending")]
    [InlineData("server", "running")]
    [InlineData("server", "terminal")]
    [InlineData("two-port", "pending")]
    [InlineData("two-port", "running")]
    [InlineData("two-port", "terminal")]
    [InlineData("local", "pending")]
    [InlineData("local", "running")]
    [InlineData("local", "terminal")]
    public void RetriedServiceAndLocalJoinsOnlyConsumeTheirOwnInputs(string kind, string lateDelivery) => StaTest.Run(() =>
    {
        const string serialNumber = "same-serial-hub-retry";
        using var container = new CVNodeContainer();
        var start = new RuntimeTestStartNode();
        var branches = new ControlledBranchNode();
        var pairs = new ConcurrentQueue<(int ImageId, int RoiId)>();
        CVCommonNode join = kind switch
        {
            "local" => new LocalJoinProbe(false, pairs),
            "two-port" => new TwoPortServerJoinProbe { MaxTime = 10000 },
            _ => new Algorithm2InNode { MaxTime = 10000 },
        };
        var end = new RecordingEndNode();
        foreach (STNode node in new STNode[] { start, branches, join, end }) { node.Create(); container.Nodes.Add(node); }
        Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(branches.Input, false));
        Assert.Equal(ConnectionStatus.Connected, branches.First.ConnectOption(join.GetAllInputOptions()[0], false));
        Assert.Equal(ConnectionStatus.Connected, branches.Second.ConnectOption(join.GetAllInputOptions()[1], false));
        Assert.Equal(ConnectionStatus.Connected, join.GetAllOutputOptions().Single().ConnectOption(end.m_in_start, false));
        using var control = new FlowEngineControl(container, false, new FlowNodeManager()) { PersistResults = false };
        var completed = new TaskCompletionSource<FlowEngineEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        int dispatches = 0;
        if (join is CVBaseServerNode server)
        {
            start.OnPublish = action =>
            {
                CVMQTTRequest request = JsonConvert.DeserializeObject<CVMQTTRequest>(action.Message)!;
                JObject parameters = JObject.FromObject(request.Data);
                pairs.Enqueue((parameters.Value<int>("MasterId"), parameters.Value<int>("POI_MasterId")));
                dispatches++;
                Assert.True(server.DoServerStatusRecv(new CVBaseDataFlowResp
                {
                    Code = 0, Message = "ok", Version = request.Version, ServiceName = request.ServiceCode,
                    DeviceNodeCode = request.DeviceNodeCode, EventName = request.EventName, SerialNumber = request.SerialNumber,
                    MsgID = request.MsgID, SendTime = DateTime.Now, ZIndex = request.ZIndex,
                    Data = new JObject { ["MasterId"] = 301, ["MasterResultType"] = 250 },
                }));
            };
        }
        else join.nodeRunEvent += (_, _) => Interlocked.Increment(ref dispatches);

        Assert.True(control.TryStartNode(start.NodeName, serialNumber));
        var retired = new CVStartCFC(start.GetCFC(serialNumber));
        retired.MasterValue(null!, 101, lateDelivery == "pending" ? 100 : 25);
        if (lateDelivery == "pending") branches.First.TransferData(retired);
        control.StopNode(start.NodeName, serialNumber);
        Assert.True(retired.RuntimeResources.IsDisposed);
        control.Finished += (_, args) => completed.TrySetResult(args);
        Assert.True(control.TryStartNode(start.NodeName, serialNumber));

        var active = Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber));
        var left = new CVStartCFC(active);
        var right = new CVStartCFC(active);
        left.MasterValue(null!, 201, 100);
        right.MasterValue(null!, 202, 25);
        if (lateDelivery == "pending")
        {
            branches.Second.TransferData(right);
            Assert.Equal(0, Volatile.Read(ref dispatches));
            branches.First.TransferData(left);
        }
        else
        {
            branches.First.TransferData(left);
            if (lateDelivery == "terminal") retired.SetStatusType(StatusTypeEnum.Canceled);
            branches.Second.TransferData(retired);
            Assert.Equal(0, Volatile.Read(ref dispatches));
            branches.Second.TransferData(right);
        }

        Assert.Equal(1, Volatile.Read(ref dispatches));
        Assert.Equal(StatusTypeEnum.Completed, completed.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult().Status);
        Assert.Equal((201, 202), Assert.Single(pairs));
        Assert.Equal(1, end.SuccessfulOutputs);
    });

    private sealed class TwoPortServerJoinProbe() : CVBaseServerNodeIn2Hub("Join fixture", "Algorithm", "SVR.Algorithm.Default", "DEV.Algorithm.Default")
    {
        protected override object getBaseEventData(CVStartCFC start)
        {
            var left = new AlgorithmPreStepParam();
            var right = new AlgorithmPreStepParam();
            getPreStepParam(0, left);
            getPreStepParam(1, right);
            return new { left.MasterId, POI_MasterId = right.MasterId };
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ActualAlgorithmHubPairsImageAndRoiFromEveryRoundAndReleasesOnlyTheFinalResult(bool roiFirst, bool deferredResponse)
        => StaTest.Run(() => VerifyAlgorithmAsync(roiFirst, deferredResponse).GetAwaiter().GetResult());

    private static async Task VerifyAlgorithmAsync(bool roiFirst, bool deferredResponse)
    {
        using var graph = new JoinGraph(roiFirst, local: false, controlled: deferredResponse);
        graph.StartFlow();
        if (deferredResponse)
            for (int round = 1; round <= 3; round++)
            {
                CVMQTTRequest request = await graph.Requests.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                await Task.Run(() => graph.Reply(request));
            }
        Assert.Equal(StatusTypeEnum.Completed, (await graph.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        graph.AssertThreeRounds();
        Assert.Equal(3, graph.Start.PublishCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ActualBuildPoiAndAlgorithmKeepCameraBranchUnchangedForSynchronousAndDeferredRoiResponses(bool roiFirst, bool deferredRoi)
        => StaTest.Run(() => VerifyActualBuildPoiAsync(roiFirst, deferredRoi).GetAwaiter().GetResult());

    private static async Task VerifyActualBuildPoiAsync(bool roiFirst, bool deferredRoi)
    {
        using var graph = new JoinGraph(roiFirst, local: false, controlled: false, realRoi: true, controlledRoi: deferredRoi);
        graph.Camera.IncludeImageMarker = true;
        graph.StartFlow();
        if (deferredRoi)
            for (int round = 1; round <= 3; round++)
            {
                CVMQTTRequest request = await graph.RoiRequests.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                await Task.Run(() => graph.ReplyRoi(request));
            }
        Assert.Equal(StatusTypeEnum.Completed, (await graph.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        graph.AssertThreeRounds();
        Assert.Equal(6, graph.Start.PublishCount);
        CVStartCFC[] cameraOutputs = graph.Camera.Published.ToArray();
        Assert.Equal(3, cameraOutputs.Length);
        for (int round = 1; round <= cameraOutputs.Length; round++)
        {
            Assert.Equal(1000 + round, Convert.ToInt32(cameraOutputs[round - 1].Data["MasterId"]));
            Assert.Equal("camera-image-" + round, cameraOutputs[round - 1].Data["Image"]);
        }
    }

    [Fact]
    public void AcceptedRoiIsNotVisibleToTheImageHandlerUntilItsOwnHubHandlerCanConsumeIt()
        => StaTest.Run(() => VerifyConcurrentHubArrivalAsync().GetAwaiter().GetResult());

    private static async Task VerifyConcurrentHubArrivalAsync()
    {
        var algorithm = new PausedRoiAlgorithm { MaxTime = 10000 };
        using var graph = new JoinGraph(roiFirst: true, local: false, controlled: false, algorithmOverride: algorithm);
        var deliveries = new ConcurrentQueue<Task>();
        graph.Roi.DispatchOutput = action =>
        {
            var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            deliveries.Enqueue(delivered.Task);
            _ = Task.Run(() =>
            {
                try { graph.Roi.Output.TransferData(action); delivered.TrySetResult(); }
                catch (Exception ex) { delivered.TrySetException(ex); }
            });
            if (Convert.ToInt32(action.Data["MasterId"]) == 2001)
                algorithm.RoiAccepted.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        };
        try
        {
            graph.StartFlow();
            // The image handler has returned, but the ROI is still between the runtime gate and its Hub handler.
            Assert.True(algorithm.RoiAccepted.Task.IsCompleted);
            Assert.Empty(graph.Pairs);
            Assert.Equal(0, graph.Start.PublishCount);
            Assert.False(graph.Completed.Task.IsCompleted);
            algorithm.AllowRoi.TrySetResult();
            Assert.Equal(StatusTypeEnum.Completed, (await graph.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10))).Status);
            graph.AssertThreeRounds();
        }
        finally
        {
            algorithm.AllowRoi.TrySetResult();
            Task[] current;
            do
            {
                current = deliveries.ToArray();
                await Task.WhenAll(current).WaitAsync(TimeSpan.FromSeconds(10));
            } while (current.Length != deliveries.Count);
        }
    }

    [Fact]
    public void SynchronousHubResponseCannotClearTheNextRoundWhileItsRoiIsStillPending()
        => StaTest.Run(() => VerifyReentrantHubAsync().GetAwaiter().GetResult());

    private static async Task VerifyReentrantHubAsync()
    {
        using var graph = new JoinGraph(roiFirst: false, local: false, controlled: false);
        graph.Roi.HoldRound = 2;
        graph.StartFlow();
        CVStartCFC pendingRoi = await graph.Roi.Pending.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(graph.Pairs);
        Assert.Equal(2, graph.Camera.Calls);
        graph.Roi.Output.TransferData(pendingRoi);
        Assert.Equal(StatusTypeEnum.Completed, (await graph.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        graph.AssertThreeRounds();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void LocalTwoInputNodeRetainsBothRoundSnapshotsAcrossImmediateAndControlledWork(bool roiFirst, bool controlled)
        => StaTest.Run(() => VerifyLocalAsync(roiFirst, controlled).GetAwaiter().GetResult());

    private static async Task VerifyLocalAsync(bool roiFirst, bool controlled)
    {
        using var graph = new JoinGraph(roiFirst, local: true, controlled);
        graph.StartFlow();
        if (controlled)
            for (int round = 1; round <= 3; round++)
            {
                ProbeExecution execution = await graph.LocalJoin!.Executions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal((1000 + round, 2000 + round), (execution.ImageId, execution.RoiId));
                execution.Continue.TrySetResult();
            }
        Assert.Equal(StatusTypeEnum.Completed, (await graph.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        graph.AssertThreeRounds();
        Assert.Equal(0, graph.Start.PublishCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FailedOrCanceledJoinDoesNotStartAnotherRoundOrReleaseASuccessfulOutput(bool local, bool cancel)
        => StaTest.Run(() => VerifyStoppedJoinAsync(local, cancel).GetAwaiter().GetResult());

    private static async Task VerifyStoppedJoinAsync(bool local, bool cancel)
    {
        using var graph = new JoinGraph(roiFirst: false, local, controlled: true);
        graph.StartFlow();
        ProbeExecution? execution = local
            ? await graph.LocalJoin!.Executions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)) : null;
        CVMQTTRequest? request = local
            ? null : await graph.Requests.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        if (cancel)
        {
            graph.Control.StopNode(graph.Start.NodeName, JoinGraph.SerialNumber);
            execution?.Continue.TrySetResult();
            if (request != null) graph.Algorithm!.DoServerStatusRecv(graph.Response(request, 0));
        }
        else if (execution != null) execution.Continue.TrySetException(new InvalidOperationException("synthetic join failure"));
        else graph.Reply(request!, 500);
        Assert.Equal(cancel ? StatusTypeEnum.Canceled : StatusTypeEnum.Failed,
            (await graph.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        if (execution != null) await execution.Exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { (1001, 2001) }, graph.Pairs.ToArray());
        Assert.Equal(1, graph.Camera.Calls);
        Assert.Equal(1, graph.Roi.Calls);
        Assert.Equal(0, graph.End.SuccessfulOutputs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InputMergePublishesTheCombinedValueWithoutRewritingEitherInput(bool firstPortArrivesLast) => StaTest.Run(() =>
    {
        using var container = new CVNodeContainer();
        var branches = new ControlledBranchNode();
        var merge = new InputMergeNode();
        foreach (STNode node in new STNode[] { branches, merge }) { node.Create(); container.Nodes.Add(node); }
        Assert.Equal(ConnectionStatus.Connected, branches.First.ConnectOption(merge.GetAllInputOptions().Last(), false));
        Assert.Equal(ConnectionStatus.Connected, branches.Second.ConnectOption(merge.GetAllInputOptions().Last(), false));
        var run = new CVStartCFC("merge-source-actions") { FlowStatus = StatusTypeEnum.Runing, PersistResults = false };
        using var resources = run.RuntimeResources;
        var left = new CVStartCFC(run) { TTL = 11 };
        left.MasterValue("left", 501, (int)CVCommCore.CVResultType.Camera_Img);
        var right = new CVStartCFC(run) { TTL = 22 };
        right.MasterValue("right", 502, (int)CVCommCore.CVResultType.Algorithm_Calibration);

        if (firstPortArrivesLast)
        {
            branches.Second.TransferData(right);
            branches.First.TransferData(left);
        }
        else
        {
            branches.First.TransferData(left);
            branches.Second.TransferData(right);
        }

        var output = Assert.IsType<CVStartCFC>(merge.GetAllOutputOptions().Single().Data);
        Assert.Equal("[501,502]", output.Data["MasterValue"]);
        Assert.Equal(-1, output.Data["MasterId"]);
        Assert.Equal(41, output.Data["MasterResultType"]);
        Assert.Same(resources, output.RuntimeResources);
        Assert.Equal(firstPortArrivesLast ? 11 : 22, output.TTL);
        Assert.Equal((501, "left", (int)CVCommCore.CVResultType.Camera_Img),
            ((int)left.Data["MasterId"], (string)left.Data["MasterValue"], (int)left.Data["MasterResultType"]));
        Assert.Equal((502, "right", (int)CVCommCore.CVResultType.Algorithm_Calibration),
            ((int)right.Data["MasterId"], (string)right.Data["MasterValue"], (int)right.Data["MasterResultType"]));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InputMergeOnlySerializesItsDiagnosticPayloadWhenDebugIsEnabled(bool debugEnabled) => StaTest.Run(() =>
    {
        using var container = new CVNodeContainer();
        var branches = new ControlledBranchNode();
        var merge = new InputMergeNode();
        foreach (STNode node in new STNode[] { branches, merge }) { node.Create(); container.Nodes.Add(node); }
        Assert.Equal(ConnectionStatus.Connected, branches.First.ConnectOption(merge.GetAllInputOptions().Last(), false));
        Assert.Equal(ConnectionStatus.Connected, branches.Second.ConnectOption(merge.GetAllInputOptions().Last(), false));
        var run = new CVStartCFC("merge-log-level") { FlowStatus = StatusTypeEnum.Runing, PersistResults = false };
        using var resources = run.RuntimeResources;
        var left = new CVStartCFC(run);
        left.MasterValue("left", 501, 25);
        var right = new CVStartCFC(run);
        right.MasterValue("right", 502, 27);
        var probe = new MergeLogSerializationProbe();
        right.Data.Add("Extension", probe);

        var logger = Assert.IsAssignableFrom<Logger>(InputMergeNode.logger.Logger);
        var hierarchy = Assert.IsType<Hierarchy>(logger.Repository);
        bool wasConfigured = hierarchy.Configured;
        Level? previousLevel = logger.Level;
        var appender = new MemoryAppender();
        try
        {
            hierarchy.Configured = true;
            logger.Level = debugEnabled ? Level.Debug : Level.Info;
            logger.AddAppender(appender);
            Assert.Equal(debugEnabled, InputMergeNode.logger.IsDebugEnabled);

            branches.First.TransferData(left);
            branches.Second.TransferData(right);

            var output = Assert.IsType<CVStartCFC>(merge.GetAllOutputOptions().Single().Data);
            Assert.Equal("[501,502]", output.Data["MasterValue"]);
            Assert.Same(probe, output.Data["Extension"]);
            Assert.Equal(debugEnabled ? 1 : 0, probe.Reads);
            if (debugEnabled)
            {
                LoggingEvent entry = Assert.Single(appender.GetEvents());
                Assert.Equal(Level.Debug, entry.Level);
                var json = JObject.Parse(entry.RenderedMessage!);
                Assert.Equal("[501,502]", json["Data"]?.Value<string>("MasterValue"));
                Assert.Equal("retained", json["Data"]?["Extension"]?.Value<string>(nameof(MergeLogSerializationProbe.Value)));
            }
            else
            {
                Assert.Empty(appender.GetEvents());
            }
        }
        finally
        {
            logger.RemoveAppender(appender);
            logger.Level = previousLevel;
            hierarchy.Configured = wasConfigured;
            appender.Close();
        }
    });

    private sealed class MergeLogSerializationProbe
    {
        [JsonIgnore] public int Reads { get; private set; }
        public string Value
        {
            get
            {
                Reads++;
                return "retained";
            }
        }
    }

    private sealed class ControlledBranchNode : STNode
    {
        internal STNodeOption Input { get; private set; } = null!;
        internal STNodeOption First { get; private set; } = null!;
        internal STNodeOption Second { get; private set; } = null!;

        protected override void OnCreate()
        {
            Input = InputOptions.Add("IN", typeof(CVStartCFC), true);
            First = OutputOptions.Add("A", typeof(CVStartCFC), false);
            Second = OutputOptions.Add("B", typeof(CVStartCFC), false);
        }
    }

    private sealed class JoinGraph : IDisposable
    {
        internal const string SerialNumber = "repeat-image-roi-join";
        private readonly CVNodeContainer container = new();
        internal RuntimeTestStartNode Start { get; } = new();
        internal ResultNode Camera { get; } = new(false);
        internal ResultNode Roi { get; } = new(true);
        internal RecordingEndNode End { get; } = new();
        internal Algorithm2InNode? Algorithm { get; }
        internal BuildPOINode? ServerRoi { get; }
        internal LocalJoinProbe? LocalJoin { get; }
        internal CVCommonNode[] Members { get; }
        internal FlowEngineControl Control { get; }
        internal Channel<CVMQTTRequest> Requests { get; } = Channel.CreateUnbounded<CVMQTTRequest>();
        internal Channel<CVMQTTRequest> RoiRequests { get; } = Channel.CreateUnbounded<CVMQTTRequest>();
        private readonly ConcurrentQueue<int> serverRoiImageIds = new();
        internal ConcurrentQueue<(int ImageId, int RoiId)> Pairs { get; } = new();
        internal TaskCompletionSource<FlowEngineEventArgs> Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal JoinGraph(bool roiFirst, bool local, bool controlled, bool realRoi = false, bool controlledRoi = false, Algorithm2InNode? algorithmOverride = null)
        {
            CVCommonNode join;
            if (local) join = LocalJoin = new LocalJoinProbe(controlled, Pairs);
            else join = Algorithm = algorithmOverride ?? new Algorithm2InNode { MaxTime = 10000 };
            CVCommonNode roiNode = realRoi ? ServerRoi = new BuildPOINode { MaxTime = 10000 } : Roi;
            Members = [Camera, roiNode, join];
            foreach (STNode node in new STNode[] { Start, Camera, roiNode, join, End }) { node.Create(); container.Nodes.Add(node); }
            string region = Guid.NewGuid().ToString();
            foreach (CVCommonNode node in Members) node.SetRepeatRegion(region, 3, Members.Length);
            STNodeOption imageInput = join.GetAllInputOptions().Single(port => port.Text == "IN_IMG");
            STNodeOption roiInput = join.GetAllInputOptions().Single(port => port.Text == "IN_ROI");
            STNodeOption roiNodeInput = roiNode.GetAllInputOptions().Single(port => port.DataType == typeof(CVStartCFC));
            STNodeOption roiNodeOutput = roiNode.GetAllOutputOptions().Single(port => port.DataType == typeof(CVStartCFC));
            Assert.Equal(ConnectionStatus.Connected, Start.m_op_start.ConnectOption(Camera.Input, false));
            // Preserve the screenshot's direct camera branch and camera -> ROI branch while testing both arrival orders.
            if (roiFirst)
            {
                Assert.Equal(ConnectionStatus.Connected, Camera.Output.ConnectOption(roiNodeInput, false));
                Assert.Equal(ConnectionStatus.Connected, Camera.Output.ConnectOption(imageInput, false));
            }
            else
            {
                Assert.Equal(ConnectionStatus.Connected, Camera.Output.ConnectOption(imageInput, false));
                Assert.Equal(ConnectionStatus.Connected, Camera.Output.ConnectOption(roiNodeInput, false));
            }
            Assert.Equal(ConnectionStatus.Connected, roiNodeOutput.ConnectOption(roiInput, false));
            Assert.Equal(ConnectionStatus.Connected, join.GetAllOutputOptions().Single(port => port.DataType == typeof(CVStartCFC)).ConnectOption(End.m_in_start, false));
            Assert.True(FlowRepeatRegion.TryCreate(Members, out _, out string error), error);
            Control = new FlowEngineControl(container, false, new FlowNodeManager()) { PersistResults = false };
            Control.Finished += (_, args) => Completed.TrySetResult(args);
            Start.OnPublish = action =>
            {
                CVMQTTRequest request = JsonConvert.DeserializeObject<CVMQTTRequest>(action.Message)!;
                JObject parameters = JObject.FromObject(request.Data);
                if (request.DeviceNodeCode == ServerRoi?.NodeID)
                {
                    serverRoiImageIds.Enqueue(parameters.Value<int>("MasterId"));
                    RoiRequests.Writer.TryWrite(request);
                    if (!controlledRoi) ReplyRoi(request);
                    return;
                }
                Pairs.Enqueue((parameters.Value<int>("MasterId"), parameters.Value<int>("POI_MasterId")));
                Requests.Writer.TryWrite(request);
                if (!controlled) Reply(request);
            };
        }

        internal void StartFlow() => Assert.True(Control.TryStartNode(Start.NodeName, SerialNumber));

        internal void Reply(CVMQTTRequest request, int code = 0) => Assert.True(Algorithm!.DoServerStatusRecv(Response(request, code)));

        internal void ReplyRoi(CVMQTTRequest request) => Assert.True(ServerRoi!.DoServerStatusRecv(Response(request, 0, roi: true)));

        internal CVBaseDataFlowResp Response(CVMQTTRequest request, int code, bool roi = false)
        {
            int round = JObject.FromObject(request.Data).Value<int>("MasterId") - 1000;
            return new CVBaseDataFlowResp
            {
                Code = code, Message = code == 0 ? "ok" : "synthetic join failure", Version = request.Version,
                ServiceName = request.ServiceCode, DeviceNodeCode = request.DeviceNodeCode, EventName = request.EventName,
                SerialNumber = request.SerialNumber, MsgID = request.MsgID, SendTime = DateTime.Now, ZIndex = request.ZIndex,
                Data = new JObject { ["MasterId"] = (roi ? 2000 : 3000) + round, ["MasterResultType"] = roi ? 25 : 250 }
            };
        }

        internal void AssertThreeRounds()
        {
            Assert.Equal(new[] { (1001, 2001), (1002, 2002), (1003, 2003) }, Pairs.ToArray());
            Assert.Equal(new[] { 1001, 1002, 1003 }, ServerRoi == null ? Roi.ParentImageIds.ToArray() : serverRoiImageIds.ToArray());
            Assert.Equal(3, Camera.Calls);
            Assert.Equal(3, ServerRoi == null ? Roi.Calls : serverRoiImageIds.Count);
            Assert.Equal(1, End.SuccessfulOutputs);
            Assert.Equal(3003, End.FinalMasterId);
            Assert.All(Members, node => Assert.Equal(STNodeGroupState.Completed, ((ISTNodeGroupMember)node).GroupState));
        }

        public void Dispose()
        {
            LocalJoin?.ReleasePending();
            Control.Dispose();
            container.Dispose();
        }
    }

    private sealed class ResultNode(bool roi) : CVCommonNode(roi ? "ROI fixture" : "Camera fixture", "JoinFixture", "JoinFixture")
    {
        private int calls;
        internal int Calls => Volatile.Read(ref calls);
        internal int HoldRound { get; set; }
        internal bool IncludeImageMarker { get; set; }
        internal Action<CVStartCFC>? DispatchOutput { get; set; }
        internal STNodeOption Input { get; private set; } = null!;
        internal STNodeOption Output { get; private set; } = null!;
        internal Channel<CVStartCFC> Pending { get; } = Channel.CreateUnbounded<CVStartCFC>();
        internal ConcurrentQueue<int> ParentImageIds { get; } = new();
        internal ConcurrentQueue<CVStartCFC> Published { get; } = new();

        protected override void OnCreate()
        {
            base.OnCreate();
            Input = InputOptions.Add("IN", typeof(CVStartCFC), true);
            Output = OutputOptions.Add("OUT", typeof(CVStartCFC), false);
            Input.DataTransfer += (_, args) =>
            {
                if (args.TargetOption.Data is not CVStartCFC incoming) return;
                if (!incoming.IsRunning) { Output.TransferData(incoming); return; }
                var action = new CVStartCFC(incoming);
                int round = Interlocked.Increment(ref calls);
                if (roi) ParentImageIds.Enqueue(Convert.ToInt32(incoming.Data["MasterId"]));
                action.MasterValue(null!, (roi ? 2000 : 1000) + round, roi ? 25 : 100);
                if (IncludeImageMarker) action.Data["Image"] = "camera-image-" + round;
                Published.Enqueue(action);
                if (round == HoldRound) Pending.Writer.TryWrite(action);
                else if (DispatchOutput != null) DispatchOutput(action);
                else Output.TransferData(action);
            };
        }
    }

    private sealed class PausedRoiAlgorithm : Algorithm2InNode
    {
        private int paused;
        internal TaskCompletionSource RoiAccepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource AllowRoi { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override bool OnInputDataTransfer(STNodeOption input, STNodeOptionEventArgs e)
        {
            bool accepted = base.OnInputDataTransfer(input, e);
            if (accepted && input.Text == "IN_ROI" && e.TargetOption.Data is CVStartCFC { IsRunning: true }
                && Interlocked.CompareExchange(ref paused, 1, 0) == 0)
            {
                RoiAccepted.TrySetResult();
                AllowRoi.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            }
            return accepted;
        }
    }

    private sealed class ProbeExecution(int imageId, int roiId)
    {
        internal int ImageId { get; } = imageId;
        internal int RoiId { get; } = roiId;
        internal TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<(int ImageId, int RoiId)> InputsAfterContinue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class LocalJoinProbe(bool controlled, ConcurrentQueue<(int ImageId, int RoiId)> pairs)
        : LocalFlowNodeBase("Local join fixture", "LocalJoinFixture", "Join", "IN_IMG", "IN_ROI")
    {
        internal Channel<ProbeExecution> Executions { get; } = Channel.CreateUnbounded<ProbeExecution>();
        private readonly ConcurrentQueue<ProbeExecution> pending = new();

        protected override LocalNodeExecutionResult ExecuteLocal(CVStartCFC action)
        {
            if (!TryGetInputMasterResult(action, 0, out int imageId, out int imageType, out _)
                || !TryGetInputMasterResult(action, 1, out int roiId, out int roiType, out _))
                throw new InvalidOperationException("The join lost one input snapshot.");
            Assert.Equal(100, imageType);
            Assert.Equal(25, roiType);
            var execution = new ProbeExecution(imageId, roiId);
            pending.Enqueue(execution);
            pairs.Enqueue((imageId, roiId));
            Executions.Writer.TryWrite(execution);
            try
            {
                if (controlled) execution.Continue.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                action.RuntimeResources.StopToken.ThrowIfCancellationRequested();
                TryGetInputMasterResult(action, 0, out int resumedImageId, out _, out _);
                TryGetInputMasterResult(action, 1, out int resumedRoiId, out _, out _);
                execution.InputsAfterContinue.TrySetResult((resumedImageId, resumedRoiId));
                action.MasterValue(null!, imageId + 2000, 250);
                return new LocalNodeExecutionResult();
            }
            finally { execution.Exited.TrySetResult(); }
        }

        internal void ReleasePending()
        {
            foreach (ProbeExecution execution in pending) execution.Continue.TrySetResult();
        }
    }

    private sealed class LocalLoopPassThrough() : LocalFlowNodeBase("Local loop fixture", "LocalLoopFixture", "Loop")
    {
        private int calls;
        internal int Calls => Volatile.Read(ref calls);
        internal ConcurrentQueue<CVStartCFC> ObservedSources { get; } = new();
        internal Action<CVStartCFC>? ObserveExecution { get; set; }

        protected override bool OnInputDataTransfer(STNodeOption input, STNodeOptionEventArgs e)
        {
            bool accepted = base.OnInputDataTransfer(input, e);
            if (accepted && e.TargetOption.Data is CVStartCFC { IsRunning: true } action)
                ObservedSources.Enqueue(action);
            return accepted;
        }

        protected override LocalNodeExecutionResult ExecuteLocal(CVStartCFC action)
        {
            Interlocked.Increment(ref calls);
            ObserveExecution?.Invoke(action);
            return new LocalNodeExecutionResult();
        }
    }

    private sealed class RemoteSmuLoopFixture : SMUNode
    {
        protected override FlowLocalExecution CreateLocalExecution(CVMQTTRequest request) => null!;

        internal int GetPreparedStep(string serialNumber)
        {
            CVTransAction transaction = null!;
            return HasTransAction(serialNumber, ref transaction)
                && transaction.trans_action.Data.TryGetValue(LoopName, out object? marker)
                && marker is LoopDataInfo loop ? loop.Step : 0;
        }
    }

    private sealed class RecordingEndNode : CVEndNode
    {
        internal int SuccessfulOutputs, FinalMasterId;
        internal string? FinalMasterValue;
        internal Action<CVStartCFC>? ObserveRunning { get; init; }
        protected override void DoNodeEnded(CVStartCFC action)
        {
            if (action.IsRunning)
            {
                Interlocked.Increment(ref SuccessfulOutputs);
                FinalMasterId = Convert.ToInt32(action.Data["MasterId"]);
                FinalMasterValue = action.Data.GetValueOrDefault("MasterValue") as string;
                ObserveRunning?.Invoke(action);
            }
            base.DoNodeEnded(action);
        }
    }
}
