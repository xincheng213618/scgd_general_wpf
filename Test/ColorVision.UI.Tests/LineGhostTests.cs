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
    public async Task IncompleteSecondTraceDoesNotPassAsOverlap()
    {
        var pixels = Chart(true, new int[5]);
        for (int j = -11; j <= 1; j++) pixels[(152 + j) * Width + 200] = 40;
        using var result = await Run(pixels, new());
        Assert.Equal("unstable_ghost", Assert.Single(result.Failures).Code);
        Assert.Empty(result.Artifacts);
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
