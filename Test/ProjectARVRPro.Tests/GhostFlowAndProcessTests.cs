using ColorVision.Algorithms;
using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing.Algorithms;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.RingGhost;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using FlowEngineLib.Base;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Exports;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Ghost;
using ProjectARVRPro.Recipe;
using SqlSugar;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ProjectARVRPro.Tests;

public sealed class GhostFlowAndProcessTests
{
    // Stable contract: valid non-detection is zero; execution/data failures never become passing zeros.
    [Fact]
    public void FailedDetectionClearsOldValuesAndCannotSaveOrPublishZero()
    {
        using var services = new NodeServices();
        var action = new CVStartCFC("bad-ghost");
        action.Data["GMR1"] = .3; action.Data["GMR2"] = 0d;
        action.SetCurrentFrame(PatternFrame(2, "blank"));
        try
        {
            Assert.Throws<InvalidOperationException>(() => new LocalRingGhostNode(services).ExecuteSynchronously(action));
            Assert.False(action.Data.ContainsKey("GMR1")); Assert.False(action.Data.ContainsKey("GMR2"));
            Assert.Null(services.Request); Assert.Equal(0, services.Published);
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    [Fact]
    public void SaturatedFrameCompletesFlowWithReferenceValuesAndKeepsCustomerResultInvalid()
    {
        using var services = new NodeServices();
        var action = new CVStartCFC("saturated-ghost");
        action.SetCurrentFrame(PatternFrame(2, "saturated"));
        try
        {
            var (saved, measurement) = new LocalRingGhostNode(services).ExecuteSynchronously(action);
            Assert.True(measurement.GMR1 > 0 && measurement.GMR2 > 0);
            Assert.Equal(1, services.Published);
            Assert.Equal(measurement.GMR1, action.Data["ReferenceRatio1Percent"]);
            Assert.False(action.Data.ContainsKey("GMR1"));
            string? warning = LocalRingGhostResult.Read(saved.ResultFilePath).PrimarySaturationWarning;
            Assert.Contains("存储满量程", warning);

            var master = LocalRingGhostResultPersistence.CreateMaster(services.Request!, batchId: 5);
            master.Id = saved.MasterId;
            Assert.Equal(warning, master.Result);
            var ex = Assert.Throws<InvalidDataException>(() => RingGhostBatchResults.Resolve(Context(services.OpenBatch(saved))));
            Assert.Contains("存储满量程", ex.Message);
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    [Fact]
    public void CiePrimaryMeasuresYPlaneLuminanceAndNeverSilentlyFallsBackToRaw()
    {
        using var services = new NodeServices();
        var missingCie = new CVStartCFC("cie-missing");
        var badFrame = LocalFlowFrame.Allocate(new LocalFrameMetadata
        {
            Width = 64, Height = 64, SourceBpp = 16, CieBpp = 32, Channels = 3, PrimaryBufferKind = LocalFrameBufferKind.CvCie
        }, 64 * 64 * 6, 0);
        // Force metadata to claim CvCie even though no CIE buffer exists.
        missingCie.SetCurrentFrame(badFrame);
        try
        {
            // Blank RAW or missing CIE must fail rather than producing passing zeros.
            Assert.Throws<InvalidOperationException>(() => new LocalRingGhostNode(services).ExecuteSynchronously(missingCie));
            Assert.Null(services.Request);
        }
        finally { missingCie.RuntimeResources.Dispose(); }

        var validAction = new CVStartCFC("cie-valid");
        validAction.SetCurrentFrame(CiePatternFrame());
        try
        {
            var (savedY, measurement) = new LocalRingGhostNode(services).ExecuteSynchronously(validAction);
            Assert.Equal("MEASURED", measurement.MeasurementStatus);
            Assert.Equal("luminance", LocalRingGhostResult.Read(savedY.ResultFilePath).SignalUnit);
            Assert.Equal(measurement.GMR1, validAction.Data["GMR1"]);
            Assert.Equal(measurement.GMR2, validAction.Data["GMR2"]);
            Assert.False(validAction.Data.ContainsKey("ReferenceRatio1Percent"));
            Assert.Null(measurement.PrimarySaturationWarning);
            Assert.InRange(measurement.GMR1, .6, 1.0);
            Assert.InRange(measurement.GMR2, .2, .45);
        }
        finally { validAction.RuntimeResources.Dispose(); }
    }

    // RAW is zero. Only the Y plane carries the main ring (1500 cd/m²) and ghosts.
    private static LocalFlowFrame CiePatternFrame()
    {
        const int size = 640;
        const double radius = 160;
        int planePixels = size * size;
        var xyz = new float[planePixels * 3];
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            double r = Math.Sqrt(Math.Pow(x - 320, 2) + Math.Pow(y - 320, 2));
            double G(double target) => Math.Exp(-Math.Pow((r - target) / 4, 2) / 2);
            xyz[planePixels + y * size + x] = (float)(1500.0 * G(radius) + 12.0 * G(radius * .65) + 4.5 * G(radius * .38));
        }
        var cieFrame = LocalFlowFrame.Allocate(new LocalFrameMetadata
        {
            Width = size, Height = size, SourceBpp = 16, CieBpp = 32, Channels = 3, PrimaryBufferKind = LocalFrameBufferKind.CvCie
        }, planePixels * 6, planePixels * 12);
        using (var lease = cieFrame.Acquire())
            Marshal.Copy(xyz, 0, lease.CiePointer, xyz.Length);

        return cieFrame;
    }

    [Fact]
    public void PersistenceFailureDoesNotPublishOrReplaceUpstreamFrame()
    {
        using var services = new NodeServices { FailSave = true };
        var action = new CVStartCFC("bad-save"); var frame = PatternFrame(1); action.SetCurrentFrame(frame);
        try
        {
            Assert.Throws<IOException>(() => new LocalRingGhostNode(services).ExecuteSynchronously(action));
            Assert.False(action.Data.ContainsKey("GMR1")); Assert.Equal(0, services.Published);
            Assert.True(action.TryGetCurrentFrame(out var current)); Assert.Same(frame, current);
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    [Fact]
    public void InputImageResultFallbackRetainsMeasuredSourceAssociation()
    {
        using var services = new NodeServices();
        string image = Path.GetTempFileName(); services.ImageFile = image;
        var action = new CVStartCFC("image-fallback"); action.MasterValue(null, 17, (int)CVCommCore.CVResultType.Camera_Img);
        try
        {
            new LocalRingGhostNode(services).ExecuteSynchronously(action);
            Assert.Equal(1, services.Opened); Assert.Equal(image, services.Request!.ImageFile);
            Assert.True(action.TryGetCurrentFrame(out var frame)); Assert.Equal(17, frame!.MasterId);
        }
        finally { action.RuntimeResources.Dispose(); File.Delete(image); }
    }

    [Fact]
    public void BatchSelectionRequiresUniqueSuccessfulLocalResultInCurrentBatch()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-ring-ghost-selection-");
        try
        {
            string path = Path.Combine(directory.FullName, "measurement.json");
            var old = new AlgResultMasterModel { Id = 1, ImgFileType = ViewResultAlgType.Ghost, version = "2.0", ResultCode = 0 };
            var local = new AlgResultMasterModel { Id = 42, ImgFileType = ViewResultAlgType.Ghost, version = LocalRingGhostResult.ResultVersion, ResultCode = 0 };
            var duplicate = new AlgResultMasterModel { Id = 43, ImgFileType = ViewResultAlgType.Ghost, version = LocalRingGhostResult.ResultVersion, ResultCode = 0 };
            DetailCommonModel detail = LocalRingGhostResultPersistence.CreateDetail(local.Id, path);
            var openBatch = ScopedProcessBatch.Create(directory, 5, [old, local], [detail]);
            var input = RingGhostBatchResults.Resolve(Context(openBatch));
            Assert.Equal(42, input.MasterId);
            Assert.Equal(path, input.JsonFile);
            Assert.Throws<InvalidDataException>(() => RingGhostBatchResults.Resolve(Context(openBatch, batchId: 6)));
            Assert.Throws<InvalidDataException>(() => RingGhostBatchResults.Resolve(Context(
                ScopedProcessBatch.Create(directory, 5, [local, duplicate], [detail]))));
            local.ResultCode = null;
            Assert.Throws<InvalidDataException>(() => RingGhostBatchResults.Resolve(Context(
                ScopedProcessBatch.Create(directory, 5, [local], [detail]))));
            local.ResultCode = 0;
            Assert.Throws<InvalidDataException>(() => RingGhostBatchResults.Resolve(Context(
                ScopedProcessBatch.Create(directory, 5, [local]))));
        }
        finally { ScopedProcessBatch.Delete(directory); }
    }

    [Fact]
    public async Task MissingMetricIsDataErrorAndOverwritesPreviousSuccess()
    {
        using var services = new NodeServices();
        var action = new CVStartCFC("corrupt"); action.SetCurrentFrame(CiePatternFrame());
        try
        {
            var done = new LocalRingGhostNode(services).ExecuteSynchronously(action);
            var process = new RingGhostProcess();
            var ctx = Context(services.OpenBatch(done.Saved));
            Assert.True(await process.Execute(ctx));
            var json = JObject.Parse(File.ReadAllText(done.Saved.ResultFilePath)); json.Remove("GMR2");
            File.WriteAllText(done.Saved.ResultFilePath, json.ToString());
            Assert.False(await process.Execute(ctx)); Assert.False(ctx.Result.Result); Assert.False(ctx.ObjectiveTestResult.TotalResult);
            Assert.Null(ctx.ObjectiveTestResult.RingGhostTestResults["RingGhost"].GMR1);
            Assert.Null(ctx.ObjectiveTestResult.RingGhostTestResults["RingGhost"].GMR2);
            Assert.All(process.GetObjectiveCsvRows(ctx.Result), row => { Assert.Equal("", row.MetricValue); Assert.Equal("DATA_ERROR", row.TestResult); });
            Assert.Null(ctx.Result.FileName);
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    [Fact]
    public async Task RelativeAndUnmarkedFramesRetainDiagnosticsAndClearOfficialValues()
    {
        using var services = new NodeServices();
        var action = new CVStartCFC("ring-source");
        try
        {
            var node = new LocalRingGhostNode(services);
            action.SetCurrentFrame(CiePatternFrame());
            var calibrated = node.ExecuteSynchronously(action);
            var ctx = Context(services.OpenBatch(calibrated.Saved));
            var process = new RingGhostProcess();
            Assert.True(await process.Execute(ctx));
            Assert.True(ctx.Result.Result);
            var historical = JObject.Parse(ctx.Result.ViewResultJson!);
            ((JObject)historical["Measurement"]!).Remove("SignalUnit");
            string historicalJson = historical.ToString();
            var historicalResult = new ProjectARVRReuslt { ViewResultJson = historicalJson };
            Assert.All(process.GetObjectiveCsvRows(historicalResult), row => Assert.Equal("PASS", row.TestResult));
            Assert.Equal(historicalJson, historicalResult.ViewResultJson);

            action.SetCurrentFrame(PatternFrame(2));
            var relative = node.ExecuteSynchronously(action);
            Assert.False(relative.Measurement.HasCalibratedLuminance);
            Assert.Equal(2, relative.Measurement.CandidateCount);
            var path = relative.Saved.ResultFilePath;
            var relativeContext = Context(services.OpenBatch(relative.Saved));
            relativeContext.Result = ctx.Result;
            relativeContext.ObjectiveTestResult = ctx.ObjectiveTestResult;
            ctx = relativeContext;
            foreach (var unit in new[] { relative.Measurement.SignalUnit, null })
            {
                relative.Measurement.SignalUnit = unit;
                Write(path, relative.Measurement);
                Assert.False(await process.Execute(ctx));
                Assert.False(ctx.Result.Result);
                Assert.False(ctx.ObjectiveTestResult.TotalResult);
                var result = ctx.ObjectiveTestResult.RingGhostTestResults["RingGhost"];
                Assert.Null(result.GMR1); Assert.Null(result.GMR2);
                var saved = JsonConvert.DeserializeObject<RingGhostViewTestResult>(ctx.Result.ViewResultJson!)!;
                Assert.Equal("DATA_ERROR", saved.Status);
                Assert.Contains("缺少校准亮度 Y", saved.Error);
                Assert.Equal(42, saved.SourceMasterId);
                Assert.Equal(relative.Measurement.GMR1, saved.Measurement!.GMR1);
                Assert.Equal(relative.Measurement.GMR2, saved.Measurement.GMR2);
                Assert.Equal(relative.Measurement.Regions.Length, saved.Measurement.Regions.Length);
                Assert.All(process.GetObjectiveCsvRows(ctx.Result), row =>
                { Assert.Equal("", row.MetricValue); Assert.Equal("DATA_ERROR", row.TestResult); });
            }
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    [Fact]
    public async Task InclusiveLimitsAndZeroPolicyUseIndependentRecipeSnapshots()
    {
        using var services = new NodeServices(); var action = new CVStartCFC("limits"); action.SetCurrentFrame(CiePatternFrame());
        try
        {
            var done = new LocalRingGhostNode(services).ExecuteSynchronously(action);
            done.Measurement.GMR1 = 1; done.Measurement.GMR2 = .5;
            Write(done.Saved.ResultFilePath, done.Measurement);
            var process = new RingGhostProcess();
            var openBatch = services.OpenBatch(done.Saved);
            var ctx = Context(openBatch);
            Assert.True(await process.Execute(ctx)); Assert.True(ctx.Result.Result);
            done.Measurement.GMR2 = .5001; Write(done.Saved.ResultFilePath, done.Measurement);
            ctx = Context(openBatch); Assert.True(await process.Execute(ctx)); Assert.False(ctx.Result.Result);
            done.Measurement.CandidateCount = 1; done.Measurement.SingleCandidateAssignedToFirst = true;
            done.Measurement.MeasurementStatus = "SECOND_NOT_DETECTED"; done.Measurement.GMR2 = 0;
            done.Measurement.Regions = done.Measurement.Regions.Take(4).ToArray(); Write(done.Saved.ResultFilePath, done.Measurement);
            process.Config.RecipeConfig.GMR2 = new RecipeBase(0, .5, 1, 4);
            ctx = Context(openBatch); Assert.True(await process.Execute(ctx)); Assert.Equal(0, ctx.ObjectiveTestResult.RingGhostTestResults["RingGhost"].GMR2!.Value);
            var restored = new RingGhostProcess(); restored.SetProcessConfig(JsonConvert.SerializeObject(process.Config));
            Assert.Equal(4, restored.Config.RecipeConfig.GMR2.B); Assert.Equal(1, restored.Config.RecipeConfig.GMR1.Max);
            Assert.Equal(ProcessTypeCatalog.DefectSubcategory, ProcessTypeCatalog.GetSubcategory(typeof(RingGhostProcess)));
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    [Fact]
    public void SavedRegionsRenderReplaceAndClearWithoutRunningDetection()
    {
        using var services = new NodeServices(); var action = new CVStartCFC("render"); action.SetCurrentFrame(PatternFrame(2));
        try
        {
            var measurement = new LocalRingGhostNode(services).ExecuteSynchronously(action).Measurement;
            ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
            {
                using var view = new ImageView();
                view.ViewBitmapSource = BitmapSource.Create(640, 640, 96, 96, PixelFormats.Gray16, null, new byte[640 * 640 * 2], 640 * 2);
                int baseline = view.ImageShow.Visuals.Count;
                var ctx = Context(); ctx.ImageView = view; ctx.Result.ViewResultJson = JsonConvert.SerializeObject(new RingGhostViewTestResult
                { Measurement = measurement, Status = "PASS" });
                var process = new RingGhostProcess(); process.Render(ctx);
                Assert.Equal(baseline + 1, view.ImageShow.Visuals.Count);
                process.Render(ctx); Assert.Equal(baseline + 1, view.ImageShow.Visuals.Count);
                process.Config.DrawRegions = false; process.Render(ctx); Assert.Equal(baseline, view.ImageShow.Visuals.Count);
            });
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    private static IProcessExecutionContext Context(Func<SqlSugarClient>? openBatch = null, int batchId = 5) => new(openBatch)
    {
        Batch = new() { Id = batchId },
        Result = new() { Result = true },
        ObjectiveTestResult = new(),
    };

    private static void Write(string path, LocalRingGhostResult measurement) => File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(measurement));

    private sealed class NodeServices : ILocalRingGhostNodeServices, IDisposable
    {
        public int Opened, Published; public bool FailSave; public string? ImageFile;
        public LocalRingGhostSaveRequest? Request;
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-ring-ghost-batch-");
        public LocalFlowFrame LoadFrame(string path) { Opened++; return PatternFrame(1); }
        public ColorVision.Engine.MeasureResultImgModel? GetImageResult(int id, MySqlConnectedEndpoint? endpoint) => new() { Id = id, FileUrl = ImageFile };
        public AlgorithmResult Detect(LocalFlowFrameLease frame, AlgorithmInvocation invocation) =>
            LocalFlowImageAlgorithmAdapter.ExecuteLuminanceOrRawAsync(frame, invocation).AsTask().GetAwaiter().GetResult();
        public LocalRingGhostSavedResult Save(LocalRingGhostSaveRequest request)
        {
            if (FailSave) throw new IOException("simulated save failure");
            Request = request;
            string path = Path.Combine(directory.FullName, Guid.NewGuid() + ".json");
            Write(path, request.Measurement);
            return new(42, path);
        }

        internal Func<SqlSugarClient> OpenBatch(LocalRingGhostSavedResult saved)
        {
            var master = LocalRingGhostResultPersistence.CreateMaster(Request!, batchId: 5);
            master.Id = saved.MasterId;
            return ScopedProcessBatch.Create(directory, 5, [master],
                [LocalRingGhostResultPersistence.CreateDetail(master.Id, saved.ResultFilePath)]);
        }

        public void Publish(string serialNumber, string nodeId, int zIndex, int masterId, MySqlConnectedEndpoint? endpoint) => Published++;
        public void Dispose() => ScopedProcessBatch.Delete(directory);
    }

    private static LocalFlowFrame PatternFrame(int ghosts, string mode = "rings")
    {
        const int width = 640; const double radius = 160;
        var data = new byte[width * width * 2];
        for (int y = 0; y < width; y++) for (int x = 0; x < width; x++)
        {
            double r = Math.Sqrt(Math.Pow(x - 320, 2) + Math.Pow(y - 320, 2));
            double Gaussian(double target) => Math.Exp(-Math.Pow((r - target) / 4, 2) / 2);
            double signal = .6 * Gaussian(radius) + (ghosts > 0 ? .0048 * Gaussian(radius * .65) : 0)
                + (ghosts > 1 ? .0018 * Gaussian(radius * .38) : 0) + .00003;
            if (mode == "blank") signal = 0;
            if (mode == "saturated" && Math.Abs(r - radius) < 2) signal = 1;
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan((y * width + x) * 2, 2), (ushort)Math.Clamp(Math.Round(signal * 65535), 0, 65535));
        }
        var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata { Width = width, Height = width, SourceBpp = 16,
            Channels = 1, PrimaryBufferKind = LocalFrameBufferKind.CvRaw }, data.Length, 0);
        using var lease = frame.Acquire(); Marshal.Copy(data, 0, lease.RawPointer, data.Length);
        return frame;
    }
}
