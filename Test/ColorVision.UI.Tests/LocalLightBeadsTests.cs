using ColorVision.Core;
using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.POI;
using ColorVision.Engine.Templates.POI;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.Draw.Rasterized;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.FindLightBeads;
using ColorVision.ImageEditor.Output;
using FlowEngineLib.Algorithm;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Node.POI;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using MQTTMessageLib.Algorithm;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class LocalLightBeadsTests
{
    [Fact]
    public Task BrightOnlyOverlayFitsMarkersWithoutMovingTheMeasurementPoints() => WpfTestHost.Invoke<Task>(async () =>
    {
        var previous = ConfigService.Instance;
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            using var view = CalibratedRawDisplayTests.CreateView();
            const int size = 72;
            var pixels = new byte[size * size];
            foreach (int y in new[] { 32, 39 })
                for (int dy = -1; dy <= 1; dy++)
                    Array.Fill(pixels, (byte)200, (y + dy) * size + 31, 3);
            var source = new WriteableBitmap(size, size, 96, 96, PixelFormats.Gray8, null);
            source.WritePixels(new Int32Rect(0, 0, size, size), pixels, size, 0);
            view.SetImageSource(source, false, false);
            var context = view.EditorContext;
            var locator = new FindLightBeads(context.ProcessingContext, context.DrawEditorContext);
            foreach (bool fit in new[] { true, false })
            {
                var config = new FindLightBeadsConfig { InspectDefects = false, AutoFitRadius = fit, Radius = 20, PoiDiameter = 3 };
                await locator.ExecuteAsync(config, default, (_, _, _, _) => { });
                var layer = Assert.Single(context.DrawCanvas.Visuals.OfType<RasterizedPoiLayer>());
                Assert.Equal(new[] { new RasterizedPoiPoint(32, 32, "LED00001"), new RasterizedPoiPoint(32, 39, "LED00002") }, layer.Points.ToArray());
                Assert.Equal(new Size(3, 3), layer.SampleSize);
                var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(layer);
                var row = new byte[size * 4];
                bitmap.CopyPixels(new Int32Rect(0, 32, size, 1), row, row.Length, 0);
                Assert.Equal(fit, row[34 * 4 + 3] > 0);
                Assert.Equal(!fit, row[51 * 4 + 3] > 0);
            }
        }
        finally { TestEnvironment.SetConfig(previous); }
    });

    // The handles are branch-local while their payload is run-owned; stale/cross-run handles must never fall back to SQL.
    [Fact]
    public void PointSetsStayOutOfMessagesAndExpireWithTheirRun()
    {
        var action = new CVStartCFC("led-runtime");
        var set = new LocalFlowPoiPointSet([new(1, 2), new(3, 4)], Metadata(), PoiShape.Circle, 3, 3);
        string handle = set.Publish(action);
        var branch = new CVStartCFC(action);
        Assert.True(LocalFlowPoiPointSet.TryResolve(branch, handle, out var resolved));
        Assert.Same(set, resolved);
        string json = JsonConvert.SerializeObject(action);
        Assert.DoesNotContain("centers", json, StringComparison.OrdinalIgnoreCase);
        var unrelated = new CVStartCFC("led-runtime");
        using var unrelatedResources = unrelated.RuntimeResources;
        Assert.Throws<InvalidOperationException>(() => LocalFlowPoiPointSet.TryResolve(unrelated, handle, out _));
        action.RuntimeResources.Dispose();
        Assert.Throws<InvalidOperationException>(() => LocalFlowPoiPointSet.TryResolve(branch, handle, out _));
    }

    // Exercise actual native POI sampling and both input snapshots with persistence enabled globally.
    // A runtime point set must still bypass every result/template DAO and avoid putting all points in diagnostic JSON.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RealPoiUsesItsPointPortAndKeepsDenseResultsInMemory(bool singleInput)
    {
        var image = new CVStartCFC("led-memory-poi");
        using var resources = image.RuntimeResources;
        LocalFlowFrame imageFrame = CreateCieFrame(7);
        imageFrame.MasterId = 301;
        image.SetCurrentFrame(imageFrame);
        image.MasterValue(null, 301, 30);
        var points = new CVStartCFC(image);
        points.SetCurrentFrame(CreateCieFrame(99));
        var set = new LocalFlowPoiPointSet([new(2, 3), new(4, 5)], Metadata(), PoiShape.Point, 1, 1);
        set.Publish(points);
        string csvDirectory = Path.Combine(Path.GetTempPath(), "cv-led-poi-" + Guid.NewGuid().ToString("N"));
        LocalFlowNodeBase node = singleInput ? new LocalPoiNode { ResultDirectory = csvDirectory } : new LocalRealPoiNode();
        try
        {
            using var execution = node.CreateCompatibilityExecution(new CVMQTTRequest
            {
                SerialNumber = image.SerialNumber, DeviceNodeCode = "led-poi", EventName = "POI"
            }, null, singleInput ? [points] : [image, points]);
            execution.Bind(points);
            execution.Execute();
            JObject summary = JObject.FromObject(execution.Complete(points)!);
            Assert.Equal(!singleInput, (bool)summary["MemoryOnly"]!);
            Assert.False((bool)summary["DatabasePersisted"]!);
            Assert.Equal(0, (int)summary["MasterId"]!);
            Assert.Equal(2, (int)summary["PointCount"]!);
            Assert.Equal(JTokenType.Null, summary["POIResult"]!.Type);
            string handle = (string)summary["ResultHandle"]!;
            Assert.True(resources.TryGet(handle, out LocalPoiResultSet? result));
            Assert.Equal(2, result!.Points.Count);
            Assert.All(result.Points, point => Assert.Equal(singleInput ? 99 : 7, Assert.IsType<POIResultDataCIEY>(point.Value).Y));
            Assert.Equal(handle, points.Data["MasterValue"]);
            if (singleInput)
            {
                string csvFile = (string)summary["ResultCsvFile"]!;
                string[] rows = File.ReadAllLines(csvFile);
                Assert.Equal(3, rows.Length);
                Assert.Equal(15, rows[1].Split(',').Length);
                Assert.Equal("99", rows[1].Split(',')[7]);
            }
        }
        finally
        {
            if (Directory.Exists(csvDirectory))
            {
                foreach (string file in Directory.GetFiles(csvDirectory)) File.Delete(file);
                Directory.Delete(csvDirectory);
            }
        }
    }

    [Fact]
    public void RuntimeTemplateRejectsDifferentImageCoordinates()
    {
        var set = new LocalFlowPoiPointSet([new(2, 3)], Metadata(), PoiShape.Circle, 3, 3);
        using var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
        {
            Width = 8, Height = 8, SourceBpp = 8, Channels = 1, FlipMode = CVImageFlipMode.X
        }, 64, 0);
        Assert.Throws<InvalidOperationException>(() => set.CreateTemplate(frame));
    }

    [Fact]
    public void RuntimePointConnectionSelectsLocalExecutionForBothLegacyPoiNodes() => StaTest.Run(() =>
    {
        var detector = new LocalLightBeadsNode();
        var poi = new POINode();
        var real = new RealPOINode();
        foreach (STNode node in new STNode[] { detector, poi, real }) node.Create();
        detector.GetAllOutputOptions()[0].ConnectOption(poi.GetAllInputOptions()[0], false);
        detector.GetAllOutputOptions()[0].ConnectOption(real.GetAllInputOptions()[1], false);
        Assert.False(poi.RequiresRemoteService);
        Assert.False(real.RequiresRemoteService);
    });

    [Fact]
    public void DetectorAndPoiCompleteAnOfflineFlowWithoutPoiTemplates() => StaTest.Run(() =>
    {
        using var canvas = new CVNodeContainer();
        var start = new RuntimeTestStartNode();
        var seed = new CieSeedNode();
        var detector = new LocalLightBeadsNode { Threshold = 1, PointShape = LocalLightBeadsPoiShape.Point, InspectDefects = false };
        var poi = new LocalPoiNode();
        var end = new CVEndNode();
        STNode[] nodes = [start, seed, detector, poi, end];
        foreach (STNode node in nodes) { node.Create(); canvas.Nodes.Add(node); }
        for (int index = 0; index < nodes.Length - 1; index++)
            nodes[index].GetAllOutputOptions()[0].ConnectOption(nodes[index + 1].GetAllInputOptions()[0], false);
        using var control = new FlowEngineControl(canvas, false, new FlowNodeManager()) { PersistResults = false };
        var run = control.StartReadyRun(start.NodeName, "led-offline-flow");
        Assert.Equal(FlowStatus.Completed, run.Completion.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult().Status);
        Assert.Equal(0, start.PublishCount);
    });

    // Static detections must not enter the viewport scaling/rebuild path or accumulate history entries on zoom.
    [Fact]
    public void DenseOverlayRemainsFrozenAcrossViewportChangesAndKeepsSingleUndo() => StaTest.Run(() =>
    {
        var points = Enumerable.Range(0, 10000).Select(index => new Point(20 + index % 100 * 32, 20 + index / 100 * 24)).ToArray();
        var visual = new DensePointVisual(points, [], 2, 100);
        DrawingGroup drawing = visual.FrozenDrawing;
        using var canvas = new DrawCanvas { Scale = 100 };
        canvas.AddVisualCommand(visual);
        Assert.Single(canvas.Visuals);
        Assert.Single(canvas.UndoStack);
        Assert.Equal(points.Length, visual.PointCount);
        int tileCount = VisualTreeHelper.GetChildrenCount(visual);
        Assert.InRange(tileCount, 2, visual.PointCount - 1);
        Assert.True(drawing.IsFrozen);
        Assert.False((object)visual is ILayoutScaleDrawingVisual);
        Assert.Equal(points.Length, visual.RenderedPointCount);
        canvas.Scale = 1;
        canvas.ApplyLayoutScaleToVisuals();
        visual.ApplyLayoutScale(new DrawingVisualScaleContext(true, 1, 0));
        canvas.Scale = 0.5;
        canvas.ApplyLayoutScaleToVisuals();
        Assert.Same(drawing, visual.FrozenDrawing);
        Assert.Equal(points.Length, visual.RenderedPointCount);
        canvas.Undo();
        Assert.Empty(canvas.Visuals);
        canvas.Redo();
        Assert.Single(canvas.Visuals);
    });

    // The display uses child tiles for culling; a rendered/background save must still include the complete frozen scene.
    [Fact]
    public void StaticPointTilesDoNotInterceptInputAndSurviveBackgroundSnapshot() => StaTest.Run(() =>
    {
        var source = new WriteableBitmap(1024, 64, 96, 96, PixelFormats.Bgra32, null);
        using var canvas = new DrawCanvas { Source = source };
        var visual = new DensePointVisual([new Point(510, 20)], [new Point(530, 44)], 6, normalBrush: Brushes.LimeGreen, defectBrush: Brushes.Red);
        canvas.AddVisualCommand(visual);
        Assert.Null(VisualTreeHelper.HitTest(visual, new Point(516, 20)));
        var capture = new ImageSnapshotCapture();
        try
        {
            using var snapshot = capture.CaptureForBackgroundSave(canvas, source, 96, 96, true, () => { });
            Assert.NotNull(snapshot);
            var scene = new DrawingVisual();
            using (DrawingContext context = scene.RenderOpen()) context.DrawDrawing(snapshot.Scene);
            foreach (Visual output in new Visual[] { visual, scene })
            {
                var bitmap = new RenderTargetBitmap(1024, 64, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(output);
                byte[] pixels = new byte[1024 * 64 * 4];
                bitmap.CopyPixels(pixels, 1024 * 4, 0);
                Assert.Contains(Enumerable.Range(504, 14), x => pixels[(20 * 1024 + x) * 4 + 1] > 0);
                Assert.Contains(Enumerable.Range(524, 14), x => pixels[(44 * 1024 + x) * 4 + 2] > 0);
            }
        }
        finally { capture.Dispose(); }
    });

    [Fact]
    public void DetectorRejectsOutOfBoundsRoiBeforeCallingNative()
    {
        var image = new HImage { pData = (IntPtr)1, cols = 10, rows = 10, depth = 8, channels = 1, stride = 10, isDispose = true };
        Assert.Throws<ArgumentOutOfRangeException>(() => LightBeadsDetector.Detect(image, new RoiRect(9, 9, 5, 5)));
    }

    [Fact]
    public void PersistedImageFallbackUsesTheFlowDatabase()
    {
        const string serial = "led-persisted-input";
        string databasePath = Path.Combine(Path.GetTempPath(), $"cv-led-source-{Guid.NewGuid():N}.db");
        string imagePath = Path.ChangeExtension(databasePath, ".cvraw");
        string connectionString = $"Data Source={databasePath};Pooling=False";
        SqlSugarClient OpenDatabase() => new(new ConnectionConfig
        {
            ConnectionString = connectionString, DbType = DbType.Sqlite,
            IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
        });

        try
        {
            using var db = OpenDatabase();
            db.CodeFirst.InitTables<MeasureResultImgModel>();
            int imageId = db.Insertable(new MeasureResultImgModel { BatchId = 1, FileUrl = imagePath }).ExecuteReturnIdentity();
            var endpoint = new MySqlConnectedEndpoint(_ => true, OpenDatabase);
            var action = new CVStartCFC(serial);
            using var resources = action.RuntimeResources;
            new FlowMeasurementBatch(serial, 1, connectionString, Stopwatch.GetTimestamp(), endpoint).Bind(resources);
            action.MasterValue(null, imageId, (int)CVCommCore.CVResultType.Camera_Img);

            using var execution = new ImagePathReaderNode().CreateCompatibilityExecution(new CVMQTTRequest
            {
                SerialNumber = serial, DeviceNodeCode = "led-input", EventName = "FindLightBeads",
            }, null, [action]);
            execution.Bind(action);
            execution.Execute();

            Assert.Equal(imagePath, JObject.FromObject(execution.Complete(action)!).Value<string>("Path"));
        }
        finally
        {
            File.Delete(databasePath);
        }
    }

    [Fact]
    public void DetectorPublishesPointsFromTheNewPersistedCameraImage() => StaTest.Run(() =>
    {
        const string serial = "led-new-camera-image";
        const int width = 18, height = 14;
        string databasePath = Path.Combine(Path.GetTempPath(), $"cv-led-source-{Guid.NewGuid():N}.db");
        string imagePath = Path.ChangeExtension(databasePath, ".png");
        string connectionString = $"Data Source={databasePath};Pooling=False";
        SqlSugarClient OpenDatabase() => new(new ConnectionConfig
        {
            ConnectionString = connectionString, DbType = DbType.Sqlite,
            IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
        });
        try
        {
            byte[] pixels = new byte[width * height];
            for (int y = 4; y <= 8; y++)
                Array.Fill(pixels, (byte)200, y * width + 6, 5);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, pixels, width)));
            using (var image = File.Create(imagePath)) encoder.Save(image);

            using var db = OpenDatabase();
            db.CodeFirst.InitTables<MeasureResultImgModel>();
            int imageId = db.Insertable(new MeasureResultImgModel { BatchId = 1, FileUrl = imagePath }).ExecuteReturnIdentity();
            var endpoint = new MySqlConnectedEndpoint(_ => true, OpenDatabase);
            var action = new CVStartCFC(serial);
            using var resources = action.RuntimeResources;
            new FlowMeasurementBatch(serial, 1, connectionString, Stopwatch.GetTimestamp(), endpoint).Bind(resources);
            LocalFlowFrame previous = CreateCieFrame(7);
            previous.MasterId = imageId + 100;
            action.SetCurrentFrame(previous);
            action.MasterValue(null!, previous.MasterId, (int)CVCommCore.CVResultType.Camera_Img);
            new CVTransAction(action).NodeFinished("Camera", JObject.FromObject(new
            {
                MasterId = imageId, MasterResultType = (int)CVCommCore.CVResultType.Camera_Img,
            }));

            var detector = new LocalLightBeadsNode { Threshold = 1, InspectDefects = false };
            var sink = new LightBeadOutputNode();
            detector.Create();
            sink.Create();
            Assert.Equal(ConnectionStatus.Connected, Assert.Single(detector.GetAllOutputOptions()).ConnectOption(Assert.Single(sink.GetAllInputOptions()), false));
            Assert.Single(detector.GetAllInputOptions()).ReceiveData(action);

            CVStartCFC output = sink.Received.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            Assert.True(output.IsRunning, output.Data.GetValueOrDefault("Msg")?.ToString());
            Assert.True(LocalFlowPoiPointSet.TryResolve(output, Assert.IsType<string>(output.Data["MasterValue"]), out var points));
            Assert.Equal((width, height), (points!.ImageWidth, points.ImageHeight));
            Assert.Equal(1, points.Count);
            Assert.Equal(0, output.Data["MasterId"]);
            Assert.Equal((int)ViewResultAlgType.BuildPOI, output.Data["MasterResultType"]);
            Assert.True(output.TryGetCurrentFrame(out LocalFlowFrame? current));
            Assert.Equal(imageId, current!.MasterId);
            Assert.Equal(imagePath, current.ResolveResultImageFilePath());
            Assert.Null(points.Inspection);
            var poi = Assert.Single(points.CreateTemplate(current).PoiPoints);
            Assert.Equal("LED00001", poi.Name);
            Assert.Equal((8d, 6d), (poi.PixX, poi.PixY));
        }
        finally
        {
            File.Delete(imagePath);
            File.Delete(databasePath);
        }
    });

    private static LocalFrameMetadata Metadata() => new() { Width = 8, Height = 8, CieBpp = 32, Channels = 1, PrimaryBufferKind = LocalFrameBufferKind.CvCie };

    private static LocalFlowFrame CreateCieFrame(float value)
    {
        var frame = LocalFlowFrame.Allocate(Metadata(), 0, 8 * 8 * sizeof(float));
        using var lease = frame.Acquire();
        Marshal.Copy(Enumerable.Repeat(value, 64).ToArray(), 0, lease.CiePointer, 64);
        return frame;
    }

    private sealed class CieSeedNode() : LocalFlowNodeBase("seed", "seed", "seed")
    {
        protected override LocalNodeExecutionResult ExecuteLocal(CVStartCFC action)
        {
            action.SetCurrentFrame(CreateCieFrame(7));
            return new LocalNodeExecutionResult();
        }
    }

    private sealed class ImagePathReaderNode() : LocalFlowNodeBase("input", "input", "input")
    {
        protected override LocalNodeExecutionResult ExecuteLocal(CVStartCFC action) => new()
        {
            Data = new { Path = ResolveInputImageFilePath(action, 0) },
        };
    }

    private sealed class LightBeadOutputNode : STNode
    {
        internal TaskCompletionSource<CVStartCFC> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override void OnCreate()
        {
            base.OnCreate();
            STNodeOption input = InputOptions.Add("IN", typeof(CVStartCFC), bSingle: true);
            input.DataTransfer += (_, e) =>
            {
                if (e.Status == ConnectionStatus.Connected && e.TargetOption.Data is CVStartCFC action)
                    Received.TrySetResult(action);
            };
        }
    }
}
