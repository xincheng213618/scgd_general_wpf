using ColorVision.Algorithms;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing.Algorithms;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.WhiteFrameChromaticAberration;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Tif;
using FlowEngineLib.Algorithm;
using SqlSugar;
using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ColorVision.UI.Tests;

public sealed class WhiteFrameChromaticAberrationTests
{
    private const int Width = 240;
    private const int Height = 160;

    [Fact]
    public void ResultVersionFitsExistingDatabaseAndReadersKeepLegacySupport()
    {
        var column = typeof(AlgResultMasterModel).GetProperty(nameof(AlgResultMasterModel.version))!.GetCustomAttribute<SugarColumn>();
        Assert.NotNull(column);
        string version = LocalWhiteFrameChromaticAberrationNode.ResultVersion;
        Assert.InRange(version.Length, 1, column.Length);
        Assert.True(WhiteFrameChromaticAberrationHistory.IsSupportedVersion(version));
        Assert.True(WhiteFrameChromaticAberrationHistory.IsSupportedVersion("LocalWhiteFrameChromaticAberrationV1"));
        Assert.False(WhiteFrameChromaticAberrationHistory.IsSupportedVersion("LcaV2"));
        Assert.False(WhiteFrameChromaticAberrationHistory.IsSupportedVersion(null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EqualTotalFovStillReportsBothSidesOfAShiftedChannel(bool use16Bit)
    {
        using var frame = DrawFrame(use16Bit);
        using var result = await Run(frame, new() { FovDist = Width, CameraDegrees = 20 });
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var measurement = Read(result);
        Assert.Equal(3.5, measurement.LeftSeparationPx, 8);
        Assert.Equal(3.5, measurement.RightSeparationPx, 8);
        Assert.Equal(0, measurement.HorizontalFovDifferenceDegrees!.Value, 8);
        Assert.InRange(measurement.LeftSeparationDegrees!.Value, 0.28, 0.30);
        Assert.Equal(measurement.LeftSeparationDegrees.Value, measurement.RightSeparationDegrees!.Value, 8);
        Assert.Equal(7, measurement.ValidRows);
    }

    [Fact]
    public async Task BandReviewPreservesRgbOrderAndTheAppliedLeakageCorrection()
    {
        using var frame = DrawFrame(false);
        var parameters = new WhiteFrameChromaticAberrationParameters { BlueIntoRed = .1 };
        using var result = await Run(frame, parameters);
        var measurement = Read(result);
        int height = measurement.SampleBottom - measurement.SampleTop + 1;
        var data = frame.Data.Slice(measurement.SampleTop * frame.Stride, height * frame.Stride).ToArray();
        using var band = new AlgorithmImageBuffer(frame.Width, height, frame.Stride, frame.Format, data);
        var rgb = DisplayMetrologyProvider.ReadWhiteFrameBand(band, measurement, parameters, default);
        Assert.Equal(Math.Round((200 + .1 * 255) / 1.1), rgb[0][49]);
        Assert.Equal(160, rgb[1][47]);
        Assert.Equal(120, rgb[2][45]);
    }

    [Fact]
    public async Task UncalibratedImageReturnsPixelsWithoutAngles()
    {
        using var frame = DrawFrame(true);
        using var result = await Run(frame, new());
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var measurement = Read(result);
        Assert.Equal(3.5, measurement.LeftSeparationPx, 8);
        Assert.Null(measurement.LeftSeparationDegrees);
        Assert.Null(measurement.Red.HorizontalFovDegrees);
        Assert.False(new WhiteFrameChromaticAberrationParameters { FovDist = Width }.Validate().IsValid);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiffuseLeakAndSensorNoisePreserveTheFrameLinePositions(bool use16Bit)
    {
        using var frame = DrawFrame(use16Bit, diffuseLeak: true, sensorNoise: true);
        using var result = await Run(frame, new());
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        AssertFrameLines(Read(result), tolerance: 0.45);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public async Task BrighterInteriorStreaksDoNotReplaceTheFrameLines(int streakWidth)
    {
        using var frame = DrawFrame(true, streakWidth: streakWidth);
        using var result = await Run(frame, new() { FovDist = Width, CameraDegrees = 20 });
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var measurement = Read(result);
        AssertFrameLines(measurement, tolerance: 0.15);
        Assert.True(measurement.LeftSeparationDegrees > 0.18);
        Assert.True(measurement.RightSeparationDegrees > 0.18);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingLineOrNoiseOnlyFailsWithoutProducingSeparation(bool drawFrame)
    {
        using var frame = DrawFrame(true, drawFrame: drawFrame, missingBlueLeft: drawFrame, sensorNoise: true);
        using var result = await Run(frame, new());
        Assert.Equal(AlgorithmResultStatus.Failed, result.Status);
        Assert.Contains(result.Failures, failure => failure.Code == "white_frame_lines_missing");
        Assert.Empty(result.Artifacts);
    }

    private static void AssertFrameLines(WhiteFrameChromaticAberrationResult measurement, double tolerance)
    {
        Assert.InRange(measurement.Blue.LeftPx, 45.25 - tolerance, 45.25 + tolerance);
        Assert.InRange(measurement.Red.LeftPx, 48.75 - tolerance, 48.75 + tolerance);
        Assert.InRange(measurement.Blue.RightPx, 190.25 - tolerance, 190.25 + tolerance);
        Assert.InRange(measurement.Red.RightPx, 193.75 - tolerance, 193.75 + tolerance);
        Assert.InRange(measurement.LeftSeparationPx, 3.5 - tolerance, 3.5 + tolerance);
        Assert.InRange(measurement.RightSeparationPx, 3.5 - tolerance, 3.5 + tolerance);
    }

    [Theory]
    [InlineData(4, 0)]
    [InlineData(4, 3)]
    [InlineData(2, 8)]
    [InlineData(0, 3)]
    public async Task InteriorColorLeakPreservesKnownChannelOffsetsAndLimit(int shift, double blur)
    {
        const int width = 960;
        var pixels = new ushort[width * Height * 3];
        for (int y = 24; y < Height - 24; y++)
        for (int x = 0; x < width; x++)
        for (int c = 0; c < 3; c++)
        {
            double left = 268.8 + shift * c / 2.0, right = 690.2;
            double distance = Math.Min(Math.Abs(x - left), Math.Abs(x - right));
            double line = Math.Exp(-distance * distance / 12.5);
            if ((y <= 26 || y >= Height - 27) && x >= left && x <= right) line = 1;
            double background = blur == 0 ? (x >= left && x <= right ? 1 : 0)
                : (1 + Math.Tanh((x - left) / blur)) * (1 + Math.Tanh((right - x) / blur)) / 4;
            pixels[(y * width + x) * 3 + c] = (ushort)Math.Round(24000 * line + (2 - c) * 12000 * background);
        }
        using var frame = new AlgorithmImageBuffer(width, Height, width * 6, AlgorithmImageFormat.Bgr48, MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray());
        using var result = await Run(frame, new() { FovDist = width, CameraDegrees = 60 });
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var m = Read(result);
        Assert.InRange(m.LeftSeparationPx, Math.Max(0, shift - 0.3), shift + 0.3);
        Assert.InRange(m.RightSeparationPx, 0, 0.3);
        Assert.Equal(shift < 3, m.LeftSeparationDegrees!.Value < 0.18);
    }

    [Fact]
    public async Task OffCenterSearchBoxKeepsOriginalAxisAndExcludedAxisIsReported()
    {
        using var frame = DrawFrame(true);
        using var measured = await Run(frame, new(), new RectangleAlgorithmRoi(32, 30, 175, 72));
        Assert.Equal((Height - 1) / 2.0, Read(measured).AxisY);
        using var excluded = await Run(frame, new(), new RectangleAlgorithmRoi(32, 21, 175, 38));
        Assert.Contains(excluded.Failures, f => f.Code == "axis_outside_roi");
    }

    [Theory]
    [InlineData(CVImageFlipMode.None, 500)]
    [InlineData(CVImageFlipMode.Y, 459)]
    public void SensorCropPrecedesResultFlip(CVImageFlipMode flip, int expected)
    {
        var metadata = new LocalFrameMetadata { Width = 960, Height = 640, FlipMode = flip,
            Acquisition = new ImageAcquisitionRecord { OpticalCenter = new(700, 400), SensorRoi = new(200, 80, 960, 640) } };
        Assert.Equal(expected, LocalWhiteFrameChromaticAberrationNode.ResolveOpticalCenterX(metadata, expected / 959.0, true, out bool used) * 959, 8);
        Assert.True(used);
    }

    [Theory]
    [InlineData(0.03, false)]
    [InlineData(1, true)]
    public async Task BandProfileRecoversWeakOrAlternatelyObscuredLines(double gain, bool obscured)
    {
        using var frame = DrawFrame(true, gain: gain, alternatelyObscured: obscured);
        using var result = await Run(frame, new());
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var m = Read(result);
        Assert.True(m.UsedBandProfile);
        Assert.Equal(0, m.ValidRows);
        AssertFrameLines(m, 0.03);
        Assert.Contains(m.QualityWarnings, w => w.Contains("平均剖面"));
        var restored = WhiteFrameChromaticAberrationHistory.Read([new DetailCommonModel { PId = 7, ResultJson = AlgorithmJson.ToElement(m).GetRawText() }], 7);
        Assert.Equal(m.LeftSeparationPx, restored.LeftSeparationPx);
        Assert.Equal(m.QualityWarnings, restored.QualityWarnings);
    }

    [Fact]
    public async Task WidthMismatchKeepsPixelsAndExplainsMissingAngles()
    {
        using var frame = DrawFrame(true);
        using var result = await Run(frame, new() { FovDist = Width * 2, CameraDegrees = 20, CalibrationImageWidth = Width * 2 });
        var m = Read(result);
        Assert.Equal(3.5, m.RightSeparationPx, 8);
        Assert.Null(m.RightSeparationDegrees);
        Assert.Contains(m.QualityWarnings, w => w.Contains("480 px"));
    }

    [Fact]
    public async Task ThinHorizontalBordersStillIdentifyTheChart()
    {
        using var frame = DrawFrame(true, crossbarWidth: 1, streakWidth: 1);
        using var result = await Run(frame, new());
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        AssertFrameLines(Read(result), 0.03);
    }

    [Fact]
    public async Task TwoVerticalStripesWithoutAnyCrossbarDoNotProduceAZero()
    {
        using var frame = DrawFrame(true, drawFrame: false, streakWidth: 1);
        using var result = await Run(frame, new());
        Assert.Equal(AlgorithmResultStatus.Failed, result.Status);
    }

    [Fact]
    public async Task FlowMeasuresMirroredRawInResultCoordinatesWithoutChangingTheSharedBuffer()
    {
        using var source = DrawFrame(true);
        byte[] pixels = source.Data.ToArray();
        using var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
        {
            Width = Width, Height = Height, SourceBpp = 16, Channels = 3, IsMirrorReady = true,
            PrimaryBufferKind = LocalFrameBufferKind.CvCie, FlipMode = CVImageFlipMode.Y
        }, pixels.Length, Width * Height * 3 * sizeof(float));
        using var lease = frame.Acquire();
        Marshal.Copy(pixels, 0, lease.RawPointer, pixels.Length);
        frame.MarkPrimaryBufferFlipApplied();
        Assert.True(lease.IsCieFlipApplied);
        Assert.False(lease.IsRawFlipApplied);
        using var result = await LocalFlowImageAlgorithmAdapter.ExecuteRawAsync(lease,
            AlgorithmInvocation.Create(DisplayMetrologyIds.WhiteFrameChromaticAberration, new WhiteFrameChromaticAberrationParameters()));
        var measured = Read(result);
        Assert.Equal(Width - 1 - 193.75, measured.Red.LeftPx, 8);
        Assert.Equal(Width - 1 - 45.25, measured.Blue.RightPx, 8);
        Assert.Equal(pixels, lease.CopyRawToArray());
    }

    [Fact]
    public async Task ClippedEdgesRemainMeasurableAndAreFlagged()
    {
        using var frame = DrawFrame(true, gain: 2);
        using var result = await Run(frame, new());
        var m = Read(result);
        Assert.InRange(m.LeftSeparationPx, 3.0, 4.0);
        Assert.Contains(m.QualityWarnings, w => w.Contains("左 R") && w.Contains("满量程"));
    }

    private static ValueTask<AlgorithmResult> Run(AlgorithmImageBuffer frame, WhiteFrameChromaticAberrationParameters parameters,
        AlgorithmRoi? roi = null)
        => ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.WhiteFrameChromaticAberration, parameters, roi),
            Inputs = [new AlgorithmInput { Name = "source", Image = frame, Ownership = AlgorithmInputOwnership.Borrowed }],
            RequiredCapabilities = AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Flow
                | (roi != null ? AlgorithmHostCapabilities.Roi : AlgorithmHostCapabilities.None)
        });

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task CurvedBarrelPincushionAndCornerClippedFramesMeasureEquatorBorders(bool barrel, bool clipCorners)
    {
        using var frame = DrawCurvedFrame(barrel, clipCorners, interiorStreak: true);
        using var result = await Run(frame, new() { FovDist = Width, CameraDegrees = 20 });
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var m = Read(result);
        double expectedLeftBlue = barrel ? 26.25 : 58.25;
        double expectedRightBlue = barrel ? 208.25 : 176.25;
        Assert.InRange(m.Blue.LeftPx, expectedLeftBlue - 0.25, expectedLeftBlue + 0.25);
        Assert.InRange(m.Red.LeftPx, expectedLeftBlue + 3.5 - 0.25, expectedLeftBlue + 3.5 + 0.25);
        Assert.InRange(m.Blue.RightPx, expectedRightBlue - 0.25, expectedRightBlue + 0.25);
        Assert.InRange(m.Red.RightPx, expectedRightBlue + 3.5 - 0.25, expectedRightBlue + 3.5 + 0.25);
        Assert.InRange(m.LeftSeparationPx, 3.3, 3.7);
        Assert.InRange(m.RightSeparationPx, 3.3, 3.7);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TightLuminousAreaRoiAndBandRoiKeepFullFrameCoordinatesAndAngles(bool tightFullBox)
    {
        using var frame = DrawFrame(true);
        // Add a bright outer reflection outside the frame that ROI must ignore.
        byte[] pixels = frame.Data.ToArray();
        for (int y = 0; y < Height; y++)
            for (int c = 0; c < 3; c++)
                BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(((y * Width + 10) * 6) + c * 2), 64000);
        using var withOuterGlare = new AlgorithmImageBuffer(Width, Height, Width * 6, AlgorithmImageFormat.Bgr48, pixels);

        var roi = tightFullBox
            ? new RectangleAlgorithmRoi(45, 20, 150, 120)
            : new RectangleAlgorithmRoi(38, 60, 164, 40);
        var parameters = new WhiteFrameChromaticAberrationParameters
        {
            FovDist = Width, CameraDegrees = 20, CalibrationImageWidth = Width
        };
        using var result = await Run(withOuterGlare, parameters, roi);
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var m = Read(result);
        AssertFrameLines(m, 0.12);
        Assert.NotNull(m.LeftSeparationDegrees);
        Assert.InRange(m.LeftSeparationDegrees!.Value, 0.28, 0.30);
    }

    [Fact]
    public async Task LeftShifted12BitSaturationAt65520StillEmitsClippingWarning()
    {
        using var frame = DrawFrame(true);
        byte[] pixels = frame.Data.ToArray();
        for (int y = 70; y <= 90; y++)
            for (int x = 47; x <= 50; x++)
                BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(((y * Width + x) * 6) + 4), 0xFFF0);
        using var clipped12Bit = new AlgorithmImageBuffer(Width, Height, Width * 6, AlgorithmImageFormat.Bgr48, pixels);
        using var result = await Run(clipped12Bit, new());
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Contains(Read(result).QualityWarnings, w => w.Contains("左 R") && w.Contains("满量程"));
    }

    [Fact]
    public void NodeOpticalCenterHonorsMirrorFlipAndIncompleteCalibrationThrowsClearMessage()
    {
        var unflipped = new LocalFrameMetadata
        {
            Width = 1001, Height = 800, FlipMode = CVImageFlipMode.None,
            Acquisition = new ImageAcquisitionRecord { OpticalCenter = new ImageOpticalCenter(480, 400) }
        };
        var mirrored = new LocalFrameMetadata
        {
            Width = 1001, Height = 800, FlipMode = CVImageFlipMode.Y,
            Acquisition = new ImageAcquisitionRecord { OpticalCenter = new ImageOpticalCenter(480, 400) }
        };
        Assert.Equal(0.48, LocalWhiteFrameChromaticAberrationNode.ResolveOpticalCenterX(unflipped, 0.5, true, out _), 8);
        Assert.Equal(0.52, LocalWhiteFrameChromaticAberrationNode.ResolveOpticalCenterX(mirrored, 0.5, true, out _), 8);
        Assert.Equal(0.5, LocalWhiteFrameChromaticAberrationNode.ResolveOpticalCenterX(mirrored, 0.5, false, out _), 8);
        Assert.Throws<InvalidOperationException>(() =>
            LocalWhiteFrameChromaticAberrationNode.ValidateSettingsOrThrow(new() { FovDist = 1000, CameraDegrees = 0 }));
    }

    [Fact]
    public async Task IndependentlyCalibratedRedAndBlueLeakageRecoverUnderlyingSeparation()
    {
        using var clean = DrawFrame(true, gain: 0.55);
        byte[] pixels = clean.Data.ToArray();
        const double redIntoBlue = 1.0 / 3, blueIntoRed = 0.20;
        for (int i = 0; i < pixels.Length; i += 6)
        {
            int blue = BinaryPrimitives.ReadUInt16LittleEndian(pixels.AsSpan(i));
            int red = BinaryPrimitives.ReadUInt16LittleEndian(pixels.AsSpan(i + 4));
            BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(i), (ushort)Math.Round(blue + redIntoBlue * red));
            BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(i + 4), (ushort)Math.Round(red + blueIntoRed * blue));
        }
        using var mixed = new AlgorithmImageBuffer(Width, Height, Width * 6, AlgorithmImageFormat.Bgr48, pixels);
        using var raw = await Run(mixed, new());
        using var corrected = await Run(mixed, new() { RedIntoBlue = redIntoBlue, BlueIntoRed = blueIntoRed });
        Assert.True(Read(raw).LeftSeparationPx < 3.4);
        AssertFrameLines(Read(corrected), 0.02);
        Assert.False(new WhiteFrameChromaticAberrationParameters { RedIntoBlue = 1, BlueIntoRed = 1 }.Validate().IsValid);
    }

    private static WhiteFrameChromaticAberrationResult Read(AlgorithmResult result) => result.Artifacts
        .OfType<AlgorithmStructuredDataArtifact>().Single(artifact => artifact.Schema == WhiteFrameChromaticAberrationResult.Schema)
        .Data.Deserialize<WhiteFrameChromaticAberrationResult>(AlgorithmJson.Options)!;

    private static AlgorithmImageBuffer DrawFrame(bool use16Bit, bool drawFrame = true, bool missingBlueLeft = false,
        bool diffuseLeak = false, bool sensorNoise = false, int streakWidth = 0, double gain = 1, bool alternatelyObscured = false, int crossbarWidth = 4)
    {
        int bytesPerPixel = use16Bit ? 6 : 3;
        int fullScale = use16Bit ? ushort.MaxValue : byte.MaxValue;
        byte[] pixels = new byte[Width * Height * bytesPerPixel];
        var random = new Random(1729);
        for (int y = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
        for (int c = 0; c < 3; c++)
        {
            double shift = c * 1.75;
            double value = 0;
            if (drawFrame && y is >= 20 and < Height - 20)
            {
                double left = missingBlueLeft && c == 0 ? 0 : Line(x, 45.25 + shift);
                double right = Line(x, 190.25 + shift);
                value = Math.Max(left, right);
                if ((y < 20 + crossbarWidth || y >= Height - 20 - crossbarWidth) && x >= 46 + shift && x <= 190 + shift) value = 1;
            }

            double amplitude = use16Bit ? 40000 + 10000 * c : 120 + 40 * c;
            if (diffuseLeak || streakWidth > 0) amplitude = (0.45 + 0.08 * c) * fullScale;
            if (alternatelyObscured && Math.Abs(y - Height / 2) <= 4 && c == (y % 2 == 0 ? 0 : 2)) value = 0;
            double level = value * amplitude * gain;
            if (diffuseLeak)
                level += fullScale * (0.055 + 0.14 * x / (Width - 1) + DiffuseGlow(x, 61, 12, 0.12) + DiffuseGlow(x, 202, 10, 0.10));
            if (sensorNoise)
                level += fullScale * (0.008 * (2 * random.NextDouble() - 1) + (diffuseLeak ? 0 : 0.04));
            if (streakWidth > 0 && y is >= 27 and < Height - 27
                && (Math.Abs(x - 81) <= streakWidth / 2 || Math.Abs(x - 155) <= streakWidth / 2))
                level = 0.97 * fullScale;

            int offset = (y * Width + x) * bytesPerPixel + c * (use16Bit ? 2 : 1);
            int sample = (int)Math.Clamp(level, 0, fullScale);
            if (use16Bit) BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(offset), (ushort)sample);
            else pixels[offset] = (byte)sample;
        }
        return new(Width, Height, Width * bytesPerPixel, use16Bit ? AlgorithmImageFormat.Bgr48 : AlgorithmImageFormat.Bgr24, pixels);
    }

    private static double Line(int x, double center) => Math.Clamp(1.75 - Math.Abs(x - center) / 2, 0, 1);

    private static double DiffuseGlow(int x, double center, double width, double amplitude)
    {
        double distance = (x - center) / width;
        return amplitude * Math.Exp(-0.5 * distance * distance);
    }

    private static AlgorithmImageBuffer DrawCurvedFrame(bool barrel, bool clipCorners, bool interiorStreak)
    {
        const int bytesPerPixel = 6;
        byte[] pixels = new byte[Width * Height * bytesPerPixel];
        double midY = (Height - 1) / 2.0;
        double halfSpanY = midY - 18;
        for (int y = 0; y < Height; y++)
        {
            double ny = (y - midY) / halfSpanY;
            for (int x = 0; x < Width; x++)
            for (int c = 0; c < 3; c++)
            {
                double shift = c * 1.75;
                double value = 0;
                if (Math.Abs(ny) <= 1.02)
                {
                    // Barrel bulges outward at equator (ny=0 -> x=26.25/208.25, ny=±1 -> x=62.25/172.25);
                    // Pincushion bows inward at equator (ny=0 -> x=58.25/176.25, ny=±1 -> x=26.25/208.25).
                    double curve = ny * ny;
                    double leftCenter = (barrel ? 26.25 + 36 * curve : 58.25 - 32 * curve) + shift;
                    double rightCenter = (barrel ? 208.25 - 36 * curve : 176.25 + 32 * curve) + shift;
                    bool inCornerGap = clipCorners && Math.Abs(ny) is > 0.58 and < 0.88;
                    if (!inCornerGap && Math.Abs(ny) <= 0.96)
                        value = Math.Max(Line(x, leftCenter), Line(x, rightCenter));

                    // Curved top/bottom arcs
                    double arch = barrel ? 18 + 8 * Math.Pow((x - Width / 2.0) / 80.0, 2) : 24 - 6 * Math.Pow((x - Width / 2.0) / 80.0, 2);
                    double topLimitLeft = clipCorners ? 74 + shift : leftCenter;
                    double topLimitRight = clipCorners ? 162 + shift : rightCenter;
                    if (x >= topLimitLeft && x <= topLimitRight)
                        value = Math.Max(value, Math.Max(Line((int)Math.Round(y - arch), 0), Line((int)Math.Round((Height - 1 - arch) - y), 0)));
                }
                double level = value * (40000 + 10000 * c);
                if (interiorStreak && y is >= 32 and < Height - 32 && (x == 96 || x == 142))
                    level = Math.Max(level, 62000);
                int offset = (y * Width + x) * bytesPerPixel + c * 2;
                BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(offset), (ushort)Math.Clamp(level, 0, ushort.MaxValue));
            }
        }
        return new(Width, Height, Width * bytesPerPixel, AlgorithmImageFormat.Bgr48, pixels);
    }
}
