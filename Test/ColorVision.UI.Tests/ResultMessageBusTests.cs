using ColorVision.Database;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services.Images.FileFusion;
using ColorVision.Engine;
using FlowEngineLib.Base;

namespace ColorVision.UI.Tests;

public sealed class ResultMessageBusTests
{
    [Theory]
    [InlineData("cross")]
    [InlineData("grid")]
    [InlineData("fov")]
    [InlineData("luminous")]
    [InlineData("fusion")]
    public void LocalAlgorithmsPublishByBatchAndNodeWithoutDevice(string algorithm)
    {
        string nodeId = Guid.NewGuid().ToString("N");
        MySqlConnectedEndpoint endpoint = new(_ => true, () => throw new InvalidOperationException("Publishing must not open the database."));
        ResultMessage? received = null;
        using IDisposable subscription = ResultMessageBus.Default.Subscribe(message =>
        {
            if (message.NodeId == nodeId) received = message;
        });
        switch (algorithm)
        {
            case "cross":
                LocalFindCrossNodeServices.Instance.Publish(new()
                {
                    NodeId = nodeId, SerialNumber = "batch", MasterId = 42, ZIndex = 3, OperatorCode = "FindCross", DatabaseEndpoint = endpoint,
                });
                break;
            case "grid":
                LocalGridDistortionNodeServices.Instance.Publish(new() { NodeId = nodeId, SerialNumber = "batch", MasterId = 42, ZIndex = 3 });
                break;
            case "fov":
                LocalFovNodeServices.Instance.Publish(new()
                {
                    NodeId = nodeId, SerialNumber = "batch", MasterId = 42, ZIndex = 3,
                    DatabaseEndpoint = endpoint,
                });
                break;
            case "luminous":
                LocalFindLuminousAreaNodeServices.Instance.Publish(new() { NodeId = nodeId, SerialNumber = "batch", MasterId = 42, ZIndex = 3, OperatorCode = "FindLightArea" });
                break;
            case "fusion":
                FileFusionServices.Instance.Publish(new CVStartCFC("batch"), nodeId, 3, new MeasureResultImgModel { Id = 42 }, null);
                break;
        }
        Assert.NotNull(received);
        Assert.Equal(ResultRoutes.LocalFlow, received.Route);
        Assert.Empty(received.DeviceCode);
        Assert.Equal("batch", received.SerialNumber);
        Assert.Equal(3, received.ZIndex);
        Assert.Equal(42, received.Data.MasterId);
        Assert.Equal(algorithm == "fusion" ? ResultKinds.Image : ResultKinds.Algorithm, received.ResultKind);
        if (algorithm is "cross" or "fov") Assert.Same(endpoint, received.DatabaseEndpoint);
    }

    [Fact]
    public void PersistedMessageUsesVersionedStandardEnvelope()
    {
        ResultMessageBus bus = new();
        ResultMessage? received = null;
        using IDisposable subscription = bus.Subscribe(message => received = message);

        bus.PublishPersisted(ResultRoutes.Camera, ResultKinds.Image, "camera-1", "GetData", "batch-1", "node-1", 3, 42, 100);

        Assert.NotNull(received);
        Assert.Equal(ResultMessage.CurrentProtocolVersion, received.ProtocolVersion);
        Assert.Equal(ResultRoutes.Camera, received.Route);
        Assert.Equal(ResultKinds.Image, received.ResultKind);
        Assert.Equal("camera-1", received.DeviceCode);
        Assert.Equal("batch-1", received.SerialNumber);
        Assert.Equal(42, received.Data.MasterId);
        Assert.Equal(100, received.Data.MasterResultType);
        Assert.Null(received.Attachment);
    }

    [Fact]
    public void DisposedSubscriptionStopsMessages()
    {
        ResultMessageBus bus = new();
        int count = 0;
        IDisposable subscription = bus.Subscribe(_ => count++);

        bus.PublishPersisted(ResultRoutes.Algorithm, ResultKinds.Algorithm, "algorithm-1", "Calculate", "batch-1", "node-1", -1, 7, 301);
        subscription.Dispose();
        bus.PublishPersisted(ResultRoutes.Algorithm, ResultKinds.Algorithm, "algorithm-1", "Calculate", "batch-2", "node-1", -1, 8, 301);

        Assert.Equal(1, count);
    }

    [Fact]
    public void NestedDeliverySeesSubscriptionChangesWhileCurrentDeliveryKeepsItsSnapshot()
    {
        ResultMessageBus bus = new();
        var deliveries = new List<(string Receiver, int Id)>();
        IDisposable? removed = null;
        IDisposable? added = null;
        using IDisposable first = bus.Subscribe(message =>
        {
            deliveries.Add(("first", message.Data.MasterId));
            if (message.Data.MasterId != 1) return;
            removed!.Dispose();
            added = bus.Subscribe(value => deliveries.Add(("added", value.Data.MasterId)));
            Publish(2);
        });
        removed = bus.Subscribe(message => deliveries.Add(("removed", message.Data.MasterId)));
        try
        {
            Publish(1);
            Publish(3);

            Assert.Equal(new[] { ("first", 1), ("first", 2), ("added", 2), ("removed", 1), ("first", 3), ("added", 3) }, deliveries);
        }
        finally
        {
            removed.Dispose();
            added?.Dispose();
        }

        void Publish(int id) => bus.PublishPersisted(ResultRoutes.Camera, ResultKinds.Image, "camera", "GetData", "batch", "node", 0, id, 100);
    }

    [Fact]
    public void PersistedMessagesStillValidateTheirIdentityWithoutSubscribers()
    {
        ResultMessageBus bus = new();
        Assert.Throws<ArgumentOutOfRangeException>(() => bus.PublishPersisted(
            ResultRoutes.Camera, ResultKinds.Image, "camera", "GetData", "batch", "node", 0, 0, 100));
    }
}
