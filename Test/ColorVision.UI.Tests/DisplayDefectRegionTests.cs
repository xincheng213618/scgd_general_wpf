using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;

namespace ColorVision.UI.Tests;

public sealed class DisplayDefectRegionTests
{
    private const int Left = 37, Top = 19;

    [Fact]
    public async Task DefectsRespectPhysicalSelectionAndExcludeTheLocalFilterBorder()
    {
        const int width = 96, height = 72;
        byte[] pixels = Enumerable.Repeat((byte)102, width * height).ToArray();
        pixels[18 * width + 5] = 201;
        pixels[44 * width + 63] = 25;
        pixels[63 * width + 2] = 255;
        using var patch = new AlgorithmImageBuffer(width, height, width, AlgorithmImageFormat.Gray8, pixels);
        using var image = Embed(patch);
        var parameters = new DisplayDefectParameters { BackgroundRadius = 5, AbsoluteThreshold = .13 };
        var area = new RectangleAlgorithmRoi(Left / 10d, Top / 5d, width / 10d, height / 5d) { CoordinateSpace = AlgorithmCoordinateSpace.Physical };
        using var reference = await Run(DisplayMetrologyIds.Defects, patch, parameters);
        using var selected = await Run(DisplayMetrologyIds.Defects, image, parameters, area);
        AssertTranslated(reference, selected);
        AssertLocalMasks(reference, selected, image);
        var rows = selected.GetArtifact<AlgorithmTableArtifact>("defect-candidates")!.Rows;
        Assert.Equal(2, rows.Count);
        Assert.Equal(Left + 5, rows[0]["x_px"].GetInt32());
        Assert.Equal(Top + 18, rows[0]["y_px"].GetInt32());
        Assert.True(rows[0]["touchesAnalysisBoundary"].GetBoolean());
        Assert.False(rows[1]["touchesAnalysisBoundary"].GetBoolean());
        using var tooSmall = await Run(DisplayMetrologyIds.Defects, image, new DisplayDefectParameters(),
            new RectangleAlgorithmRoi(Left, Top, 36, 42));
        Assert.Equal("background_region_too_small", Assert.Single(tooSmall.Failures).Code);
    }

    [Fact]
    public async Task DustResizesOnlyTheSelectedFieldAndReturnsTheSourceApertureAndSpot()
    {
        const int width = 512, height = 320;
        var pixels = new byte[width * height * sizeof(float)];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            BinaryPrimitives.WriteSingleLittleEndian(pixels.AsSpan((y * width + x) * sizeof(float)),
                x is >= 210 and < 230 && y is >= 140 and < 160 ? .05f : .75f);
        using var patch = new AlgorithmImageBuffer(width, height, width * sizeof(float), AlgorithmImageFormat.Gray32Float, pixels);
        using var image = Embed(patch);
        var parameters = new DustDetectionParameters { MaximumAnalysisDimension = 256, BorderMargin = 12, ContrastPercent = 8, BackgroundKernel = 121 };
        using var reference = await Run(DisplayMetrologyIds.Dust, patch, parameters);
        using var selected = await Run(DisplayMetrologyIds.Dust, image, parameters, new RectangleAlgorithmRoi(Left, Top, width, height));
        AssertTranslated(reference, selected);
        AssertLocalMasks(reference, selected, image);
        var candidate = Assert.Single(selected.GetArtifact<AlgorithmTableArtifact>("灰尘候选")!.Rows);
        var expected = Assert.Single(reference.GetArtifact<AlgorithmTableArtifact>("灰尘候选")!.Rows);
        Assert.Equal(Left + expected["原图X_px"].GetDouble(), candidate["原图X_px"].GetDouble());
        Assert.Equal(Top + expected["原图Y_px"].GetDouble(), candidate["原图Y_px"].GetDouble());
        Assert.Equal(expected["原图等效面积_px2"].GetDouble(), candidate["原图等效面积_px2"].GetDouble());
        var summary = selected.GetArtifact<AlgorithmStructuredDataArtifact>("dust-analysis")!.Data;
        Assert.Equal(image.Width, summary.GetProperty("sourceWidth").GetInt32());
        Assert.Equal(image.Height, summary.GetProperty("sourceHeight").GetInt32());
        Assert.Equal(Left, summary.GetProperty("originX").GetInt32());
        Assert.Equal(Top, summary.GetProperty("originY").GetInt32());
        Assert.Equal(2, summary.GetProperty("sourcePixelsPerAnalysisPixelX").GetDouble());
        Assert.Equal(2, summary.GetProperty("sourcePixelsPerAnalysisPixelY").GetDouble());
        using var invalid = await Run(DisplayMetrologyIds.Dust, image, parameters, new RectangleAlgorithmRoi(Left - 1, Top, width, height));
        Assert.Equal("invalid_signal", Assert.Single(invalid.Failures).Code);
    }

    [Theory]
    [InlineData(128)]
    [InlineData(1024)]
    public async Task GhostUsesWindowRelativePrimaryAndOnlySelectedOutsidePixels(int side)
    {
        // The larger image exercises the Gray16 packed path. Both images have an odd source stride.
        var pixels = new byte[side * side * sizeof(ushort)];
        for (int y = 0; y < side; y++)
        for (int x = 0; x < side; x++)
        {
            bool primary = x >= side / 4 && x < 3 * side / 4 && y >= side / 4 && y < 3 * side / 4;
            ushort value = (ushort)(primary ? 35000 : x >= side - 8 && y >= side - 5 ? 17000 : 100);
            BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan((y * side + x) * sizeof(ushort)), value);
        }
        using var patch = new AlgorithmImageBuffer(side, side, side * sizeof(ushort), AlgorithmImageFormat.Gray16, pixels);
        using var image = Embed(patch, padding: 3);
        var parameters = new GhostMeasurementParameters { PrimaryX = .25, PrimaryY = .25, PrimaryWidth = .5, PrimaryHeight = .5, Background = .1 };
        using var reference = await Run(DisplayMetrologyIds.Ghost, patch, parameters);
        using var selected = await Run(DisplayMetrologyIds.Ghost, image, parameters, new RectangleAlgorithmRoi(Left, Top, side, side));
        AssertTranslated(reference, selected);
        var row = Assert.Single(selected.GetArtifact<AlgorithmTableArtifact>("stray-light-candidates")!.Rows);
        Assert.Equal(Left + side - 4.5, row["x_px"].GetDouble(), 8);
        Assert.Equal(Top + side - 3d, row["y_px"].GetDouble(), 8);
        var summary = selected.GetArtifact<AlgorithmMeasurementArtifact>("summary-1")!.Measurements;
        Assert.Equal(row["peakOverPrimaryPeak"].GetDouble() * 40 / (.75 * side * side),
            summary.Single(m => m.Name == "outside_mean_over_primary_peak").Value, 12);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompleteRingsKeepPhotometryAndTranslateEveryBoundaryWhileClippedRingsFail(bool calibrated)
    {
        const int side = 320;
        var format = calibrated ? AlgorithmImageFormat.Gray32Float : AlgorithmImageFormat.Gray16;
        int pixelBytes = format.BytesPerPixel();
        byte[] pixels = new byte[side * side * pixelBytes];
        for (int y = 0; y < side; y++)
        for (int x = 0; x < side; x++)
        {
            double radius = Math.Sqrt((x - 160) * (x - 160) + (y - 160) * (y - 160));
            double Ring(double target) => Math.Exp(-Math.Pow(radius - target, 2) / 12.5);
            double signal = Ring(100) + .008 * Ring(65) + .003 * Ring(38);
            var sample = pixels.AsSpan((y * side + x) * pixelBytes);
            if (calibrated) BinaryPrimitives.WriteSingleLittleEndian(sample, (float)(signal * 400 - .005));
            else BinaryPrimitives.WriteUInt16LittleEndian(sample, (ushort)Math.Min(ushort.MaxValue, Math.Round(signal * 72000)));
        }
        using var patch = new AlgorithmImageBuffer(side, side, side * pixelBytes, format, pixels);
        using var image = Embed(patch);
        var parameters = new RingGhostMeasurementParameters { OrderMapping = RingGhostOrderMapping.OuterIsFirst, DecodeExponent = calibrated ? 2 : 1 };
        using var reference = await Run(DisplayMetrologyIds.RingGhost, patch, parameters, calibrated: calibrated);
        using var selected = await Run(DisplayMetrologyIds.RingGhost, image, parameters, new RectangleAlgorithmRoi(Left, Top, side, side), calibrated);
        AssertTranslated(reference, selected);
        var data = selected.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")!.Data;
        var expected = reference.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")!.Data;
        Assert.Equal("two_candidates_resolved", data.GetProperty("status").GetString());
        Assert.Equal(Left + expected.GetProperty("centerX").GetDouble(), data.GetProperty("centerX").GetDouble(), 3);
        Assert.Equal(Top + expected.GetProperty("centerY").GetDouble(), data.GetProperty("centerY").GetDouble(), 3);
        Assert.Equal(expected.GetProperty("primaryMean").GetDouble(), data.GetProperty("primaryMean").GetDouble());
        if (calibrated)
        {
            Assert.Equal(expected.GetProperty("gmr1Percent").GetDouble(), data.GetProperty("gmr1Percent").GetDouble());
            Assert.Equal(expected.GetProperty("gmr2Percent").GetDouble(), data.GetProperty("gmr2Percent").GetDouble());
            Assert.True(data.GetProperty("primaryMean").GetDouble() > 100);
        }
        else
        {
            Assert.Equal(JsonValueKind.String, data.GetProperty("primarySaturationWarning").ValueKind);
            Assert.Equal(JsonValueKind.Null, data.GetProperty("gmr1Percent").ValueKind);
        }
        var rows = selected.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")!.Rows;
        var local = reference.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")!.Rows;
        for (int i = 0; i < rows.Count; i++)
        {
            Assert.Equal(Left + local[i]["中心X_px"].GetDouble(), rows[i]["中心X_px"].GetDouble(), 3);
            Assert.Equal(Top + local[i]["中心Y_px"].GetDouble(), rows[i]["中心Y_px"].GetDouble(), 3);
        }
        using var clipped = await Run(DisplayMetrologyIds.RingGhost, image, parameters, new RectangleAlgorithmRoi(Left + 112, Top, side - 112, side), calibrated);
        Assert.Equal("primary_ring_missing", Assert.Single(clipped.Failures).Code);
    }

    private static AlgorithmImageBuffer Embed(AlgorithmImageBuffer patch, int padding = 4)
    {
        // White border in integer images, NaN border in float images. The ROI reaches the last row.
        int width = Left + patch.Width + 11, height = Top + patch.Height, bytes = patch.Format.BytesPerPixel();
        int stride = width * bytes + padding;
        var pixels = new byte[stride * height];
        Array.Fill(pixels, byte.MaxValue);
        for (int y = 0; y < patch.Height; y++)
            patch.Data.Span.Slice(y * patch.Stride, patch.Width * bytes).CopyTo(pixels.AsSpan((y + Top) * stride + Left * bytes));
        return new AlgorithmImageBuffer(width, height, stride, patch.Format, pixels, 254, 127);
    }

    private static ValueTask<AlgorithmResult> Run(AlgorithmId id, AlgorithmImageBuffer image, DisplayMetrologyParameters parameters,
        RectangleAlgorithmRoi? area = null, bool calibrated = false) => ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(id, parameters, area),
            Inputs = [new AlgorithmInput { Image = image, Name = "source", ColorSpace = calibrated ? AlgorithmInput.CieLuminance : "sensor" }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local,
        });

    private static void AssertTranslated(AlgorithmResult local, AlgorithmResult selected)
    {
        Assert.True(local.Status == AlgorithmResultStatus.Succeeded, string.Join(", ", local.Failures.Select(f => f.Message)));
        Assert.True(selected.Status == AlgorithmResultStatus.Succeeded, string.Join(", ", selected.Failures.Select(f => f.Message)));
        foreach (var artifact in local.Artifacts.OfType<AlgorithmGeometryArtifact>())
        {
            var shifted = selected.GetArtifact<AlgorithmGeometryArtifact>(artifact.Name)!;
            Assert.Equal(AlgorithmCoordinateSpace.Pixel, shifted.CoordinateSpace);
            Assert.Equal(artifact.Geometries.Count, shifted.Geometries.Count);
            foreach (var geometry in artifact.Geometries)
            {
                var source = shifted.Geometries.Single(g => g.Id == geometry.Id);
                Assert.Equal(geometry.Points.Count, source.Points.Count);
                for (int i = 0; i < geometry.Points.Count; i++)
                {
                    Assert.Equal(Left + geometry.Points[i].X, source.Points[i].X, 8);
                    Assert.Equal(Top + geometry.Points[i].Y, source.Points[i].Y, 8);
                }
            }
        }
    }

    private static void AssertLocalMasks(AlgorithmResult local, AlgorithmResult selected, AlgorithmImageBuffer image)
    {
        foreach (var mask in local.Artifacts.OfType<AlgorithmImageArtifact>())
        {
            var roi = selected.GetArtifact<AlgorithmImageArtifact>(mask.Name)!;
            Assert.Equal((mask.Image.Width, mask.Image.Height), (roi.Image.Width, roi.Image.Height));
            Assert.True(mask.Image.Data.Span.SequenceEqual(roi.Image.Data.Span));
            Assert.False(mask.Metadata!.ContainsKey("originX"));
            Assert.Equal(Left.ToString(CultureInfo.InvariantCulture), roi.Metadata!["originX"]);
            Assert.Equal(Top.ToString(CultureInfo.InvariantCulture), roi.Metadata["originY"]);
            Assert.Equal(image.Width.ToString(CultureInfo.InvariantCulture), roi.Metadata["sourceWidth"]);
            Assert.Equal(image.Height.ToString(CultureInfo.InvariantCulture), roi.Metadata["sourceHeight"]);
        }
    }
}
