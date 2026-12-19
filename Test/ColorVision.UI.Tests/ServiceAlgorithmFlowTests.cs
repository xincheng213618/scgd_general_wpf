using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services.Devices.Algorithm.Local;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.RC;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.FindCross;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.Engine.Templates.POI;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using FlowEngineLib;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Logical;
using FlowEngineLib.Node.OLED;
using FlowEngineLib.Node.POI;
using Newtonsoft.Json.Linq;
using SqlSugar;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class ServiceAlgorithmFlowTests
{
    private sealed class Algorithm : Algorithm2InNode
    {
        public Library? Backend { get; init; }
        public override bool RequiresRemoteService => Backend == null;
        protected override FlowLocalExecution? CreateLocalExecution(CVMQTTRequest request)
            => LocalServiceAlgorithmExecution.TryCreate(this, request, () => Backend);

        internal CVMQTTRequest Request(CVStartCFC image, CVStartCFC roi)
        {
            masterInput[0] = image;
            masterInput[1] = roi;
            return new CVMQTTRequest("SVR.Algorithm.Default", "synthetic", operatorCode, image.SerialNumber,
                getBaseEventData(roi), string.Empty, 5) { DeviceNodeCode = "old-node" };
        }
    }

    private sealed class Build : BuildPOINode
    {
        internal FlowLocalExecution? CreateExecution(CVStartCFC action) => CreateLocalExecution(
            new CVMQTTRequest("SVR.Algorithm.Default", "synthetic", "BuildPOI", action.SerialNumber,
                getBaseEventData(action), string.Empty, 2) { DeviceNodeCode = "legacy-build" });
    }

    private sealed class Library : IServiceAlgorithmLibrary
    {
        public string Version => "test";
        public IntPtr Pointer { get; private set; }
        public string? Template { get; private set; }
        public string? Roi { get; private set; }
        public int Calls { get; private set; }
        public ViewResultAlgType Type { get; private set; }
        public bool Fail { get; init; }
        public string Response { get; set; } = """{"result":[{"name":"M_Test","mtfValue":0.53222870826721191}]}""";

        public string Run(ViewResultAlgType type, LocalFlowFrameLease image, string template, string roi, CancellationToken stop)
        {
            Calls++;
            Pointer = image.RawPointer;
            Type = type;
            Template = template;
            Roi = roi;
            if (Fail) throw new ServiceAlgorithmException("FAILED");
            return Response;
        }
    }

    private static LocalFlowFrame CreateFrame(int id)
    {
        var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
        {
            Width = 80, Height = 60, Channels = 3, SourceBpp = 16, PrimaryBufferKind = LocalFrameBufferKind.CvRaw
        }, 80 * 60 * 3 * 2, 0);
        frame.MasterId = id;
        return frame;
    }

    [Fact]
    public async Task ConcurrentMeasurementsKeepIndependentResultsEvenBeyondThePoolSize()
    {
        using var barrier = new Barrier(3);
        Task<string> Run(ViewResultAlgType type, string result) => Task.Factory.StartNew(() =>
            ServiceAlgorithmLibrary.RunWithResultBuffer(type, buffer =>
            {
                System.Text.Encoding.UTF8.GetBytes(result, buffer);
                Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(10)));
                return (1, buffer.Length);
            }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        string[] results = await Task.WhenAll(Run(ViewResultAlgType.MTF, "左眼 MTF"),
            Run(ViewResultAlgType.MTF, "右眼 MTF"), Run(ViewResultAlgType.FindCross, "十字"));
        Assert.Equal(new[] { "左眼 MTF", "右眼 MTF", "十字" }, results);
    }

    [Fact]
    public void ReusedOutputCannotLeakFailedOrCancelledResults()
    {
        const ViewResultAlgType type = ViewResultAlgType.MTF;
        var failure = Assert.Throws<ServiceAlgorithmException>(() => ServiceAlgorithmLibrary.RunWithResultBuffer(type, buffer =>
        {
            "failed result"u8.CopyTo(buffer);
            return (-3, buffer.Length);
        }));
        Assert.Equal("ERR_JSON", failure.Code);
        Assert.Throws<OperationCanceledException>(() => ServiceAlgorithmLibrary.RunWithResultBuffer(type, buffer =>
        {
            "cancelled result"u8.CopyTo(buffer);
            throw new OperationCanceledException();
        }));
        Assert.Throws<InvalidDataException>(() => ServiceAlgorithmLibrary.RunWithResultBuffer(type, buffer => (1, buffer.Length)));
        Assert.Equal("ok", ServiceAlgorithmLibrary.RunWithResultBuffer(type, buffer =>
        {
            "ok"u8.CopyTo(buffer);
            return (1, buffer.Length);
        }));
    }

    [Theory]
    [InlineData("  \"C:\\Program Files\\CV\\main.exe\" --service", @"C:\Program Files\CV\main.exe")]
    [InlineData(@"C:\Program Files\CV\main.exe --service other.exe", @"C:\Program Files\CV\main.exe")]
    [InlineData(@"C:\Build.exe\CV Service\main.EXE", @"C:\Build.exe\CV Service\main.EXE")]
    [InlineData("C:\\Service\\main.exe\t-service", @"C:\Service\main.exe")]
    [InlineData("\"C:\\Missing quote\\main.exe", null)]
    [InlineData(" ", null)]
    public void ServiceImagePathKeepsTheExecutableWithoutArguments(string command, string? expected)
        => Assert.Equal(expected, ServiceManagerUitl.ParseExecutablePath(command));

    [Fact]
    public void LibraryResolutionRequiresTheInstalledAlgorithmPlugin()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("cv-service-library-");
        DirectoryInfo plugins = root.CreateSubdirectory("plugin");
        DirectoryInfo algorithm = plugins.CreateSubdirectory("Algorithm");
        string executable = Path.Combine(root.FullName, "service.exe");
        string library = Path.Combine(algorithm.FullName, "CV_algorithm.dll");
        string plugin = Path.Combine(algorithm.FullName, "AlgorithmPlugin.dll");
        try
        {
            File.WriteAllText(library, string.Empty);
            File.WriteAllText(plugin, string.Empty);
            Assert.Null(ServiceAlgorithmLocator.ResolvePath(executable));
            File.WriteAllText(executable, string.Empty);
            Assert.Equal(library, ServiceAlgorithmLocator.ResolvePath(executable));
            File.Delete(plugin);
            Assert.Null(ServiceAlgorithmLocator.ResolvePath(executable));
            File.WriteAllText(plugin, string.Empty);
            File.Delete(library);
            Assert.Null(ServiceAlgorithmLocator.ResolvePath(executable));
        }
        finally
        {
            File.Delete(library);
            File.Delete(plugin);
            File.Delete(executable);
            algorithm.Delete();
            plugins.Delete();
            root.Delete();
        }
    }

    [Theory]
    [InlineData(Algorithm2Type.MTF, ViewResultAlgType.MTF, false)]
    [InlineData(Algorithm2Type.十字计算, ViewResultAlgType.FindCross, true)]
    public void OldTemplateRemappingFeedsTheOriginalImageRegardlessOfArrivalOrder(Algorithm2Type op, ViewResultAlgType type, bool roiLast)
        => WpfTestHost.Invoke(() =>
    {
        const string json = """{"threshold":21}""";
        var from = new PoiParam { Id = -1 };
        foreach (var (x, y) in new[] { (0, 0), (80, 0), (80, 60), (0, 60) })
            from.PoiPoints.Add(new PoiPoint { PixX = x, PixY = y });
        var to = new PoiParam { Id = -1, LeftTopX = 0, LeftTopY = 0, RightTopX = 80, RightTopY = 0,
            RightBottomX = 80, RightBottomY = 60, LeftBottomX = 0, LeftBottomY = 60 };
        to.PoiPoints.Add(new PoiPoint(37, 0, "Test", PoiShape.Rect, 19, 25, 9, 7));
        var layout = new TemplateModel<PoiParam>("test-local-roi", from);
        var mapping = new TemplateModel<PoiParam>("test-local-mapping", to);
        var mtf = new TemplateModel<TJMTFParam>("test-local-mtf", new TJMTFParam(new ModMasterModel { Id = 7, JsonVal = json }));
        var cross = new TemplateModel<TJFindCrossParam>("test-local-cross", new TJFindCrossParam(new ModMasterModel { Id = 8, JsonVal = json }));
        TemplatePoi.Params.Add(layout);
        TemplatePoi.Params.Add(mapping);
        TemplateMTF2.Params.Add(mtf);
        TemplateFindCross.Params.Add(cross);
        try
        {
            var image = new CVStartCFC("test-memory") { PersistResults = false };
            using var resources = image.RuntimeResources;
            image.SetCurrentFrame(CreateFrame(0));
            image.MasterValue(null!, 0, 100);
            var roi = new CVStartCFC(image);
            roi.SetCurrentFrame(CreateFrame(99)); // The ROI branch must never supply the algorithm's pixels.
            var build = new Build();
            build.Create();
            build.BuildType = POIBuildType.ReMapping;
            build.LayoutROITemplate = layout.Key;
            build.RePOITemplateName = mapping.Key;
            build.PrefixName = "M_";
            build.ImgFileName = "this-image-does-not-exist.cvraw";
            Assert.False(build.RequiresRemoteService);
            using (var remap = Assert.IsAssignableFrom<FlowLocalExecution>(build.CreateExecution(roi)))
            {
                remap.Bind(roi);
                remap.Execute();
                var result = Assert.IsType<LocalBuildPoiNodeResultData>(remap.Complete(roi));
                Assert.False(result.DatabasePersisted);
                Assert.Equal(1, result.PointCount);
                Assert.NotNull(result.ResultHandle);
                new CVTransAction(roi).NodeFinished("Algorithm", result);
                Assert.Equal(result.ResultHandle, roi.Data["MasterValue"]);
            }

            var node = new Algorithm();
            node.Create();
            node.Algorithm = op;
            node.TempName = type == ViewResultAlgType.MTF ? mtf.Key : cross.Key;
            var request = node.Request(image, roi);
            var library = new Library();
            var owner = new CVStartCFC(roiLast ? roi : image);
            using var execution = LocalServiceAlgorithmExecution.TryCreate(node, request, () => library);
            Assert.NotNull(execution);
            execution.Bind(owner);
            execution.Execute();
            Assert.Equal(roiLast ? 10 : 100, owner.Data["MasterResultType"]);
            object reply = execution.Complete(owner);
            new CVTransAction(owner).NodeFinished("Algorithm", reply);
            var completed = JObject.FromObject(reply);
            Assert.False(completed.Value<bool>("DatabasePersisted"));
            Assert.Equal(1, library.Calls);
            Assert.Equal(type, library.Type);
            Assert.Equal(json, library.Template);
            Assert.Equal("""{"RoiRects":[{"x":14,"y":22,"w":9,"h":7,"name":"M_Test"}]}""", library.Roi);
            Assert.True(image.TryAcquireCurrentFrame(out var expected));
            using (expected) Assert.Equal(expected!.RawPointer, library.Pointer);
            Assert.Equal(image.Data[LocalFlowFrameRuntime.FrameIdDataKey], owner.Data[LocalFlowFrameRuntime.FrameIdDataKey]);
            Assert.Equal((int)type, owner.Data["MasterResultType"]);
            Assert.Equal(library.Response, owner.Data["MasterValue"]);
            Assert.Null(completed.Value<string>("ResultFileName"));
            Assert.Null(completed.Value<string>("ImgFileName"));
            Assert.Null(LocalServiceAlgorithmExecution.TryCreate(node, request, () => null));
        }
        finally
        {
            TemplatePoi.Params.Remove(mapping);
            TemplatePoi.Params.Remove(layout);
            TemplateMTF2.Params.Remove(mtf);
            TemplateFindCross.Params.Remove(cross);
        }
    });

    [Fact]
    public void OtherModesAndSideEffectsStayOnTheService() => WpfTestHost.Invoke(() =>
    {
        var action = new CVStartCFC("test-remote") { PersistResults = false };
        using var resources = action.RuntimeResources;
        var node = new Build();
        node.Create();
        var layout = new TemplateModel<PoiParam>("test-routing-corners", new PoiParam { Id = -1 });
        var mapping = new TemplateModel<PoiParam>("test-routing-pattern", new PoiParam { Id = -1 });
        node.LayoutROITemplate = layout.Key;
        node.RePOITemplateName = mapping.Key;
        void Remote()
        {
            Assert.True(node.RequiresRemoteService);
            Assert.Null(node.CreateExecution(action));
        }
        TemplatePoi.Params.Add(layout);
        try
        {
            node.BuildType = POIBuildType.ReMapping;
            Remote(); // Named in the legacy graph, unavailable on this host.
            TemplatePoi.Params.Add(mapping);
            Assert.False(node.RequiresRemoteService);
            node.BuildType = POIBuildType.Common;
            Remote();
            node.BuildType = POIBuildType.CADMapping;
            Remote();
            node.BuildType = POIBuildType.ReMapping;
            node.POIOutput = POIStorageModel.File;
            Remote();
            node.POIOutput = POIStorageModel.Db;
            node.SavePOITempName = "output";
            Remote();
            node.SavePOITempName = string.Empty;
            node.LayoutROITemplate = string.Empty;
            Remote();
        }
        finally
        {
            TemplatePoi.Params.Remove(mapping);
            TemplatePoi.Params.Remove(layout);
        }

        var algorithm = new Algorithm();
        algorithm.Create();
        algorithm.TempName = "missing";
        var roi = new CVStartCFC(action);
        void CheckRemote()
        {
            var request = algorithm.Request(action, roi);
            Assert.Null(LocalServiceAlgorithmExecution.TryCreate(algorithm, request,
                () => throw new InvalidOperationException("unsupported input must not load the SDK")));
        }
        CheckRemote();
        action.SetCurrentFrame(CreateFrame(7));
        action.MasterValue(null!, 8, 100);
        CheckRemote();
        action.MasterValue(null!, 7, 100);
        CheckRemote();
        algorithm.Algorithm = Algorithm2Type.SFR;
        CheckRemote();
    });

    [Theory]
    [InlineData(Algorithm2Type.MTF, "MTF", "2.0", 5, false)]
    [InlineData(Algorithm2Type.十字计算, "FindCross", "1.0", 63, false)]
    [InlineData(Algorithm2Type.十字计算, "FindCross", "1.0", 63, true)]
    public void UsesBoundDatabaseAndPreservesTheServiceResultContract(Algorithm2Type op, string code, string version, int resultType, bool fail)
        => WpfTestHost.Invoke(() =>
    {
        string database = Path.GetTempFileName();
        string? resultPath = null;
        try
        {
            var endpoint = new MySqlConnectedEndpoint(_ => true, () => new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={database};Pooling=False", DbType = DbType.Sqlite,
                IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute
            }));
            using var db = endpoint.CreateDbClient();
            db.CodeFirst.InitTables(typeof(MeasureBatchModel), typeof(AlgResultMasterModel), typeof(DetailCommonModel),
                typeof(SysDictionaryModModel), typeof(ModMasterModel), typeof(PoiPointResultModel));
            const string json = """{"minWidth":23}""";
            int dictionary = db.Insertable(new SysDictionaryModModel
                { Code = code, Name = code, Ptype = 1, Version = version, JsonVal = "{}", Remark = string.Empty }).ExecuteReturnIdentity();
            int templateId = db.Insertable(new ModMasterModel { Name = "original", Pid = dictionary, JsonVal = json }).ExecuteReturnIdentity();
            db.Insertable(new PoiPointResultModel { Pid = 12, PoiId = 5, PoiName = "ROI", PoiType = CVCommCore.CVAlgorithm.POIPointTypes.Rect,
                PoiX = 18, PoiY = 16, PoiWidth = 10, PoiHeight = 8, Value = "{}" }).ExecuteCommand();
            var image = new CVStartCFC("test-batch") { PersistResults = true };
            using var resources = image.RuntimeResources;
            var batch = new MeasureBatchModel { Name = image.SerialNumber, Code = image.SerialNumber };
            FlowMeasurementBatch.Insert(batch, endpoint).Bind(resources);
            image.SetCurrentFrame(CreateFrame(31));
            image.MasterValue(null!, 31, 100);
            var roi = new CVStartCFC(image);
            roi.MasterValue(null!, 12, 10);
            var node = new Algorithm();
            node.Create();
            node.Algorithm = op;
            node.TempName = "original";
            var request = node.Request(image, roi);
            var data = Assert.IsType<Algorithm2InParam>(request.Data);
            data.TemplateParam.ID = templateId;
            var library = new Library { Fail = fail };
            var owner = new CVStartCFC(roi);
            using var execution = LocalServiceAlgorithmExecution.TryCreate(node, request, () => library);
            Assert.NotNull(execution);
            execution.Bind(owner);
            execution.Execute();
            Assert.Empty(db.Queryable<AlgResultMasterModel>().ToList());
            var response = JObject.FromObject(execution.Complete(owner));
            resultPath = response.Value<string>("ResultFileName");
            var master = Assert.Single(db.Queryable<AlgResultMasterModel>().ToList());
            Assert.Equal(master.Id, owner.Data["MasterId"]);
            Assert.Equal(batch.Id, master.BatchId);
            Assert.Equal(resultType, (int)master.ImgFileType);
            Assert.Equal("original", master.TName);
            Assert.Equal(templateId, master.TId);
            Assert.Equal(version, master.version);
            Assert.Equal("synthetic", master.DeviceCode);
            Assert.Equal(5, master.Zindex);
            Assert.Equal(json, master.Params);
            Assert.Equal(json, library.Template);
            Assert.Equal("""{"RoiRects":[{"x":13,"y":12,"w":10,"h":8,"name":"ROI"}]}""", library.Roi);
            Assert.Equal(1, library.Calls);
            if (fail)
            {
                Assert.Equal(-1, master.ResultCode);
                Assert.Equal("FAILED", response.Value<string>("MasterResultCode"));
                Assert.Equal("SDK return failed => FAILED", execution.FailureMessage);
                Assert.Null(resultPath);
                Assert.Empty(db.Queryable<DetailCommonModel>().ToList());
            }
            else
            {
                Assert.Null(execution.FailureMessage);
                Assert.Equal(0, master.ResultCode);
                Assert.Equal(library.Response, File.ReadAllText(resultPath!));
                var detail = Assert.Single(db.Queryable<DetailCommonModel>().ToList());
                Assert.Equal(master.Id, detail.PId);
                Assert.Equal(resultPath, JObject.Parse(detail.ResultJson!).Value<string>("ResultFileName"));
            }
            data.TemplateParam.ID = -1;
            Assert.NotNull(ServiceAlgorithmTemplate.Match(op, data.TemplateParam, endpoint));
            db.Updateable<SysDictionaryModModel>().SetColumns(d => d.Version == "0.0").Where(d => d.Id == dictionary).ExecuteCommand();
            Assert.Null(LocalServiceAlgorithmExecution.TryCreate(node, request, () => library));
        }
        finally
        {
            if (resultPath != null) File.Delete(resultPath);
            File.Delete(database);
        }
    });

    private sealed class RawSource : CVBaseServerNode
    {
        internal RawSource() : base("RAW", "Camera", "SVR.Camera.Default", "DEV.Camera.Default") => operatorCode = "GetData";
        public bool Remote { get; init; }
        public override bool RequiresRemoteService => Remote;
        protected override object getBaseEventData(CVStartCFC start) => new { };
        protected override FlowLocalExecution CreateLocalExecution(CVMQTTRequest request) => new Capture();

        private sealed class Capture : FlowLocalExecution
        {
            public override void Execute() { }
            public override object Complete(CVStartCFC action)
            {
                action.SetCurrentFrame(CreateFrame(0));
                return new { MasterId = 0, MasterResultType = 100 };
            }
            public override void Dispose() { }
        }
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void ImagePreflightFollowsOnlyThePairedTimerRow(int localRow, bool useTestImage) => WpfTestHost.Invoke(() =>
    {
        using var canvas = new CVNodeContainer();
        STNode local = useTestImage ? new TestMessageBoxNode() : new RawSource();
        var remote = new RawSource { Remote = true };
        var timer = new FlowEngineLib.simulator.Timer();
        var next = new FlowEngineLib.simulator.Timer();
        var mtf = new Algorithm2InNode();
        var cross = new Algorithm2InNode();
        foreach (var node in new STNode[] { local, remote, timer, next, mtf, cross }) { node.Create(); canvas.Nodes.Add(node); }
        timer.OnLoadNode(new() { ["count"] = BitConverter.GetBytes(2) });
        cross.Algorithm = Algorithm2Type.十字计算;
        Assert.False(LocalServiceAlgorithmExecution.HasLocalImageSource(mtf));
        Connect(local, 0, timer, localRow);
        Connect(remote, 0, timer, 1 - localRow);
        Connect(timer, localRow, next, 0);
        Connect(next, 0, mtf, 0);
        Connect(timer, 1 - localRow, mtf, 1);
        Connect(timer, 1 - localRow, cross, 0);
        Connect(next, 0, cross, 1);
        Assert.True(LocalServiceAlgorithmExecution.HasLocalImageSource(mtf));
        Assert.False(LocalServiceAlgorithmExecution.HasLocalImageSource(cross));
    });

    [Fact]
    public void ImagePreflightStopsAtCalibrationAndBranchJoins() => WpfTestHost.Invoke(() =>
    {
        using var canvas = new CVNodeContainer();
        var camera = new RawSource();
        var direct = new Algorithm2InNode();
        foreach (var node in new STNode[] { camera, direct }) { node.Create(); canvas.Nodes.Add(node); }
        Connect(camera, 0, direct, 0);
        Assert.True(LocalServiceAlgorithmExecution.HasLocalImageSource(direct));
        foreach (var intermediate in new STNode[] { new LocalCalibrationNode(), new LogicalANDNode(), new AnyPathMergeNode() })
        {
            var timer = new FlowEngineLib.simulator.Timer();
            var algorithm = new Algorithm2InNode();
            foreach (var node in new STNode[] { intermediate, timer, algorithm }) { node.Create(); canvas.Nodes.Add(node); }
            Connect(camera, 0, intermediate, 0);
            Connect(intermediate, 0, timer, 0);
            Connect(timer, 0, algorithm, 0);
            Assert.False(LocalServiceAlgorithmExecution.HasLocalImageSource(algorithm));
        }
    });

    private static void Connect(STNode source, int output, STNode target, int input) =>
        Assert.Equal(ConnectionStatus.Connected, source.GetAllOutputOptions()[output].ConnectOption(target.GetAllInputOptions()[input], false));

    [Theory]
    [InlineData(false, false, FlowStatus.Completed)]
    [InlineData(true, false, FlowStatus.Failed)]
    [InlineData(true, true, FlowStatus.Completed)]
    public void OriginalGraphDeliversOneReplyAndHonorsContinueOnFail(bool fail, bool ignore, FlowStatus expected)
        => WpfTestHost.Invoke(() =>
    {
        var layout = new TemplateModel<PoiParam>("graph-layout", new PoiParam { Id = -1 });
        foreach (var (x, y) in new[] { (0, 0), (80, 0), (80, 60), (0, 60) })
            layout.Value.PoiPoints.Add(new PoiPoint { PixX = x, PixY = y });
        var mapped = new TemplateModel<PoiParam>("graph-target", new PoiParam { Id = -1,
            LeftTopX = 0, LeftTopY = 0, RightTopX = 80, RightTopY = 0, RightBottomX = 80, RightBottomY = 60, LeftBottomX = 0, LeftBottomY = 60 });
        mapped.Value.PoiPoints.Add(new PoiPoint(3, 0, "Center", PoiShape.Rect, 30, 20, 8, 8));
        var template = new TemplateModel<TJMTFParam>("graph-mtf", new TJMTFParam(new ModMasterModel { Id = 1, JsonVal = "{}" }));
        TemplatePoi.Params.Add(layout);
        TemplatePoi.Params.Add(mapped);
        TemplateMTF2.Params.Add(template);
        try
        {
            using var canvas = new CVNodeContainer();
            var start = new RuntimeTestStartNode();
            var source = new RawSource();
            var build = new BuildPOINode();
            var library = new Library { Fail = fail };
            var alg = new Algorithm { Backend = library };
            var end = new CVEndNode();
            foreach (STNode node in new STNode[] { start, source, build, alg, end }) { node.Create(); canvas.Nodes.Add(node); }
            alg.TempName = template.Key;
            alg.ContinueOnFail = ignore;
            build.BuildType = POIBuildType.ReMapping;
            build.LayoutROITemplate = layout.Key;
            build.RePOITemplateName = mapped.Key;
            Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(source.GetAllInputOptions()[0], false));
            Assert.Equal(ConnectionStatus.Connected, source.GetAllOutputOptions()[0].ConnectOption(build.GetAllInputOptions()[0], false));
            Assert.Equal(ConnectionStatus.Connected, source.GetAllOutputOptions()[0].ConnectOption(alg.GetAllInputOptions()[0], false));
            Assert.Equal(ConnectionStatus.Connected, build.GetAllOutputOptions()[0].ConnectOption(alg.GetAllInputOptions()[1], false));
            Assert.Equal(ConnectionStatus.Connected, alg.GetAllOutputOptions()[0].ConnectOption(end.m_in_start, false));
            using var control = new FlowEngineControl(canvas, false, new FlowNodeManager()) { PersistResults = false };
            Assert.Null(control.FindRemoteServiceNode(start.NodeName));
            var run = control.StartReadyRun(start.NodeName, "memory-only-algorithm");
            var result = run.Completion.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            Assert.Equal(expected, result.Status);
            Assert.Equal(0, start.PublishCount);
            Assert.Equal(1, library.Calls);
            Assert.Equal("""{"RoiRects":[{"x":26,"y":16,"w":8,"h":8,"name":"Center"}]}""", library.Roi);
        }
        finally
        {
            TemplateMTF2.Params.Remove(template);
            TemplatePoi.Params.Remove(mapped);
            TemplatePoi.Params.Remove(layout);
        }
    });
}
