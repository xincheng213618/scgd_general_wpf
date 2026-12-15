using ColorVision.Engine.Services.Devices.Spectrum.Local;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Node.Spectrum;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;

namespace ColorVision.UI.Tests;

public sealed class SpectrumNdFlowProtocolTests
{
    [Fact]
    public void MissingLocalSpectrumWheelCannotFallBackToService() => StaTest.Run(() =>
    {
        var previousPredicate = FlowLocalExecution.CanExecuteLocally;
        var previousFactory = FlowLocalExecution.CreateForNode;
        try
        {
            FlowLocalExecution.CanExecuteLocally = _ => false;
            FlowLocalExecution.CreateForNode = (_, _) => null!;
            using var graph = new CVNodeContainer();
            var start = new RuntimeTestStartNode();
            var wheel = new WheelProbe();
            var end = new CVEndNode();
            foreach (STNode node in new STNode[] { start, wheel, end }) { node.Create(); graph.Nodes.Add(node); }
            foreach (var model in new[] { FWModelType.FilterWheel, FWModelType.Camera_FilterWheel })
            {
                wheel.ModelType = model;
                Assert.True(wheel.RequiresRemoteService);
                Assert.Null(wheel.Resolve());
            }
            wheel.ModelType = FWModelType.Spectrum_FilterWheel;
            Assert.False(wheel.RequiresRemoteService);
            Assert.Contains("独立滤轮节点", Assert.Throws<NotSupportedException>(() => wheel.Resolve()).Message);
            Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(wheel.GetAllInputOptions()[0], false));
            Assert.Equal(ConnectionStatus.Connected, wheel.GetAllOutputOptions()[0].ConnectOption(end.m_in_start, false));
            using var engine = new FlowEngineControl(graph, false, new FlowNodeManager()) { PersistResults = false };
            var completion = new TaskCompletionSource<FlowEngineEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.Finished += (_, result) => completion.TrySetResult(result);
            Assert.True(engine.TryStartNode(start.NodeName, "no-remote-spectrum-wheel"));
            var result = completion.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            Assert.Equal(StatusTypeEnum.Failed, result.Status);
            Assert.Equal(0, start.PublishCount);
        }
        finally
        {
            FlowLocalExecution.CanExecuteLocally = previousPredicate;
            FlowLocalExecution.CreateForNode = previousFactory;
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ServiceRequestsOmitNdAndLocalCaptureKeepsItsExistingSettings(bool withNd) => StaTest.Run(() =>
    {
        var action = new CVStartCFC();
        using var resources = action.RuntimeResources;
        var spectrum = new SpectrumProbe();
        spectrum.Create();
        spectrum.IsWithND = withNd;
        var eqe = new EqeProbe();
        eqe.Create();
        eqe.IsCustomVI = true;
        eqe.Voltage = 3.25f;
        eqe.Current = 12.5f;
        eqe.IsWithND = withNd;
        Check("GetData", spectrum.Build(action), withNd);
        // Existing EQE templates did not drive automatic ND switching.
        Check("EQE.GetData", eqe.Build(action), false);

        void Check(string operation, object data, bool localWithNd)
        {
            var request = new CVMQTTRequest("sp", "sp", operation, "nd", data, "", 1);
            var payload = JObject.Parse(JsonConvert.SerializeObject(request))["params"]!;
            Assert.Null(payload["IsWithND"]);
            Assert.Equal(100, payload.Value<int>("IntegralTime"));
            Assert.Equal(localWithNd, LocalSpectrumFlowExecution.ReadLegacyParameters(request).IsWithND);
        }
    });

    private sealed class WheelProbe : FWNode
    {
        internal FlowLocalExecution? Resolve() => CreateLocalExecution(new CVMQTTRequest { EventName = "SetPort", DeviceCode = DeviceCode });
    }

    private sealed class SpectrumProbe : SpectrumNode
    {
        internal object Build(CVStartCFC action) => getBaseEventData(action);
    }

    private sealed class EqeProbe : SpectrumEQENode
    {
        public override bool RequiresRemoteService => false;
        internal object Build(CVStartCFC action) => getBaseEventData(action);
    }
}
