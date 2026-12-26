using ColorVision.Core;
using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Messages;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Services.Devices.Algorithm.Local;
using ColorVision.Engine.Services.Results;
using ColorVision.ImageEditor;
using ColorVision.Themes;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.KB;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using cvColorVision;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Node.Algorithm;
using Newtonsoft.Json.Linq;
using SqlSugar;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class KeyboardAlgorithmFlowTests
{
    private const string Template = """
        {"keyRect":[
          {"name":"A","x":130,"y":120,"w":100,"h":100,"doKey":true,"doHalo":true,
           "key":{"move":20,"offset_X":0,"offset_Y":0,"thresholdV":5000,"KeyScale":1.5,"Area":3},
           "halo":{"move":20,"haloSize":15,"offset_X":0,"offset_Y":0,"thresholdV":300,"HaloScale":2}},
          {"name":"B","x":345,"y":120,"w":100,"h":100,"doKey":true,"doHalo":true,
           "key":{"move":20,"offset_X":0,"offset_Y":0,"thresholdV":5000,"KeyScale":1,"Area":4},
           "halo":{"move":20,"haloSize":15,"offset_X":0,"offset_Y":0,"thresholdV":300,"HaloScale":1}}
        ],"saveProcessData":false,"debugPath":""}
        """;

    private sealed class InstalledKeyboardFactAttribute : FactAttribute
    {
        public InstalledKeyboardFactAttribute()
        {
            if (ServiceAlgorithmLocator.FindKeyboardLibrary() == null) Skip = "需要安装 x64 KB 算法库。";
        }
    }

    [Fact]
    public void BundledCameraOpenCvProvidesThePhotoImportRequiredByKb()
    {
        // Windows can bind cvOled.dll to the camera's already-loaded OpenCV before considering the plugin directory.
        string file = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", "opencv_world401.dll");
        var module = NativeLibrary.Load(file);
        try
        {
            Assert.True(NativeLibrary.TryGetExport(module, "?inpaint@cv@@YAXAEBV_InputArray@1@0AEBV_OutputArray@1@NH@Z", out _),
                "KB requires the OpenCV 4.0.1 photo module (cv::inpaint).");
        }
        finally { NativeLibrary.Free(module); }
    }

    private static void CreateKeyboardTables(SqlSugarClient db)
    {
        db.CodeFirst.InitTables(typeof(MeasureBatchModel), typeof(MeasureResultImgModel), typeof(AlgResultMasterModel),
            typeof(ModMasterModel), typeof(DetailImageEntity));
        // Installed MySQL permits NULL poi_id for keyboard regions without an independent POI template.
        db.Ado.ExecuteCommand("""
            CREATE TABLE t_scgd_algorithm_result_detail_poi_mtf (
                id INTEGER PRIMARY KEY, pid INTEGER, poi_id INTEGER NULL, poi_name TEXT, poi_type INTEGER,
                poi_x INTEGER, poi_y INTEGER, poi_width INTEGER, poi_height INTEGER, value TEXT)
            """);
    }

    private static short[] KeyPixels(int width, int height)
    {
        short[] pixels = new short[width * height];
        for (int y = 150; y < 190; y++)
        {
            Array.Fill(pixels, (short)10000, y * width + 160, 40);
            Array.Fill(pixels, (short)9000, y * width + 375, 40);
        }
        return pixels;
    }

    private sealed class DisconnectedAlgorithm(ConfigAlgorithm config) : MQTTAlgorithm(config)
    {
        internal int PublishCount { get; private set; }
        internal override MsgRecord PublishAsyncClient(MsgSend message, double timeout = 30000)
        {
            PublishCount++;
            throw new InvalidOperationException("KB 文件调试不应发布 MQTT 请求。");
        }
    }

    [InstalledKeyboardFact]
    public Task WorkbenchReadsPngAndReportsGrayValuesWithUnknownService() => RunFileEditor(true);

    [InstalledKeyboardFact]
    public Task HistoryDebugButtonReadsCvRawWithUnknownService() => RunFileEditor(false);

    private static Task RunFileEditor(bool workbench) => WpfTestHost.Invoke<Task>(async () =>
    {
        var previous = ConfigService.Instance;
        var templates = TemplateKB.Params;
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        string database = Path.GetTempFileName(), file = database + (workbench ? "键盘.png" : "键盘.cvraw");
        string? annotation = null, samples = null;
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            foreach (var resource in theme) Application.Current.Resources.MergedDictionaries.Add(resource);
            var endpoint = TestEndpoint(database);
            using var db = endpoint.CreateDbClient();
            CreateKeyboardTables(db);
            int tid = db.Insertable(new ModMasterModel { Name = "key-file", Pid = 150, JsonVal = Template }).ExecuteReturnIdentity();
            TemplateKB.Params = [new("key-file", new TemplateJsonKBParam(new ModMasterModel
                { Id = tid, Pid = 150, Name = "key-file", JsonVal = Template }))];
            if (workbench)
            {
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(BitmapSource.Create(640, 480, 96, 96, PixelFormats.Gray16, null, KeyPixels(640, 480), 1280)));
                using var stream = File.Create(file);
                png.Save(stream);
            }
            else SaveTestRaw(file);
            using var device = new DeviceAlgorithm(new SysResourceModel { Id = -2, Code = "offline-kb", Value = "{}" })
                { ResultDatabaseEndpoint = endpoint };
            device.DService.Dispose();
            var service = new DisconnectedAlgorithm(device.Config);
            device.DService = service;
            var manager = DisplayAlgorithmManager.GetInstance();
            var meta = Assert.Single(manager.AlgorithmMetas, item => item.Type == typeof(AlgorithmKB));
            using var editor = new DisplayAlgorithmEditor(meta, [device], file, workbench ? _ => true : null);
            Assert.Equal(DeviceStatusType.Unknown, service.DeviceStatus);
            Assert.True(editor.CanRun);
            List<ResultMessage> messages = [];
            using var subscription = ResultMessageBus.Default.Subscribe(message =>
            {
                if (message.SourceDevice == device) messages.Add(message);
            });
            if (workbench)
            {
                string? report = null;
                IReadOnlyList<AnalysisWorkbenchMetric>? metrics = null;
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    editor.RunAsync((_, _, _, _) => { }, new CancellationToken(canceled: true)));
                await editor.RunAsync((text, _, _, values) => (report, metrics) = (text, values), CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(15));
                Assert.True(metrics?.Count == 4, report);
                Assert.Equal(10000, metrics[0].Value);
                Assert.Equal(9000, metrics[2].Value);
            }
            else
            {
                var button = Assert.IsType<DisplayAlgorithmControl>(editor.AlgorithmContent.Content).CalculateButton;
                var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                button.IsEnabledChanged += (_, _) => { if (button.IsEnabled) restored.TrySetResult(); };
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await restored.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            Assert.Equal(0, service.PublishCount);
            var message = Assert.Single(messages);
            Assert.Equal(ResultRoutes.Algorithm, message.Route);
            Assert.Same(endpoint, message.DatabaseEndpoint);
            var master = Assert.Single(db.Queryable<AlgResultMasterModel>().ToList());
            annotation = master.ResultImagFile;
            samples = Assert.Single(db.Queryable<DetailImageEntity>().ToList()).FileName;
            Assert.Null(master.BatchId);
            Assert.Equal(message.Data.MasterId, master.Id);
            Assert.Equal(device.Code, master.DeviceCode);
            Assert.Equal(ViewResultAlgType.KB_Raw, master.ImgFileType);
            Assert.Equal((file, tid), (master.ImgFile, master.TId));
            Assert.True(File.Exists(annotation) && File.Exists(samples));
            service.DeviceStatus = DeviceStatusType.Unauthorized;
            Assert.False(editor.CanRun);
        }
        finally
        {
            foreach (var resource in theme) Application.Current.Resources.MergedDictionaries.Remove(resource);
            TemplateKB.Params = templates;
            TestEnvironment.SetConfig(previous);
            if (annotation != null) File.Delete(annotation);
            if (samples != null) File.Delete(samples);
            File.Delete(file);
            File.Delete(database);
        }
    });

    [Fact]
    public Task MissingPanelInputFailsLocallyWithoutWaitingForService() => WpfTestHost.Invoke<Task>(async () =>
    {
        using var device = new DeviceAlgorithm(new SysResourceModel { Id = -2, Code = "offline-kb", Value = "{}" })
            { ResultDatabaseEndpoint = TestEndpoint(":memory:") };
        device.DService.Dispose();
        var service = new DisconnectedAlgorithm(device.Config) { DeviceStatus = DeviceStatusType.Opened };
        device.DService = service;
        var algorithm = new AlgorithmKB(device);
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".cvraw");
        var record = algorithm.SendCommand(new TemplateJsonKBParam { Name = "missing" }, "", "", file, default);
        Assert.Equal(MsgRecordState.Fail, await record.WorkerCompletion!.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("图像文件不存在", record.MsgReturn.Message);
        Assert.Equal(0, service.PublishCount);
    });

    private static void SaveTestRaw(string file)
    {
        const int width = 640, height = 480;
        using var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
        {
            Width = width, Height = height, Channels = 1, SourceBpp = 16, PrimaryBufferKind = LocalFrameBufferKind.CvRaw,
            Exposure = [42f]
        }, width * height * 2, 0);
        short[] pixels = KeyPixels(width, height);
        using (var lease = frame.Acquire()) Marshal.Copy(pixels, 0, lease.RawPointer, pixels.Length);
        LocalFrameFileService.SaveCapture(frame, file);
    }

    [InstalledKeyboardFact]
    public void OriginalNodeRunsInstalledSdkAndSavesItsOwnBatchWithoutPublishing() => WpfTestHost.Invoke(() =>
    {
        string database = Path.GetTempFileName();
        string file = database + ".cvraw";
        string? annotation = null, samples = null;
        var template = new TemplateModel<TemplateJsonKBParam>("test-kb", new TemplateJsonKBParam(
            new ModMasterModel { Id = 31, Pid = 150, Name = "test-kb", JsonVal = Template }));
        TemplateKB.Params.Add(template);
        try
        {
            var endpoint = TestEndpoint(database);
            using var db = endpoint.CreateDbClient();
            CreateKeyboardTables(db);
            int tid = db.Insertable(new ModMasterModel { Name = template.Key, Pid = 150, JsonVal = Template }).ExecuteReturnIdentity();
            var batch = new MeasureBatchModel { Code = "kb-sdk", Name = "kb-sdk" };
            var receipt = FlowMeasurementBatch.Insert(batch, endpoint);
            SaveTestRaw(file);
            using var canvas = new CVNodeContainer();
            var start = new RuntimeTestStartNode();
            var source = new TestMessageBoxNode { ImageFileUrl = file };
            var kb = new AlgorithmKBNode();
            var end = new CVEndNode();
            foreach (STNode node in new STNode[] { start, source, kb, end }) { node.Create(); canvas.Nodes.Add(node); }
            kb.TempName = template.Key;
            Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(source.GetAllInputOptions()[0], false));
            Assert.Equal(ConnectionStatus.Connected, source.GetAllOutputOptions()[0].ConnectOption(kb.GetAllInputOptions()[0], false));
            Assert.Equal(ConnectionStatus.Connected, kb.GetAllOutputOptions()[0].ConnectOption(end.m_in_start, false));
            using var control = new FlowEngineControl(canvas, false, new FlowNodeManager()) { PersistResults = true };
            kb.ImgFileName = file;
            Assert.Same(kb, control.FindRemoteServiceNode(start.NodeName));
            kb.ImgFileName = "";
            Assert.Null(control.FindRemoteServiceNode(start.NodeName));
            var run = control.StartAsync(start.NodeName, batch.Code, TimeSpan.FromSeconds(12), initializeRuntimeResources: receipt.Bind)
                .GetAwaiter().GetResult();
            var result = run.Completion.WaitAsync(TimeSpan.FromSeconds(16)).GetAwaiter().GetResult();
            Assert.Equal(0, start.PublishCount);
            Assert.True(result.Succeeded, result.Message);
            var master = Assert.Single(db.Queryable<AlgResultMasterModel>().ToList());
            annotation = master.ResultImagFile;
            var image = Assert.Single(db.Queryable<DetailImageEntity>().ToList());
            samples = image.FileName;
            Assert.Equal(batch.Id, master.BatchId);
            Assert.Equal(tid, master.TId);
            Assert.Equal(ViewResultAlgType.KB_Raw, master.ImgFileType);
            Assert.Equal(master.Id, image.PId);
            Assert.True(File.Exists(annotation));
            using var compact = LocalFrameFileService.Load(samples);
            Assert.Equal((2, 2, 42f), (compact.Metadata.Width, compact.Metadata.Height, compact.Metadata.Exposure[0]));
            using var read = compact.Acquire();
            Assert.Equal(10000, BitConverter.ToUInt16(read.CopyRawToArray(), 0));
            var keys = db.Queryable<PoiPointResultModel>().OrderBy(row => row.Id).ToList();
            Assert.Equal(["A", "B"], keys.Select(k => k.PoiName));
            Assert.All(keys, key => Assert.Equal(master.Id, key.Pid));
            Assert.Equal(9000, (int)JArray.Parse(keys[1].Value!)[0]!["Y"]!);
            Assert.Equal(1600, (int)JArray.Parse(keys[0].Value!)[0]!["PixNumber"]!);
        }
        finally
        {
            TemplateKB.Params.Remove(template);
            if (annotation != null) File.Delete(annotation);
            if (samples != null) File.Delete(samples);
            File.Delete(file);
            File.Delete(database);
        }
    });

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void CalibratedRowsKeepKeyAndHaloCountsAndRejectInputsFromAnotherLayout(bool combined, bool persist) => WpfTestHost.Invoke(() =>
    {
        string database = Path.GetTempFileName();
        string calibration = database + ".dat";
        string csvDirectory = database + "-csv";
        try
        {
            var endpoint = TestEndpoint(database);
            using var db = endpoint.CreateDbClient();
            db.CodeFirst.InitTables(typeof(MeasureBatchModel), typeof(MeasureResultImgModel), typeof(AlgResultMasterModel), typeof(PoiPointResultModel));
            var batch = new MeasureBatchModel { Code = "kb-poi", Name = "kb-poi" };
            var raw = new CVStartCFC(batch.Code) { PersistResults = persist };
            using var resources = raw.RuntimeResources;
            FlowMeasurementBatch.Insert(batch, endpoint).Bind(resources);
            var compact = LocalFlowFrame.Allocate(new LocalFrameMetadata
            {
                Width = 2, Height = 2, Channels = 1, SourceBpp = 16, Exposure = [2f], PrimaryBufferKind = LocalFrameBufferKind.CvRaw
            }, 8, 0);
            compact.MasterId = persist ? 73 : 0;
            using (var lease = compact.Acquire()) Marshal.Copy(new short[] { 1776, 0, 32, 112 }, 0, lease.RawPointer, 4);
            File.WriteAllText(calibration, """{"bpp":16,"a":0.125}""");
            using var cache = new LocalCalibrationCacheManager("keyboard-test");
            var file = new DeviceCameraCalibrationFile("Luminance", CalibrationType.Luminance, "test", Path.GetFileName(calibration), calibration);
            cache.Prepare([file], "test").Apply(compact, combined ? CalibrationOutputMode.DeferredColor : CalibrationOutputMode.FullCie);
            var layout = new KeyboardLayout(KeyboardRegion.Parse(Template, null)!, [14, 15, 16, 0], "kb");
            raw.SetCurrentFrame(compact);
            raw.MasterValue(null, compact.MasterId, (int)ViewResultAlgType.KB_Raw);
            raw.SetRuntimeResource(KeyboardLayout.ResourceKey(compact.FrameId.ToString("N")), layout);
            var image = new CVStartCFC(raw);
            var request = new CVMQTTRequest { SerialNumber = batch.Code, DeviceNodeCode = "poi-node" };
            if (!combined)
            {
                using var correction = new LocalCalibrationNode { AllowAcceleration = false }.CreateCompatibilityExecution(request, null, raw);
                correction.Bind(image);
                correction.Execute();
                correction.Complete(image);
            }
            LocalFlowNodeBase node = combined ? new LocalCalibrationRealPoiNode() : new LocalRealPoiNode { ResultDirectory = csvDirectory };
            void Execute(CVStartCFC points)
            {
                using var execution = node.CreateCompatibilityExecution(request, null, image, points);
                var action = new CVStartCFC(image);
                execution.Bind(action);
                execution.Execute();
                execution.Complete(action);
            }
            var wrong = new CVStartCFC(raw);
            wrong.MasterValue(null, 71, (int)ViewResultAlgType.KB_Raw);
            Assert.Throws<InvalidOperationException>(() => Execute(wrong));
            Execute(raw);
            if (!persist)
            {
                Assert.Empty(db.Queryable<AlgResultMasterModel>().ToList());
                var rows = File.ReadAllLines(Assert.Single(Directory.GetFiles(csvDirectory)));
                Assert.Equal("PoiName,Value", rows[0]);
                Assert.StartsWith("\"A\",", rows[1]);
                Assert.Contains("\"\"Y\"\":111", rows[1]);
                Assert.Contains("\"\"PixNumber\"\":16", rows[1]);
                return;
            }
            var master = Assert.Single(db.Queryable<AlgResultMasterModel>().ToList());
            Assert.Equal(ViewResultAlgType.POI_Y_V2, master.ImgFileType);
            Assert.Equal(73, (int)JObject.Parse(master.Params!)["POISourceMasterId"]!);
            var keys = db.Queryable<PoiPointResultModel>().OrderBy(row => row.Id).ToList();
            Assert.Equal(["A", "B"], keys.Select(k => k.PoiName));
            Assert.Equal((180, 170, 100), (keys[0].PoiX, keys[0].PoiY, keys[0].PoiWidth));
            var a = JArray.Parse(keys[0].Value!);
            var b = JArray.Parse(keys[1].Value!);
            Assert.Equal(111, (float)a[0]!["Y"]!);
            Assert.Equal(2, (float)a[1]!["Y"]!);
            Assert.Equal(1.5, (double)a[0]!["BizInfo"]!["Scale"]!);
            Assert.Equal(16, (int)a[1]!["PixNumber"]!);
            Assert.Equal(0, (float)b[0]!["Y"]!);
            Assert.Equal(-1, (float)b[1]!["Y"]!);
        }
        finally
        {
            if (Directory.Exists(csvDirectory))
            {
                foreach (var path in Directory.GetFiles(csvDirectory)) File.Delete(path);
                Directory.Delete(csvDirectory);
            }
            File.Delete(calibration);
            File.Delete(database);
        }
    });

    private static MySqlConnectedEndpoint TestEndpoint(string file) => new(_ => true, () => new SqlSugarClient(new ConnectionConfig
    {
        ConnectionString = $"Data Source={file};Pooling=False", DbType = DbType.Sqlite,
        IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute
    }));
}
