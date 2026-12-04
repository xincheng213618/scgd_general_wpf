using ColorVision.Algorithms;
using ColorVision.Engine.Templates.Jsons.RingGhost;
using ColorVision.ImageEditor.Algorithms;
using OpenCvSharp;
using System.Buffers.Binary;
using System.Reflection;
using System.Text.Json;

namespace ColorVision.UI.Tests;

public sealed class RingGhostMeasurementTests
{
    [Fact]
    public void CompactPolarSamplingStillChecksTheFullRayMargin()
    {
        const int width = 297, height = 241;
        var signal = new float[width * height];
        var ellipse = new RotatedRect(new Point2f(40, 120), new Size2f(70, 70), 3);
        var sample = typeof(DisplayMetrologyProvider).GetMethod("SampleRing", BindingFlags.NonPublic | BindingFlags.Static)!;
        // The local window ends well inside the image, while the full ray runs off the left edge.
        var error = Assert.Throws<TargetInvocationException>(() => sample.Invoke(null,
            [signal, width, height, ellipse, 0.1, 650, CancellationToken.None, 20, 50]));
        var inner = Assert.IsAssignableFrom<Exception>(error.InnerException);
        Assert.Equal("ring_margin_missing", inner.GetType().GetProperty("Code")?.GetValue(inner) as string);
    }

    [Fact]
    public void AngularMedianMatchesSortForRepeatedValuesAndExceptionalSamples()
    {
        const int angles = 720;
        var random = new Random(7331);
        // Include ties around the two middle ranks, empty signal, and arrays
        // that tend to produce unfavourable partitions.
        for (int i = 0; i < 40; i++)
            AssertMedian(Enumerable.Range(0, angles).Select(_ => random.Next(8) / 7d).ToArray());
        AssertMedian(Enumerable.Range(0, angles).Select(i => (double)i).ToArray());
        AssertMedian(Enumerable.Range(0, angles).Select(i => (double)(angles - i)).ToArray());
        AssertMedian(Enumerable.Range(0, angles).Select(i => (double)Math.Abs(i - angles / 2)).ToArray());
        AssertMedian(new double[angles]);
        AssertMedian(Enumerable.Repeat(double.MaxValue, angles).ToArray());

        var unusual = Enumerable.Range(0, angles).Select(i => i % 5 == 0 ? 0d : -0d).ToArray();
        AssertMedian(unusual);
        unusual[0] = double.NaN;
        unusual[1] = double.PositiveInfinity;
        unusual[2] = double.NegativeInfinity;
        AssertMedian(unusual);
    }

    private static void AssertMedian(double[] input)
    {
        var sorted = (double[])input.Clone();
        Array.Sort(sorted);
        int middle = sorted.Length / 2;
        double expected = (sorted[middle - 1] + sorted[middle]) / 2;
        double actual = DisplayMetrologyProvider.RingMedian((double[])input.Clone());
        Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(actual));
    }

    // Protect weak-signal photometry and the distinction between geometric candidates and physical orders.
    [Theory]
    [InlineData(100, 1, 1, 0)]
    [InlineData(180, .25, .8, .5)]
    [InlineData(180, 1, .8, .5)]
    [InlineData(650, .25, .8, .5)]
    public async Task AutomaticMeasurementHandlesScaleExposureAndEllipticity(int radius, double exposure, double aspect, double rotation)
    {
        using var image = Pattern(radius, exposure, aspect, rotation);
        using var result = await Run(image);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(";", result.Failures.Select(f => f.Message)));
        var data = result.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")!.Data;
        Assert.Equal("two_candidates_resolved", data.GetProperty("status").GetString());
        Assert.False(data.GetProperty("physicalOrderConfirmed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("gmr1Percent").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("gmr2Percent").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("productPass").ValueKind);
        var rows = result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")!.Rows;
        Assert.Equal(2, rows.Count);
        // Gaussian rings share their shape; half-height annulus means should preserve their known amplitude ratios.
        Assert.InRange(rows[0]["平均信号比_%"].GetDouble(), .70, .92);
        Assert.InRange(rows[1]["平均信号比_%"].GetDouble(), .24, .39);
        Assert.All(rows, row => Assert.Equal(JsonValueKind.Null, row["阶次"].ValueKind));
        Assert.InRange(data.GetProperty("centerX").GetDouble(), image.Width * .53 - 2, image.Width * .53 + 2);
        Assert.InRange(data.GetProperty("centerY").GetDouble(), image.Height * .47 - 2, image.Height * .47 + 2);
    }

    [Fact]
    public async Task LargePackedAndPaddedGray16ProduceIdenticalRingMeasurements()
    {
        using var packed = Pattern(730, .25, .8, .5);
        int stride = packed.Stride + 3;
        byte[] paddedData = new byte[stride * packed.Height];
        for (int y = 0; y < packed.Height; y++)
            packed.Data.Span.Slice(y * packed.Stride, packed.Stride).CopyTo(paddedData.AsSpan(y * stride, packed.Stride));
        using var padded = new AlgorithmImageBuffer(packed.Width, packed.Height, stride, AlgorithmImageFormat.Gray16, paddedData);

        using var expected = await Run(padded, RingGhostOrderMapping.OuterIsFirst);
        using var actual = await Run(packed, RingGhostOrderMapping.OuterIsFirst);
        Assert.Equal(AlgorithmResultStatus.Succeeded, expected.Status);
        Assert.Equal(AlgorithmResultStatus.Succeeded, actual.Status);
        Assert.Equal(2, actual.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")!.Rows.Count);
        Assert.Equal(JsonSerializer.Serialize(expected.Artifacts, AlgorithmJson.Options),
            JsonSerializer.Serialize(actual.Artifacts, AlgorithmJson.Options));
    }

    [Fact]
    public async Task ExplicitMappingChangesOnlyOrderAndNeverManufacturesAPass()
    {
        using var image = Pattern(160);
        using var first = await Run(image, RingGhostOrderMapping.OuterIsFirst);
        using var second = await Run(image, RingGhostOrderMapping.InnerIsFirst);
        var a = first.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")!.Data;
        var b = second.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")!.Data;
        Assert.True(a.GetProperty("physicalOrderConfirmed").GetBoolean());
        Assert.Equal(a.GetProperty("gmr1Percent").GetDouble(), b.GetProperty("gmr2Percent").GetDouble());
        Assert.Equal(a.GetProperty("gmr2Percent").GetDouble(), b.GetProperty("gmr1Percent").GetDouble());
        Assert.Equal(JsonValueKind.Null, b.GetProperty("productPass").ValueKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrPartialWeakRingRemainsUnresolvedEvenWithMapping(bool partial)
    {
        using var image = Pattern(160, second: partial, partial: partial);
        using var result = await Run(image, RingGhostOrderMapping.OuterIsFirst);
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")!.Rows);
        var data = result.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")!.Data;
        Assert.Equal("unresolved_ring_count", data.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("gmr2Percent").ValueKind);
    }

    [Theory]
    [InlineData("blank", "primary_ring_missing")]
    [InlineData("disk", "primary_ring_missing")]
    [InlineData("clipped", "primary_ring_missing")]
    public async Task InvalidReferenceCannotProduceARatio(string mode, string reason)
    {
        using var image = Pattern(160, mode: mode);
        using var result = await Run(image);
        Assert.Equal(AlgorithmResultStatus.Failed, result.Status);
        Assert.Contains(result.Failures, f => f.Code == reason);
        Assert.Empty(result.Artifacts);
    }

    // Separate radial peaks must survive candidate de-duplication even near the former 6% radius cutoff.
    [Theory]
    [InlineData(17)]
    [InlineData(18)]
    public async Task IndependentNearbyGhostRingsRemainTwoCandidates(int separation)
    {
        using var image = RadialPattern(300, r => 65535 * (.6 * Gaussian(r - 300, 7.5)
            + .0048 * Gaussian(r - 195, 3) + .0036 * Gaussian(r - (195 - separation), 3)));
        using var result = await Run(image, RingGhostOrderMapping.OuterIsFirst);
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Equal(2, result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")!.Rows.Count);
        var data = result.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")!.Data;
        Assert.True(data.GetProperty("gmr2Percent").GetDouble() > .5);
    }

    // A broad, complete annulus has a plateau rather than a single sharp maximum.
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task BroadPlateauGhostRingsAreNotDiscardedAsZeroProminence(double noiseAmplitudeDn)
    {
        using var image = RadialPattern(280, r => Math.Abs(r - 280) <= 6 ? 40000
            : Math.Abs(r - 196) <= 20 ? 200 : Math.Abs(r - 126) <= 20 ? 100 : 0,
            noiseAmplitudeDn: noiseAmplitudeDn);
        using var result = await Run(image, RingGhostOrderMapping.OuterIsFirst);
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Equal(2, result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")!.Rows.Count);
        var data = result.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")!.Data;
        Assert.True(data.GetProperty("gmr1Percent").GetDouble() > 0);
        Assert.True(data.GetProperty("gmr2Percent").GetDouble() > 0);
    }

    [Theory]
    [InlineData(65535, 1, 1, "存在存储满量程")]
    [InlineData(65280, 256, 1, "接近 16 位存储满量程")]
    [InlineData(65472, 64, 1, "接近 16 位存储满量程")]
    [InlineData(65520, 1, 1, "接近 16 位存储满量程")]
    [InlineData(65520, 16, 5, "接近 16 位存储满量程")]
    [InlineData(65532, 4, 1, "接近 16 位存储满量程")]
    [InlineData(65279, 1, 1, null)]
    [InlineData(60000, 1, 1, null)]
    [InlineData(16000, 16, 1, null)]
    [InlineData(4095, 1, 1, null)]
    public async Task RawPrimarySaturationWarnsWithoutHidingDiagnosticResults(int primaryDn, int quantizationStep,
        double decodeExponent, string? expectedWarning)
    {
        // The power-of-two steps represent lower-bit-depth images stored left-aligned in Gray16.
        int secondGhostDn = Math.Max(100, quantizationStep);
        using var image = RadialPattern(280, r => Math.Abs(r - 280) <= 6 ? primaryDn
            : Math.Abs(r - 196) <= 6 ? 2 * secondGhostDn : Math.Abs(r - 126) <= 6 ? secondGhostDn : 0,
            quantizationStep: quantizationStep);
        const RingGhostOrderMapping mapping = RingGhostOrderMapping.OuterIsFirst;
        using var result = await Run(image, mapping, decodeExponent);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(";", result.Failures.Select(f => f.Message)));
        var data = result.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")!.Data;
        string? warning = data.GetProperty("primarySaturationWarning").GetString();
        var measurement = LocalRingGhostResult.FromAlgorithm(result, image.Width, image.Height, mapping);
        Assert.Equal(warning, measurement.PrimarySaturationWarning);
        if (decodeExponent == 1)
        {
            Assert.Equal(2, result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")!.Rows.Count);
            Assert.Equal("MEASURED", measurement.MeasurementStatus);
            Assert.True(measurement.GMR1 > 0 && measurement.GMR2 > 0);
        }
        if (expectedWarning is null)
        {
            Assert.Null(warning);
        }
        else
        {
            Assert.Contains(expectedWarning, warning);
            var quality = result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-quality")!;
            Assert.Equal(warning, quality.Rows[0]["说明"].GetString());
        }
    }

    [Fact]
    public async Task SaturationInAnotherChannelOrStridePaddingPreservesRingMeasurements()
    {
        using var gray = Pattern(100, aspect: .8, rotation: .5);
        int stride = gray.Width * 6 + 10;
        byte[] pixels = new byte[stride * gray.Height];
        for (int y = 0; y < gray.Height; y++)
        {
            Span<byte> row = pixels.AsSpan(y * stride, stride);
            row[(gray.Width * 6)..].Fill(byte.MaxValue);
            ReadOnlySpan<byte> source = gray.Data.Span.Slice(y * gray.Stride, gray.Width * 2);
            for (int x = 0; x < gray.Width; x++)
            {
                if (y % 2 == 0) BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(x * 6, 2), ushort.MaxValue);
                source.Slice(x * 2, 2).CopyTo(row.Slice(x * 6 + 2, 2));
            }
        }

        using var color = new AlgorithmImageBuffer(gray.Width, gray.Height, stride, AlgorithmImageFormat.Bgr48, pixels);
        using var expected = await Run(gray);
        using var actual = await Run(color);
        Assert.Equal(AlgorithmResultStatus.Succeeded, expected.Status);
        Assert.Equal(expected.Status, actual.Status);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(expected.Artifacts), JsonSerializer.SerializeToUtf8Bytes(actual.Artifacts));
    }

    // Fixed pixel/byte budgets must not reject valid field images or their persisted results.
    [Fact]
    public async Task FullResolutionRingAboveFormerPixelAndByteBudgetsIsAccepted()
    {
        const int width = 10000, height = 10000, radius = 1000;
        var data = new byte[width * height * 6];
        for (int y = -radius - 16; y <= radius + 16; y++)
            for (int x = -radius - 16; x <= radius + 16; x++)
            {
                int squared = x * x + y * y;
                if (squared >= (radius - 16) * (radius - 16) && squared <= (radius + 16) * (radius + 16))
                    for (int channel = 0; channel < 3; channel++)
                        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(((y + height / 2) * width + x + width / 2) * 6 + channel * 2, 2), 40000);
            }
        using var image = new AlgorithmImageBuffer(width, height, width * 6, AlgorithmImageFormat.Bgr48, data);
        using var result = await Run(image);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(";", result.Failures.Select(f => f.Message)));
        Assert.Empty(result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")!.Rows);
        // Persistence must accept the same image domain as the algorithm, including normal zero results.
        new ColorVision.Engine.Templates.Jsons.RingGhost.LocalRingGhostResult
        {
            ImageWidth = width, ImageHeight = height, CandidateCount = 0,
            OrderMapping = RingGhostOrderMapping.OuterIsFirst, MeasurementStatus = "NOT_DETECTED",
            Regions = result.GetArtifact<AlgorithmGeometryArtifact>("display-regions")!.Geometries.ToArray(),
        }.Validate();
    }

    // Independent ring geometry must follow real displaced optical paths, not the main-image centre.
    [Theory]
    [InlineData(20, 0, false)]
    [InlineData(0, 25, false)]
    [InlineData(25, 15, true)]
    [InlineData(-30, -20, true)]
    public async Task DisplacedGhostRingsUseTheirOwnMeasurementEllipses(int dx, int dy, bool second)
    {
        const int center = 560;
        using var image = DisplacedPattern(dx, dy, second);
        using var result = await Run(image, RingGhostOrderMapping.OuterIsFirst);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(";", result.Failures.Select(f => f.Message)));
        var rows = result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")!.Rows;
        Assert.Equal(second ? 2 : 1, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.True(row["独立椭圆精修"].GetBoolean());
            Assert.InRange(row["中心X_px"].GetDouble(), center + dx - 4, center + dx + 4);
            Assert.InRange(row["中心Y_px"].GetDouble(), center + dy - 4, center + dy + 4);
            Assert.InRange(row["圆周支持率"].GetDouble(), 2.0 / 3, 1);
        });
        Assert.InRange(rows[0]["平均信号比_%"].GetDouble(), .72, .88);
        if (second) Assert.InRange(rows[1]["平均信号比_%"].GetDouble(), .25, .35);
    }

    // Angular-mean proposals must not turn a bright partial arc into a complete ghost ring.
    [Theory]
    [InlineData(.25)]
    [InlineData(.5)]
    public async Task DisplacedPartialArcDoesNotManufactureACompleteGhost(double visibleFraction)
    {
        using var image = DisplacedPattern(20, 0, false, visibleFraction);
        using var result = await Run(image);
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Empty(result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")!.Rows);
    }

    private static AlgorithmImageBuffer DisplacedPattern(int dx, int dy, bool second, double visibleFraction = 1)
    {
        const int size = 1120, center = size / 2;
        var data = new byte[size * size * 2];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                double r = Math.Sqrt(Math.Pow(x - center, 2) + Math.Pow(y - center, 2));
                double g = Math.Sqrt(Math.Pow(x - center - dx, 2) + Math.Pow(y - center - dy, 2));
                bool visible = Math.Abs(Math.Atan2(y - center - dy, x - center - dx)) <= Math.PI * visibleFraction;
                double value = .6 * Gaussian(r - 280, 12) + (visible ? .0048 * Gaussian(g - 196, 12)
                    + (second ? .0018 * Gaussian(g - 110, 12) : 0) : 0) + .00003;
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan((y * size + x) * 2, 2), (ushort)Math.Round(value * 65535));
            }
        return new AlgorithmImageBuffer(size, size, size * 2, AlgorithmImageFormat.Gray16, data);
    }

    private static ValueTask<AlgorithmResult> Run(AlgorithmImageBuffer image,
        RingGhostOrderMapping mapping = RingGhostOrderMapping.Unconfirmed, double decodeExponent = 1)
        => ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.RingGhost, new RingGhostMeasurementParameters { OrderMapping = mapping, DecodeExponent = decodeExponent }),
            Inputs = [new AlgorithmInput { Name = "source", Image = image, Ownership = AlgorithmInputOwnership.Borrowed, ColorSpace = "linear-device-values" }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local,
        });

    private static double Gaussian(double distance, double sigma) => Math.Exp(-distance * distance / (2 * sigma * sigma));

    private static AlgorithmImageBuffer RadialPattern(int radius, Func<double, double> signal,
        int quantizationStep = 1, double noiseAmplitudeDn = 0)
    {
        int width = radius * 4, height = radius * 4;
        var data = new byte[width * height * 2];
        var random = new Random(731);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                double r = Math.Sqrt(Math.Pow(x - width / 2.0, 2) + Math.Pow(y - height / 2.0, 2));
                double value = signal(r) + (random.NextDouble() * 2 - 1) * noiseAmplitudeDn;
                ushort sample = (ushort)Math.Clamp(Math.Round(value / quantizationStep) * quantizationStep, 0, 65535);
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan((y * width + x) * 2, 2), sample);
            }
        return new AlgorithmImageBuffer(width, height, width * 2, AlgorithmImageFormat.Gray16, data);
    }

    private static AlgorithmImageBuffer Pattern(int radius, double exposure = 1, double aspect = 1, double rotation = 0,
        bool second = true, bool partial = false, string mode = "rings")
    {
        int width = radius * 4, height = radius * 4;
        var data = new byte[width * height * 2];
        var random = new Random(731);
        double cx = mode == "clipped" ? radius * .5 : width * .53, cy = height * .47;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                double dx = x - cx, dy = y - cy;
                double u = dx * Math.Cos(rotation) + dy * Math.Sin(rotation), v = (-dx * Math.Sin(rotation) + dy * Math.Cos(rotation)) / aspect;
                double r = Math.Sqrt(u * u + v * v), sigma = radius * .025;
                double Gaussian(double target) => Math.Exp(-Math.Pow((r - target) / sigma, 2) / 2);
                double signal = .6 * Gaussian(radius) + .0048 * Gaussian(radius * .65)
                    + (second && (!partial || Math.Abs(Math.Atan2(v, u)) < Math.PI / 4) ? .0018 * Gaussian(radius * .38) : 0);
                if (mode == "blank") signal = 0;
                if (mode == "disk") signal = r < radius ? .6 : 0;
                signal = Math.Max(0, signal + .00005 + (random.NextDouble() - .5) * .0001) * exposure;
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan((y * width + x) * 2, 2), (ushort)Math.Clamp(Math.Round(signal * 65535), 0, 65535));
            }
        return new AlgorithmImageBuffer(width, height, width * 2, AlgorithmImageFormat.Gray16, data);
    }
}
