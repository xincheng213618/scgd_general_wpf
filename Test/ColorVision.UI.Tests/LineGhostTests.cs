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

    private static async Task<AlgorithmResult> Run(byte[] pixels, LineGhostParameters parameters, RectangleAlgorithmRoi? roi = null)
    {
        using var image = new AlgorithmImageBuffer(Width, Height, Width, AlgorithmImageFormat.Gray8, pixels);
        return await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.LineGhost, parameters, roi),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local
                | (roi == null ? AlgorithmHostCapabilities.None : AlgorithmHostCapabilities.Roi)
        });
    }
}
