using ColorVision.Core;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Templates.POI;
using ColorVision.FileIO;
using cvColorVision;
using FlowEngineLib.Algorithm;
using Newtonsoft.Json;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using FlowCalibrationExecution = ColorVision.Engine.FlowProcessing.Nodes.LocalCalibrationExecution;

namespace ColorVision.UI.Tests;

public sealed class LocalDeferredColorCalibrationTests
{
    private const string ColorJson = """
        {"a":0.123456789,"b":-0.025,"c":0.007,"d":0.009,"e":0.22,"f":-0.05,"g":0.03,"h":0.009,"i":0.32,
         "Gain_x":2,"Gain_y":3,"Gain_z":4,"Gain":[2.123456789,3,4],"pa":[0.123456789,-0.025,0.007,0.009,0.22,-0.05,0.03,0.009,0.32]}
        """;

    [Theory]
    [InlineData(CalibrationType.Luminance, 8, CVImageFlipMode.None)]
    [InlineData(CalibrationType.Luminance, 8, CVImageFlipMode.XY)]
    [InlineData(CalibrationType.Luminance, 16, CVImageFlipMode.None)]
    [InlineData(CalibrationType.Luminance, 16, CVImageFlipMode.X)]
    [InlineData(CalibrationType.LumOneColor, 8, CVImageFlipMode.None)]
    [InlineData(CalibrationType.LumOneColor, 8, CVImageFlipMode.Y)]
    [InlineData(CalibrationType.LumOneColor, 16, CVImageFlipMode.None)]
    [InlineData(CalibrationType.LumOneColor, 16, CVImageFlipMode.XY)]
    [InlineData(CalibrationType.LumFourColor, 8, CVImageFlipMode.None)]
    [InlineData(CalibrationType.LumFourColor, 8, CVImageFlipMode.X)]
    [InlineData(CalibrationType.LumFourColor, 16, CVImageFlipMode.None)]
    [InlineData(CalibrationType.LumFourColor, 16, CVImageFlipMode.Y)]
    [InlineData(CalibrationType.LumMultiColor, 8, CVImageFlipMode.None)]
    [InlineData(CalibrationType.LumMultiColor, 8, CVImageFlipMode.XY)]
    [InlineData(CalibrationType.LumMultiColor, 16, CVImageFlipMode.None)]
    [InlineData(CalibrationType.LumMultiColor, 16, CVImageFlipMode.XY)]
    public void DeferredPoiMatchesFullCieAndRawFileReplay(CalibrationType type, int bpp, CVImageFlipMode flip)
        => ComparePaths(type, bpp, flip, false);

    [Theory]
    [InlineData(CVImageFlipMode.X)]
    [InlineData(CVImageFlipMode.Y)]
    [InlineData(CVImageFlipMode.XY)]
    public void BasicStagesStillRunBeforeDeferredColor(CVImageFlipMode flip)
        => ComparePaths(CalibrationType.LumFourColor, 16, flip, true);

    private static void ComparePaths(CalibrationType type, int bpp, CVImageFlipMode flip, bool basic)
    {
        string root = Path.Combine(Path.GetTempPath(), $"cv-deferred-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            string colorPath = Path.Combine(root, "color.dat"), darkPath = Path.Combine(root, "dark.dat");
            File.WriteAllText(colorPath, ColorJson);
            File.WriteAllText(darkPath, """{"bpp":16,"Texp_x":1.0,"DarkNoiseRatio":2.0}""");
            DeviceCameraCalibrationFile color = new("color", type, "color", "color.dat", colorPath);
            DeviceCameraCalibrationFile dark = new("dark", CalibrationType.DarkNoise, "dark", "dark.dat", darkPath);
            // Native semantics move color last even when the template lists it first.
            DeviceCameraCalibrationFile[] files = basic ? [color, dark] : [color];
            if (basic)
            {
                string spatialPath = Path.Combine(root, "color_diff.dat");
                File.WriteAllText(spatialPath, """{"CalibDis":1,"MeasDis":1,"CenterCol":48,"CenterRow":36,"ColRowCoeffs_GB":[-1,0.25],"ColRowCoeffs_GR":[0.5,-1],"ColorDiffCoeffs_GB":[0.2,0.01],"ColorDiffCoeffs_GR":[-0.3,0.02],"h":73,"w":97}""");
                files = [color, dark, new("spatial", CalibrationType.ColorDiff, "spatial", "color_diff.dat", spatialPath)];
            }
            using CVCIEFile raw = RawColorCalibrationTests.CreateRaw(97, 73, bpp, type == CalibrationType.Luminance ? 1 : 3);
            using LocalFlowFrame full = CreateFrame(raw, flip);
            using LocalFlowFrame fast = CreateFrame(raw, flip);
            using LocalCalibrationCacheManager cache = new("deferred-tests");
            var plan = cache.Prepare(files, "test");
            plan.Apply(full, CalibrationOutputMode.FullCie);
            Assert.True(full.HasCie);
            plan.Apply(fast, CalibrationOutputMode.DeferredColor);
            Assert.False(fast.HasCie);
            Assert.NotNull(fast.ColorCalibration);
            using (LocalFlowFrameLease lease = fast.Acquire())
            {
                Assert.Equal(IntPtr.Zero, lease.CiePointer);
                Assert.Equal(0, lease.CieLength);
                Assert.True(lease.IsRawFlipApplied);
            }
            string expected = Measure(full);
            Assert.Equal(expected, Measure(fast));
            if (flip != CVImageFlipMode.None && !basic)
            {
                string original = Path.Combine(root, "sensor.cvraw");
                Assert.True(CVFileUtil.WriteCVRaw(original, raw));
                full.CvRawFilePath = original;
                LocalFrameFileService.SaveColorParametersToInput(full);
                using LocalFlowFrame annotated = LocalFrameFileService.Load(original);
                Assert.True(annotated.ColorCalibration!.CanReplay);
                Assert.Equal(CVImageFlipMode.None, annotated.Metadata.FlipMode);
                using LocalFlowFrame sensorOrder = CreateFrame(raw, CVImageFlipMode.None);
                plan.Apply(sensorOrder, CalibrationOutputMode.FullCie);
                Assert.Equal(Measure(sensorOrder), Measure(annotated));
            }
            string fullPath = LocalFrameFileService.CreateCapturePath(root, "camera");
            LocalFrameFileService.SaveCapture(full, fullPath);
            Assert.Equal(flip == CVImageFlipMode.None, full.IsRawFlipApplied);
            using LocalFlowFrame reopenedFull = LocalFrameFileService.Load(fullPath);
            Assert.Equal(flip, reopenedFull.Metadata.FlipMode);
            Assert.True(reopenedFull.IsRawFlipApplied);
            Assert.True(reopenedFull.Metadata.IsMirrorReady);
            Assert.Equal(expected, Measure(reopenedFull));
            using (var reader = new CalibratedRawFileReader(fullPath))
            using (var fullResult = full.Acquire())
            {
                byte[] planes = fullResult.CopyCieToArray();
                int bytesPerChannel = planes.Length / reader.Channels;
                for (int channel = 0; channel < reader.Channels; channel++)
                {
                    using var savedChannel = reader.ReadChannel(channel);
                    Assert.Equal(planes.AsSpan(channel * bytesPerChannel, bytesPerChannel).ToArray(), savedChannel.Data);
                }
            }
            if (basic)
            {
                foreach (string selected in new[] { string.Empty, "test" })
                {
                    var replay = new FlowEngineLib.Base.CVStartCFC("saved-color-reuse");
                    using var replayResources = replay.RuntimeResources;
                    using var input = LocalFrameFileService.Load(fullPath);
                    replay.SetCurrentFrame(input);
                    var replayNode = new LocalCalibrationNode { AllowAcceleration = true, CalibTempName = selected };

                    using var result = ExecuteCalibration(replayNode, replay, false);
                    Assert.Same(input, result.Frame);
                    Assert.Equal(expected, Measure(result.Frame));
                }
                using var sensorBranch = full.ForkForCalibration();
                plan.Apply(sensorBranch, CalibrationOutputMode.FullCie);
                plan.Apply(reopenedFull, CalibrationOutputMode.FullCie);
                using var sensorResult = sensorBranch.Acquire();
                using var fileResult = reopenedFull.Acquire();
                Assert.Equal(sensorResult.CopyRawToArray(), fileResult.CopyRawToArray());
                Assert.Equal(sensorResult.CopyCieToArray(), fileResult.CopyCieToArray());
            }
            // Repeated measurement never promotes the flow frame to full XYZ.
            for (int i = 0; i < 10; i++) Assert.Equal(expected, Measure(fast));
            Assert.False(fast.HasCie);
            LocalFrameFileService.SaveCapture(fast, LocalFrameFileService.CreateCapturePath(root, "camera"));
            Assert.Empty(fast.CvCieFilePath);
            Assert.Empty(Directory.GetFiles(root, "*.cvcie", SearchOption.AllDirectories));
            using LocalFlowFrame reopened = LocalFrameFileService.Load(fast.CvRawFilePath);
            Assert.True(reopened.ColorCalibration!.CanReplay);
            Assert.Equal(expected, Measure(reopened));
            Assert.False(reopened.HasCie);
            // Switching back to full color on already-oriented RAW must not mirror twice.
            LocalFrameCalibrationService.ReuseColorCalibration(fast, LocalColorCalibrationOutput.FullCie);
            Assert.True(fast.HasCie);
            using (LocalFlowFrameLease fullLease = full.Acquire())
            using (LocalFlowFrameLease fastLease = fast.Acquire())
            {
                float[] fullCie = new float[fullLease.CieLength / sizeof(float)];
                float[] fastCie = new float[fastLease.CieLength / sizeof(float)];
                Marshal.Copy(fullLease.CiePointer, fullCie, 0, fullCie.Length);
                Marshal.Copy(fastLease.CiePointer, fastCie, 0, fastCie.Length);
                Assert.Equal(fullCie, fastCie);
            }
            Assert.Equal(expected, Measure(fast));
            LocalFrameCalibrationService.ReuseColorCalibration(fast, LocalColorCalibrationOutput.Deferred);
            Assert.False(fast.HasCie);
            Assert.Equal(expected, Measure(fast));
            var action = new FlowEngineLib.Base.CVStartCFC("deferred-reuse");
            using var resources = action.RuntimeResources;
            action.SetCurrentFrame(full);
            using LocalFlowFrameLease upstream = full.Acquire();
            LocalCalibrationNode node = new() { AllowAcceleration = true, CalibTempName = "test" };

            using var execution = ExecuteCalibration(node, action, false);
            Assert.False(execution.Frame.HasCie);
            Assert.Empty(execution.Frame.CvCieFilePath);
            Assert.Equal(expected, Measure(execution.Frame));
            Assert.NotSame(full, execution.Frame);
            Assert.True(full.HasCie);
            Assert.Equal(flip == CVImageFlipMode.None, full.IsRawFlipApplied);
            Assert.Equal(expected, Measure(full));
            using LocalFlowFrameLease derived = execution.Frame.Acquire();
            Assert.Equal(flip == CVImageFlipMode.None, upstream.RawPointer == derived.RawPointer);
            execution.TransferFrameTo(action);
            using var reused = ExecuteCalibration(node, action, false);
            Assert.Same(execution.Frame, reused.Frame);
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.Delete(file);
        }
    }

    [Fact]
    public void FailedCorrectionOnForkPreservesPublishedPixelsAndSourceFile()
    {
        using CVCIEFile raw = RawColorCalibrationTests.CreateRaw(3, 2, 8, 1);
        using var capturePool = new LocalCameraRawBufferPool();
        using LocalFlowFrame source = CreateFrame(raw, CVImageFlipMode.None, capturePool);
        capturePool.Dispose();
        source.CvRawFilePath = "capture.cvraw";
        using LocalFlowFrameLease reader = source.Acquire();
        byte[] original = reader.CopyRawToArray();
        using LocalFlowFrame branch = source.ForkForCalibration();
        Assert.Equal(source.CvRawFilePath, branch.Metadata.SourceFilePath);
        Assert.Throws<InvalidDataException>(() => branch.ApplyCalibration("failed", 0, true, null, (input, _) =>
        {
            Assert.NotEqual(reader.RawPointer, input.RawPointer);
            Marshal.WriteByte(input.RawPointer, (byte)~original[0]);
            throw new InvalidDataException();
        }));
        Assert.Equal("capture.cvraw", source.CvRawFilePath);
        using LocalFlowFrameLease afterFailure = branch.Acquire();
        Assert.Equal(reader.RawPointer, afterFailure.RawPointer);
        Assert.Equal(original, afterFailure.CopyRawToArray());
        source.Dispose();
        Assert.Equal(original, reader.CopyRawToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreparedGeometryWritesAForkAndPublishesOnlyOnSuccess(bool mismatchedGeometry)
    {
        string shiftPath = Path.GetTempFileName(), distortionPath = Path.GetTempFileName();
        try
        {
            File.WriteAllText(shiftPath, """{"fillOffset":true,"offset":{"X":-1,"Y":2}}""");
            int mapWidth = mismatchedGeometry ? 10 : 11;
            File.WriteAllText(distortionPath, $$"""
                {"w":{{mapWidth}},"h":9,"alpha":0,"useFisheye":true,
                 "cameraMatrix":[8,0,5,0,8,4,0,0,1],"distCoeffs":[0.12,0.01,0,0]}
                """);
            DeviceCameraCalibrationFile[] files =
            [
                new("shift", CalibrationType.ColorShift, "shift", "shift.dat", shiftPath),
                new("distortion", CalibrationType.Distortion, "distortion", "distortion.dat", distortionPath)
            ];
            using var cache = new LocalCalibrationCacheManager("raw-geometry-fork");
            var plan = cache.Prepare(files, "raw-optics");
            var output = plan.OutputFor(LocalColorCalibrationOutput.FullCie);
            Assert.Equal(CalibrationOutputMode.RawOnly, output);
            using CVCIEFile raw = RawColorCalibrationTests.CreateRaw(11, 9, 16, 3);
            using LocalFlowFrame source = CreateFrame(raw, CVImageFlipMode.None);
            source.CvRawFilePath = "capture.cvraw";
            using LocalFlowFrameLease upstream = source.Acquire();
            using LocalFlowFrame branch = source.ForkForCalibration();
            byte[] original = upstream.CopyRawToArray();

            if (mismatchedGeometry)
            {
                Assert.Throws<InvalidOperationException>(() => plan.Apply(branch, output));
                using LocalFlowFrameLease failed = branch.Acquire();
                Assert.Equal(upstream.RawPointer, failed.RawPointer);
                Assert.Equal(original, failed.CopyRawToArray());
                Assert.Equal("capture.cvraw", branch.CvRawFilePath);
            }
            else
            {
                plan.Apply(branch, output);
                using LocalFlowFrame reference = CreateFrame(raw, CVImageFlipMode.None);
                plan.Apply(reference, output);
                using LocalFlowFrameLease expected = reference.Acquire();
                using LocalFlowFrameLease corrected = branch.Acquire();
                Assert.NotEqual(upstream.RawPointer, corrected.RawPointer);
                Assert.Equal(expected.CopyRawToArray(), corrected.CopyRawToArray());
                Assert.False(branch.HasCie);
                Assert.Equal(2, corrected.CalibrationProvenance!.Sources.Length);
                Assert.Empty(branch.CvRawFilePath);
            }
            Assert.Equal("capture.cvraw", source.CvRawFilePath);
            source.Dispose();
            Assert.Equal(original, upstream.CopyRawToArray());
        }
        finally
        {
            File.Delete(shiftPath);
            File.Delete(distortionPath);
        }
    }

    [Fact]
    public void PromotedCalibrationCommitsOnlyOnSuccessAndKeepsUpstreamLeasesReadable()
    {
        using CVCIEFile raw = RawColorCalibrationTests.CreateRaw(3, 2, 8, 1);
        using LocalFlowFrame source = CreateFrame(raw, CVImageFlipMode.X);
        source.MarkPrimaryBufferFlipApplied();
        source.CvRawFilePath = "original.cvraw";
        using LocalFlowFrame branch = source.ForkForCalibration();
        using LocalFlowFrameLease reader = branch.Acquire();
        byte[] original = reader.CopyRawToArray();
        byte[] promoted = original.SelectMany(value => new byte[] { 0, value }).ToArray();

        Assert.Throws<InvalidDataException>(() => branch.ApplyCalibration("failed", 0, false, null, (working, _) =>
        {
            Assert.True(working.IsRawFlipApplied);
            Assert.Equal(16, working.Metadata.SourceBpp);
            Assert.Equal(promoted, working.CopyRawToArray());
            Marshal.WriteInt16(working.RawPointer, -1);
            throw new InvalidDataException();
        }, promoteRaw8To16: true));
        Assert.Equal(8, branch.Metadata.SourceBpp);
        Assert.Equal(source.CvRawFilePath, branch.CvRawFilePath);
        using (var afterFailure = branch.Acquire()) Assert.Equal(reader.RawPointer, afterFailure.RawPointer);

        branch.ApplyCalibration("success", 0, false, null, (_, _) => default, promoteRaw8To16: true);
        using LocalFlowFrameLease result = branch.Acquire();
        Assert.Equal(16, result.Metadata.SourceBpp);
        Assert.Equal(8, result.Metadata.SourceFileBpp);
        Assert.True(result.IsRawFlipApplied);
        Assert.Empty(branch.CvRawFilePath);
        Assert.Equal(promoted, result.CopyRawToArray());
        Assert.Equal(8, reader.Metadata.SourceBpp);
        Assert.Equal(original, reader.CopyRawToArray());
        using LocalFlowFrameLease upstream = source.Acquire();
        Assert.Equal(original, upstream.CopyRawToArray());
    }

    [Fact]
    public void DeferredColorEnablesReplayForPreviouslySavedMirroredRaw()
    {
        string root = Path.Combine(Path.GetTempPath(), $"cv-deferred-mirrored-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "capture.cvraw");
            string darkPath = Path.Combine(root, "dark.dat");
            string colorPath = Path.Combine(root, "color.dat");
            File.WriteAllText(darkPath, """{"bpp":16,"Texp_x":1.0,"DarkNoiseRatio":2.0}""");
            File.WriteAllText(colorPath, ColorJson);
            DeviceCameraCalibrationFile dark = new("dark", CalibrationType.DarkNoise, "dark", "dark.dat", darkPath);
            DeviceCameraCalibrationFile color = new("color", CalibrationType.LumFourColor, "color", "color.dat", colorPath);

            using CVCIEFile raw = RawColorCalibrationTests.CreateRaw(97, 73, 16, 3);
            using LocalFlowFrame captured = CreateFrame(raw, CVImageFlipMode.X);
            using var cache = new LocalCalibrationCacheManager("deferred-mirrored-replay");
            cache.Prepare([dark], "basic").Apply(captured, CalibrationOutputMode.RawOnly);
            Assert.True(captured.IsRawFlipApplied);
            LocalFrameFileService.SaveCapture(captured, path);
            using (FileStream saved = File.OpenRead(path))
                Assert.DoesNotContain(ColorCalibrationSnapshot.PropertyKind, CVFileMetadata.ReadFromStream(saved).Keys);
            using LocalFlowFrameLease capturedPixels = captured.Acquire();
            byte[] savedPixels = capturedPixels.CopyRawToArray();

            using LocalFlowFrame deferred = captured.ForkForCalibration();
            cache.Prepare([color], "color").Apply(deferred, CalibrationOutputMode.DeferredColor);
            string expected = Measure(deferred);
            LocalFrameFileService.SaveColorParametersToInput(deferred);

            using LocalFlowFrame reopened = LocalFrameFileService.Load(path);
            ColorCalibrationSnapshot snapshot = Assert.IsType<ColorCalibrationSnapshot>(reopened.ColorCalibration);
            Assert.True(snapshot.CanReplay);
            Assert.Equal(CVImageFlipMode.X, snapshot.AppliedRawFlip);
            Assert.True(reopened.IsRawFlipApplied);
            Assert.False(reopened.HasCie);
            using LocalFlowFrameLease reopenedPixels = reopened.Acquire();
            Assert.Equal(savedPixels, reopenedPixels.CopyRawToArray());
            Assert.Equal(expected, Measure(reopened));
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(root)) File.Delete(file);
            Directory.Delete(root);
        }
    }

    [Theory]
    [InlineData(CVFileSaveMode.Synchronous)]
    [InlineData(CVFileSaveMode.MemoryOnly)]
    public void ColorMetadataIsWrittenWithoutSavingCieAndNonReplayableRawIsRejected(CVFileSaveMode saveMode)
    {
        bool cacheEnabled = CVFileReadCache.IsEnabled;
        CVFileReadCache.IsEnabled = true; // This fixture explicitly exercises the existing cache-only save contract.
        string root = Path.Combine(Path.GetTempPath(), $"cv-deferred-metadata-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "input.cvraw"), calibration = Path.Combine(root, "color.dat");
        try
        {
            using CVCIEFile raw = RawColorCalibrationTests.CreateRaw(97, 73, 16, 3);
            Assert.True(CVFileUtil.WriteCVRaw(path, raw, saveMode));

            File.WriteAllText(calibration, ColorJson);
            using LocalFlowFrame frame = LocalFrameFileService.Load(path);
            using LocalCalibrationCacheManager cache = new("deferred-metadata");
            DeviceCameraCalibrationFile file = new("color", CalibrationType.LumFourColor, "color", "color.dat", calibration);
            cache.Prepare([file], "test").Apply(frame, CalibrationOutputMode.DeferredColor);
            LocalFrameFileService.SaveColorParametersToInput(frame);
            Assert.True(CVFileUtil.Read(path, out CVCIEFile cachedRaw));
            using (cachedRaw) Assert.Equal(raw.Data, cachedRaw.Data);
            Assert.Equal(saveMode == CVFileSaveMode.Synchronous, File.Exists(path));
            Assert.Empty(frame.CvCieFilePath);
            using (LocalFlowFrame reopened = LocalFrameFileService.Load(path))
            {
                var action = new FlowEngineLib.Base.CVStartCFC("input-color");
                using var resources = action.RuntimeResources;
                reopened.MasterId = 42;
                action.SetCurrentFrame(reopened);
                LocalCalibrationRealPoiNode node = new() { AllowAcceleration = false };

                LocalFrameMetadata metadata = reopened.Metadata;
                ColorCalibrationSnapshot? color = reopened.ColorCalibration;
                using var execution = ExecuteCalibration(node, action, true);
                Assert.Same(reopened, execution.Frame);
                Assert.Same(metadata, reopened.Metadata);
                Assert.Same(color, reopened.ColorCalibration);
                Assert.False(execution.Calibrated);
                Assert.False(reopened.HasCie);
                Assert.Equal(42, reopened.MasterId);
                Assert.Equal(path, reopened.CvRawFilePath);
                Assert.Equal(Measure(frame), Measure(execution.Frame));
            }
            CameraFileTestData.WriteCalibration(path, frame.ColorCalibration!, canReplay: false);
            using LocalFlowFrame invalid = LocalFrameFileService.Load(path);
            Assert.Throws<InvalidOperationException>(() => Measure(invalid));
            using LocalFlowFrame uncalibrated = CreateFrame(raw, CVImageFlipMode.None);
            Assert.Throws<InvalidOperationException>(() => Measure(uncalibrated));
        }
        finally
        {
            CVFileReadCache.Release();
            CVFileReadCache.IsEnabled = cacheEnabled;
            foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.Delete(file);
        }
    }

    [Theory]
    [InlineData(typeof(LocalCalibrationNode), false)]
    [InlineData(typeof(LocalCalibrationRealPoiNode), true)]
    public void AccelerationUsesNodeDefaultAndPreservesExplicitSavedValues(Type type, bool expectedDefault)
    {
        var node = (LocalFlowNodeBase)Activator.CreateInstance(type)!;
        node.Create();
        var property = type.GetProperty("AllowAcceleration")!;
        Assert.Equal(expectedDefault, (bool)property.GetValue(node)!);
        node.OnLoadNode(new Dictionary<string, byte[]>());
        Assert.Equal(expectedDefault, (bool)property.GetValue(node)!);
        node.OnLoadNode(new Dictionary<string, byte[]> { ["AllowAcceleration"] = System.Text.Encoding.UTF8.GetBytes("True"), ["SaveFiles"] = System.Text.Encoding.UTF8.GetBytes("True") });
        Assert.True((bool)property.GetValue(node)!);
        Assert.Null(type.GetProperty("SaveFiles"));
        Assert.Contains("AllowAcceleration", System.Text.Encoding.UTF8.GetString(node.GetSaveData()));
        node.OnLoadNode(new Dictionary<string, byte[]> { ["AllowAcceleration"] = System.Text.Encoding.UTF8.GetBytes("False") });
        Assert.False((bool)property.GetValue(node)!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("True")]
    [InlineData("False")]
    public void LocalCameraIgnoresLegacyAccelerationOption(string? savedAcceleration)
    {
        var node = new LocalCameraNode();
        node.Create();
        var saved = new Dictionary<string, byte[]> { ["SaveFiles"] = System.Text.Encoding.UTF8.GetBytes("False") };
        if (savedAcceleration != null) saved["AllowAcceleration"] = System.Text.Encoding.UTF8.GetBytes(savedAcceleration);
        node.OnLoadNode(saved);
        Assert.False(node.SaveFiles);
        Assert.DoesNotContain("AllowAcceleration", System.Text.Encoding.UTF8.GetString(node.GetSaveData()));
    }

    [Theory]
    [InlineData(typeof(LocalCalibrationNode), false)]
    [InlineData(typeof(LocalCalibrationRealPoiNode), true)]
    public void InMemoryCieInputIsReusedWhenAccelerationIsEnabled(Type type, bool useInputColor)
    {
        using var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
            { Width = 1, Height = 1, Channels = 3, PrimaryBufferKind = LocalFrameBufferKind.CvCie }, 0, 12);
        var action = new FlowEngineLib.Base.CVStartCFC("legacy-cie");
        using var resources = action.RuntimeResources;
        action.SetCurrentFrame(frame);
        var node = (LocalCalibrationNodeBase)Activator.CreateInstance(type)!;
        node.AllowAcceleration = true;

        using var execution = ExecuteCalibration(node, action, useInputColor);
        Assert.Same(frame, execution.Frame);
        Assert.True(frame.HasCie);
        Assert.False(frame.HasRaw);
    }

    [Fact]
    public void CalibrationRealPoiRejectsCvcieFileEvenWhenAlreadyLoaded()
    {
        string path = Path.Combine(Path.GetTempPath(), $"cv-cie-{Guid.NewGuid():N}.CVCIE");
        try
        {
            Assert.True(CVFileUtil.WriteCIEFile(path, new byte[12], 1, 1, 32, 3));
            using LocalFlowFrame frame = LocalFrameFileService.Load(path);
            var action = new FlowEngineLib.Base.CVStartCFC("file-cie");
            using var resources = action.RuntimeResources;
            action.SetCurrentFrame(frame);

            using var calibration = ExecuteCalibration(new LocalCalibrationNode(), action, false);
            Assert.Same(frame, calibration.Frame);

            var error = Assert.Throws<TargetInvocationException>(() => ExecuteCalibration(new LocalCalibrationRealPoiNode(), action, useInputColor: true));
            Assert.Contains("CVRAW", Assert.IsType<NotSupportedException>(error.InnerException).Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static readonly MethodInfo ExecuteCalibrationCore = typeof(LocalCalibrationNodeBase)
        .GetMethod("ExecuteCalibrationCore", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static FlowCalibrationExecution ExecuteCalibration(LocalCalibrationNodeBase node, FlowEngineLib.Base.CVStartCFC action, bool useInputColor)
        => (FlowCalibrationExecution)ExecuteCalibrationCore.Invoke(node, [action, useInputColor, null, node is LocalCalibrationRealPoiNode])!;

    private static LocalFlowFrame CreateFrame(CVCIEFile raw, CVImageFlipMode flip, LocalCameraRawBufferPool? capturePool = null)
    {
        LocalFlowFrame frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
        {
            Width = raw.Cols, Height = raw.Rows, SourceBpp = raw.Bpp, Channels = raw.Channels,
            Exposure = raw.Exp, PrimaryBufferKind = LocalFrameBufferKind.CvRaw, FlipMode = flip
        }, raw.Data.Length, 0, capturePool);
        using LocalFlowFrameLease lease = frame.Acquire();
        Marshal.Copy(raw.Data, 0, lease.RawPointer, raw.Data.Length);
        return frame;
    }

    private static string Measure(LocalFlowFrame frame)
    {
        PoiParam poi = new() { Name = "test" };
        poi.PoiPoints.Add(new PoiPoint { Id = 1, PointType = PoiShape.Point, PixX = 0, PixY = 0 });
        poi.PoiPoints.Add(new PoiPoint { Id = 2, PointType = PoiShape.Circle, PixX = 10, PixY = 12, PixWidth = 9, PixHeight = 9 });
        poi.PoiPoints.Add(new PoiPoint { Id = 3, PointType = PoiShape.Rect, PixX = 96, PixY = 72, PixWidth = 7, PixHeight = 5 });
        using LocalFlowFrameLease lease = frame.Acquire();
        return JsonConvert.SerializeObject(LocalPoiCalculator.Calculate(lease, poi).Points);
    }
}
