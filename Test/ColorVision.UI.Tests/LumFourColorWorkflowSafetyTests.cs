using ColorVision.Engine.Media;
using ColorVision.ImageEditor.Draw;
using ColorVision.Engine.Services.PhyCameras.Group;
using ColorVision.Engine.Services.Types;
using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.PhyCameras.Calibration;
using ColorVision.Engine.Services.POI;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.POI;
using System.IO;
using ColorVision.FileIO;
using Newtonsoft.Json.Linq;
using System.Windows;
using System.Windows.Media;

namespace ColorVision.UI.Tests;

public sealed class LumFourColorWorkflowSafetyTests
{
    [Fact]
    public void SavedCalibrationChoicesSurviveSerializationAndNeverSelectAReplacementByNameOrIndex()
    {
        WpfTestHost.Invoke(() =>
        {
            var calibration = new TemplateModel<CalibrationParam>("ND10", new CalibrationParam { Id = 18 });
            var poi = new TemplateModel<PoiParam>("Center", new PoiParam { Id = -8 });
            var settings = new LumFourColorPoiOptions
            {
                UseRectangle = true,
                LastSelection = new("Camera1", "Physical1", "SP100", CalibrationTemplateChoice.From(calibration),
                    "example.dat", CalibrationTemplateChoice.From(poi)),
            };
            var restored = JObject.FromObject(settings).ToObject<LumFourColorPoiOptions>()!;
            Assert.Equal(settings.LastSelection, restored.LastSelection);
            Assert.True(restored.UseRectangle);
            var replacement = new TemplateModel<PoiParam>("Center", new PoiParam { Id = 8 });
            var choice = restored.LastSelection!.PoiTemplate!;
            Assert.Same(poi, choice.Find(new[] { replacement, poi }));
            Assert.Null(choice.Find(new[] { replacement }));
            poi.Key = "Corner";
            Assert.Null(choice.Find(new[] { poi }));
        });
    }

    [Fact]
    public void ManualPoiReuseRequiresSameCameraSourceAndImageSize()
    {
        var settings = new LumFourColorPoiOptions
        {
            LastRegion = new("Camera1", "Physical1", "original.dat", 640, 480, new(320, 240, 40, 40, PoiMeasurementShape.Circle))
        };
        var region = JObject.FromObject(settings).ToObject<LumFourColorPoiOptions>()!.LastRegion!;
        Assert.Equal(settings.LastRegion, region);
        Assert.True(region.Matches("Camera1", "Physical1", "original.dat"));
        Assert.False(region.Matches("Camera2", "Physical1", "original.dat"));
        Assert.False(region.Matches("Camera1", "Physical2", "original.dat"));
        Assert.False(region.Matches("Camera1", "Physical1", "other.dat"));
        Assert.True(region.Fits(640, 480));
        Assert.False(region.Fits(1280, 960));
        Assert.False((region with { Point = region.Point with { X = 0 } }).Fits(640, 480));
    }

    [Theory]
    [InlineData(29.9, true)]
    [InlineData(30, false)]
    [InlineData(95, false)]
    [InlineData(95.1, true)]
    public void IpUsesTheDocumentedInclusiveThirtyToNinetyFivePercentRange(double percent, bool warning)
    {
        Assert.Equal(warning, LumFourColorDataChecks.SpectrumWarning(percent * 65535 / 100) != null);
    }

    [Fact]
    public void MissingIpIsUnverifiedAndImpossiblePeakAdIsRejected()
    {
        Assert.NotNull(LumFourColorDataChecks.SpectrumWarning(null));
        foreach (double invalid in new[] { -1d, 65536d, double.NaN, double.PositiveInfinity })
            Assert.Throws<InvalidOperationException>(() => LumFourColorDataChecks.SpectrumWarning(invalid));
    }

    [Fact]
    public void SpectrumCapturePreservesRawValuesQualityAndSourceMetadata()
    {
        var source = new SpectrumColorMeasurement(71, DateTimeOffset.UnixEpoch, -3, -0.2, -0.4,
            new[] { new SpectrumValuePoint(380, -0.1), new SpectrumValuePoint(381, 0.4) })
        { PeakAd = 32767.5, IntegrationTime = 100, NdPort = 2, DeviceCode = "SP-Test" };
        var sample = new LumFourColorCalibrationSample(LumFourColorCorrectionTarget.Red);
        sample.SetSpectrumMeasurement(LumFourColorSpectrumCapture.FromMeasurement(source));
        Assert.Equal(-3, sample.ReferenceY);
        Assert.Equal(-0.1, sample.Spectrum[0].Value);
        Assert.Equal(50, sample.SpectrumIpPercent);
        Assert.Equal(100, sample.SpectrumIntegrationTime);
        Assert.Equal(2, sample.SpectrumNdPort);
        Assert.Equal("SP-Test", sample.SpectrumSource);
        Assert.Equal(DateTimeOffset.UnixEpoch, sample.SpectrumCapturedAt);
        sample.SetSpectrumMeasurement(LumFourColorSpectrumCapture.FromMeasurement(source with { CapturedAt = default }));
        Assert.Null(sample.SpectrumCapturedAt);
        Assert.Contains(sample.GetWarnings("source"), warning => warning.Contains("采集时间", StringComparison.Ordinal));
    }

    [Fact]
    public void SampleOverviewDistinguishesReviewFromMissingOrManuallyEditedMeasurements()
    {
        var sample = new LumFourColorCalibrationSample(LumFourColorCorrectionTarget.Red);
        string noImage = sample.CameraState;
        sample.SetFrame(Frame("source"), null!);
        Assert.NotEqual(noImage, sample.CameraState);
        Assert.Contains("POI", sample.CameraState);

        FillSample(sample, "source", 42);
        Assert.Contains("Y", sample.CameraState);
        Assert.Contains("Y", sample.SpectrumState);
        foreach (var capture in new[] { Spectrum(1) with { PeakAd = 64000 }, Spectrum(2) with { PeakAd = null }, Spectrum(3) with { CapturedAt = default } })
        {
            sample.SetSpectrumMeasurement(capture);
            Assert.True(sample.IsComplete);
            Assert.Equal(EngineLocalization.Get("光谱 · 待复核"), sample.SpectrumState);
            sample.ReferenceYInput = "7";
            Assert.Equal(EngineLocalization.Get("光谱 · 手动"), sample.SpectrumState);
            sample.RestoreReference();
            Assert.Equal(EngineLocalization.Get("光谱 · 待复核"), sample.SpectrumState);
        }
    }

    [Fact]
    public void InvalidReplacementNeverLeavesThePreviousSpectrumUsable()
    {
        var sample = new LumFourColorCalibrationSample(LumFourColorCorrectionTarget.Red);
        sample.SetSpectrumMeasurement(Spectrum(1));
        Assert.Throws<InvalidOperationException>(() => sample.SetSpectrumMeasurement(Spectrum(2) with
        { Measurement = new ColorCorrectionYxy(1, 0.2, 0) }));
        Assert.False(sample.HasSpectrumMeasurement);
        Assert.Null(sample.SpectrumResultId);
        Assert.Empty(sample.Spectrum);

        sample.SetSpectrumMeasurement(Spectrum(1));
        Assert.Throws<InvalidOperationException>(() => sample.SetSpectrumMeasurement(Spectrum(2) with
        { Spectrum = new[] { new ColorCorrectionSpectrumPoint(380, 1), new ColorCorrectionSpectrumPoint(380, 2) } }));
        Assert.False(sample.HasSpectrumMeasurement);
    }

    [Fact]
    public void SpectrumPointsAreCopiedAndFiniteNegativeCameraDataSurvives()
    {
        var points = new[] { new ColorCorrectionSpectrumPoint(380, -0.01) };
        var sample = new LumFourColorCalibrationSample(LumFourColorCorrectionTarget.SinglePoint);
        sample.SetSpectrumMeasurement(Spectrum(1) with { Spectrum = points });
        points[0] = new ColorCorrectionSpectrumPoint(380, double.NaN);
        sample.SetCameraMeasurement(new(0, 0, 1, 1, PoiMeasurementShape.Rect), new(-1, -2, -3, -0.25f, -0.5f, 0, 0, 0, 0));
        Assert.Equal(-0.01, sample.Spectrum[0].Value);
        Assert.Equal(-2, sample.CreateMeasurement().Camera.Y);
        Assert.Throws<InvalidOperationException>(() => sample.SetCameraMeasurement(new(0, 0, 1, 1, PoiMeasurementShape.Rect), new(1, 2, 3, 0.2f, 0, 0, 0, 0, 0)));
        Assert.False(sample.HasCameraMeasurement);
    }

    [Fact]
    public void ImportedImagesAndMismatchedCalibrationAreNeverReportedAsVerified()
    {
        var sample = new LumFourColorCalibrationSample(LumFourColorCorrectionTarget.SinglePoint);
        sample.SetSpectrumMeasurement(Spectrum(1));
        sample.SetFrame(Frame(null), null!);
        Assert.Single(sample.GetWarnings("current"));
        sample.SetFrame(Frame("different"), null!);
        Assert.Single(sample.GetWarnings("current"));
        sample.SetFrame(Frame("current"), null!);
        Assert.Empty(sample.GetWarnings("current"));
    }

    [Fact]
    public void DifferentColorBlocksCannotReuseOneSpectrumResult()
    {
        var session = new LumFourColorCalibrationSession();
        session.SetMode(LumFourColorCorrectionMode.MatlabRgbw);
        foreach (var sample in session.Samples)
            FillSample(sample, "source", 123);
        Assert.Contains("同一条光谱", Assert.Throws<InvalidOperationException>(() => session.Calculate(Identity())).Message);
    }

    [Fact]
    public void SavingProtectsSourceAndDetectsEditsEvenWhenLengthAndTimestampAreUnchanged()
    {
        string original = Path.GetTempFileName(), destination = Path.GetTempFileName();
        try
        {
            WriteSource(original);
            var snapshot = LumFourColorSourceSnapshot.Load(original);
            string originalText = File.ReadAllText(original);
            Assert.Throws<InvalidOperationException>(() => snapshot.SaveCopy(original, Identity()));
            Assert.Equal(originalText, File.ReadAllText(original));
            snapshot.SaveCopy(destination, Identity());
            Assert.True(CVRawManualCieCalculator.TryLoadLumFourColorCalibrationDefaults(destination, out _, out _));
            string saved = File.ReadAllText(destination);
            var stamp = File.GetLastWriteTimeUtc(original);
            File.WriteAllText(original, originalText.Replace("\"a\": 1.0", "\"a\": 2.0"));
            Assert.NotEqual(originalText, File.ReadAllText(original));
            File.SetLastWriteTimeUtc(original, stamp);
            Assert.Throws<InvalidOperationException>(() => snapshot.SaveCopy(destination, Identity()));
            Assert.Equal(saved, File.ReadAllText(destination));
        }
        finally { File.Delete(original); File.Delete(destination); }
    }

    [Fact]
    public void ManualReferenceWithoutInstrumentOrWaveformCanCalculate()
    {
        var session = new LumFourColorCalibrationSession();
        session.SetMode(LumFourColorCorrectionMode.SinglePoint);
        var sample = session.Samples[0];
        sample.SetCameraMeasurement(new(0, 0, 1, 1, PoiMeasurementShape.Rect), new(1, 2, 3, 0.2f, 0.3f, 0, 0, 0, 0));
        sample.ReferenceYInput = "4";
        sample.ReferenceCieXInput = sample.CameraCieX!.Value.ToString("G17", System.Globalization.CultureInfo.CurrentCulture);
        Assert.False(sample.HasSpectrumMeasurement);
        sample.ReferenceCieYInput = sample.CameraCieY!.Value.ToString("G17", System.Globalization.CultureInfo.CurrentCulture);
        Assert.True(session.IsComplete);
        Assert.True(sample.IsReferenceEdited);
        Assert.Null(sample.SpectrumResultId);
        Assert.Null(sample.SpectrumPeakAd);
        Assert.False(sample.CanRestoreReference);
        Assert.Empty(sample.Spectrum);
        Assert.Null(sample.CreateMeasurement().Spectrum);
        Assert.Contains(sample.GetWarnings("source"), warning => warning.Contains("手动"));
        var corrected = session.Calculate(Identity());
        Assert.Equal(2, corrected.A);
        Assert.Equal(2, corrected.E);
        Assert.Equal(2, corrected.I);
    }

    [Fact]
    public void EditingReferenceRetainsOriginalRecordAndCanRestoreOrReacquire()
    {
        var sample = new LumFourColorCalibrationSample(LumFourColorCorrectionTarget.Red);
        FillSample(sample, "source", 42);
        var original = sample.Spectrum;
        sample.ReferenceYInput = "-2";
        Assert.True(sample.HasSpectrumMeasurement);
        Assert.True(sample.IsReferenceEdited);
        Assert.True(sample.CanRestoreReference);
        Assert.Equal(-2, sample.ReferenceY);
        Assert.Equal(42, sample.SpectrumResultId);
        Assert.Same(original, sample.Spectrum);
        Assert.Equal(32767.5, sample.SpectrumPeakAd);
        Assert.Contains("手动", sample.SpectrumQuality);
        Assert.DoesNotContain("合格", sample.SpectrumState);
        Assert.Null(sample.CreateMeasurement().Spectrum);
        sample.ReferenceCieYInput = "0";
        Assert.False(sample.HasSpectrumMeasurement);
        Assert.Null(sample.ReferenceY);
        Assert.Contains("不能为 0", sample.ReferenceInputError);
        sample.RestoreReference();
        Assert.False(sample.IsReferenceEdited);
        Assert.False(sample.CanRestoreReference);
        Assert.True(sample.HasSpectrumMeasurement);
        Assert.Equal(2, sample.ReferenceY);
        Assert.Equal(0.3, sample.ReferenceCieY);
        Assert.Same(original, sample.CreateMeasurement().Spectrum);
        Assert.Empty(sample.GetWarnings("source"));
        sample.ReferenceYInput = "7";
        sample.SetSpectrumMeasurement(Spectrum(43));
        Assert.False(sample.IsReferenceEdited);
        Assert.Equal("2", sample.ReferenceYInput);
        Assert.Equal(43, sample.SpectrumResultId);
        sample.ReferenceYInput = "9";
        sample.ClearSpectrum();
        Assert.False(sample.IsReferenceEdited);
        Assert.False(sample.CanRestoreReference);
        Assert.Equal("", sample.ReferenceYInput);
        sample.RestoreReference();
        Assert.False(sample.HasSpectrumMeasurement);
    }

    [Fact]
    public void ManuallyOverriddenReferencesDoNotReuseOriginalWaveformsOrBlockOnOriginalIds()
    {
        var session = new LumFourColorCalibrationSession();
        session.SetMode(LumFourColorCorrectionMode.MatlabRgbw);
        var colors = new[] { (2f, 0.6f, 0.3f), (3f, 0.25f, 0.6f), (1f, 0.15f, 0.06f), (4f, 0.3f, 0.3f) };
        for (int i = 0; i < session.Samples.Count; i++)
        {
            var sample = session.Samples[i];
            FillSample(sample, "source", 42);
            var (y, x, cy) = colors[i];
            sample.SetCameraMeasurement(new(0, 0, 1, 1, PoiMeasurementShape.Rect), new(1, y, 3, x, cy, 0, 0, 0, 0));
            sample.ReferenceYInput = ((double)y).ToString("R");
            sample.ReferenceCieXInput = ((double)x).ToString("R");
            sample.ReferenceCieYInput = ((double)cy).ToString("R");
            Assert.True(sample.IsReferenceEdited);
            Assert.Null(sample.CreateMeasurement().Spectrum);
        }
        Assert.True(session.IsComplete);
        var result = session.Calculate(Identity());
        Assert.Equal(1, result.A, 10);
        Assert.Equal(1, result.E, 10);
        Assert.Equal(1, result.I, 10);
    }

    [Theory]
    [InlineData("NaN", "0.2", "0.3")]
    [InlineData("2", "bad", "0.3")]
    [InlineData("2", "0.2", "")]
    [InlineData("2", "0.2", "0")]
    [InlineData("1e308", "1e308", "0.3")]
    public void InvalidManualReferenceCannotReuseAcquiredValues(string y, string x, string chromaY)
    {
        var sample = new LumFourColorCalibrationSample(LumFourColorCorrectionTarget.Red);
        FillSample(sample, "source", 42);
        sample.ReferenceYInput = y;
        sample.ReferenceCieXInput = x;
        sample.ReferenceCieYInput = chromaY;
        Assert.True(sample.IsReferenceEdited);
        Assert.False(sample.IsComplete);
        Assert.False(sample.HasSpectrumMeasurement);
        Assert.False(string.IsNullOrWhiteSpace(sample.ReferenceInputError));
        Assert.Throws<InvalidOperationException>(() => sample.CreateMeasurement());
    }

    [Fact]
    public void ExcelPasteIsAtomicSupportsPartialRectanglesAndRoundTripsHeaders()
    {
        var rows = new[] { new CorrectionMeasurementRow { Target = "R", CameraY = "old" }, new CorrectionMeasurementRow { Target = "G" } };
        Assert.Throws<InvalidOperationException>(() => LumFourColorMeasurementClipboard.Paste(rows, "1\t0.2\t0.3\n2\tNaN\t0.3", 0, 1));
        Assert.Equal("old", rows[0].CameraY);
        LumFourColorMeasurementClipboard.Paste(rows, "-2\t2e-1\t0.3\n3\t0.25\t0.35", 0, 1);
        Assert.Equal("-2", rows[0].CameraY);
        Assert.Equal("0.35", rows[1].CameraYChromaticity);
        LumFourColorMeasurementClipboard.Paste(rows, "4\t0.2\t0.3\n5\t0.25\t0.35", 0, 4);
        string copied = LumFourColorMeasurementClipboard.CopyAll(rows);
        var restored = new[] { new CorrectionMeasurementRow { Target = "R" }, new CorrectionMeasurementRow { Target = "G" } };
        LumFourColorMeasurementClipboard.Paste(restored, copied + "\r\n", 0, 0);
        Assert.Equal(copied, LumFourColorMeasurementClipboard.CopyAll(restored));
        Assert.Throws<InvalidOperationException>(() => LumFourColorMeasurementClipboard.Paste(rows, "G\t1\t2\t3\t4\t5\t6", 0, 0));
        Assert.Throws<InvalidOperationException>(() => LumFourColorMeasurementClipboard.Paste(rows, "1\t2\n3", 0, 1));
        Assert.Throws<InvalidOperationException>(() => LumFourColorMeasurementClipboard.Paste(rows, "1\t2", 0, 6));
        Assert.Throws<InvalidOperationException>(() => LumFourColorMeasurementClipboard.Paste(rows, "1\n2\n3", 0, 1));
        Assert.Equal(copied, LumFourColorMeasurementClipboard.CopyAll(rows));
    }

    [Fact]
    public void TemplateReferencesSelectTheConfiguredFileAndNeverFallBackToGroupDefault()
    {
        WpfTestHost.Invoke(() =>
        {
            var slot = CalibrationSlotDefinitions.ByKey["LumFourColor"];
            var template = new CalibrationParam();
            template.Color.LumFourColor.FilePath = "custom.dat";
            var groupDefault = new CalibrationResource(new SysResourceModel { Id = 900001, Name = "group-default.dat", Type = (int)ServiceTypes.LumFourColor });
            var wrongType = new CalibrationResource(new SysResourceModel { Id = 900002, Name = "custom.dat", Type = (int)ServiceTypes.DarkNoise });
            var configured = new CalibrationResource(new SysResourceModel { Id = 900003, Name = "custom.dat", Type = (int)ServiceTypes.LumFourColor });
            var resources = new[] { groupDefault, wrongType, configured };
            try
            {
                Assert.Same(configured, slot.FindTemplateResource(template, resources));
                template.Color.LumFourColor.FilePath = "missing.dat";
                Assert.Null(slot.FindTemplateResource(template, resources));
                template.Color.LumFourColor.FilePath = "";
                Assert.Null(slot.FindTemplateResource(template, resources));
            }
            finally { foreach (var resource in resources) CalibrationResource.CalibrationResources.Remove(resource); }
        });
    }

    [Fact]
    public void RoiUsesImageCoordinatesAndRawValuesAndRejectsOutOfBounds()
    {
        WpfTestHost.Invoke(() =>
        {
            var rect = new RectangleTextProperties { Rect = new Rect(6, 4, 4, 6) };
            var point = LumFourColorPoiEditor.GetMeasurementPoint(rect, 20, 16);
            Assert.Equal(new PoiMeasurementPoint(8, 7, 4, 6, PoiMeasurementShape.Rect), point);
            var floats = new float[20 * 16 * 3];
            for (int i = 0; i < 320; i++) { floats[i] = -2; floats[320 + i] = 1; floats[640 + i] = 3; }
            // Native POI includes pixel centers on both rectangle borders.
            for (int y = 4; y <= 10; y++) for (int x = 6; x <= 10; x++) floats[320 + y * 20 + x] = 10;
            var frame = new LumFourColorCieCapture(new byte[floats.Length * sizeof(float)], 20, 16, 32, 3, 1, [10f, 10f, 10f]);
            Buffer.BlockCopy(floats, 0, frame.Data, 0, frame.Data.Length);
            var result = LumFourColorCieService.Measure(frame, point);
            Assert.Equal(10, result.Y);
            Assert.Equal(-2, result.X);
            var circle = new CircleTextProperties { Center = new Point(8, 7), Radius = 2 };
            var round = LumFourColorPoiEditor.GetMeasurementPoint(circle, 20, 16);
            Assert.Equal(new PoiMeasurementPoint(8, 7, 4, 4, PoiMeasurementShape.Circle), round);
            Assert.Equal(-2, LumFourColorCieService.Measure(frame, round).X);
            circle.Center = new Point(0, 0);
            Assert.Throws<InvalidOperationException>(() => LumFourColorPoiEditor.GetMeasurementPoint(circle, 20, 16));
            Assert.Throws<InvalidOperationException>(() => LumFourColorPoiEditor.GetMeasurementPoint(new RectangleTextProperties { Rect = new Rect(19, 15, 2, 2) }, 20, 16));
        });
    }

    [Fact]
    public void SixManualValuesCanCalculateWithoutImageAndRestoreExactPoiMeasurement()
    {
        var sample = new LumFourColorCalibrationSample(LumFourColorCorrectionTarget.SinglePoint);
        sample.CameraYInput = "2"; sample.CameraCieXInput = "0.2"; sample.CameraCieYInput = "0.3";
        sample.ReferenceYInput = "4"; sample.ReferenceCieXInput = "0.2"; sample.ReferenceCieYInput = "0.3";
        Assert.True(sample.IsComplete);
        Assert.Null(sample.Frame);
        Assert.Equal(2, LumFourColorCorrectionCalculator.CorrectSinglePoint(Identity(), sample.CreateMeasurement()).A, 10);
        Assert.Contains(sample.GetWarnings("hash"), message => message.Contains("相机 Y / x / y"));
        sample.CameraCieYInput = "0";
        Assert.False(sample.HasCameraMeasurement);
        Assert.Null(sample.CameraX);
        Assert.True(sample.HasSpectrumMeasurement);
        Assert.Throws<InvalidOperationException>(() => sample.CreateMeasurement());
        sample.CameraCieYInput = "-0.3";
        Assert.True(sample.HasCameraMeasurement);
        Assert.True(sample.CameraX < 0);

        var poi = new PoiMeasurementPoint(4, 4, 2, 2, PoiMeasurementShape.Circle);
        var raw = new PoiMeasurementResult(-1, 2, -3, -.25f, -.5f, 0, 0, 0, 0);
        sample.SetCameraMeasurement(poi, raw);
        sample.CameraYInput = "7";
        Assert.Equal(poi, sample.Poi);
        Assert.True(sample.CanRestoreCamera);
        sample.RestoreCamera();
        Assert.Equal(raw.X, sample.CameraX); Assert.Equal(raw.Z, sample.CameraZ);
        Assert.False(sample.IsCameraEdited);
        sample.CameraYInput = "NaN";
        Assert.False(sample.HasCameraMeasurement);
        sample.ClearCameraMeasurement();
        Assert.False(sample.CanRestoreCamera);
        Assert.Equal("", sample.CameraYInput);
    }

    [Fact]
    public void PoiTemplateUsesFirstPointAndRejectsWrongSizeOrUnsupportedFirstShape()
    {
        var template = new PoiParam { Width = 20, Height = 16 };
        template.PoiPoints.Add(new PoiPoint { PointType = PoiShape.Circle, PixX = 10, PixY = 8, PixWidth = 4 });
        template.PoiPoints.Add(new PoiPoint { PointType = PoiShape.Rect, PixX = 5, PixY = 5, PixWidth = 2, PixHeight = 2 });
        Assert.Equal(new PoiMeasurementPoint(10, 8, 4, 4, PoiMeasurementShape.Circle), LumFourColorPoiEditor.GetTemplatePoint(template, 20, 16));
        Assert.Throws<InvalidOperationException>(() => LumFourColorPoiEditor.GetTemplatePoint(template, 40, 32));
        template.PoiPoints[0].PointType = PoiShape.LeftTopRect;
        template.PoiPoints[0].PixHeight = 2;
        Assert.Equal(new PoiMeasurementPoint(12, 9, 4, 2, PoiMeasurementShape.Rect), LumFourColorPoiEditor.GetTemplatePoint(template, 20, 16));
        template.PoiPoints[0].PixX = 19;
        Assert.Throws<InvalidOperationException>(() => LumFourColorPoiEditor.GetTemplatePoint(template, 20, 16));
        template.PoiPoints[0].PointType = PoiShape.Point;
        Assert.Throws<InvalidOperationException>(() => LumFourColorPoiEditor.GetTemplatePoint(template, 20, 16));
    }

    [Fact]
    public void LuminanceCorrectionOnlyReplacesCoefficientA()
    {
        const string original = """{"a":2,"bpp":16,"Texp_x":12.5,"b":0,"device":{"capturedAt":"2026-01-01T12:00:00+08:00"}}""";
        string path = Path.GetTempFileName();
        string? backup = null;
        try
        {
            File.WriteAllText(path, original);
            var source = LumFourColorSourceSnapshot.Load(path, luminanceOnly: true);
            Assert.Throws<InvalidOperationException>(() => LumFourColorCorrectionCalculator.CorrectLuminance(source.Config.A, 0, 135));
            double corrected = LumFourColorCorrectionCalculator.CorrectLuminance(source.Config.A, 90, 135);
            Assert.Equal(3, corrected);
            backup = source.ReplaceOriginal(new CVRawManualCieConfig { A = corrected });
            Assert.Equal(original, File.ReadAllText(backup));
            JObject expected = JObject.Parse(original);
            expected["a"] = 3.0;
            Assert.True(JToken.DeepEquals(expected, JObject.Parse(File.ReadAllText(path))));
        }
        finally
        {
            File.Delete(path);
            if (backup != null) File.Delete(backup);
        }
    }

    [Fact]
    public void SessionRejectsUnknownModeAndIncompleteRgbwCollection()
    {
        var session = new LumFourColorCalibrationSession();
        session.SetMode(LumFourColorCorrectionMode.MatlabRgbw);
        Assert.Throws<ArgumentOutOfRangeException>(() => session.SetMode((LumFourColorCorrectionMode)2));
        Assert.Equal(4, session.Samples.Count);
        session.Samples.RemoveAt(3);
        int id = 0;
        foreach (var sample in session.Samples) FillSample(sample, "hash", ++id);
        Assert.False(session.IsComplete);
        Assert.Throws<InvalidOperationException>(() => session.Calculate(Identity()));
    }

    [Fact]
    public void RecentImagesRequireSuccessfulOwnedCapturesAndReplayableXyz()
    {
        string rawPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".cvraw");
        try
        {
            using var raw = new CVCIEFile { Version = 1, FileExtType = CVType.Raw, Cols = 1, Rows = 1, Bpp = 16, Channels = 3, Exp = [1, 1, 1], Data = [1, 0, 2, 0, 3, 0] };
            Assert.True(CVFileUtil.WriteCVRaw(rawPath, raw));
            var row = new LumFourColorRecentImage(1, "A", DateTime.Now, rawPath, 0);
            Assert.Contains("当前相机", Assert.Throws<InvalidOperationException>(() => LumFourColorRecentImages.Load(row, "B")).Message);
            Assert.Contains("拍摄失败", Assert.Throws<InvalidOperationException>(() => LumFourColorRecentImages.Load(row with { ResultCode = 1 }, "A")).Message);
            Assert.Contains("XYZ", Assert.Throws<InvalidOperationException>(() => LumFourColorRecentImages.Load(row, "A")).Message);
            var snapshot = new ColorCalibrationSnapshot
            {
                Width = 1, Height = 1, RawBpp = 16, Channels = 3,
                Coefficients = [2, 0, 0, 0, -3, 0, 0, 0, 4], Exposure = [1, 1, 1]
            };
            CameraFileTestData.WriteCalibration(rawPath, snapshot, canReplay: true);
            byte[] original = File.ReadAllBytes(rawPath);
            var calibrated = LumFourColorRecentImages.Load(row, "A");
            Assert.Equal(32, calibrated.BitsPerChannel);
            Assert.Equal(new[] { 6f, -6f, 4f }, Enumerable.Range(0, 3).Select(channel => BitConverter.ToSingle(calibrated.Data, channel * sizeof(float))));
            Assert.Null(calibrated.CalibrationHash);
            var preview = LumFourColorCieService.Render(calibrated);
            Assert.Equal(PixelFormats.Rgb48, preview.Format);
            byte[] previewPixels = new byte[6];
            preview.CopyPixels(previewPixels, 6, 0);
            Assert.Equal(new byte[] { 3, 0, 2, 0, 1, 0 }, previewPixels);
            Assert.Equal(original, File.ReadAllBytes(rawPath));
            CameraFileTestData.WriteCalibration(rawPath, snapshot, canReplay: false);
            Assert.Contains("XYZ", Assert.Throws<InvalidOperationException>(() => LumFourColorRecentImages.Load(row, "A")).Message);
            var items = LumFourColorRecentImages.CreateList([new MeasureResultImgModel { Id = 1, DeviceCode = "A", FileUrl = "preview.png", RawFile = "result.cvcie" }], "A");
            Assert.Equal("result.cvcie", Assert.Single(items).FilePath);
            Assert.Empty(LumFourColorRecentImages.CreateList([new MeasureResultImgModel { DeviceCode = "B" }], "A"));
        }
        finally { File.Delete(rawPath); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CiePreviewUsesAssociatedOriginalOrYAndPreservesMeasurementData(bool hasOriginal)
    {
        WpfTestHost.Invoke(() =>
        {
            string ciePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".cvcie");
            string rawPath = Path.ChangeExtension(ciePath, ".cvraw");
            float[] xyz = [100, 200, 10, 30, 500, 600];
            byte[] data = new byte[xyz.Length * sizeof(float)];
            Buffer.BlockCopy(xyz, 0, data, 0, data.Length);
            byte[] rawPixels = [1, 25, 250, 180, 20, 5];
            try
            {
                using var cie = new CVCIEFile { Version = 1, Cols = 2, Rows = 1, Bpp = 32, Channels = 3,
                    Gain = 1, Exp = [1, 1, 1], Data = data, SrcFileName = rawPath };
                Assert.True(CVFileUtil.WriteCIEFile(ciePath, cie));
                if (hasOriginal)
                {
                    using var raw = new CVCIEFile { Version = 1, FileExtType = CVType.Raw, Cols = 2, Rows = 1,
                        Bpp = 8, Channels = 3, Gain = 1, Exp = [1, 1, 1], Data = rawPixels };
                    Assert.True(CVFileUtil.WriteCVRaw(rawPath, raw));
                }

                var frame = LumFourColorCieService.Load(ciePath);
                var preview = LumFourColorCieService.Render(frame);
                Assert.Equal(hasOriginal ? PixelFormats.Bgr24 : PixelFormats.Gray8, preview.Format);
                byte[] pixels = new byte[hasOriginal ? 6 : 2];
                preview.CopyPixels(pixels, pixels.Length, 0);
                Assert.Equal(hasOriginal ? rawPixels : new byte[] { 0, 255 }, pixels);
                Assert.True(preview.IsFrozen);
                Assert.Equal(data, frame.Data);
                var measurement = LumFourColorCieService.Measure(frame, new(0, 0, 1, 1, PoiMeasurementShape.Rect));
                Assert.Equal(100, measurement.X);
                Assert.Equal(10, measurement.Y);
                Assert.Equal(500, measurement.Z);
                Assert.Equal(data, frame.Data);
            }
            finally
            {
                File.Delete(ciePath);
                File.Delete(rawPath);
            }
        });
    }

    private static CVRawManualCieConfig Identity() => new() { Gain_x = 1, Gain_y = 1, Gain_z = 1, A = 1, E = 1, I = 1, B = 0, C = 0, D = 0, F = 0, G = 0, H = 0 };
    private static void WriteSource(string path) => File.WriteAllText(path, LumFourColorCorrectionCalculator.SerializeCalibrationFile(Identity()));
    private static LumFourColorCieCapture Frame(string? hash) => new(new byte[12], 1, 1, 32, 3, 1, new[] { 1f, 1f, 1f }) { CalibrationHash = hash, Source = "测试 CIE" };
    private static LumFourColorSpectrumCapture Spectrum(int id) => new(new ColorCorrectionYxy(2, 0.2, 0.3), new[] { new ColorCorrectionSpectrumPoint(380, 1) }, id, DateTimeOffset.UnixEpoch) { PeakAd = 32767.5, Source = "SP-Test" };
    private static void FillSample(LumFourColorCalibrationSample sample, string? hash, int id)
    {
        sample.SetFrame(Frame(hash), null!);
        sample.SetCameraMeasurement(new(0, 0, 1, 1, PoiMeasurementShape.Rect), new(1, 2, 3, 0.2f, 0.3f, 0, 0, 0, 0));
        sample.SetSpectrumMeasurement(Spectrum(id));
    }
}
