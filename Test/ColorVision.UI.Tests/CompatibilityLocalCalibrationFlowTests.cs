using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Calibration;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Templates.POI;
using ColorVision.Engine.Templates;
using FlowEngineLib;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Node.POI;
using Newtonsoft.Json.Linq;
using SqlSugar;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.Reflection;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public sealed class CompatibilityLocalCalibrationFlowTests
{
    [Fact]
    public void LocalCalibrationPersistsItsOwnerWithoutReplacingTheCameraCode() => WpfTestHost.Invoke(() =>
    {
        using var scope = new DeviceScope();
        string database = Path.GetTempFileName();
        try
        {
            var endpoint = new MySqlConnectedEndpoint(_ => true, () => new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={database};Pooling=False",
                DbType = DbType.Sqlite, IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
            }));
            using var db = endpoint.CreateDbClient();
            db.CodeFirst.InitTables<MeasureBatchModel, MeasureResultImgModel>();
            scope.First.ResultDatabaseEndpoint = endpoint;
            scope.Second.ResultDatabaseEndpoint = endpoint;
            var camera = (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));
            camera.Config = new ConfigCamera { Code = "synthetic-calibration-source-camera" };
            camera.SysResourceModel = new SysResourceModel { Code = camera.Config.Code };
            var physicalCamera = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
            physicalCamera.DeviceCalibration = scope.First;
            typeof(DeviceCamera).GetField("_PhyCamera", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(camera, physicalCamera);
            scope.Manager.DeviceServices.Add(camera);

            var action = new CVStartCFC("local-calibration-history") { PersistResults = true };
            using var resources = action.RuntimeResources;
            FlowMeasurementBatch.Insert(new MeasureBatchModel { Code = action.SerialNumber }, endpoint).Bind(resources);
            action.SetCurrentFrame(CreateCieFrame(7));
            var node = new LocalCalibrationNode { DeviceCode = camera.Code };
            typeof(LocalCalibrationNode).GetMethod("ExecuteLocal", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(node, [action]);

            var stored = Assert.Single(db.Queryable<MeasureResultImgModel>().ToList());
            Assert.Equal(camera.Code, stored.DeviceCode);
            Assert.Equal(scope.First.Code, JObject.Parse(stored.Params!).Value<string>("CalibrationDeviceCode"));
            Assert.Equal(stored.Id, Assert.Single(CalibrationResultHistory.Query(db, scope.First.Code).ToList()).Id);
            Assert.Empty(CalibrationResultHistory.Query(db, scope.Second.Code).ToList());
        }
        finally { File.Delete(database); }
    });

    [Fact]
    public void ReusedCieCalibrationKeepsTheSiblingImageIdentity() => WpfTestHost.Invoke(() =>
    {
        using var scope = new DeviceScope();
        string database = Path.GetTempFileName();
        try
        {
            var endpoint = new MySqlConnectedEndpoint(_ => true, () => new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={database};Pooling=False",
                DbType = DbType.Sqlite, IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
            }));
            using var db = endpoint.CreateDbClient();
            db.CodeFirst.InitTables<MeasureBatchModel, MeasureResultImgModel>();
            var input = new CVStartCFC("calibration-sibling-image") { PersistResults = true };
            using var resources = input.RuntimeResources;
            var batch = new MeasureBatchModel { Code = input.SerialNumber };
            FlowMeasurementBatch.Insert(batch, endpoint).Bind(resources);
            int cameraImageId = db.Insertable(new MeasureResultImgModel { BatchId = batch.Id, DeviceCode = "camera" }).ExecuteReturnIdentity();
            LocalFlowFrame sourceFrame = CreateCieFrame(7, channels: 3);
            sourceFrame.MasterId = cameraImageId;
            input.SetCurrentFrame(sourceFrame);
            input.MasterValue(null!, cameraImageId, (int)CVCommCore.CVResultType.Camera_Img);
            var sibling = new CVStartCFC(input);
            var calibration = new CVStartCFC(input);
            var node = new LocalCalibrationNode();
            LocalCalibrationNodeResultData result;
            using (var execution = node.CreateCompatibilityExecution(new CVMQTTRequest { SerialNumber = input.SerialNumber }, null, input))
            {
                execution.Bind(calibration);
                execution.Execute();
                result = Assert.IsType<LocalCalibrationNodeResultData>(execution.Complete(calibration));
            }

            Assert.NotEqual(cameraImageId, result.MasterId);
            Assert.Equal(cameraImageId, sibling.Data["MasterId"]);
            Assert.True(sibling.TryGetCurrentFrame(out LocalFlowFrame? siblingFrame));
            Assert.Same(sourceFrame, siblingFrame);
            Assert.Equal(cameraImageId, siblingFrame!.MasterId);
            Assert.True(calibration.TryGetCurrentFrame(out LocalFlowFrame? calibratedFrame));
            Assert.Equal(result.MasterId, calibratedFrame!.MasterId);
            Assert.NotEqual(sourceFrame.FrameId, calibratedFrame.FrameId);
            Assert.Equal(calibratedFrame.FrameId.ToString("N"), result.FrameId);
            var saved = db.Queryable<MeasureResultImgModel>().First(row => row.Id == result.MasterId);
            Assert.Equal(sourceFrame.FrameId.ToString("N"), JObject.Parse(saved!.Params!).Value<string>("SourceFrameId"));

            using (LocalFlowFrameLease original = sourceFrame.Acquire())
            using (LocalFlowFrameLease calibrated = calibratedFrame.Acquire())
            {
                Assert.Equal(original.CiePointer, calibrated.CiePointer);
                Assert.Equal(original.CopyCieToArray(), calibrated.CopyCieToArray());
            }
            calibratedFrame.Dispose();
            using LocalFlowFrameLease siblingLease = sourceFrame.Acquire();
            Assert.Equal(7f, Marshal.PtrToStructure<float>(siblingLease.CiePointer));
        }
        finally { File.Delete(database); }
    });

    [Fact]
    public void TemplatePoiFollowsCameraOwnershipAndConsumesItsMemoryFrame() => WpfTestHost.Invoke(() => // TemplatePoi.Params is bound on the shared WPF host thread
    {
        using var scope = new DeviceScope();
        var camera = (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));
        camera.Config = new ConfigCamera { Code = "synthetic-template-poi-camera" };
        camera.SysResourceModel = new SysResourceModel { Code = camera.Config.Code };
        var backend = new CameraBackendState(false);
        typeof(DeviceCamera).GetField("<CameraBackend>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(camera, backend);
        scope.Manager.DeviceServices.Add(camera);
        scope.First.DisplayConfig.UseLocalCalibration = false;
        using var canvas = new CVNodeContainer();
        var source = new CVCameraNode { DeviceCode = camera.Code };
        var calibration = new CalibrationNode { DeviceCode = scope.First.Code };
        var poi = new POINode();
        foreach (STNode node in new STNode[] { source, calibration, poi }) { node.Create(); canvas.Nodes.Add(node); }
        source.GetAllOutputOptions()[0].ConnectOption(calibration.GetAllInputOptions()[0], false);
        calibration.GetAllOutputOptions()[0].ConnectOption(poi.GetAllInputOptions()[0], false);

        var template = new TemplateModel<PoiParam>("memory-only-poi-contract", new PoiParam { Id = -1, Name = "memory-only-poi-contract" });
        var data = new POIDataParam("saved-filter", "saved-revise", "saved-output", new AlgorithmPreStepParam(), true, true)
            { TemplateParam = new CVTemplateParam { Name = template.Key } };
        var request = new CVMQTTRequest { SerialNumber = "memory-only-poi", EventName = "POI", DeviceNodeCode = poi.NodeID, Data = data };
        Assert.True(poi.RequiresRemoteService);
        Assert.Null(CreateExecution(poi, request));
        backend.SetPreference(true);
        Assert.False(poi.RequiresRemoteService);
        TemplatePoi.Params.Add(template);
        try
        {
            var action = new CVStartCFC(request.SerialNumber);
            using var resources = action.RuntimeResources;
            action.SetCurrentFrame(CreateCieFrame(7));
            using var execution = CreateExecution(poi, request)!;
            Assert.NotNull(execution);
            Assert.False(execution.UseNodeTimeout);
            execution.Bind(action);
            // Reaching template validation proves the selected template and fileless frame reached LocalPoiNode.
            Assert.Equal($"POI 模板没有关注点：{template.Value.Name}", Assert.Throws<InvalidOperationException>(execution.Execute).Message);
        }
        finally { TemplatePoi.Params.Remove(template); }

        backend.ObserveService(DeviceStatusType.Opened);
        Assert.True(poi.RequiresRemoteService);
        Assert.Null(CreateExecution(poi, request));
        backend.ObserveService(DeviceStatusType.Closed);
        backend.BeginLocalOpen();
        backend.SetLocalStatus(DeviceStatusType.Opened);
        backend.SetPreference(false);
        Assert.False(poi.RequiresRemoteService);
        source.DeviceCode = "missing-camera";
        Assert.True(poi.RequiresRemoteService);
    });

    // Protect old canvas routing, image ownership and result identities across the backend switch.
    [Fact]
    public void BothNodesFollowTheirImageBranchCalibrationPreference() => StaTest.Run(() =>
    {
        using var scope = new DeviceScope();
        using var canvas = new CVNodeContainer();
        var calibration = new CalibrationNode { DeviceCode = scope.First.Code };
        var poi = new RealPOINode();
        foreach (STNode node in new STNode[] { calibration, poi }) { node.Create(); canvas.Nodes.Add(node); }
        calibration.GetAllOutputOptions()[0].ConnectOption(poi.GetAllInputOptions()[0], false);
        scope.Second.DisplayConfig.UseLocalCalibration = false;
        foreach (bool local in new[] { true, false })
        {
            scope.First.DisplayConfig.UseLocalCalibration = local;
            Assert.Equal(!local, calibration.RequiresRemoteService);
            Assert.Equal(!local, poi.RequiresRemoteService);
            CVMQTTRequest request = CalibrationRequest();
            request.DeviceCode = scope.First.Code;
            using var execution = CreateExecution(calibration, request);
            Assert.Equal(local, execution != null);
        }
        // An explicit device remains authoritative even when another service is enabled.
        scope.First.DisplayConfig.UseLocalCalibration = true;
        calibration.DeviceCode = scope.Second.Code;
        Assert.True(poi.RequiresRemoteService);
        calibration.DeviceCode = "missing-device";
        Assert.True(poi.RequiresRemoteService);
    });

    [Fact]
    public void PoiWithoutCalibrationBranchUsesTheOnlyServiceAndKeepsAdvancedRequest() => StaTest.Run(() =>
    {
        using var scope = new DeviceScope();
        scope.Manager.DeviceServices.Remove(scope.Second);
        var poi = new RealPOINode();
        poi.Create();
        poi.FilterTemplateName = "missing-filter";
        poi.ReviseTemplateName = "missing-revise";
        poi.ReviseFileName = "missing-file";
        poi.OutputTemplateName = "missing-output";
        poi.SubPixelTemplateName = "missing-subpixel";
        scope.First.DisplayConfig.UseLocalCalibration = false;
        Assert.True(poi.RequiresRemoteService);
        var data = (RealPOIData)typeof(RealPOINode).GetMethod("getBaseEventData", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(poi, [new CVStartCFC("request")])!;
        Assert.Equal("missing-filter", data.FilterTemplate.Name);
        Assert.Equal("missing-revise", data.ReviseTemplate.Name);
        Assert.Equal("missing-file", data.POIReviseFileName);
        Assert.Equal("missing-output", data.OutputTemplate.Name);
        Assert.Equal("missing-subpixel", data.SubPixelTemplate.Name);
        Assert.Null(CreateExecution(poi, new CVMQTTRequest { Data = data }));
        scope.First.DisplayConfig.UseLocalCalibration = true;
        Assert.False(poi.RequiresRemoteService);
    });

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
    public void LegacyPoiGraphUsesTheImagePortInEitherArrivalOrder(bool imageFirst) => StaTest.Run(() =>
    {
        using var scope = new DeviceScope();
        scope.Manager.DeviceServices.Remove(scope.Second);
        using var canvas = new CVNodeContainer();
        var start = new RuntimeTestStartNode();
        var image = new SeedNode(true);
        var layout = new SeedNode(false);
        var probe = new ProbeNode();
        var poi = new InternalPoiNode(probe);
        var end = new CVEndNode();
        foreach (STNode node in new STNode[] { start, image, layout, poi, end }) { node.Create(); canvas.Nodes.Add(node); }
        foreach (SeedNode seed in imageFirst ? new[] { image, layout } : new[] { layout, image })
            start.m_op_start.ConnectOption(seed.GetAllInputOptions()[0], false);
        image.GetAllOutputOptions()[0].ConnectOption(poi.GetAllInputOptions()[0], false);
        layout.GetAllOutputOptions()[0].ConnectOption(poi.GetAllInputOptions()[1], false);
        poi.GetAllOutputOptions()[0].ConnectOption(end.m_in_start, false);
        using var control = new FlowEngineControl(canvas, false, new FlowNodeManager()) { PersistResults = false };
        var completed = new TaskCompletionSource<FlowEngineEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        control.Finished += (_, result) => completed.TrySetResult(result);
        Assert.True(control.TryStartNode(start.NodeName, "local-contract"));
        Assert.Equal(StatusTypeEnum.Completed, completed.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult().Status);
        Assert.Equal(0, start.PublishCount);
        Assert.Equal(7, probe.Y);
    });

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
    [InlineData(false)]
    [InlineData(true)]
    public void InternalFailureCompletesLegacyNodeWithoutPublishingMqtt(bool poi) => StaTest.Run(() =>
    {
        using var scope = new DeviceScope();
        using var canvas = new CVNodeContainer();
        var start = new RuntimeTestStartNode();
        scope.Manager.DeviceServices.Remove(scope.Second);
        CVBaseServerNode node = poi ? new RealPOINode() : new CalibrationNode();
        node.DeviceCode = scope.First.Code;
        var end = new CVEndNode();
        foreach (STNode item in new STNode[] { start, node, end }) { item.Create(); canvas.Nodes.Add(item); }
        foreach (STNodeOption input in node.GetAllInputOptions()) start.m_op_start.ConnectOption(input, false);
        node.GetAllOutputOptions()[0].ConnectOption(end.m_in_start, false);
        using var control = new FlowEngineControl(canvas, false, new FlowNodeManager()) { PersistResults = false };
        var completed = new TaskCompletionSource<FlowEngineEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        control.Finished += (_, result) => completed.TrySetResult(result);
        Assert.True(control.TryStartNode(start.NodeName, "local-failure"));
        Assert.Equal(StatusTypeEnum.Failed, completed.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult().Status);
        Assert.Equal(0, start.PublishCount);
    });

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

    private static CVMQTTRequest CalibrationRequest() => new()
    {
        SerialNumber = "local-contract", EventName = "Calibration", DeviceNodeCode = "calibration-node", ZIndex = 3,
        Data = new CalibrationData("", new AlgorithmPreStepParam(), true) { TemplateParam = new CVTemplateParam { Name = "selected-calibration" } }
    };

    private static CVMQTTRequest PoiRequest(int imageMasterId) => new()
    {
        SerialNumber = "local-contract", EventName = "Real_POI", DeviceNodeCode = "poi-node", ZIndex = 4,
        Data = new RealPOIData("", "missing-filter", "missing-revise", "missing-file", "missing-output", "missing-subpixel",
            new POITypeData { PointType = POIPointTypes.SubPixel }, imageMasterId, 30, 10, true, true, false)
    };

    private static FlowLocalExecution? CreateExecution(CVBaseServerNode node, CVMQTTRequest request)
        => (FlowLocalExecution?)node.GetType().GetMethod("CreateLocalExecution", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(node, [request]);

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

    private sealed class InternalPoiNode(ProbeNode probe) : RealPOINode
    {
        protected override FlowLocalExecution CreateLocalExecution(CVMQTTRequest request)
            => probe.CreateCompatibilityExecution(request, null, GetInputAction(0), GetInputAction(1));
    }

    private sealed class SeedNode(bool image) : STNode
    {
        protected override void OnCreate()
        {
            base.OnCreate();
            STNodeOption input = InputOptions.Add("IN", typeof(CVStartCFC), true);
            STNodeOption output = OutputOptions.Add("OUT", typeof(CVStartCFC), false);
            input.DataTransfer += (_, e) =>
            {
                if (e.TargetOption.Data is not CVStartCFC action || !action.IsRunning) return;
                var branch = new CVStartCFC(action);
                LocalFlowFrame frame = CreateCieFrame(image ? 7 : 99);
                frame.MasterId = image ? 301 : 102;
                branch.SetCurrentFrame(frame);
                branch.MasterValue(null, image ? 301 : 10, image ? 100 : 10);
                output.TransferData(branch);
            };
        }
    }

    private sealed class DeviceScope : IDisposable
    {
        private readonly FieldInfo managerField = typeof(ServiceManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly object? previous;
        public ServiceManager Manager { get; }
        public DeviceCalibration First { get; } = CreateDevice();
        public DeviceCalibration Second { get; } = CreateDevice();
        public DeviceScope()
        {
            previous = managerField.GetValue(null);
            Manager = (ServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(ServiceManager));
            Manager.DeviceServices = [First, Second];
            managerField.SetValue(null, Manager);
        }
        private static DeviceCalibration CreateDevice()
        {
            var device = (DeviceCalibration)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCalibration));
            string code = "synthetic-calibration-" + Guid.NewGuid().ToString("N");
            device.Config = new ConfigCalibration { Code = code };
            device.SysResourceModel = new SysResourceModel { Code = code };
            return device;
        }
        public void Dispose()
        {
            managerField.SetValue(null, previous);
            DisplayConfigManager.Instance.Configs.TryRemove(First.Code, out _);
            DisplayConfigManager.Instance.Configs.TryRemove(Second.Code, out _);
        }
    }
}
