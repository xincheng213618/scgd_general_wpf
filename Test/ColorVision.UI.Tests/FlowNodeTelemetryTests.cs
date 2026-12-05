using ColorVision.Engine.FlowProcessing.Diagnostics;
using FlowEngineLib.Base;
using ST.Library.UI.NodeEditor;

namespace ColorVision.UI.Tests;

public sealed class FlowNodeTelemetryTests
{
    [Fact]
    public void NodeIdFollowsTheGuidRestoredDuringLoadingAndRegeneratedByPaste()
        => StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            STNodeTypeRegistry.LoadAssembly(typeof(NodeIdentityProbe).Assembly);
            var source = new NodeIdentityProbe();
            source.Create();
            string createdId = source.NodeID;
            Guid savedGuid = Guid.Parse("6d4eea82-b972-43e8-a0a1-9c1e94cd4606");

            source.OnLoadNode(new() { ["Guid"] = savedGuid.ToByteArray() });
            Assert.NotEqual(createdId, source.NodeID);
            Assert.Equal(savedGuid.ToString(), source.NodeID);
            editor.Nodes.Add(source);

            var pasted = Assert.IsType<NodeIdentityProbe>(
                Assert.Single(editor.ImportSelectionData(editor.GetNodesData([source]))));
            Assert.Equal(savedGuid.ToString(), pasted.IdObservedWhileLoading);
            Assert.NotEqual(source.NodeID, pasted.NodeID);
            Assert.Equal(pasted.Guid.ToString(), pasted.NodeID);
            Assert.Equal(savedGuid.ToString(), source.NodeID);
        });

    [Fact]
    public void StartSnapshotsCannotBeChangedByFastNodeCompletion()
    {
        DateTime started = DateTime.UtcNow;
        var record = new FlowNodeRecord
        {
            BatchId = 42,
            SerialNumber = "SN-1",
            NodeId = "node-1",
            NodeName = "Node 1",
            NodeType = "Test",
            StartTime = started,
            EndTime = started.AddMilliseconds(25),
            ElapsedMs = 25,
        };
        var message = new FlowNodeMessage
        {
            BatchId = 42,
            SerialNumber = "SN-1",
            NodeId = "node-1",
            NodeName = "Node 1",
            MsgId = "message-1",
            EventName = "Run",
            SendTopic = "send",
            SendPayload = "request",
            SendTime = started,
            RecvTopic = "receive",
            RecvPayload = "response",
            RecvTime = started.AddMilliseconds(25),
            StatusCode = 0,
            StatusMessage = "ok",
            State = FlowMessageState.Success,
        };

        FlowNodeRecord startRecord =
            FlowNodeRecordDataBaseHelper.CloneNodeStartRecord(record);
        FlowNodeMessage startMessage =
            FlowNodeRecordDataBaseHelper.CloneNodeStartMessage(message);

        Assert.Equal(started, startRecord.StartTime);
        Assert.Null(startRecord.EndTime);
        Assert.Equal(0, startRecord.ElapsedMs);
        Assert.Equal(FlowMessageState.Sent, startMessage.State);
        Assert.Null(startMessage.RecvTime);
        Assert.Null(startMessage.StatusCode);
        Assert.Null(startMessage.RecvPayload);
    }

    public sealed class NodeIdentityProbe() : CVCommonNode("Node identity probe", "Local", "Probe")
    {
        internal string? IdObservedWhileLoading { get; private set; }

        public override void OnLoadNode(Dictionary<string, byte[]> data)
        {
            base.OnLoadNode(data);
            IdObservedWhileLoading = NodeID;
        }
    }
}
