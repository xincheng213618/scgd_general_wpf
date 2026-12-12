using ColorVision.Algorithms;
using ColorVision.Engine.Templates.Jsons.RingGhost;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms;
using OpenCvSharp;
using System.Buffers.Binary;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class RingGhostMeasurementTests
{
    [Theory]
    [InlineData(16, false, true)]
    [InlineData(10, false, true)]
    [InlineData(10, true, true)]
    [InlineData(2, true, false)]
    public async Task TightFrameUsesTheVisibleOuterFlankOfThePrimaryRing(int outsidePixels, bool allSides, bool measurable)
    {
        const int radius = 220;
        using var full = RadialPattern(radius, r => 10 + 39000 * Gaussian(r - radius, 5)
            + 310 * Gaussian(r - 150, 4) + 155 * Gaussian(r - 90, 4));
        int left = full.Width / 2 - radius - outsidePixels;
        int top = allSides ? left : 0;
        int width = full.Width - left - top, height = full.Height - 2 * top;
        var pixels = new byte[width * height * 2];
        for (int y = 0; y < height; y++)
            full.Data.Span.Slice((y + top) * full.Stride + left * 2, width * 2).CopyTo(pixels.AsSpan(y * width * 2));
        using var cropped = new AlgorithmImageBuffer(width, height, width * 2, AlgorithmImageFormat.Gray16, pixels);
        using var result = await Run(cropped, RingGhostOrderMapping.OuterIsFirst);
        if (!measurable)
        {
            Assert.Equal(AlgorithmResultStatus.Failed, result.Status);
            Assert.Empty(result.Artifacts);
            return;
        }

        using var reference = await Run(full, RingGhostOrderMapping.OuterIsFirst);
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Equal(AlgorithmResultStatus.Succeeded, reference.Status);
        for (int order = 1; order <= 2; order++)
            Assert.InRange(CandidatePercent(result, order) / CandidatePercent(reference, order), .98, 1.02);
    }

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
        Assert.Equal(CandidatePercent(first, 1), CandidatePercent(second, 2));
        Assert.Equal(CandidatePercent(first, 2), CandidatePercent(second, 1));
        Assert.True(CandidatePercent(first, 1) > CandidatePercent(first, 2));
        foreach (var result in new[] { first, second })
        {
            var details = result.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")!.Data;
            Assert.Equal(JsonValueKind.Null, details.GetProperty("gmr1Percent").ValueKind);
            Assert.Equal(JsonValueKind.Null, details.GetProperty("gmr2Percent").ValueKind);
            var metrics = result.Artifacts.OfType<AlgorithmMeasurementArtifact>().SelectMany(artifact => artifact.Measurements);
            Assert.DoesNotContain(metrics, metric => metric.Name.StartsWith("GMR", StringComparison.Ordinal));
            Assert.Contains(metrics, metric => metric.Name == "ring_candidate_A_percent");
            Assert.Contains(metrics, metric => metric.Name == "ring_candidate_B_percent");
        }
        Assert.Equal(JsonValueKind.Null, b.GetProperty("productPass").ValueKind);
    }

    [Fact]
    public async Task CalibratedFloatLuminanceSupportsCandelaScaleWithoutFalseSaturation()
    {
        // Simulate a calibrated CIE Y / Radiant luminance map peaking around 1,800 cd/m² with slight negative zero-floor noise.
        const int radius = 160, width = radius * 4, height = radius * 4;
        var floats = new float[width * height];
        var random = new Random(731);
        double cx = width * .52, cy = height * .48, sigma = radius * .025;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            double r = Math.Sqrt(Math.Pow(x - cx, 2) + Math.Pow(y - cy, 2));
            double G(double target) => Math.Exp(-Math.Pow((r - target) / sigma, 2) / 2);
            double lum = 1800.0 * G(radius) + 12.6 * G(radius * .62) + 4.5 * G(radius * .42) + (random.NextDouble() - .5) * .04;
            floats[y * width + x] = (float)lum;
        }
        byte[] bytes = new byte[floats.Length * sizeof(float)];
        Buffer.BlockCopy(floats, 0, bytes, 0, bytes.Length);
        using var image = new AlgorithmImageBuffer(width, height, width * sizeof(float), AlgorithmImageFormat.Gray32Float, bytes);
        using var result = await Run(image, RingGhostOrderMapping.OuterIsFirst, decodeExponent: 2, colorSpace: AlgorithmInput.CieLuminance);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(";", result.Failures.Select(f => f.Message)));
        var data = result.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")!.Data;
        Assert.Equal(JsonValueKind.Null, data.GetProperty("primarySaturationWarning").ValueKind);
        Assert.Equal("luminance", data.GetProperty("signalUnit").GetString());
        using var relative = await Run(image, RingGhostOrderMapping.BrighterIsFirst);
        var relativeData = relative.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")!.Data;
        Assert.Equal("relative-signal", relativeData.GetProperty("signalUnit").GetString());
        Assert.True(CandidatePercent(relative, 1) > CandidatePercent(relative, 2));
        Assert.Equal(JsonValueKind.Null, relativeData.GetProperty("gmr1Percent").ValueKind);
        Assert.Equal(JsonValueKind.Null, relativeData.GetProperty("gmr2Percent").ValueKind);
        Assert.False(relativeData.GetProperty("physicalOrderConfirmed").GetBoolean());
        Assert.Equal(data.GetProperty("primaryMean").GetDouble(), relativeData.GetProperty("primaryMean").GetDouble());
        Assert.True(data.GetProperty("primaryMean").GetDouble() > 1000);
        Assert.InRange(data.GetProperty("gmr1Percent").GetDouble(), .55, .85);
        Assert.InRange(data.GetProperty("gmr2Percent").GetDouble(), .18, .35);
        var metrics = result.Artifacts.OfType<AlgorithmMeasurementArtifact>().SelectMany(artifact => artifact.Measurements);
        Assert.Equal(CandidatePercent(relative, 1), metrics.Single(m => m.Name == "GMR1_percent").Value);
        Assert.Equal(CandidatePercent(relative, 2), metrics.Single(m => m.Name == "GMR2_percent").Value);
    }

    [Fact]
    public async Task LuminanceRatioAveragesSignedPixelsAfterDarkCorrection()
    {
        const int size = 1024;
        var samples = new float[size * size];
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            double dx = x - (size - 1) / 2.0, dy = y - (size - 1) / 2.0;
            double radius = Math.Sqrt(dx * dx + dy * dy);
            double Band(double peak) => Math.Clamp((12 - Math.Abs(radius - peak)) / 2, 0, 1);
            double darkResidual = (x + y) % 2 == 0 ? 1 : -1;
            samples[y * size + x] = (float)(500 * Band(340) + 3.5 * Band(230) + .25 * Band(128) + darkResidual);
        }
        var bytes = new byte[samples.Length * sizeof(float)];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        using var image = new AlgorithmImageBuffer(size, size, size * sizeof(float), AlgorithmImageFormat.Gray32Float, bytes);
        using var result = await Run(image, RingGhostOrderMapping.OuterIsFirst, colorSpace: AlgorithmInput.CieLuminance);
        var data = result.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")!.Data;
        Assert.InRange(data.GetProperty("gmr2Percent").GetDouble(), .045, .055);
    }

    [Fact]
    public async Task IsolatedHotPixelsInPrimaryRingDoNotTriggerFalseSaturation()
    {
        using var image = Pattern(160);
        Span<byte> span = System.Runtime.InteropServices.MemoryMarshal.AsBytes(
            System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(image.Data.Span), image.Data.Length));
        int cx = (int)Math.Round(image.Width * .53), cy = (int)Math.Round(image.Height * .47);
        // Inject 4 isolated full-scale hot pixels directly on the primary ring crest.
        foreach (var (hx, hy) in new[] { (cx + 160, cy), (cx - 160, cy), (cx, cy + 160), (cx, cy - 160) })
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice((hy * image.Width + hx) * 2, 2), ushort.MaxValue);
        using var result = await Run(image, RingGhostOrderMapping.OuterIsFirst);
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var data = result.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")!.Data;
        Assert.Equal(JsonValueKind.Null, data.GetProperty("primarySaturationWarning").ValueKind);
    }

    [Fact]
    public async Task TightFovRingPatternSucceedsWithFifteenPercentTopBottomMargin()
    {
        const int radius = 200, width = 640, height = 468; // 234 / 200 = 1.17x outer radius vertically (< former 1.30x)
        var data = new byte[width * height * 2];
        double cx = width / 2.0, cy = height / 2.0, sigma = radius * .025;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            double r = Math.Sqrt(Math.Pow(x - cx, 2) + Math.Pow(y - cy, 2));
            double G(double target) => Math.Exp(-Math.Pow((r - target) / sigma, 2) / 2);
            double signal = .6 * G(radius) + .0048 * G(radius * .62) + .0018 * G(radius * .44) + .00003;
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan((y * width + x) * 2, 2), (ushort)Math.Round(signal * 65535));
        }
        using var image = new AlgorithmImageBuffer(width, height, width * 2, AlgorithmImageFormat.Gray16, data);
        using var result = await Run(image, RingGhostOrderMapping.OuterIsFirst);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(";", result.Failures.Select(f => f.Message)));
        Assert.Equal(2, result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")!.Rows.Count);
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
    [InlineData(1.0, true)]
    [InlineData(0.25, false)]
    [InlineData(0.0, false)]
    public async Task BackgroundSeparationRecoversAFullWeakRingAndRejectsItsArcOrHalo(double fraction, bool shouldEstimate)
    {
        using var image = WeakShoulderPattern(fraction);
        const RingGhostOrderMapping mapping = RingGhostOrderMapping.OuterIsFirst;
        using var result = await Run(image, mapping);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(";", result.Failures.Select(f => f.Message)));
        var rows = result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")!.Rows;
        var output = LocalRingGhostResult.FromAlgorithm(result, image.Width, image.Height, mapping);
        Assert.Equal(shouldEstimate, output.InnerRingEstimated);
        Assert.Equal(shouldEstimate ? 2 : 1, rows.Count);
        Assert.Null(output.UnresolvedInnerRing);
        if (shouldEstimate)
        {
            Assert.True(rows[1]["弱环估计"].GetBoolean());
            Assert.InRange(rows[1]["环半径_px"].GetDouble(), 121, 138);
            Assert.InRange(rows[1]["圆周支持率"].GetDouble(), 2.0 / 3, 1.0);
            Assert.InRange(rows[1]["平均信号比_%"].GetDouble(), .2, .5);
            Assert.NotNull(output.ResultWarning);
        }
    }

    [Theory]
    [InlineData(1.0, true, true)]
    [InlineData(1.0, false, true)]
    [InlineData(0.50, true, false)]
    [InlineData(0.25, true, false)]
    [InlineData(0.0, true, false)]
    public async Task OuterTrackRecoversDisplacedNarrowRingWithOrWithoutInnerRing(double fraction, bool includeInnerRing, bool shouldEstimate)
    {
        using var image = NarrowOuterRingPattern(fraction, includeInnerRing);
        const RingGhostOrderMapping mapping = RingGhostOrderMapping.OuterIsFirst;
        using var result = await Run(image, mapping);
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var rows = result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")!.Rows;
        int expectedCount = (includeInnerRing ? 1 : 0) + (shouldEstimate ? 1 : 0);
        Assert.Equal(expectedCount, rows.Count);
        if (shouldEstimate)
        {
            Assert.True(rows[0]["弱环估计"].GetBoolean());
            Assert.InRange(rows[0]["环半径_px"].GetDouble(), 216, 225);
            Assert.InRange(rows[0]["圆周支持率"].GetDouble(), 2.0 / 3, 1);
            Assert.True(rows[0]["平均信号比_%"].GetDouble() > 0);
            if (includeInnerRing) Assert.True(rows[1]["平均信号比_%"].GetDouble() > 0);
            var aligned = result.GetArtifact<AlgorithmTableArtifact>("ring-aligned-profiles")!.Rows;
            Assert.Contains(aligned, row => row["候选"].GetString() == "A");
            Assert.All(aligned, row => Assert.Contains(row["候选"].GetString(), new[] { "A", "B" }));
        }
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
        Assert.True(CandidatePercent(result, 2) > .5);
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
        Assert.True(CandidatePercent(result, 1) > 0);
        Assert.True(CandidatePercent(result, 2) > 0);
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
            Assert.True(CandidatePercent(result, 1) > 0 && CandidatePercent(result, 2) > 0);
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

    private static double CandidatePercent(AlgorithmResult result, int order)
        => result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")!.Rows
            .Single(row => row["阶次"].GetInt32() == order)["平均信号比_%"].GetDouble();

    private static ValueTask<AlgorithmResult> Run(AlgorithmImageBuffer image,
        RingGhostOrderMapping mapping = RingGhostOrderMapping.Unconfirmed, double decodeExponent = 1,
        string colorSpace = "linear-device-values")
        => ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.RingGhost, new RingGhostMeasurementParameters { OrderMapping = mapping, DecodeExponent = decodeExponent }),
            Inputs = [new AlgorithmInput { Name = "source", Image = image, Ownership = AlgorithmInputOwnership.Borrowed, ColorSpace = colorSpace }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local,
        });

    private static double Gaussian(double distance, double sigma) => Math.Exp(-distance * distance / (2 * sigma * sigma));

    [Theory]
    [InlineData(1.32, true, false)]
    [InlineData(1.32, true, true)]
    [InlineData(1.15, true, true)]
    [InlineData(.85, false, true)]
    [InlineData(0, false, true)]
    public async Task DisplacedShoulderCanProduceAnInitialResultWithoutAFormalSecondRatio(double returnHalfAngle, bool shouldLocate, bool calibrated)
    {
        const int size = 900;
        int pixelBytes = calibrated ? 4 : 2;
        var pixels = new byte[size * size * pixelBytes];
        static double Step(double position, double width) => 1 / (1 + Math.Exp(-position / width));
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            double dx = x - 452.7, dy = y - 447.2;
            double radius = Math.Sqrt(dx * dx + dy * dy);
            double innerX = dx - 23, innerY = dy + 8;
            double innerRadius = Math.Sqrt(innerX * innerX + innerY * innerY);
            double angle = Math.Abs(Math.Atan2(innerY, innerX));
            double returnArc = 1 - Step(angle - returnHalfAngle, .06);
            double signal = 40 + 39000 * Gaussian(radius - 260, 5) + 280 * Gaussian(radius - 196, 6)
                + 150 * Step(innerRadius - 110, 4) + 35 * (1 - 2 * returnArc) * Step(innerRadius - 149, 6);
            var sample = pixels.AsSpan((y * size + x) * pixelBytes, pixelBytes);
            if (calibrated) BinaryPrimitives.WriteSingleLittleEndian(sample, (float)Math.Round(signal));
            else BinaryPrimitives.WriteUInt16LittleEndian(sample, (ushort)Math.Round(signal));
        }

        using var image = new AlgorithmImageBuffer(size, size, size * pixelBytes,
            calibrated ? AlgorithmImageFormat.Gray32Float : AlgorithmImageFormat.Gray16, pixels);
        const RingGhostOrderMapping mapping = RingGhostOrderMapping.OuterIsFirst;
        using var result = await Run(image, mapping, colorSpace: calibrated ? AlgorithmInput.CieLuminance : "linear-device-values");
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var output = LocalRingGhostResult.FromAlgorithm(result, size, size, mapping);
        Assert.Equal(1, output.CandidateCount);
        Assert.Equal(shouldLocate, output.UnresolvedInnerRing != null);
        Assert.Equal(shouldLocate ? "SECOND_DETECTED" : "SECOND_NOT_DETECTED", output.MeasurementStatus);
        var ratios = output.GetOutputRatios();
        Assert.Equal(!shouldLocate, ratios.ContainsKey(calibrated ? "GMR2" : "ReferenceRatio2Percent"));
        Assert.Equal(shouldLocate && calibrated, ratios.ContainsKey("InitialGMR2Percent"));
        if (shouldLocate && calibrated)
        {
            double initial = ratios["InitialGMR2Percent"];
            Assert.InRange(initial, .35, .7);
            var data = result.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")!.Data;
            // The outer flank returns on a partial arc. Sectors still rising cannot supply its mean.
            Assert.InRange(data.GetProperty("initialInnerSamplingCoverage").GetDouble(), 1.0 / 3, .45);
            WpfTestHost.Invoke(() =>
            {
                string[] text = ReadText(RingGhostResultView.Create(result)).ToArray();
                int initialLabel = Array.IndexOf(text, global::ColorVision.ImageEditor.DisplayText.Get("二阶初测"));
                Assert.True(initialLabel >= 0, "The result view must label the initial second-order estimate.");
                Assert.Contains($"{initial:0.##}%", text.Skip(initialLabel + 1));

                static IEnumerable<string> ReadText(DependencyObject element)
                {
                    if (element is TextBlock textBlock)
                        yield return textBlock.Text;
                    foreach (var child in LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>())
                        foreach (string value in ReadText(child))
                            yield return value;
                }
            });
        }
        if (output.UnresolvedInnerRing is { } contour)
        {
            double left = contour.Points.Min(point => point.X), right = contour.Points.Max(point => point.X);
            double top = contour.Points.Min(point => point.Y), bottom = contour.Points.Max(point => point.Y);
            Assert.InRange((left + right) / 2, 473, 479);
            Assert.InRange((top + bottom) / 2, 436, 442);
            Assert.InRange((right - left + bottom - top) / 4, 107, 113);
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-18, 14)]
    public async Task DoubleEccentricNarrowOuterAndBroadInnerRingsResolveBothOrdersAcrossTranslations(int shiftX, int shiftY)
    {
        const int size = 960;
        const double primaryRadius = 260;
        double cx = 472.4 + shiftX, cy = 468.6 + shiftY;
        var floats = new float[size * size];
        var random = new Random(20261207);
        static double Step(double position, double width) => 1 / (1 + Math.Exp(-position / width));

        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            double dx = x - cx, dy = y - cy;
            double rPrimary = Math.Sqrt(dx * dx + dy * dy);
            double rOuter = Math.Sqrt((dx - 1.5) * (dx - 1.5) + (dy + 8.5) * (dy + 8.5));
            double rInner = Math.Sqrt((dx - 23.5) * (dx - 23.5) + (dy + 7.5) * (dy + 7.5));
            double rHole = Math.Sqrt((dx + 4.0) * (dx + 4.0) + (dy + 19.0) * (dy + 19.0));

            double haloSlope = Math.Clamp(rPrimary / primaryRadius - .30, 0, .68);
            double halo = .24 + .42 * haloSlope + .65 * haloSlope * haloSlope;
            double broadInner = .46 * Step(rInner - 115, 4.5) * (1 - Step(rInner - 165, 6.0));
            double holeRipple = .07 * Gaussian(rHole - 82, 6.5);
            double narrowOuter = .62 * Gaussian(rOuter - 198, 4.4);
            double primary = 520.0 * Gaussian(rPrimary - primaryRadius, 5.8);
            double noise = (random.NextDouble() - .5) * .04;
            floats[y * size + x] = (float)(halo + broadInner + holeRipple + narrowOuter + primary + noise);
        }

        byte[] bytes = new byte[floats.Length * sizeof(float)];
        Buffer.BlockCopy(floats, 0, bytes, 0, bytes.Length);
        using var image = new AlgorithmImageBuffer(size, size, size * sizeof(float), AlgorithmImageFormat.Gray32Float, bytes);
        const RingGhostOrderMapping mapping = RingGhostOrderMapping.OuterIsFirst;
        using var result = await Run(image, mapping, colorSpace: AlgorithmInput.CieLuminance);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(";", result.Failures.Select(f => f.Message)));

        var output = LocalRingGhostResult.FromAlgorithm(result, size, size, mapping);
        Assert.Equal(2, output.CandidateCount);
        Assert.Equal("MEASURED", output.MeasurementStatus);
        Assert.Null(output.UnresolvedInnerRing);
        Assert.True(output.GMR1 > output.GMR2);
        Assert.InRange(output.GMR1, .20, .34);
        Assert.InRange(output.GMR2, .14, .24);

        var rows = result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")!.Rows;
        Assert.Equal(2, rows.Count);
        Assert.InRange(rows[1]["中心X_px"].GetDouble(), cx + 23.5 - 8, cx + 23.5 + 8);
        Assert.InRange(rows[1]["中心Y_px"].GetDouble(), cy - 7.5 - 8, cy - 7.5 + 8);
        Assert.True(rows[1]["外边界_px"].GetDouble() - rows[1]["内边界_px"].GetDouble() >= 30);
    }

    [Theory]
    [InlineData("noisy_step")]
    [InlineData("partial_broad_arc")]
    public async Task BroadDisplacedFlatStepOrPartialArcDoesNotManufactureSecondOrderGhost(string mode)
    {
        const int size = 900;
        var pixels = new byte[size * size * 2];
        var random = new Random(9071);
        static double Step(double position, double width) => 1 / (1 + Math.Exp(-position / width));

        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            double dx = x - 450.0, dy = y - 450.0;
            double radius = Math.Sqrt(dx * dx + dy * dy);
            double innerX = dx - 22.0, innerY = dy + 7.0;
            double innerRadius = Math.Sqrt(innerX * innerX + innerY * innerY);
            double innerFeature = mode == "noisy_step"
                ? 140 * Step(innerRadius - 112, 4.0)
                : Math.Abs(Math.Atan2(innerY, innerX)) <= .40 * Math.PI
                    ? 140 * Step(innerRadius - 112, 4.0) * (1 - Step(innerRadius - 156, 5.0))
                    : 0;
            double signal = 45 + 39000 * Gaussian(radius - 260, 5.2) + 260 * Gaussian(radius - 196, 5.5)
                + innerFeature + (random.NextDouble() - .5) * 6.0;
            BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan((y * size + x) * 2, 2), (ushort)Math.Clamp(Math.Round(signal), 0, 65535));
        }

        using var image = new AlgorithmImageBuffer(size, size, size * 2, AlgorithmImageFormat.Gray16, pixels);
        const RingGhostOrderMapping mapping = RingGhostOrderMapping.OuterIsFirst;
        using var result = await Run(image, mapping);
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var output = LocalRingGhostResult.FromAlgorithm(result, size, size, mapping);
        Assert.Equal(1, output.CandidateCount);
        Assert.Null(output.UnresolvedInnerRing);
    }

    [Theory]
    [InlineData(36, -12, .68, 48, 1, 0, 1.0, true)]
    [InlineData(36, -12, .68, 48, 1, 0, .35, false)]
    [InlineData(48, -48, .76, 27, .55, 12, 1.0, true)]
    [InlineData(-48, 48, .76, 27, 1.4, 12, 1.0, true)]
    [InlineData(70, 0, .76, 48, 1, 8, 1.0, true)]
    [InlineData(0, -70, .76, 48, 1, 8, 1.0, true)]
    [InlineData(48, -48, .76, 27, .55, 12, .35, false)]
    public async Task EccentricInnerRingPositionIsRecoveredAcrossDirectionsAndPartialArcsAreRejected(
        int offsetX, int offsetY, double outerFraction, double contrast, double exposure, double noise, double arcFraction, bool shouldResolveSecond)
    {
        const int size = 960, center = size / 2, radius = 280;
        var pixels = new byte[size * size * 2];
        var random = new Random(20261207);
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            double dx = x - center, dy = y - center;
            double radial = Math.Sqrt(dx * dx + dy * dy);
            double ghostX = dx - offsetX, ghostY = dy - offsetY;
            double ghostRadius = Math.Sqrt(ghostX * ghostX + ghostY * ghostY);
            double slope = Math.Clamp(radial / radius - .25, 0, .62);
            double value = 55 + 110 * slope + 480 * slope * slope
                + 39000 * Gaussian(radial - radius, 6.8) + 210 * Gaussian(radial - outerFraction * radius, 7.5);
            if (Math.Abs(Math.Atan2(ghostY, ghostX)) <= arcFraction * Math.PI)
                value += contrast * Gaussian(ghostRadius - .44 * radius, 5.2);
            double sample = value * exposure + (random.NextDouble() - .5) * noise;
            BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan((y * size + x) * 2, 2), (ushort)Math.Round(sample));
        }

        using var image = new AlgorithmImageBuffer(size, size, size * 2, AlgorithmImageFormat.Gray16, pixels);
        const RingGhostOrderMapping mapping = RingGhostOrderMapping.OuterIsFirst;
        using var result = await Run(image, mapping);
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var rows = result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")!.Rows;
        Assert.Equal(shouldResolveSecond ? 2 : 1, rows.Count);
        if (shouldResolveSecond)
        {
            Assert.InRange(rows[1]["中心X_px"].GetDouble(), center + offsetX - 5, center + offsetX + 5);
            Assert.InRange(rows[1]["中心Y_px"].GetDouble(), center + offsetY - 5, center + offsetY + 5);
            Assert.InRange(rows[1]["环半径_px"].GetDouble(), .44 * radius - 3, .44 * radius + 3);
        }
    }

    private static AlgorithmImageBuffer NarrowOuterRingPattern(double fraction, bool includeInnerRing = true)
    {
        const int size = 1024, center = size / 2, radius = 280;
        var data = new byte[size * size * 2];
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            double dx = x - center, dy = y - center;
            double radial = Math.Sqrt(dx * dx + dy * dy);
            double ghostX = dx - 9, ghostY = dy + 4;
            double ghostRadius = Math.Sqrt(ghostX * ghostX + ghostY * ghostY);
            double slope = Math.Clamp(radial / radius - .64, 0, .65);
            double value = 18 + 180 * slope + 440 * slope * slope
                + 39000 * Gaussian(radial - radius, 7)
                + (includeInnerRing ? 105 * Gaussian(radial - .43 * radius, .065 * radius) : 0);
            if (fraction > 0 && Math.Abs(Math.Atan2(ghostY, ghostX)) <= fraction * Math.PI)
                value += 16 * Gaussian(ghostRadius - .78 * radius, 4.3);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan((y * size + x) * 2, 2), (ushort)Math.Round(value));
        }
        return new AlgorithmImageBuffer(size, size, size * 2, AlgorithmImageFormat.Gray16, data);
    }

    private static AlgorithmImageBuffer WeakShoulderPattern(double fraction)
    {
        const int size = 840, center = size / 2, radius = 280, displacement = 13;
        var data = new byte[size * size * 2];
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            double dx = x - center, dy = y - center;
            double radial = Math.Sqrt(dx * dx + dy * dy);
            double ghostX = dx - displacement, ghostY = dy + displacement / 3.0;
            double ghostRadius = Math.Sqrt(ghostX * ghostX + ghostY * ghostY);
            double slope = Math.Clamp(radial / radius - .27, 0, .6);
            double background = 66 + 110 * slope + 550 * slope * slope;
            double value = background + 39000 * Gaussian(radial - radius, 7) + 180 * Gaussian(radial - .6 * radius, 9);
            if (fraction > 0 && Math.Abs(Math.Atan2(ghostY, ghostX)) <= fraction * Math.PI)
                value += 36 * Gaussian(ghostRadius - .46 * radius, 5);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan((y * size + x) * 2, 2), (ushort)Math.Round(value));
        }
        return new AlgorithmImageBuffer(size, size, size * 2, AlgorithmImageFormat.Gray16, data);
    }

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
