using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using System.Text.Json;

namespace ColorVision.UI.Tests;

public sealed class LineGhostTests
{
    private const int Width = 360, Height = 304;
    private static readonly (int X, int Y)[] Sites = [(100, 48), (284, 48), (192, 152), (100, 256), (284, 256)];

    private static byte[] Chart(bool vertical, int[] shifts, int count = 5)
    {
        var pixels = new byte[Width * Height];
        for (int i = 0; i < count; i++)
        {
            var (x, y) = Sites[i];
            for (int j = -20; j <= 20; j++)
            {
                int index = y * Width + x + j * (vertical ? Width : 1);
                pixels[index] = 180;
                if (shifts[i] != 0) pixels[index + shifts[i] * (vertical ? 1 : Width)] = 60;
            }
        }
        for (int y = -10; y <= 10; y++)
        for (int x = -10; x <= 10; x++)
        {
            pixels[(152 + y) * Width + 100 + x] = 255;
            if (x * x + y * y <= 100) pixels[(152 + y) * Width + 284 + x] = 255;
        }
        // Stray elongated foreground outside the pattern.
        for (int y = 80; y <= 140; y++) pixels[y * Width + 12] = 238;
        return pixels;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FiveIndependentNormalDistancesIncludeOverlapAndBothSides(bool vertical)
    {
        int[] shifts = [4, -7, 0, -10, 12];
        using var result = await Run(Chart(vertical, shifts), new() { BoxWidth = 39, BoxHeight = 35 },
            new RectangleAlgorithmRoi(55, 16, 270, 274));
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(",", result.Failures.Select(e => e.Message)));
        var data = Assert.Single(result.Artifacts.OfType<AlgorithmStructuredDataArtifact>(), a => a.Schema == LineGhostMeasurement.Schema);
        var m = data.Data.Deserialize<LineGhostMeasurement>(AlgorithmJson.Options)!;
        Assert.Equal(vertical ? LineGhostDirection.Vertical : LineGhostDirection.Horizontal, m.Direction);
        Assert.Equal(5, m.Points.Length);
        for (int i = 0; i < 5; i++)
        {
            var pt = m.Points[i];
            Assert.Equal((i + 1, 39, 35), (pt.Point, pt.Width, pt.Height));
            Assert.Equal(vertical ? Sites[i].X : Sites[i].Y, pt.Primary);
            Assert.Equal(shifts[i], pt.Ghost - pt.Primary);
            Assert.Equal(Math.Abs(shifts[i]), pt.DistancePx);
        }
        Assert.Equal(5, Assert.Single(result.Artifacts.OfType<AlgorithmMeasurementArtifact>()).Measurements.Count);
        Assert.Contains("P3   0 px", AnalysisWorkbenchMeasurement.Summary(result));
        Assert.Equal(14, Assert.Single(result.Artifacts.OfType<AlgorithmOverlayArtifact>()).Items.Count);
    }

    [Fact]
    public async Task MissingLineAndOversizedBoxFailRatherThanReportingZero()
    {
        using var missing = await Run(Chart(true, new int[5], 4), new());
        Assert.Equal(AlgorithmResultStatus.Failed, missing.Status);
        using var clipped = await Run(Chart(false, new int[5]), new() { BoxHeight = 120 });
        Assert.Equal("line_box_clipped", Assert.Single(clipped.Failures).Code);
        Assert.Empty(clipped.Artifacts);
    }

    [Fact]
    public async Task AShortBrightSpeckIsNotAParallelTrace()
    {
        var pixels = Chart(true, new int[5]);
        pixels[152 * Width + 200] = 200;
        using var result = await Run(pixels, new());
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.All(Assert.Single(result.Artifacts.OfType<AlgorithmMeasurementArtifact>()).Measurements, m => Assert.Equal(0, m.Value));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UsesBackgroundSubtractedCentroidsEvenForVeryWeakTraces(bool vertical)
    {
        var pixels = Chart(vertical, new int[5]);
        int step = vertical ? 1 : Width;
        foreach (var (x, y) in Sites)
        for (int j = -20; j <= 20; j++)
        {
            int index = y * Width + x + j * (vertical ? Width : 1);
            for (int k = -20; k <= 20; k++) pixels[index + k * step] = 8;
            pixels[index] += 180;
            pixels[index + step] += 90;
            pixels[index - 7 * step] += 1;
            pixels[index + 9 * step] += 2;
            pixels[index + 10 * step] += 1;
            pixels[index + 11 * step] += 1;
        }
        using var result = await Run(pixels, new() { MinimumProminence = 0.9 });
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(",", result.Failures.Select(e => e.Message)));
        var table = Assert.Single(result.Artifacts.OfType<AlgorithmTableArtifact>());
        Assert.All(table.Rows, row => Assert.Equal(9.75 - 1.0 / 3, row["distance_px"].GetDouble(), 5));
        Assert.All(table.Rows, row => Assert.Equal(new[] { "point", "direction", "axis", "distance_px" }, row.Keys));
    }

    [Fact]
    public async Task SlopingBlackLevelDoesNotMasqueradeAsAGhostOrHideAWeakParallelLine()
    {
        var rng = new Random(25);
        var pixels = new byte[Width * Height * 2];
        for (int i = 0; i < Width * Height; i++)
        {
            double noise = (rng.NextDouble() + rng.NextDouble() + rng.NextDouble() - 1.5) * 2;
            int x = i % Width, y = i / Width;
            double signal = 0.04 + 0.002 * (noise + (x - 180) / 50.0);
            foreach (var site in Sites)
            {
                int v = y - site.Y;
                if (Math.Abs(v) > 20) continue;
                double d = x - site.X - 0.2 - 0.02 * v;
                signal += 0.6 * Math.Exp(-d * d / 2);
                if (site.X == 192) signal += 0.005 * Math.Exp(-(d - 8) * (d - 8) / 2);
            }
            BitConverter.TryWriteBytes(pixels.AsSpan(i * 2, 2), (ushort)(signal * ushort.MaxValue));
        }
        using var result = await Run(pixels, new() { BoxWidth = 100 }, format: AlgorithmImageFormat.Gray16);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(",", result.Failures.Select(e => e.Message)));
        var values = Assert.Single(result.Artifacts.OfType<AlgorithmMeasurementArtifact>()).Measurements;
        Assert.InRange(values[2].Value, 7.5, 8.5);
        Assert.All(values.Where(m => m.Name != "X_P3"), m => Assert.Equal(0, m.Value));
    }

    [Fact]
    public async Task SelectsBrightestParallelTraceAcrossBandsWhenBrightnessOrderChanges()
    {
        var pixels = Chart(true, new int[5]);
        foreach (var (x, y) in Sites)
        for (int j = -20; j <= 20; j++)
        {
            int index = (y + j) * Width + x;
            pixels[index - 7] = j < 0 ? (byte)50 : (byte)110;
            pixels[index + 11] = j < 0 ? (byte)80 : (byte)30;
        }
        using var result = await Run(pixels, new());
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.All(Assert.Single(result.Artifacts.OfType<AlgorithmMeasurementArtifact>()).Measurements, m => Assert.Equal(7, m.Value));
    }

    [Fact]
    public async Task RegistrationMarksSelectTheChartAndStayOutsideTheDistanceMeasurement()
    {
        var pixels = new byte[Width * Height];
        foreach (var (x, y) in new[] { (42, 102), (138, 102), (90, 152), (42, 202), (138, 202) })
        for (int j = -15; j <= 15; j++)
        {
            pixels[y * Width + x + j] = 120;
            pixels[(y + 5) * Width + x + j] = 15;
            pixels[y * Width + x + j + 180] = 200; // A brighter, unmarked pattern.
        }
        for (int y = -9; y <= 9; y++)
        for (int x = -9; x <= 9; x++)
        {
            pixels[(102 + y) * Width + 90 + x] = 255;
            if (x * x + y * y <= 81) pixels[(202 + y) * Width + 90 + x] = 255;
        }
        // Both marks fall inside the centre point's manual box.
        using var result = await Run(pixels, new() { BoxHeight = 145 });
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(",", result.Failures.Select(e => e.Message)));
        Assert.All(Assert.Single(result.Artifacts.OfType<AlgorithmMeasurementArtifact>()).Measurements, m => Assert.Equal(5, m.Value));
    }

    [Fact]
    public async Task ASharpStrayStripeCannotReplaceTheBrighterBlurredChart()
    {
        // With no registration marks, the dim stripe alone looks like a thin chart
        // at the first threshold. The bright lines become distinct at higher levels.
        var data = new byte[Width * Height * 2];
        foreach (var (x, y) in Sites)
        for (int j = -20; j <= 20; j++)
        for (int i = -34; i <= 20; i++)
        {
            int index = (y + j) * Width + x + i;
            double v = i == -32 ? 1450 : 15000 * Math.Exp(-0.5 * Math.Pow(i / 3.7, 2));
            BitConverter.TryWriteBytes(data.AsSpan(2 * index, 2), (ushort)Math.Round(v));
        }
        using var result = await Run(data, new(), format: AlgorithmImageFormat.Gray16);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(",", result.Failures.Select(f => f.Message)));
        var m = Assert.Single(result.Artifacts.OfType<AlgorithmStructuredDataArtifact>(), a => a.Schema == LineGhostMeasurement.Schema)
            .Data.Deserialize<LineGhostMeasurement>(AlgorithmJson.Options)!;
        Assert.All(m.Points, point =>
        {
            Assert.Equal(Sites[point.Point - 1].X, point.Primary, 3);
            Assert.Equal(0, point.DistancePx);
        });
    }

    [Fact]
    public async Task AGradualMarkerHaloCanReachTheBoxEdgeButACutLineCannot()
    {
        var chart = Chart(true, [7, 7, 7, 7, 7]);
        var pixels = new byte[chart.Length * 2];
        var random = new Random(628);
        for (int y = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
        {
            int index = y * Width + x;
            int halo = Math.Abs(y - 152) <= 20 ? Math.Max(0, Math.Abs(x - 192) - 40) * 2 : 0;
            int value = 500 + random.Next(-8, 9) + halo + 160 * chart[index];
            BitConverter.TryWriteBytes(pixels.AsSpan(index * 2, 2), (ushort)value);
        }

        using var ok = await Run(pixels, new() { BoxWidth = 121 }, format: AlgorithmImageFormat.Gray16);
        Assert.True(ok.Status == AlgorithmResultStatus.Succeeded, string.Join(",", ok.Failures.Select(e => e.Message)));
        Assert.All(Assert.Single(ok.Artifacts.OfType<AlgorithmMeasurementArtifact>()).Measurements,
            m => Assert.InRange(m.Value, 6.95, 7.05));

        for (int y = 132; y <= 172; y++)
            BitConverter.TryWriteBytes(pixels.AsSpan(2 * (y * Width + 252), 2), (ushort)8500);
        using var clipped = await Run(pixels, new() { BoxWidth = 121 }, format: AlgorithmImageFormat.Gray16);
        Assert.Equal("line_clipped", Assert.Single(clipped.Failures).Code);
    }

    [Fact]
    public async Task CommonRowBandDoesNotLookLikeAClippedLineOrAnExtraPeak()
    {
        var data = new byte[Width * Height * 2];
        for (int y = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
        {
            double band = 550 + 200 * Math.Cos((y - 33) * Math.PI / 32);
            BitConverter.TryWriteBytes(data.AsSpan(2 * (y * Width + x), 2), (ushort)Math.Round(band));
        }
        foreach (var (x, y) in new[] { (112, 65), (248, 65), (180, 152), (112, 239), (248, 239) })
        for (int j = -20; j <= 20; j++)
        {
            int index = 2 * (y * Width + x + j);
            BitConverter.TryWriteBytes(data.AsSpan(index, 2), (ushort)20000);
            var copy = data.AsSpan(index + 10 * Width, 2);
            BitConverter.TryWriteBytes(copy, (ushort)(BitConverter.ToUInt16(copy) + 180));
        }
        using var result = await Run(data, new() { BoxHeight = 65 }, format: AlgorithmImageFormat.Gray16);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(",", result.Failures.Select(e => e.Message)));
        var measurement = Assert.Single(result.Artifacts.OfType<AlgorithmStructuredDataArtifact>(), a => a.Schema == LineGhostMeasurement.Schema)
            .Data.Deserialize<LineGhostMeasurement>(AlgorithmJson.Options)!;
        Assert.Equal(5, measurement.Points.Length);
        Assert.All(measurement.Points, p => Assert.Equal(5, p.Ghost - p.Primary, 2));
    }

    [Fact]
    public async Task CurvedBlackLevelCanReachTheBoxEdgeButASecondaryLineCannot()
    {
        var data = new byte[Width * Height * 2];
        var random = new Random(621);
        static double Spread(double x) => Math.Exp(-0.5 * Math.Pow(x / 2.6, 2));
        double[] gaps = [-3.8, 3.8, 0, 6.5, -6.5];
        for (int i = 0; i < Sites.Length; i++)
        for (int along = -47; along <= 47; along++)
        for (int across = -51; across <= 51; across++)
        {
            // The sloping background extends past both ends of the line.
            double value = 600 + 2 * across + 0.05 * across * across + random.Next(-9, 10);
            double d = across - 0.25 - 0.01 * along;
            if (Math.Abs(along) <= 32)
                value += 20000 * (Spread(d) + (gaps[i] == 0 ? 0 : 0.05 * Spread(d - gaps[i])));
            int index = (Sites[i].Y + along) * Width + Sites[i].X + across;
            BitConverter.TryWriteBytes(data.AsSpan(index * 2, 2), (ushort)Math.Round(value));
        }
        using var result = await Run(data, new() { BoxWidth = 97 }, format: AlgorithmImageFormat.Gray16);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(",", result.Failures.Select(f => f.Message)));
        var m = Assert.Single(result.Artifacts.OfType<AlgorithmStructuredDataArtifact>(), a => a.Schema == LineGhostMeasurement.Schema)
            .Data.Deserialize<LineGhostMeasurement>(AlgorithmJson.Options)!;
        foreach (var pt in m.Points)
        {
            double gap = gaps[pt.Point - 1];
            if (gap == 0) Assert.Equal(0, pt.DistancePx);
            else Assert.InRange(pt.Ghost - pt.Primary, gap - 0.5, gap + 0.5);
        }

        for (int y = 120; y <= 184; y++)
            BitConverter.TryWriteBytes(data.AsSpan(2 * (y * Width + 240), 2), (ushort)3200);
        using var clipped = await Run(data, new() { BoxWidth = 97 }, format: AlgorithmImageFormat.Gray16);
        Assert.Equal("line_clipped", Assert.Single(clipped.Failures).Code);
    }

    [Fact]
    public async Task TwoBrightReflectionsAtTheTipsDoNotReverseTheWeakCopy()
    {
        var data = new byte[Width * Height * 2];
        var random = new Random(715);
        static double Spread(double x) => Math.Exp(-0.5 * Math.Pow(x / 2.4, 2));
        foreach (var (x, y) in Sites)
        for (int j = -40; j <= 40; j++)
        for (int i = -46; i <= 46; i++)
        {
            double d = i + 0.02 * j;
            double signal = Spread(d) + 0.03 * Spread(d - 6);
            if (Math.Abs(j) >= 18) signal += 0.10 * Spread(d + 10);
            double value = 500 + 19000 * signal + random.Next(-18, 19);
            BitConverter.TryWriteBytes(data.AsSpan(2 * ((y + j) * Width + x + i), 2), (ushort)Math.Round(value));
        }
        using var result = await Run(data, new() { BoxWidth = 89 }, format: AlgorithmImageFormat.Gray16);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(",", result.Failures.Select(f => f.Message)));
        var measurement = Assert.Single(result.Artifacts.OfType<AlgorithmStructuredDataArtifact>(), a => a.Schema == LineGhostMeasurement.Schema)
            .Data.Deserialize<LineGhostMeasurement>(AlgorithmJson.Options)!;
        Assert.All(measurement.Points, pt =>
        {
            Assert.InRange(pt.Ghost - pt.Primary, 5.5, 6.5);
            Assert.InRange(pt.SeparatedBands, 4, 5);
        });
    }

    [Fact]
    public async Task IncompleteSecondTraceDoesNotPassAsOverlap()
    {
        var pixels = Chart(true, new int[5]);
        for (int j = -11; j <= 1; j++) pixels[(152 + j) * Width + 200] = 40;
        using var result = await Run(pixels, new());
        Assert.Equal("unstable_ghost", Assert.Single(result.Failures).Code);
        Assert.Empty(result.Artifacts);
    }

    [Theory]
    [InlineData(false, 0.0, 9, 2.8, 0.10)]
    [InlineData(false, 0.025, 9, 2.8, 0.10)]
    [InlineData(true, -0.025, 9, 2.8, 0.10)]
    [InlineData(true, 0.0, 6, 2.5, 0.15)]
    public async Task ResolvesMergedShouldersOnEitherSideWithoutSplittingOneBroadLine(bool vertical, double slope,
        int gap, double sigma, double ratio)
    {
        // A close pair can have only one intensity maximum. At a 6 px separation,
        // the two maxima of the curvature response are further apart than the lines.
        int[] shifts = [-gap, gap, 0, gap, -gap];
        var rng = new Random(72);
        var data = new byte[Width * Height * 2];
        double Line(double x) => Math.Exp(-x * x / (2 * sigma * sigma));
        for (int i = 0; i < Sites.Length; i++)
        for (int along = -25; along <= 25; along++)
        for (int across = -36; across <= 36; across++)
        {
            double d = across - slope * along;
            double ghost = shifts[i] == 0 ? 0 : ratio * Line(d - shifts[i]);
            int x = Sites[i].X + (vertical ? across : along);
            int y = Sites[i].Y + (vertical ? along : across);
            double dn = 300 + across + rng.Next(-5, 6) + 24000 * (Line(d) + ghost);
            BitConverter.TryWriteBytes(data.AsSpan(2 * (y * Width + x), 2), (ushort)dn);
        }
        using var result = await Run(data, new() { BoxWidth = 68, BoxHeight = 68 }, format: AlgorithmImageFormat.Gray16);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(",", result.Failures.Select(f => f.Message)));
        var m = Assert.Single(result.Artifacts.OfType<AlgorithmStructuredDataArtifact>(), a => a.Schema == LineGhostMeasurement.Schema)
            .Data.Deserialize<LineGhostMeasurement>(AlgorithmJson.Options)!;
        foreach (var pt in m.Points)
        {
            int expected = shifts[pt.Point - 1];
            if (expected == 0) Assert.Equal(0, pt.DistancePx);
            else
            {
                Assert.InRange(pt.SeparatedBands, 4, 5);
                Assert.InRange(pt.Ghost - pt.Primary, expected - 1.0, expected + 1.0);
            }
        }
    }

    [Theory]
    [InlineData(true, 0.02)]
    [InlineData(false, -0.025)]
    public async Task WeakCopiesInsideOneIntensityPeakRequireConsistentOffsets(bool vertical, double slope)
    {
        // P1-P3 each have a single intensity maximum. P4 has a single asymmetric halo,
        // and only two bands of P5 have a copy. Neither is a parallel secondary line.
        double[] gaps = [-4.3, 5.7, -6, 0, 0];
        var pixels = new byte[Width * Height * 2];
        var random = new Random(638);
        static double Spread(double value) => Math.Exp(-0.5 * Math.Pow(value / 3.1, 2));
        for (int i = 0; i < Sites.Length; i++)
        for (int along = -29; along <= 29; along++)
        for (int across = -39; across <= 39; across++)
        {
            int x = Sites[i].X + (vertical ? across : along);
            int y = Sites[i].Y + (vertical ? along : across);
            double d = across - slope * along - 0.35;
            double signal = i switch
            {
                2 => Spread(d) + 0.03 * Spread(d - gaps[i]),
                3 => 0.76 * Spread(d) + 0.24 * Math.Exp(-d * d / (d > 0 ? 180 : 90)),
                4 => Spread(d) + (along < -4 ? 0.1 * Spread(d - 6) : 0),
                _ => Spread(d) + 0.10 * Spread(d - gaps[i])
            };
            double value = 730 + 0.85 * across + signal * 18000 + random.Next(-16, 17);
            BitConverter.TryWriteBytes(pixels.AsSpan(2 * (y * Width + x), 2), (ushort)Math.Round(value));
        }
        using var result = await Run(pixels, new() { BoxWidth = 74, BoxHeight = 74 }, format: AlgorithmImageFormat.Gray16);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(",", result.Failures.Select(f => f.Message)));
        var m = Assert.Single(result.Artifacts.OfType<AlgorithmStructuredDataArtifact>(), a => a.Schema == LineGhostMeasurement.Schema)
            .Data.Deserialize<LineGhostMeasurement>(AlgorithmJson.Options)!;
        foreach (var pt in m.Points)
        {
            double gap = gaps[pt.Point - 1];
            if (gap == 0) Assert.Equal(0, pt.DistancePx);
            else
            {
                Assert.InRange(pt.SeparatedBands, 4, 5);
                Assert.InRange(pt.Ghost - pt.Primary, gap - 0.5, gap + 0.5);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TiltedSubpixelCopiesSurviveIsolatedBadPixelsAndSingleLinesStayAtZero(bool vertical)
    {
        // The copy is inside the primary core at P1 and P2. P4 and P5 are negative
        // controls: one asymmetric line and one quantized line with a broad halo.
        double[] gaps = [2.35, -3.4, 5.8, 0, 0];
        var pixels = new byte[Width * Height * 2];
        var random = new Random(419);
        static double Spread(double x) => 0.72 * Math.Exp(-x * x / 9) + 0.28 * Math.Exp(-x * x / 50);
        for (int i = 0; i < Sites.Length; i++)
        for (int along = -33; along <= 33; along++)
        for (int across = -44; across <= 44; across++)
        {
            int x = Sites[i].X + (vertical ? across : along);
            int y = Sites[i].Y + (vertical ? along : across);
            double d = across + 0.031 * along - 0.26;
            double intensity = i switch
            {
                3 => Math.Exp(-d * d / (d < 0 ? 18 : 36)),
                4 => Math.Round(170 * Spread(d)) / 170,
                _ => Spread(d) + (i == 0 ? 0.42 : i == 1 ? 0.23 : 0.045) * Spread(d - gaps[i])
            };
            double value = 800 + 23000 * intensity + random.Next(-12, 13);
            if (along == -12 && across == 8) value = 65000;
            if (along == 14 && across == -6) value = 0;
            BitConverter.TryWriteBytes(pixels.AsSpan(2 * (y * Width + x), 2), (ushort)Math.Round(value));
        }
        using var result = await Run(pixels, new() { BoxWidth = 85, BoxHeight = 85 }, format: AlgorithmImageFormat.Gray16);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(",", result.Failures.Select(f => f.Message)));
        var measurement = Assert.Single(result.Artifacts.OfType<AlgorithmStructuredDataArtifact>(), a => a.Schema == LineGhostMeasurement.Schema)
            .Data.Deserialize<LineGhostMeasurement>(AlgorithmJson.Options)!;
        foreach (var point in measurement.Points)
        {
            double gap = gaps[point.Point - 1];
            if (gap == 0) Assert.Equal(0, point.DistancePx);
            else
            {
                Assert.InRange(point.SeparatedBands, 4, 5);
                Assert.InRange(point.Ghost - point.Primary, gap - 0.5, gap + 0.5);
            }
        }
    }

    [Theory]
    [InlineData(false, 371)]
    [InlineData(true, 409)]
    public async Task ADecenteredHaloAndShotNoiseDoNotReplaceOrHideWeakCopies(bool vertical, int seed)
    {
        // P1-P3 have displaced copies. P4 and P5 have only a wide halo with its
        // center slightly off axis. Add read noise and noise increasing with signal.
        double[] gaps = [-5.5, 7, -6, 0, 0];
        var pixels = new byte[Width * Height * 2];
        var random = new Random(seed);
        static double Line(double x) => Math.Exp(-0.5 * x * x);
        for (int i = 0; i < Sites.Length; i++)
        for (int along = -32; along <= 32; along++)
        for (int across = -44; across <= 44; across++)
        {
            int x = Sites[i].X + (vertical ? across : along);
            int y = Sites[i].Y + (vertical ? along : across);
            double z = (across - 0.024 * along + i * 0.13) / 2.6;
            double signal = i < 3
                ? Line(z) + 0.045 * Line(z - gaps[i] / 2.6)
                : 0.84 * Line(z) + 0.16 * Line((z + (i == 3 ? 0.35 : -0.35)) / 1.5);
            double noise = (random.NextDouble() + random.NextDouble() + random.NextDouble() - 1.5) * 2;
            double value = 950 + across + signal * 21000 + noise * Math.Sqrt(400 + signal * 11000);
            BitConverter.TryWriteBytes(pixels.AsSpan(2 * (y * Width + x), 2), (ushort)Math.Round(value));
        }
        using var result = await Run(pixels, new() { BoxWidth = 84, BoxHeight = 84 }, format: AlgorithmImageFormat.Gray16);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(",", result.Failures.Select(f => f.Message)));
        var measurement = Assert.Single(result.Artifacts.OfType<AlgorithmStructuredDataArtifact>(), a => a.Schema == LineGhostMeasurement.Schema)
            .Data.Deserialize<LineGhostMeasurement>(AlgorithmJson.Options)!;
        foreach (var point in measurement.Points)
        {
            double gap = gaps[point.Point - 1];
            if (gap == 0) Assert.Equal(0, point.DistancePx);
            else Assert.InRange(point.Ghost - point.Primary, gap - 0.75, gap + 0.75);
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 35)]
    public async Task QuantizedRampAndFlatTopDoNotProduceParallelGhosts(bool flatTop, int noise)
    {
        var rng = new Random(107);
        var pixels = new byte[Width * Height * 2];
        // Centre the chart so the entire 173-pixel ramp fits on both sides of the image.
        foreach (var (x, y) in Sites)
        for (int along = -33; along <= 33; along++)
        for (int across = -86; across <= 86; across++)
        {
            double d = (across - 0.22) / 2.4;
            double value = Math.Min(1, (flatTop ? 2 : 1) * Math.Exp(-0.5 * d * d));
            double dn = 750 + 0.85 * across + 19000 * value + noise * (rng.NextDouble() - 0.5);
            BitConverter.TryWriteBytes(pixels.AsSpan(2 * ((y + along) * Width + x - 12 + across), 2), (ushort)Math.Round(dn));
        }
        using var result = await Run(pixels, new() { BoxWidth = 152 }, format: AlgorithmImageFormat.Gray16);
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(",", result.Failures.Select(f => f.Message)));
        Assert.All(Assert.Single(result.Artifacts.OfType<AlgorithmMeasurementArtifact>()).Measurements, m => Assert.Equal(0, m.Value));
    }

    [Theory]
    [InlineData(AlgorithmImageFormat.Bgr48, 0)]
    [InlineData(AlgorithmImageFormat.Bgr48, 1)]
    [InlineData(AlgorithmImageFormat.Bgr48, 2)]
    [InlineData(AlgorithmImageFormat.Bgr24, 1)]
    public async Task PackedGreenPoolingIgnoresLegacyChannelAndKeepsSinglePixelLinesInAnOffsetRoi(AlgorithmImageFormat format, int channel)
    {
        const int width = 2443, offset = 2062;
        // Exercise an odd-height large ROI with P3 straddling the middle output row.
        int height = format == AlgorithmImageFormat.Bgr48 && channel == 1 ? 3531 : Height;
        int top = (height - Height) / 2;
        int[] shifts = [6, -8, 0, 10, -12];
        var chart = Chart(false, shifts);
        int bytes = format.BytesPerPixel(), stride = width * bytes + 7;
        var data = new byte[stride * height];
        for (int y = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
        {
            int pos = (top + y) * stride + (x + offset) * bytes + bytes / 3;
            data.AsSpan(pos, bytes / 3).Fill(chart[y * Width + x]);
        }
        using var image = new AlgorithmImageBuffer(width, height, stride, format, data);
        using var result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.LineGhost, new LineGhostParameters { Channel = channel, DecodeExponent = 1.3 },
                new RectangleAlgorithmRoi(7, 3, 2435, height - 6)),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi
        });
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(",", result.Failures.Select(f => f.Message)));
        var m = Assert.Single(result.Artifacts.OfType<AlgorithmStructuredDataArtifact>(), a => a.Schema == LineGhostMeasurement.Schema)
            .Data.Deserialize<LineGhostMeasurement>(AlgorithmJson.Options)!;
        Assert.Equal(shifts.Select(d => (double)Math.Abs(d)), m.Points.Select(pt => pt.DistancePx));
        Assert.True(m.Points[0].X >= offset);
    }

    [Theory]
    [InlineData(true, 3.25, 0.70, 0.15, -0.8, 16)]
    [InlineData(false, 3.25, 0.70, 0.15, -0.8, 16)]
    [InlineData(true, 2.0, 0.03, 0.05, 0.5, 37)]
    [InlineData(false, 2.0, 0.03, 0.05, 0.5, 37)]
    public async Task ResolvesBothDirectionsOfAMergedPairOnADecenteredHalo(bool calibrated, double sigma, double ratio,
        double halo, double bias, int seed)
    {
        const int side = 780, length = 184;
        (int X, int Y)[] sites = [(180, 160), (600, 160), (390, 390), (180, 620), (600, 620)];
        int bytes = calibrated ? sizeof(float) : sizeof(ushort);
        var pixels = new byte[side * side * bytes];
        static double Line(double x, double sigma) => Math.Exp(-0.5 * x * x / (sigma * sigma));
        for (int i = 0; i < sites.Length; i++)
        {
            // Mirror the same noisy exposure. A broad halo is present at all
            // five sites, but only the top pair contains a displaced copy.
            var random = new Random(seed);
            for (int y = 0; y < length; y++)
            for (int x = 0; x < length; x++)
            {
                double d = x - 91.65;
                double light = Line(d, sigma) + halo * Line(d - bias, 2.3 * sigma);
                if (i < 2) light += ratio * Line(d - 4, sigma);
                double value = 25 * light + (random.NextDouble() - 0.5) * (0.1 + 0.32 * Math.Sqrt(light));
                int xx = sites[i].X - length / 2 + (i % 2 == 1 ? length - 1 - x : x);
                int yy = sites[i].Y - length / 2 + y;
                int offset = (yy * side + xx) * bytes;
                if (calibrated) BitConverter.TryWriteBytes(pixels.AsSpan(offset), (float)value);
                else BitConverter.TryWriteBytes(pixels.AsSpan(offset), (ushort)Math.Round(300 + 1000 * value));
            }
        }
        using var image = new AlgorithmImageBuffer(side, side, side * bytes,
            calibrated ? AlgorithmImageFormat.Gray32Float : AlgorithmImageFormat.Gray16, pixels);
        using var result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.LineGhost, new LineGhostParameters()),
            Inputs = [new AlgorithmInput { Name = "source", Image = image, ColorSpace = calibrated ? AlgorithmInput.CieLuminance : "encoded-device-values" }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local
        });
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var points = result.GetArtifact<AlgorithmStructuredDataArtifact>("line-ghost-measurement")!
            .Data.Deserialize<LineGhostMeasurement>(AlgorithmJson.Options)!.Points;
        Assert.InRange(points[0].Ghost - points[0].Primary, 3.75, 4.25);
        Assert.InRange(points[1].Ghost - points[1].Primary, -4.25, -3.75);
        Assert.All(points.Skip(2), point => Assert.Equal(0, point.DistancePx));
    }

    [Fact]
    public async Task CalibratedSinglePeakResolvesCloseCopyButNotAnAsymmetricSingleLine()
    {
        // A narrow core with diffuse wings. The two-pixel doublet has just one
        // maximum. The last two sites are single lines with and without skew.
        const int side = 780, length = 184;
        (int X, int Y)[] sites = [(180, 160), (600, 160), (390, 390), (180, 620), (600, 620)];
        var pixels = new byte[side * side * sizeof(float)];
        static double Line(double x) => Math.Exp(-x * x / 9.68) + 0.17 * Math.Exp(-(x - 1) * (x - 1) / 50)
            + 0.04 * Math.Exp(-x * x / 392) + 0.02 * Math.Exp(-x * x / 1.28);
        for (int i = 0; i < sites.Length; i++)
        {
            var random = new Random(147 + i * 4);
            for (int y = 0; y < length; y++)
            for (int x = 0; x < length; x++)
            {
                double d = x - 91.65;
                double sigma = 2.5 * (1 + (i == 3 ? 0.1 : 0) * Math.Tanh(d / 5));
                double light = i < 3 ? Line(d) + 0.55 * Line(d + 2) : Math.Exp(-0.5 * d * d / (sigma * sigma));
                double noise = (random.NextDouble() - 0.5) * (0.1 + 0.32 * Math.Sqrt(light));
                int xx = sites[i].X - length / 2 + (i == 1 ? length - 1 - x : x);
                int yy = sites[i].Y - length / 2 + y;
                BitConverter.TryWriteBytes(pixels.AsSpan((yy * side + xx) * sizeof(float)), (float)(25 * light + noise));
            }
        }
        using var image = new AlgorithmImageBuffer(side, side, side * sizeof(float), AlgorithmImageFormat.Gray32Float, pixels);
        using var result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.LineGhost, new LineGhostParameters()),
            Inputs = [new AlgorithmInput { Name = "source", Image = image, ColorSpace = AlgorithmInput.CieLuminance }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local
        });
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var measurement = result.GetArtifact<AlgorithmStructuredDataArtifact>("line-ghost-measurement")!
            .Data.Deserialize<LineGhostMeasurement>(AlgorithmJson.Options)!;
        Assert.Equal(5, measurement.Points.Length);
        foreach (var point in measurement.Points)
        {
            double expected = point.Point switch { 1 or 3 => -2, 2 => 2, _ => 0 };
            if (expected == 0) Assert.Equal(0, point.DistancePx);
            else Assert.InRange(point.Ghost - point.Primary, expected - 0.25, expected + 0.25);
        }
    }

    private static async Task<AlgorithmResult> Run(byte[] pixels, LineGhostParameters parameters, RectangleAlgorithmRoi? roi = null,
        AlgorithmImageFormat format = AlgorithmImageFormat.Gray8)
    {
        using var image = new AlgorithmImageBuffer(Width, Height, pixels.Length / Height, format, pixels);
        return await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.LineGhost, parameters, roi),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local
                | (roi == null ? AlgorithmHostCapabilities.None : AlgorithmHostCapabilities.Roi)
        });
    }
}
