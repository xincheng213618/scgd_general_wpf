using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Templates.POI;
using FlowEngineLib.Base;
using FlowEngineLib.Node.POI;
using Newtonsoft.Json.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public sealed class CompatibilityLocalCalibrationFlowTests
{
    [Theory]
    [InlineData(1, 2)]
    [InlineData(3, 1)]
    public void BridgeKeepsLocalPoiMeasurementTypeForDownstreamAnalysis(int channels, int resultType)
    {
        var image = new CVStartCFC("local-contract");
        using var resources = image.RuntimeResources;
        image.SetCurrentFrame(CreateCieFrame(7, channels));
        image.MasterValue(null, 301, 30);
        var poi = new CVStartCFC(image);
        poi.SetCurrentFrame(CreateCieFrame(99));
        poi.MasterValue(null, 10, 10);
        var node = new ProbeNode();
        using var execution = node.CreateCompatibilityExecution(PoiRequest(301), null, image, poi);
        execution.Bind(poi);
        execution.Execute();
        Assert.Equal(10, poi.Data["MasterId"]);
        JObject result = JObject.FromObject(execution.Complete(poi)!);
        Assert.Equal(7, (float)result["Y"]!);
        Assert.Equal(301, (int)result["ImageMasterId"]!);
        Assert.Equal(10, (int)result["PoiMasterId"]!);
        Assert.Equal("poi-node", (string?)result["NodeId"]);
        Assert.Equal(4, (int)result["ZIndex"]!);
        Assert.Equal(1801, poi.Data["MasterId"]);
        Assert.Equal(resultType, poi.Data["MasterResultType"]);
        var analysis = new POIAnalysisNode();
        analysis.Create();
        var request = (PoiAnalysisParam)typeof(POIAnalysisNode).GetMethod("getBaseEventData", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(analysis, [poi])!;
        Assert.Equal(1801, request.MasterId);
        Assert.Equal(resultType, request.MasterResultType);
        Assert.NotEqual(18, request.MasterResultType);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BridgeRejectsStoppedWorkAndDoesNotCommitResults(bool stopBeforeExecute)
    {
        var action = new CVStartCFC("local-contract");
        LocalFlowFrame frame = CreateCieFrame(5);
        action.SetCurrentFrame(frame);
        var node = new ProbeNode();
        using var execution = node.CreateCompatibilityExecution(PoiRequest(-1), null, action, action);
        execution.Bind(action);
        if (!stopBeforeExecute) execution.Execute();
        action.RuntimeResources.Dispose();
        if (stopBeforeExecute) Assert.Throws<OperationCanceledException>(execution.Execute);
        Assert.Throws<OperationCanceledException>(() => execution.Complete(action));
        Assert.False(action.Data.ContainsKey("LocalProbe"));
        Assert.Throws<ObjectDisposedException>(() => frame.Acquire());
    }

    [Theory]
    [InlineData(POIPointTypes.None, PoiShape.Point)]
    [InlineData(POIPointTypes.SubPixel, PoiShape.Point)]
    [InlineData(POIPointTypes.Rect, PoiShape.Rect)]
    [InlineData(POIPointTypes.Circle, PoiShape.Circle)]
    public void BasicPointOverridesDoNotMutateUpstreamPoi(POIPointTypes type, PoiShape expected)
    {
        PoiParam source = CreatePoi();
        PoiParam measured = LocalRealPoiNode.ApplyPointType(source, new POITypeData { PointType = type, Width = 4, Height = 2 });
        Assert.Equal(expected, measured.PoiPoints.Single().PointType);
        Assert.Equal(PoiShape.Point, source.PoiPoints.Single().PointType);
    }

    private static LocalFlowFrame CreateCieFrame(float value, int channels = 1)
    {
        LocalFlowFrame frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
            { Width = 1, Height = 1, Channels = channels, SourceBpp = 16, PrimaryBufferKind = LocalFrameBufferKind.CvCie, IsMirrorReady = true }, 0, sizeof(float) * channels);
        using var lease = frame.Acquire();
        Marshal.Copy(Enumerable.Repeat(value, channels).ToArray(), 0, lease.CiePointer, channels);
        return frame;
    }

    private static PoiParam CreatePoi()
    {
        PoiParam poi = new() { Id = 10, Name = "upstream" };
        poi.PoiPoints.Add(new PoiPoint { Id = 1, Name = "center", PointType = PoiShape.Point, PixWidth = 1, PixHeight = 1 });
        return poi;
    }

    private static CVMQTTRequest PoiRequest(int imageMasterId) => new()
    {
        SerialNumber = "local-contract", EventName = "Real_POI", DeviceNodeCode = "poi-node", ZIndex = 4,
        Data = new RealPOIData("", "missing-filter", "missing-revise", "missing-file", "missing-output", "missing-subpixel",
            new POITypeData { PointType = POIPointTypes.SubPixel }, imageMasterId, 30, 10, true, true, false)
    };

    private sealed class ProbeNode() : LocalFlowNodeBase("Probe", "Probe", "Probe", "IN_CIE", "IN_POI")
    {
        internal float Y;
        protected override LocalNodeExecutionResult ExecuteLocal(CVStartCFC action)
        {
            ViewResultAlgType resultType;
            Assert.True(action.TryAcquireCurrentFrame(out LocalFlowFrameLease? frame));
            using (frame)
            {
                LocalPoiResultSet result = LocalPoiCalculator.Calculate(frame!, CreatePoi());
                Y = JObject.FromObject(result.Points.Single().Value)["Y"]!.Value<float>();
                resultType = LocalPoiCalculator.ResolveResultType(frame!.Metadata.Channels);
            }
            TryGetInputMasterResult(action, 0, out int imageMasterId, out _, out _);
            TryGetInputMasterResult(action, 1, out int poiMasterId, out _, out _);
            action.Data["LocalProbe"] = true;
            action.MasterValue(null, 1801, (int)resultType);
            return new LocalNodeExecutionResult { Data = new { Y, ImageMasterId = imageMasterId, PoiMasterId = poiMasterId, NodeId = ExecutionNodeId, ZIndex } };
        }
    }
}
