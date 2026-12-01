using ColorVision.Algorithms;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImageComparison;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class ImageComparisonAdvancedV1Tests
{

    [Fact]
    public async Task PersistedM3SchemaMigratesToM4DefaultsAndRetainsLegacyValues()
    {
        using AlgorithmImageBuffer reference = Bgra32(Enumerable.Repeat((byte)10, 8 * 8 * 4).ToArray(), 8, 8);
        using AlgorithmImageBuffer candidate = Bgra32(Enumerable.Repeat((byte)10, 8 * 8 * 4).ToArray(), 8, 8);
        AlgorithmInvocation legacy = new()
        {
            AlgorithmId = StandardAlgorithmIds.ImageComparison,
            ParameterSchemaVersion = 1,
            Parameters = JsonSerializer.SerializeToElement(new
            {
                includeAlphaInMetrics = false,
                floatPeakValue = 2.0,
                heatmapMaximum = 25.0,
            }, AlgorithmJson.Options),
        };
        using AlgorithmResult result = await RunAsync(reference, candidate, invocation: legacy);
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Equal(new AlgorithmVersion(1, 1, 0), result.AlgorithmVersion);
        Assert.Equal(1, Measurement(result, "comparison.ssim"), 12);
        Assert.Equal(3, result.GetArtifact<AlgorithmTableArtifact>("image-comparison-channels")!.Rows.Count);
        AlgorithmStructuredDataArtifact structured = result.GetArtifact<AlgorithmStructuredDataArtifact>("image-comparison")!;
        Assert.Equal("colorvision.analysis.image-comparison/v2", structured.Schema);
        Assert.Equal(25, structured.Data.GetProperty("heatmapMaximum").GetDouble());
    }

    [Theory]
    [InlineData(AlgorithmImageFormat.Gray8)]
    [InlineData(AlgorithmImageFormat.Gray16)]
    [InlineData(AlgorithmImageFormat.Gray32Float)]
    [InlineData(AlgorithmImageFormat.Bgr24)]
    public async Task IdenticalImagesHaveGoldenSsimOneAcrossDepthsAndChannels(AlgorithmImageFormat format)
    {
        using AlgorithmImageBuffer reference = Pattern(format, 9, 7);
        using AlgorithmImageBuffer candidate = reference.Clone();
        using AlgorithmResult result = await RunAsync(reference, candidate, new ImageComparisonParameters { AlignmentSearchRadius = 2 });
        Assert.Equal(1, Measurement(result, "comparison.ssim"), 12);
        Assert.All(result.GetArtifact<AlgorithmTableArtifact>("image-comparison-channels")!.Rows,
            row => Assert.Equal(1, row["SSIM"].GetDouble(), 12));
    }

    [Fact]
    public async Task ConstantImageSsimMatchesClosedFormLuminanceTerm()
    {
        using AlgorithmImageBuffer reference = Gray8(Enumerable.Repeat((byte)10, 25).ToArray(), 5, 5);
        using AlgorithmImageBuffer candidate = Gray8(Enumerable.Repeat((byte)20, 25).ToArray(), 5, 5);
        ImageComparisonParameters parameters = new() { SsimWindowSize = 3, EnableAlignmentPrecheck = false };
        using AlgorithmResult result = await RunAsync(reference, candidate, parameters);
        double c1 = Math.Pow(parameters.SsimK1 * 255, 2);
        double expected = (2 * 10 * 20 + c1) / (10 * 10 + 20 * 20 + c1);
        Assert.Equal(expected, Measurement(result, "comparison.ssim"), 12);
    }

    [Fact]
    public async Task LargeColorComparisonPreservesPerChannelSsimAndWindowCounts()
    {
        const int side = 1024;
        using AlgorithmImageBuffer reference = ConstantColor(0x46321E0A);
        using AlgorithmImageBuffer candidate = ConstantColor(0x644B0F0A);
        ImageComparisonParameters parameters = new() { EnableAlignmentPrecheck = false };
        AlgorithmInvocation invocation = new()
        {
            AlgorithmId = StandardAlgorithmIds.ImageComparison,
            ParameterSchemaVersion = parameters.SchemaVersion,
            Parameters = AlgorithmJson.ToElement(parameters),
            Metadata = ImageComparisonOutputPlan.CreateMetadata(ImageComparisonArtifactOutputs.None),
        };
        using AlgorithmResult result = await RunAsync(reference, candidate, invocation: invocation);
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var rows = result.GetArtifact<AlgorithmTableArtifact>("image-comparison-channels")!.Rows;
        Assert.Equal(new[] { "B", "G", "R", "A" }, rows.Select(row => row["Channel"].GetString()));
        double c1 = Math.Pow(parameters.SsimK1 * 255, 2);
        double[] expected = [Expected(10, 10), Expected(30, 15), Expected(50, 75), Expected(70, 100)];
        for (int channel = 0; channel < expected.Length; channel++)
        {
            Assert.Equal(expected[channel], rows[channel]["SSIM"].GetDouble(), 12);
            Assert.Equal(side * side, rows[channel]["ValidSsimWindows"].GetInt64());
            Assert.Equal(0, rows[channel]["InvalidSsimWindows"].GetInt64());
        }
        Assert.Equal(expected.Average(), Measurement(result, "comparison.ssim"), 12);

        double Expected(int first, int second) => (2 * first * second + c1) / (first * first + second * second + c1);
        static AlgorithmImageBuffer ConstantColor(uint value)
        {
            var pixels = new uint[side * side];
            Array.Fill(pixels, value);
            return new AlgorithmImageBuffer(side, side, side * 4, AlgorithmImageFormat.Bgra32,
                MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IntegerSsimReusesIdenticalChannelsInsideRoi(bool useCircle)
    {
        const int side = 257;
        ushort[] samples = new ushort[side * side * 3];
        ushort[] changed = new ushort[samples.Length];
        for (int offset = 0; offset < samples.Length; offset += 3)
        {
            samples[offset] = changed[offset] = 65534;
            samples[offset + 1] = 42000;
            changed[offset + 1] = 35000;
            samples[offset + 2] = changed[offset + 2] = 65535;
        }
        int centerOffset = (128 * side + 128) * 3;
        samples[centerOffset] = changed[centerOffset] = 65533;
        changed[0] = changed[2] = 0;
        using AlgorithmImageBuffer reference = UShort(samples, side, side, AlgorithmImageFormat.Bgr48);
        using AlgorithmImageBuffer candidate = UShort(changed, side, side, AlgorithmImageFormat.Bgr48);
        AlgorithmRoi roi = useCircle ? new CircleAlgorithmRoi(new AlgorithmPoint(128, 128), 116)
            : new RectangleAlgorithmRoi(1, 1, 255, 255);
        ImageComparisonParameters parameters = new()
        {
            SsimWindowSize = 255, SsimK1 = 0.000001, SsimK2 = 0.000001,
            SsimMinimumValidFraction = 1, EnableAlignmentPrecheck = false,
        };

        using AlgorithmResult result = await RunAsync(reference, candidate, parameters, roi);
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var rows = result.GetArtifact<AlgorithmTableArtifact>("image-comparison-channels")!.Rows;
        long windows = rows[1]["ValidSsimWindows"].GetInt64();
        Assert.InRange(windows, 1, 255 * 255);
        Assert.All(rows, row =>
        {
            Assert.Equal(windows, row["ValidSsimWindows"].GetInt64());
            Assert.Equal(0, row["InvalidSsimWindows"].GetInt64());
        });
        Assert.Equal(1, rows[0]["SSIM"].GetDouble());
        Assert.Equal(1, rows[2]["SSIM"].GetDouble());
        double c1 = Math.Pow(parameters.SsimK1 * ushort.MaxValue, 2);
        double green = (2.0 * 42000 * 35000 + c1) / (42000.0 * 42000 + 35000.0 * 35000 + c1);
        Assert.Equal(green, rows[1]["SSIM"].GetDouble(), 12);
        Assert.Equal((2 + green) / 3, Measurement(result, "comparison.ssim"), 12);
    }

    [Fact]
    public async Task SsimIsScaleConsistentForEightSixteenAndFloatInputs()
    {
        using AlgorithmImageBuffer byteReference = Gray8([0, 32, 64, 96, 128, 160, 192, 224, 255], 3, 3);
        using AlgorithmImageBuffer byteCandidate = Gray8([0, 40, 60, 100, 120, 170, 180, 230, 250], 3, 3);
        using AlgorithmResult byteResult = await RunAsync(byteReference, byteCandidate, new ImageComparisonParameters { SsimWindowSize = 3, EnableAlignmentPrecheck = false });

        ushort[] reference16 = byteReference.Data.Span.ToArray().Select(value => (ushort)(value * 257)).ToArray();
        ushort[] candidate16 = byteCandidate.Data.Span.ToArray().Select(value => (ushort)(value * 257)).ToArray();
        using AlgorithmImageBuffer ushortReference = UShort(reference16, 3, 3, AlgorithmImageFormat.Gray16);
        using AlgorithmImageBuffer ushortCandidate = UShort(candidate16, 3, 3, AlgorithmImageFormat.Gray16);
        using AlgorithmResult ushortResult = await RunAsync(ushortReference, ushortCandidate, new ImageComparisonParameters { SsimWindowSize = 3, EnableAlignmentPrecheck = false });

        float[] referenceFloat = byteReference.Data.Span.ToArray().Select(value => value / 255f).ToArray();
        float[] candidateFloat = byteCandidate.Data.Span.ToArray().Select(value => value / 255f).ToArray();
        using AlgorithmImageBuffer floatReference = Floats(referenceFloat, 3, 3, AlgorithmImageFormat.Gray32Float);
        using AlgorithmImageBuffer floatCandidate = Floats(candidateFloat, 3, 3, AlgorithmImageFormat.Gray32Float);
        using AlgorithmResult floatResult = await RunAsync(floatReference, floatCandidate, new ImageComparisonParameters { SsimWindowSize = 3, EnableAlignmentPrecheck = false });

        double expected = Measurement(byteResult, "comparison.ssim");
        Assert.Equal(expected, Measurement(ushortResult, "comparison.ssim"), 10);
        Assert.Equal(expected, Measurement(floatResult, "comparison.ssim"), 6);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IntegerRectangleSsimMatchesPackedRowsWithOddStrides(bool includeAlpha)
    {
        const int width = 7, height = 5, channelCount = 4;
        ushort[] left = Enumerable.Range(0, width * height * channelCount).Select(i => (ushort)(i * 931 % 65536)).ToArray();
        ushort[] right = Enumerable.Range(0, left.Length).Select(i => (ushort)((i * 577 + 1000) % 65536)).ToArray();
        using AlgorithmImageBuffer reference = UShort(left, width, height, AlgorithmImageFormat.Bgra64);
        using AlgorithmImageBuffer candidate = UShort(right, width, height, AlgorithmImageFormat.Bgra64);
        using AlgorithmImageBuffer paddedReference = PadRows(reference, 3);
        using AlgorithmImageBuffer paddedCandidate = PadRows(candidate, 5);
        RectangleAlgorithmRoi roi = new(2, 1, 4, 3);
        ImageComparisonParameters parameters = new() { SsimWindowSize = 3, EnableAlignmentPrecheck = false, IncludeAlphaInMetrics = includeAlpha };
        using AlgorithmResult packed = await RunAsync(reference, candidate, parameters, roi);
        using AlgorithmResult padded = await RunAsync(paddedReference, paddedCandidate, parameters, roi);

        Assert.Equal(AlgorithmResultStatus.Succeeded, padded.Status);
        Assert.Equal(12 * (includeAlpha ? 4 : 3), Measurement(padded, "comparison.ssim.valid_window_count"));
        Assert.Equal(Measurement(packed, "comparison.ssim"), Measurement(padded, "comparison.ssim"));
        Assert.Equal(
            packed.GetArtifact<AlgorithmTableArtifact>("image-comparison-channels")!.Rows.Select(row => row["SSIM"].GetDouble()),
            padded.GetArtifact<AlgorithmTableArtifact>("image-comparison-channels")!.Rows.Select(row => row["SSIM"].GetDouble()));

        static AlgorithmImageBuffer PadRows(AlgorithmImageBuffer image, int padding)
        {
            int stride = image.Stride + padding;
            byte[] pixels = new byte[stride * image.Height];
            Array.Fill(pixels, byte.MaxValue);
            for (int y = 0; y < image.Height; y++)
                image.Data.Span.Slice(y * image.Stride, image.Stride).CopyTo(pixels.AsSpan(y * stride));
            return new AlgorithmImageBuffer(image.Width, image.Height, stride, image.Format, pixels);
        }
    }

    [Theory]
    [InlineData(AlgorithmImageFormat.Gray8, 3)]
    [InlineData(AlgorithmImageFormat.Bgr48, 11)]
    [InlineData(AlgorithmImageFormat.Bgra64, 255)]
    public async Task IntegerSsimMatchesScalarPolygonForTheSameOddWidthRegion(AlgorithmImageFormat format, int windowSize)
    {
        using AlgorithmImageBuffer reference = Pattern(format, 35, 31);
        byte[] candidatePixels = reference.Data.ToArray();
        Array.Reverse(candidatePixels);
        using AlgorithmImageBuffer candidate = new(reference.Width, reference.Height, reference.Stride, format, candidatePixels);
        RectangleAlgorithmRoi rectangle = new(2, 3, 31, 25);
        PolygonAlgorithmRoi polygon = new([new(2, 3), new(32, 3), new(32, 27), new(2, 27)]);
        ImageComparisonParameters parameters = new() { SsimWindowSize = windowSize, EnableAlignmentPrecheck = false };

        using AlgorithmResult rectangular = await RunAsync(reference, candidate, parameters, rectangle);
        using AlgorithmResult scalar = await RunAsync(reference, candidate, parameters, polygon);
        Assert.Equal(AlgorithmResultStatus.Succeeded, rectangular.Status);
        Assert.Equal(AlgorithmResultStatus.Succeeded, scalar.Status);
        Assert.Equal(31 * 25 * format.Channels(), Measurement(rectangular, "comparison.ssim.valid_window_count"));
        Assert.Equal(Measurement(scalar, "comparison.ssim"), Measurement(rectangular, "comparison.ssim"));
        var actual = rectangular.GetArtifact<AlgorithmTableArtifact>("image-comparison-channels")!;
        var expected = scalar.GetArtifact<AlgorithmTableArtifact>("image-comparison-channels")!;
        Assert.Equal(AlgorithmJson.ToElement(expected.Rows).GetRawText(), AlgorithmJson.ToElement(actual.Rows).GetRawText());
    }

    [Fact]
    public async Task LargePaddedBgr48ArtifactsMatchScalarOutputRows()
    {
        const int width = 1027, height = 1024;
        using AlgorithmImageBuffer reference = Pattern(AlgorithmImageFormat.Bgr48, width, 2);
        byte[] reversed = reference.Data.ToArray();
        Array.Reverse(reversed);
        using AlgorithmImageBuffer candidate = new(width, 2, reference.Stride, reference.Format, reversed);
        using AlgorithmImageBuffer largeReference = RepeatPadded(reference, 3);
        using AlgorithmImageBuffer largeCandidate = RepeatPadded(candidate, 5);
        ImageComparisonParameters parameters = new()
        {
            EnableSsim = false, EnableAlignmentPrecheck = false, HeatmapMaximum = 23117,
        };

        using AlgorithmResult scalar = await RunAsync(reference, candidate, parameters);
        using AlgorithmResult large = await RunAsync(largeReference, largeCandidate, parameters);
        Assert.Equal(AlgorithmResultStatus.Succeeded, scalar.Status);
        Assert.Equal(AlgorithmResultStatus.Succeeded, large.Status);
        Assert.Equal(Measurement(scalar, "comparison.mse"), Measurement(large, "comparison.mse"));
        Assert.Equal(width * height * 3, Measurement(large, "comparison.finite_sample_count"));
        foreach (AlgorithmImageArtifact expected in scalar.Artifacts.OfType<AlgorithmImageArtifact>())
        {
            AlgorithmImageBuffer actual = Image(large, expected.Name);
            int stride = expected.Image.Stride;
            Assert.Equal(stride, actual.Stride);
            for (int y = 0; y < height; y++)
                Assert.True(expected.Image.Data.Span.Slice((y % 2) * stride, stride)
                    .SequenceEqual(actual.Data.Span.Slice(y * stride, stride)));
        }

        static AlgorithmImageBuffer RepeatPadded(AlgorithmImageBuffer source, int padding)
        {
            int stride = source.Stride + padding;
            byte[] data = new byte[stride * height];
            Array.Fill(data, byte.MaxValue);
            for (int y = 0; y < height; y++)
                source.Data.Span.Slice((y % 2) * source.Stride, source.Stride).CopyTo(data.AsSpan(y * stride));
            return new AlgorithmImageBuffer(source.Width, height, stride, source.Format, data);
        }
    }

    [Theory]
    [InlineData(ImageComparisonArtifactOutputs.All)]
    [InlineData(ImageComparisonArtifactOutputs.None)]
    public async Task RoiRestrictsMetricsAndSsimAndProducesRequestedArtifacts(ImageComparisonArtifactOutputs outputs)
    {
        byte[] referencePixels = new byte[400];
        byte[] candidatePixels = Enumerable.Repeat((byte)100, 400).ToArray();
        for (int y = 17; y < 19; y++)
            for (int x = 17; x < 19; x++) candidatePixels[y * 20 + x] = 0;
        using AlgorithmImageBuffer reference = Gray8(referencePixels, 20, 20);
        using AlgorithmImageBuffer candidate = Gray8(candidatePixels, 20, 20);
        RectangleAlgorithmRoi roi = new(17, 17, 2, 2);
        ImageComparisonParameters parameters = new() { SsimWindowSize = 3, EnableAlignmentPrecheck = false };
        using AlgorithmResult result = await RunAsync(reference, candidate, invocation: new AlgorithmInvocation
        {
            AlgorithmId = StandardAlgorithmIds.ImageComparison,
            ParameterSchemaVersion = parameters.SchemaVersion,
            Parameters = AlgorithmJson.ToElement(parameters),
            Roi = roi,
            Metadata = ImageComparisonOutputPlan.CreateMetadata(outputs),
        });

        Assert.Equal(0, Measurement(result, "comparison.mse"));
        Assert.Equal(4, Measurement(result, "comparison.finite_sample_count"));
        Assert.Equal(1, Measurement(result, "comparison.ssim"), 12);
        Assert.Equal(4, Measurement(result, "comparison.ssim.valid_window_count"));
        Assert.Equal(0, Measurement(result, "comparison.ssim.invalid_window_count"));
        Assert.NotNull(result.GetArtifact<AlgorithmGeometryArtifact>("comparison-roi"));
        Assert.Equal(AlgorithmOverlayLifetime.Transient, result.GetArtifact<AlgorithmOverlayArtifact>("comparison-roi-overlay")!.Lifetime);
        if (outputs == ImageComparisonArtifactOutputs.None)
            Assert.Empty(result.Artifacts.OfType<AlgorithmImageArtifact>());
        else
        {
            Assert.Equal(100, Image(result, "absolute-difference").Data.Span[399]);
            AlgorithmImageBuffer heatmap = Image(result, "difference-heatmap");
            Assert.Equal(new byte[] { 0, 0, 0 }, heatmap.Data.Span.Slice((19 * 20 + 19) * 3, 3).ToArray());
        }
    }

    [Theory]
    [MemberData(nameof(RoiCases))]
    public async Task RectangleCirclePolygonAndPhysicalRoiSharePixelCenterRules(AlgorithmRoi roi, double expectedPixels)
    {
        using AlgorithmImageBuffer reference = new(5, 5, 5, AlgorithmImageFormat.Gray8, new byte[25], 254, 254);
        using AlgorithmImageBuffer candidate = new(5, 5, 5, AlgorithmImageFormat.Gray8, new byte[25], 254, 254);
        ImageComparisonParameters parameters = new() { SsimWindowSize = 3, EnableAlignmentPrecheck = false };
        using AlgorithmResult result = await RunAsync(reference, candidate, roi: roi, parameters: parameters);
        Assert.Equal(expectedPixels, Measurement(result, "comparison.finite_sample_count"));
        Assert.Equal(expectedPixels, Measurement(result, "comparison.ssim.valid_window_count"));
        Assert.Equal(1, Measurement(result, "comparison.ssim"));
        using AlgorithmResult metricsOnly = await RunAsync(reference, candidate, invocation: new AlgorithmInvocation
        {
            AlgorithmId = StandardAlgorithmIds.ImageComparison,
            ParameterSchemaVersion = parameters.SchemaVersion,
            Parameters = AlgorithmJson.ToElement(parameters),
            Roi = roi,
            Metadata = ImageComparisonOutputPlan.CreateMetadata(ImageComparisonArtifactOutputs.None),
        });
        Assert.Equal(AlgorithmResultStatus.Succeeded, metricsOnly.Status);
        Assert.Equal(AlgorithmJson.ToElement(result.GetArtifact<AlgorithmMeasurementArtifact>("image-comparison")).GetRawText(),
            AlgorithmJson.ToElement(metricsOnly.GetArtifact<AlgorithmMeasurementArtifact>("image-comparison")).GetRawText());
    }

    public static TheoryData<AlgorithmRoi, double> RoiCases => new()
    {
        { new RectangleAlgorithmRoi(1, 1, 2, 2), 4 },
        { new RectangleAlgorithmRoi(1.25, 1.25, 2, 2), 4 },
        { new CircleAlgorithmRoi(new AlgorithmPoint(2, 2), 1), 5 },
        { new PolygonAlgorithmRoi([new(0, 0), new(2, 0), new(0, 2)]), 6 },
        { new RectangleAlgorithmRoi(0.1, 0.1, 0.2, 0.2) { CoordinateSpace = AlgorithmCoordinateSpace.Physical }, 4 },
        // Boundary tolerance can include integer pixels outside the nominal bounds.
        { new CircleAlgorithmRoi(new AlgorithmPoint(2, 2), 0.9999999998), 5 },
        { new PolygonAlgorithmRoi([new(0, 0), new(1.99999999999, 0), new(0, 1.99999999999)]), 6 },
        // Circle tolerance is normalized by its radius and can extend by more than one pixel.
        { new CircleAlgorithmRoi(new AlgorithmPoint(-2_100_000_000 + 1.99, 2), 2_100_000_000), 20 },
    };

    [Theory]
    [MemberData(nameof(PreparedRoiCases))]
    public void SamplingScanlinesPreserveMembershipAcrossTheFullImage(AlgorithmRoi roi)
    {
        const int width = 193, height = 181;
        using AlgorithmImageBuffer image = new(width, height, width, AlgorithmImageFormat.Gray8, new byte[width * height], 254, 508);
        var original = AlgorithmPixelRoi.Create(roi, image);
        var bounds = original.GetSamplingBounds(image);
        var prepared = original.WithCircleScanlines(CancellationToken.None, bounds).WithPolygonScanlines(CancellationToken.None, bounds);
        Assert.NotSame(original, prepared);
        Assert.Same(original.Geometry, prepared.Geometry);
        Assert.Equal(original.WasClipped, prepared.WasClipped);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            bool expected = original.Contains(x, y);
            bool actual = prepared.Contains(x, y);
            Assert.True(actual == expected, $"Membership differs at ({x}, {y}).");
        }
    }

    public static TheoryData<AlgorithmRoi> PreparedRoiCases => new()
    {
        new CircleAlgorithmRoi(new AlgorithmPoint(7.65, 3.2), 2.3) { CoordinateSpace = AlgorithmCoordinateSpace.Physical },
        new CircleAlgorithmRoi(new AlgorithmPoint(-2_100_000_000 + 65.99, 80), 2_100_000_000),
        new PolygonAlgorithmRoi([
            new(-12.4, 28), new(150.9999999999998, 28), new(150.9999999999998, 61.4),
            new(90.25, 61.4), new(90.25, 144.9999999999998), new(5.4, 144.9999999999998),
        ]),
    };

    [Fact]
    public async Task EmptyAndClippedRoiHaveStructuredBehavior()
    {
        using AlgorithmImageBuffer reference = Gray8(new byte[16], 4, 4);
        using AlgorithmImageBuffer candidate = Gray8(new byte[16], 4, 4);
        using AlgorithmResult empty = await RunAsync(reference, candidate, roi: new RectangleAlgorithmRoi(10, 10, 2, 2));
        Assert.Contains(empty.Failures, failure => failure.Code == "comparison_roi_empty");

        using AlgorithmImageBuffer reference2 = Gray8(new byte[16], 4, 4);
        using AlgorithmImageBuffer candidate2 = Gray8(new byte[16], 4, 4);
        using AlgorithmResult clipped = await RunAsync(reference2, candidate2, roi: new RectangleAlgorithmRoi(-1, -1, 3, 3),
            parameters: new ImageComparisonParameters { EnableSsim = false, EnableAlignmentPrecheck = false });
        Assert.Equal(4, Measurement(clipped, "comparison.finite_sample_count"));
        Assert.Contains(clipped.Diagnostics.Messages, message => message.Code == "comparison_roi_clipped");
    }

    [Theory]
    [InlineData(false, 690, 690.0 / 768)]
    [InlineData(true, 317, 1)]
    public async Task AlignmentPrecheckFindsKnownCandidateOffsetWithoutTransformingImages(
        bool useCircularRoi, int expectedSamples, double expectedOverlap)
    {
        const int width = 32;
        const int height = 24;
        byte[] left = PatternBytes(width, height);
        byte[] right = new byte[left.Length];
        const int shiftX = 2;
        const int shiftY = -1;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int targetX = x + shiftX;
                int targetY = y + shiftY;
                if (targetX >= 0 && targetX < width && targetY >= 0 && targetY < height)
                    right[targetY * width + targetX] = left[y * width + x];
            }
        }
        using AlgorithmImageBuffer reference = Gray8(left, width, height);
        using AlgorithmImageBuffer candidate = Gray8(right, width, height);
        using AlgorithmResult result = await RunAsync(reference, candidate, new ImageComparisonParameters
        {
            EnableSsim = false,
            AlignmentSearchRadius = 4,
            AlignmentMinimumOverlapFraction = 0.7,
            AlignmentMaximumSamples = 4096,
        }, roi: useCircularRoi ? new CircleAlgorithmRoi(new(11, 12), 10) : null);
        AlgorithmTableArtifact alignment = result.GetArtifact<AlgorithmTableArtifact>("image-comparison-alignment")!;
        IReadOnlyDictionary<string, JsonElement> row = Assert.Single(alignment.Rows);
        Assert.Equal("ok", row["Status"].GetString());
        Assert.Equal(shiftX, row["EstimatedShiftX"].GetInt32());
        Assert.Equal(shiftY, row["EstimatedShiftY"].GetInt32());
        Assert.Equal(1, row["BestCorrelation"].GetDouble(), 12);
        Assert.Equal(expectedSamples, row["SampleCount"].GetInt32());
        Assert.Equal(expectedOverlap, row["OverlapFraction"].GetDouble(), 12);
        Assert.Contains(result.Diagnostics.Messages, message => message.Code == "alignment_shift_suspected");
        Assert.NotNull(result.GetArtifact<AlgorithmGeometryArtifact>("alignment-precheck"));
        Assert.Equal(left, reference.Data.ToArray());
        Assert.Equal(right, candidate.Data.ToArray());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task DenseColorAlignmentKeepsShiftOverlapAndFiniteLuminanceRules(bool useRoi, bool floating)
    {
        const int width = 259, height = 257, channels = 4, shiftX = 7, shiftY = -5;
        float[] referenceSamples = new float[width * height * channels];
        float[] candidateSamples = new float[referenceSamples.Length];
        var random = new Random(9541);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int offset = (y * width + x) * channels;
            for (int c = 0; c < channels; c++) referenceSamples[offset + c] = random.NextSingle();
            int targetX = x + shiftX, targetY = y + shiftY;
            if (targetX < width && targetY >= 0)
                Array.Copy(referenceSamples, offset, candidateSamples, (targetY * width + targetX) * channels, channels);
        }
        if (floating)
        {
            candidateSamples[(45 * width + 57) * channels] = float.NaN;
            candidateSamples[(115 * width + 102) * channels + 1] = float.PositiveInfinity;
            candidateSamples[(95 * width + 77) * channels + 3] = float.NaN; // Alignment excludes alpha.
        }
        using AlgorithmImageBuffer reference = MakeImage(referenceSamples);
        using AlgorithmImageBuffer candidate = MakeImage(candidateSamples);

        using AlgorithmResult result = await RunAsync(reference, candidate, new ImageComparisonParameters
        {
            EnableSsim = false,
            AlignmentSearchRadius = 16,
        }, useRoi ? new RectangleAlgorithmRoi(25, 35, 209, 197) : null);
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var row = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("image-comparison-alignment")!.Rows);
        Assert.Equal("ok", row["Status"].GetString());
        Assert.Equal(shiftX, row["EstimatedShiftX"].GetInt32());
        Assert.Equal(shiftY, row["EstimatedShiftY"].GetInt32());
        Assert.Equal(useRoi ? 4 : 5, row["SampleStep"].GetInt32());
        int expectedSamples = useRoi ? 53 * 50 : 51 * 51 - (floating ? 2 : 0);
        Assert.Equal(expectedSamples, row["SampleCount"].GetInt32());
        Assert.Equal(useRoi ? 1 : expectedSamples / (double)(52 * 52), row["OverlapFraction"].GetDouble(), 12);
        Assert.Equal(1, row["BestCorrelation"].GetDouble(), 12);

        AlgorithmImageBuffer MakeImage(float[] values) => floating
            ? Floats(values, width, height, AlgorithmImageFormat.Bgra128Float)
            : UShort(values.Select(value => (ushort)(value * ushort.MaxValue)).ToArray(), width, height, AlgorithmImageFormat.Bgra64);
    }

    [Fact]
    public async Task PackedBgr48AlignmentPreservesShiftAndEdgesWithOddStride()
    {
        const int width = 253, height = 251, pixelBytes = 6, stride = width * pixelBytes + 3;
        const int shiftX = 7, shiftY = -5;
        byte[] left = new byte[stride * height], right = new byte[stride * height];
        var random = new Random(3670);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            Span<byte> pixel = left.AsSpan(y * stride + x * pixelBytes, pixelBytes);
            for (int c = 0; c < pixelBytes; c += 2)
                BinaryPrimitives.WriteUInt16LittleEndian(pixel[c..], (ushort)random.Next(ushort.MaxValue + 1));
            int targetX = x + shiftX, targetY = y + shiftY;
            if (targetX < width && targetY >= 0)
                pixel.CopyTo(right.AsSpan(targetY * stride + targetX * pixelBytes, pixelBytes));
        }
        using AlgorithmImageBuffer reference = new(width, height, stride, AlgorithmImageFormat.Bgr48, left);
        using AlgorithmImageBuffer candidate = new(width, height, stride, AlgorithmImageFormat.Bgr48, right);
        using AlgorithmResult result = await RunAsync(reference, candidate, new ImageComparisonParameters { EnableSsim = false });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var row = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("image-comparison-alignment")!.Rows);
        Assert.Equal("ok", row["Status"].GetString());
        Assert.Equal(shiftX, row["EstimatedShiftX"].GetInt32());
        Assert.Equal(shiftY, row["EstimatedShiftY"].GetInt32());
        Assert.Equal(4, row["SampleStep"].GetInt32());
        Assert.Equal(62 * 61, row["SampleCount"].GetInt32());
        Assert.Equal(1, row["BestCorrelation"].GetDouble(), 12);
    }

    [Fact]
    public async Task LargeAlignmentSearchKeepsTheFirstOfTiedPeaksAcrossRows()
    {
        const int width = 144, height = 120;
        byte[] values = new byte[width * height];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            values[y * width + x] = (byte)((x & 2) == 0 ? 10 : 110);

        using AlgorithmImageBuffer reference = Gray8(values, width, height);
        using AlgorithmImageBuffer candidate = reference.Clone();
        using AlgorithmResult result = await RunAsync(reference, candidate, new ImageComparisonParameters
        {
            EnableSsim = false,
            AlignmentSearchRadius = 8,
            AlignmentMinimumOverlapFraction = 1,
        }, roi: new RectangleAlgorithmRoi(12, 12, 120, 96));

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var row = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("image-comparison-alignment")!.Rows);
        Assert.Equal("ok", row["Status"].GetString());
        Assert.Equal(-8, row["EstimatedShiftX"].GetInt32());
        Assert.Equal(-8, row["EstimatedShiftY"].GetInt32());
        Assert.Equal(2_880, row["SampleCount"].GetInt64());
        Assert.Equal(1, row["BestCorrelation"].GetDouble(), 12);
        Assert.Equal(0, row["PeakMargin"].GetDouble());
    }

    [Fact]
    public async Task FlatContentProducesInconclusiveAlignmentDiagnostic()
    {
        using AlgorithmImageBuffer reference = Gray8(Enumerable.Repeat((byte)10, 16 * 16).ToArray(), 16, 16);
        using AlgorithmImageBuffer candidate = Gray8(Enumerable.Repeat((byte)10, 16 * 16).ToArray(), 16, 16);
        using AlgorithmResult result = await RunAsync(reference, candidate, new ImageComparisonParameters { EnableSsim = false });
        IReadOnlyDictionary<string, JsonElement> row = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("image-comparison-alignment")!.Rows);
        Assert.Equal("low_texture", row["Status"].GetString());
        Assert.Contains(result.Diagnostics.Messages, message => message.Code == "alignment_precheck_inconclusive");
    }

    [Theory]
    [InlineData(257, 257, 256, 17, 256)]
    [InlineData(10000, 1, 4096, 3, 3334)]
    [InlineData(1, 10000, 4096, 3, 3334)]
    [InlineData(86, 86, 300, 6, 225)]
    public async Task AlignmentPrecheckHonorsDeterministicSampleBound(int width, int height, int maximumSamples, int expectedStep, long expectedSamples)
    {
        byte[] values = PatternBytes(width, height);
        // Keep texture at the far end so a first-N cutoff on the long ROIs cannot produce a correlation.
        Array.Fill(values, (byte)10, 0, values.Length * 9 / 10);
        using AlgorithmImageBuffer reference = Gray8(values, width, height);
        using AlgorithmImageBuffer candidate = reference.Clone();
        using AlgorithmResult result = await RunAsync(reference, candidate, new ImageComparisonParameters
        {
            EnableSsim = false,
            AlignmentSearchRadius = 0,
            AlignmentMaximumSamples = maximumSamples,
        });
        IReadOnlyDictionary<string, JsonElement> row = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("image-comparison-alignment")!.Rows);
        Assert.InRange(row["SampleCount"].GetInt64(), 4, maximumSamples);
        Assert.Equal(expectedSamples, row["SampleCount"].GetInt64());
        Assert.Equal(expectedStep, row["SampleStep"].GetInt32());
        Assert.Equal("ok", row["Status"].GetString());
        Assert.Equal(1, row["BestCorrelation"].GetDouble(), 12);
    }

    [Fact]
    public async Task NonFiniteWindowsAreExcludedAndReportedWithoutLosingFinitePixelMetrics()
    {
        float[] values = Enumerable.Repeat(float.NaN, 9).ToArray();
        values[4] = 1;
        using AlgorithmImageBuffer reference = Floats(values, 3, 3, AlgorithmImageFormat.Gray32Float);
        using AlgorithmImageBuffer candidate = reference.Clone();
        using AlgorithmResult result = await RunAsync(reference, candidate, new ImageComparisonParameters
        {
            SsimWindowSize = 3,
            SsimMinimumValidFraction = 0.9,
            EnableAlignmentPrecheck = false,
        });

        Assert.Equal(1, Measurement(result, "comparison.finite_sample_count"));
        Assert.Null(result.GetArtifact<AlgorithmMeasurementArtifact>("image-comparison")!.Measurements
            .SingleOrDefault(value => value.Name == "comparison.ssim"));
        Assert.Equal(0, Measurement(result, "comparison.ssim.valid_window_count"));
        Assert.Equal(9, Measurement(result, "comparison.ssim.invalid_window_count"));
        Assert.Contains(result.Diagnostics.Messages, message => message.Code == "ssim_unavailable");
    }

    [Fact]
    public async Task CancellationDuringSsimReleasesTransferredInputs()
    {
        const int width = 512;
        const int height = 512;
        AlgorithmImageBuffer reference = Gray8(PatternBytes(width, height), width, height);
        AlgorithmImageBuffer candidate = reference.Clone();
        using CancellationTokenSource cancellation = new();
        InlineProgress progress = new(value =>
        {
            if (value.Stage == "comparison.ssim") cancellation.Cancel();
        });
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImageComparison, new ImageComparisonParameters()),
            Inputs = [Input("reference", reference, AlgorithmInputOwnership.Transferred), Input("candidate", candidate, AlgorithmInputOwnership.Transferred)],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
            Progress = progress,
        }, cancellation.Token);
        Assert.Equal(AlgorithmResultStatus.Cancelled, result.Status);
        Assert.True(reference.IsDisposed);
        Assert.True(candidate.IsDisposed);
    }

    [Fact]
    public async Task CancellationDuringAlignmentPrecheckReleasesTransferredInputs()
    {
        const int width = 512;
        const int height = 512;
        AlgorithmImageBuffer reference = Gray8(PatternBytes(width, height), width, height);
        AlgorithmImageBuffer candidate = reference.Clone();
        using CancellationTokenSource cancellation = new();
        InlineProgress progress = new(value =>
        {
            if (value.Stage == "comparison.alignment-precheck") cancellation.Cancel();
        });
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImageComparison, new ImageComparisonParameters { EnableSsim = false }),
            Inputs = [Input("reference", reference, AlgorithmInputOwnership.Transferred), Input("candidate", candidate, AlgorithmInputOwnership.Transferred)],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
            Progress = progress,
        }, cancellation.Token);
        Assert.Equal(AlgorithmResultStatus.Cancelled, result.Status);
        Assert.True(reference.IsDisposed);
        Assert.True(candidate.IsDisposed);
    }

    private static async Task<AlgorithmResult> RunAsync(
        AlgorithmImageBuffer reference,
        AlgorithmImageBuffer candidate,
        ImageComparisonParameters? parameters = null,
        AlgorithmRoi? roi = null,
        AlgorithmInvocation? invocation = null)
        => await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = invocation ?? AlgorithmInvocation.Create(StandardAlgorithmIds.ImageComparison, parameters ?? new ImageComparisonParameters(), roi),
            Inputs = [Input("reference", reference, AlgorithmInputOwnership.Borrowed), Input("candidate", candidate, AlgorithmInputOwnership.Borrowed)],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
        });

    private static AlgorithmInput Input(string name, AlgorithmImageBuffer image, AlgorithmInputOwnership ownership)
        => new() { Name = name, Image = image, Ownership = ownership, ColorSpace = "encoded-device-values" };

    private static double Measurement(AlgorithmResult result, string name)
        => result.GetArtifact<AlgorithmMeasurementArtifact>("image-comparison")!.Measurements.Single(value => value.Name == name).Value;

    private static AlgorithmImageBuffer Image(AlgorithmResult result, string name)
        => result.GetArtifact<AlgorithmImageArtifact>(name)!.Image;

    private static AlgorithmImageBuffer Pattern(AlgorithmImageFormat format, int width, int height)
    {
        int channels = format.Channels();
        if (format.BitsPerChannel() == 8)
        {
            byte[] values = new byte[width * height * channels];
            for (int index = 0; index < values.Length; index++) values[index] = (byte)((index * 37 + index / 7 * 13) % 251);
            return new AlgorithmImageBuffer(width, height, width * format.BytesPerPixel(), format, values);
        }
        if (format.BitsPerChannel() == 16)
        {
            ushort[] values = new ushort[width * height * channels];
            for (int index = 0; index < values.Length; index++) values[index] = (ushort)((index * 977 + index / 7 * 313) % 65521);
            return UShort(values, width, height, format);
        }
        float[] floats = new float[width * height * channels];
        for (int index = 0; index < floats.Length; index++) floats[index] = ((index * 37 + index / 7 * 13) % 251) / 250f;
        return Floats(floats, width, height, format);
    }

    private static byte[] PatternBytes(int width, int height)
    {
        byte[] values = new byte[width * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++) values[y * width + x] = (byte)((x * 31 + y * 47 + x * y * 7) % 251);
        return values;
    }

    private static AlgorithmImageBuffer Gray8(byte[] values, int width, int height)
        => new(width, height, width, AlgorithmImageFormat.Gray8, values.ToArray());

    private static AlgorithmImageBuffer Bgra32(byte[] values, int width, int height)
        => new(width, height, width * 4, AlgorithmImageFormat.Bgra32, values.ToArray());

    private static AlgorithmImageBuffer UShort(ushort[] values, int width, int height, AlgorithmImageFormat format)
        => new(width, height, width * format.BytesPerPixel(), format, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

    private static AlgorithmImageBuffer Floats(float[] values, int width, int height, AlgorithmImageFormat format)
        => new(width, height, width * format.BytesPerPixel(), format, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

    private sealed class InlineProgress(Action<AlgorithmProgress> report) : IProgress<AlgorithmProgress>
    {
        public void Report(AlgorithmProgress value) => report(value);
    }
}
