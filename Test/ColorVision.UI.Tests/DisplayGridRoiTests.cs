using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using System.Buffers.Binary;
using System.Text.Json;

namespace ColorVision.UI.Tests;

public sealed class DisplayGridRoiTests
{
    [Fact]
    public async Task RgbSearchExcludesOtherTargetsAndReturnsFullImageCentersOnStridedBgr48()
    {
        const int x0 = 29, y0 = 11, width = x0 + 521, height = y0 + 263, stride = width * 6 + 5;
        var data = new byte[stride * height];
        for (int channel = 0; channel < 3; channel++)
        {
            Spot(8, 10, channel); // A second equally strong pattern makes the full frame ambiguous.
            Spot(channel switch { 0 => 264, 1 => 266, _ => 269 }, channel switch { 0 => 153, 1 => 149, _ => 147 }, channel);
        }
        void Spot(int cx, int cy, int channel)
        {
            for (int y = cy - 2; y <= cy + 2; y++)
            for (int x = cx - 2; x <= cx + 2; x++)
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(y * stride + x * 6 + channel * 2), ushort.MaxValue);
        }

        using var frame = new AlgorithmImageBuffer(width, height, stride, AlgorithmImageFormat.Bgr48, data);
        var options = new RgbRegistrationParameters { Rows = 1, Columns = 1, DecodeExponent = 2.2 };
        using var full = await Run(DisplayMetrologyIds.RgbRegistration, options, null, frame);
        Assert.Contains(full.Failures, f => f.Code == "no_valid_targets");
        using var measured = await Run(DisplayMetrologyIds.RgbRegistration, options, new(x0, y0, width - x0, height - y0), frame);
        Success(measured);
        var rows = measured.GetArtifact<AlgorithmTableArtifact>("RGB-displacement")!.Rows;
        Assert.Equal(2, rows.Count);
        var lines = measured.GetArtifact<AlgorithmGeometryArtifact>("display-regions")!.Geometries;
        foreach (var row in rows)
        {
            var pair = row["pair"].GetString();
            int dx = pair == "R-G" ? 3 : -2, dy = pair == "R-G" ? -2 : 4;
            Assert.Equal(266, row["referenceX_px"].GetDouble());
            Assert.Equal(149, row["referenceY_px"].GetDouble());
            Assert.Equal(dx, row["dx_px"].GetDouble());
            Assert.Equal(dy, row["dy_px"].GetDouble());
            var line = Assert.Single(lines, line => line.Id == $"{pair}-0");
            Assert.Equal(new AlgorithmPoint(266, 149), line.Points[0]);
            Assert.Equal(new AlgorithmPoint(266 + dx, 149 + dy), line.Points[1]);
        }
        options.Rows = options.Columns = 2;
        using var small = await Run(DisplayMetrologyIds.RgbRegistration, options, new(30, 20, 40, 40), frame);
        Assert.Contains(small.Failures, f => f.Code == "grid_too_small");
    }

    [Theory]
    [InlineData(AlgorithmImageFormat.Bgr24, true)]
    [InlineData(AlgorithmImageFormat.Bgr24, false)]
    [InlineData(AlgorithmImageFormat.Bgra32, true)]
    [InlineData(AlgorithmImageFormat.Bgra32, false)]
    public async Task BothEyesUseTheLeftPixelGridAndReportTheOriginalSimilarityTransform(AlgorithmImageFormat format, bool align)
    {
        const int x0 = 32, y0 = 16, width = x0 + 96, height = y0 + 96;
        using var left = Eye(false);
        using var right = Eye(true);
        // The physical ROI on the left is [32,128) x [16,112). The right file has different DPI metadata.
        var roi = new RectangleAlgorithmRoi(3.2, 1.6, 9.6, 9.6) { CoordinateSpace = AlgorithmCoordinateSpace.Physical };
        var parameters = new BinocularQualityParameters { Columns = 2, Rows = 2, MeasureAlignment = align };
        using var result = await Run(DisplayMetrologyIds.Binocular, parameters, roi, left, right);
        Success(result);
        var rows = result.GetArtifact<AlgorithmTableArtifact>("binocular-field")!.Rows;
        Assert.Equal(4, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal(align, row["alignmentValid"].GetBoolean());
            Assert.Equal(9d / (48 * 48), row["leftSignal"].GetDouble(), 12);
            Assert.Equal((float)(128d / 255), row["rightOverLeft"].GetDouble(), 10);
        });
        var channels = result.GetArtifact<AlgorithmTableArtifact>("binocular-channel-consistency")!.Rows;
        Assert.Equal(12, channels.Count);
        Assert.All(channels, row => Assert.Equal((float)(128d / 255), row["rightOverLeft"].GetDouble(), 10));
        var fit = result.GetArtifact<AlgorithmStructuredDataArtifact>("left-to-right-fit");
        if (!align)
        {
            Assert.Null(fit);
            return;
        }

        // Local translation (6, -6) changes with the origin because the transform also rotates and scales.
        var matrix = fit!.Data.GetProperty("matrix").EnumerateArray().Select(v => v.GetDouble()).ToArray();
        Assert.Equal(new double[] { 1, -0.125, 8, 0.125, 1, -10, 0, 0, 1 }, matrix);
        var first = result.GetArtifact<AlgorithmGeometryArtifact>("display-regions")!.Geometries[0];
        Assert.Equal(new AlgorithmPoint(x0 + 24, y0 + 24), first.Points[0]);
        Assert.Equal(new AlgorithmPoint(x0 + 27, y0 + 21), first.Points[1]);

        AlgorithmImageBuffer Eye(bool moving)
        {
            int bytes = format.BytesPerPixel(), stride = width * bytes + (moving ? 7 : 3);
            var pixels = new byte[height * stride];
            // For BGRA, only the acquired field is opaque.
            if (bytes == 4)
                for (int y = y0; y < height; y++)
                for (int x = x0; x < width; x++)
                    pixels[y * stride + x * 4 + 3] = byte.MaxValue;
            for (int row = 0; row < 2; row++)
            for (int column = 0; column < 2; column++)
            {
                int u = 24 + 48 * column, v = 24 + 48 * row;
                int cx = x0 + u + (moving ? 6 - v / 8 : 0);
                int cy = y0 + v + (moving ? u / 8 - 6 : 0);
                for (int y = cy - 1; y <= cy + 1; y++)
                for (int x = cx - 1; x <= cx + 1; x++)
                    pixels.AsSpan(y * stride + x * bytes, 3).Fill(moving ? (byte)128 : byte.MaxValue);
            }
            double dpi = moving ? 127 : 254;
            return new(width, height, stride, format, pixels, dpi, dpi);
        }
    }

    [Fact]
    public async Task CalibratedFieldSfrUsesTheFullFramePeakAndReportsOnlySelectedPatternCells()
    {
        const int x0 = 17, y0 = 7, width = x0 + 274, height = y0 + 65, stride = width * 4 + 9;
        byte[] pixels = new byte[stride * height];
        BinaryPrimitives.WriteSingleLittleEndian(pixels, 200f);
        for (int y = 0; y < 65; y++)
        for (int x = 0; x < 274; x++)
        {
            float edge = Math.Clamp(.5f + (x % 137 - 68 - .1f * (y - 32)) / 4, 0, 1);
            float peak = x < 137 ? 20 : 80;
            BinaryPrimitives.WriteSingleLittleEndian(pixels.AsSpan((y0 + y) * stride + (x0 + x) * 4), peak * (.125f + .875f * edge));
        }
        using var plane = new AlgorithmImageBuffer(width, height, stride, AlgorithmImageFormat.Gray32Float, pixels);
        var parameters = new FieldSfrParameters { Rows = 1, Columns = 2, MinimumContrast = .2, DecodeExponent = 2.2 };
        using var result = await Run(DisplayMetrologyIds.FieldSfr, parameters, new(x0, y0, 274, 65), plane, calibrated: true);
        Success(result);
        var rows = result.GetArtifact<AlgorithmTableArtifact>("field-sfr")!.Rows;
        Assert.Equal(2, rows.Count);
        Assert.Equal("low_edge_contrast", rows[0]["reason"].GetString()); // Would pass if the ROI peak (80) were used.
        Assert.True(rows[1]["valid"].GetBoolean());
        Assert.Equal(x0 + 137 + 68, rows[1]["centerX_px"].GetDouble());
        Assert.Equal(y0 + 32, rows[1]["centerY_px"].GetDouble());
        var curves = result.GetArtifact<AlgorithmTableArtifact>("sfr-curves")!.Rows;
        Assert.Equal(65, curves.Count);
        Assert.All(curves, row => Assert.Equal(1, row["cell"].GetInt32()));
        var box = Assert.Single(result.GetArtifact<AlgorithmGeometryArtifact>("display-regions")!.Geometries);
        Assert.Equal(new AlgorithmPoint(x0 + 137, y0), box.Points[0]);
        Assert.Equal(new AlgorithmPoint(width, height), box.Points[1]);
        var map = result.GetArtifact<AlgorithmImageArtifact>("mtf50-field-map")!.Image;
        Assert.Equal((2, 1), (map.Width, map.Height));
    }

    [Fact]
    public async Task CalibratedFieldSfrRejectsNonFiniteSamplesOutsideTheRegionUsedForEdges()
    {
        const int width = 128, height = 96, stride = width * 4 + 7;
        var pixels = new byte[stride * height];
        BinaryPrimitives.WriteSingleLittleEndian(pixels.AsSpan(40 * stride + 40 * 4), 63f);
        BinaryPrimitives.WriteSingleLittleEndian(pixels.AsSpan(93 * stride + 120 * 4), float.NaN);
        using var plane = new AlgorithmImageBuffer(width, height, stride, AlgorithmImageFormat.Gray32Float, pixels);
        var parameters = new FieldSfrParameters { Rows = 1, Columns = 1 };
        using var result = await Run(DisplayMetrologyIds.FieldSfr, parameters, new(16, 8, 80, 64), plane, calibrated: true);
        Assert.Contains(result.Failures, f => f.Code == "invalid_signal" && f.Message.Contains("(120,93)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PaddedBgr48FieldSfrPreservesEveryCurveBinOfTheSelectedEdge(bool horizontal)
    {
        const int x0 = 21, y0 = 13;
        int width = horizontal ? 513 : 1027, height = horizontal ? 1027 : 513;
        int stride = (x0 + width) * 6 + 7;
        byte[] data = new byte[stride * (height + y0)];
        byte[] crop = new byte[width * height * 6];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                double d = horizontal ? y - 513 - 0.1 * (x - 256) : x - 513 - 0.1 * (y - 256);
                ushort level = (ushort)Math.Round(1000 + 48000 * Math.Clamp(.5 + d / 4, 0, 1));
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan((y0 + y) * stride + (x0 + x) * 6 + 2), level);
            }
            Array.Copy(data, (y0 + y) * stride + x0 * 6, crop, y * width * 6, width * 6);
        }
        using var source = new AlgorithmImageBuffer(x0 + width, y0 + height, stride, AlgorithmImageFormat.Bgr48, data);
        using var reference = new AlgorithmImageBuffer(width, height, width * 6, AlgorithmImageFormat.Bgr48, crop);
        var p = new FieldSfrParameters { Columns = 1, Rows = 1, HorizontalEdge = horizontal };
        using var expected = await Run(DisplayMetrologyIds.FieldSfr, p, null, reference);
        using var actual = await Run(DisplayMetrologyIds.FieldSfr, p, new(x0, y0, width, height), source);
        Success(expected);
        Success(actual);
        Assert.Equal(JsonSerializer.Serialize(expected.GetArtifact<AlgorithmTableArtifact>("sfr-curves")!.Rows),
            JsonSerializer.Serialize(actual.GetArtifact<AlgorithmTableArtifact>("sfr-curves")!.Rows));
    }

    private static ValueTask<AlgorithmResult> Run<T>(AlgorithmId id, T parameters, RectangleAlgorithmRoi? roi,
        AlgorithmImageBuffer source, AlgorithmImageBuffer? right = null, bool calibrated = false) where T : IAlgorithmParameters
    {
        var inputs = new List<AlgorithmInput> { new() { Name = right == null ? "source" : "left", Image = source,
            ColorSpace = calibrated ? AlgorithmInput.CieLuminance : "sensor" } };
        if (right != null) inputs.Add(new AlgorithmInput { Name = "right", Image = right, ColorSpace = "sensor" });
        return ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(id, parameters, roi), Inputs = inputs,
            RequiredCapabilities = AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Headless
        });
    }

    private static void Success(AlgorithmResult result) =>
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(Environment.NewLine, result.Failures.Select(f => f.Message)));
}
