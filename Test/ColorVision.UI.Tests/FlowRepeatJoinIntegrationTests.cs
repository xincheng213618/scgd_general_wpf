using ColorVision.Engine.FlowProcessing.Nodes;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Node.OLED;
using FlowEngineLib.Repeat;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace ColorVision.UI.Tests;

public sealed class FlowRepeatJoinIntegrationTests
{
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
        var run = control.StartReadyRun(start.NodeName, serial);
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
        Assert.Equal(FlowStatus.Completed, run.Completion.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult().Status);
        Assert.Equal((1002, 42), Assert.Single(pairs));
        Assert.Equal(1, end.SuccessfulOutputs);
        Assert.Equal(3002, end.FinalMasterId);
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

        var run = control.StartReadyRun(start.NodeName, "legacy-loop-repeat");

        Assert.Equal(FlowStatus.Completed, run.Completion.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult().Status);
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
        Assert.Equal(FlowStatus.Completed, (await graph.Completion.WaitAsync(TimeSpan.FromSeconds(10))).Status);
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
            graph.Control.Stop();
            execution?.Continue.TrySetResult();
            if (request != null) graph.Algorithm!.DoServerStatusRecv(graph.Response(request, 0));
        }
        else if (execution != null) execution.Continue.TrySetException(new InvalidOperationException("synthetic join failure"));
        else graph.Reply(request!, 500);
        Assert.Equal(cancel ? FlowStatus.Canceled : FlowStatus.Failed,
            (await graph.Completion.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        if (execution != null) await execution.Exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { (1001, 2001) }, graph.Pairs.ToArray());
        Assert.Equal(1, graph.Camera.Calls);
        Assert.Equal(1, graph.Roi.Calls);
        Assert.Equal(0, graph.End.SuccessfulOutputs);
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
        internal Task<FlowRunResult> Completion { get; private set; } = null!;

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

        internal void StartFlow() => Completion = Control.StartReadyRun(Start.NodeName, SerialNumber).Completion;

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
