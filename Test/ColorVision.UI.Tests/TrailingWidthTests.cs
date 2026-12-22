using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ColorVision.UI.Tests;

public sealed class TrailingWidthTests
{
    [Fact]
    public async Task NineUnequalBlocksMeasureBothEdgesInOriginalPixels()
    {
        const int width = 550, height = 320, stride = width + 6;
        var pixels = new ushort[stride * height];
        for (int i = 0; i < 9; i++)
        {
            int cx = 150 + i % 3 * 110, cy = 103 + i / 3 * 52;
            int peak = 12000 + 5000 * i;
            for (int y = cy - 16; y < cy + 16; y++)
                for (int x = cx - 20; x <= cx + 38; x++)
                {
                    double fraction = Math.Min(1, Math.Min((x - cx + 20) / 10.0, 1 - (x - cx - 10) / (12.0 + 2 * i)));
                    pixels[y * stride + x] = (ushort)Math.Round(peak * Math.Max(0, fraction));
                }
        }
        using var image = new AlgorithmImageBuffer(width, height, stride * 2, AlgorithmImageFormat.Gray16, MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray());
        using var result = await Measure(image, new());
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var rows = result.GetArtifact<AlgorithmTableArtifact>("trailing-width")!.Rows;
        Assert.Equal(9, rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            Assert.Equal(5, rows[i]["left_px"].GetInt32());
            Assert.Equal(6 + i, rows[i]["right_px"].GetInt32());
            Assert.Equal(6 + i, rows[i]["max_px"].GetInt32());
        }
        Assert.Equal(14, result.Artifacts.OfType<AlgorithmMeasurementArtifact>().SelectMany(a => a.Measurements)
            .Single(m => m.Name == "maximum_trailing_width").Value);
        var summary = AnalysisWorkbenchMeasurement.Summary(result).Split(Environment.NewLine);
        Assert.Equal(4, summary.Length);
        Assert.EndsWith("14 px", summary[0]);
        var overlays = result.GetArtifact<AlgorithmOverlayArtifact>("trailing-edges")!;
        for (int i = 0; i < rows.Count; i++)
        {
            Assert.Matches($@"P{i + 1}\s+{6 + i} px", summary[1 + i / 3]);
            Assert.Equal($"P{i + 1} {6 + i} px", overlays.Items.Single(o => o.GeometryId == $"P{i + 1}").Style.Label);
        }
    }

    [Fact]
    public async Task RectangleUsesColumnMeansAndAbsolutePeakFractionsWithoutShiftingCoordinates()
    {
        const int width = 144, height = 96;
        var pixels = Enumerable.Repeat((byte)40, width * height).ToArray();
        for (int y = 31; y < 51; y++)
        {
            Array.Fill(pixels, (byte)200, y * width + 10, 18); // Outside the selected rectangle.
            Array.Fill(pixels, (byte)200, y * width + 75, 24);
            // In the central ten rows the mean rises from 50 to 190 by 10 per column.
            // At a peak of 200, 30% and 80% are at X=61 and X=71.
            for (int x = 60; x < 75; x++)
                pixels[y * width + x] = (byte)(y is >= 36 and < 46 ? 50 + 10 * (x - 60) + (y % 2 == 0 ? 10 : -10) : 200);
        }
        using var image = new AlgorithmImageBuffer(width, height, width, AlgorithmImageFormat.Gray8, pixels);
        using var result = await Measure(image, new() { Columns = 1, Rows = 1 }, new RectangleAlgorithmRoi(48, 16, 72, 50));
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var row = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("trailing-width")!.Rows);
        Assert.Equal(61, row["left30_x"].GetInt32());
        Assert.Equal(71, row["left80_x"].GetInt32());
        Assert.Equal(10, row["left_px"].GetInt32());
        Assert.Equal(1, row["right_px"].GetInt32());
        Assert.Matches(@"P1\s+10 px", AnalysisWorkbenchMeasurement.Summary(result));
    }

    [Fact]
    public async Task TightSelectionCanContainALongOneSidedTail()
    {
        const int width = 112, height = 96;
        var pixels = new byte[width * height];
        for (int y = 30; y < 60; y++)
        {
            Array.Fill(pixels, (byte)200, y * width + 34, 16);
            for (int i = 1; i <= 50; i++) pixels[y * width + 49 + i] = (byte)(200 - 4 * i);
        }
        using var image = new AlgorithmImageBuffer(width, height, width, AlgorithmImageFormat.Gray8, pixels);
        using var result = await Measure(image, new() { Rows = 1, Columns = 1 }, new RectangleAlgorithmRoi(31, 27, 72, 36));
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var row = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("trailing-width")!.Rows);
        Assert.Equal(1, row["left_px"].GetInt32());
        Assert.Equal(25, row["right_px"].GetInt32());
    }

    [Fact]
    public async Task MissingOrClippedBlocksCannotProduceAnOverallWidth()
    {
        var pixels = new byte[120 * 60];
        for (int y = 20; y < 40; y++)
        {
            Array.Fill(pixels, (byte)230, y * 120, 20);
            Array.Fill(pixels, (byte)230, y * 120 + 75, 20);
        }
        using var image = new AlgorithmImageBuffer(120, 60, 120, AlgorithmImageFormat.Gray8, pixels);
        using var partial = await Measure(image, new() { Rows = 1, Columns = 2 });
        Assert.Equal(AlgorithmResultStatus.Succeeded, partial.Status);
        var rows = partial.GetArtifact<AlgorithmTableArtifact>("trailing-width")!.Rows;
        Assert.False(rows[0]["valid"].GetBoolean());
        Assert.Equal(JsonValueKind.Null, rows[0]["max_px"].ValueKind);
        Assert.Equal(1, rows[1]["max_px"].GetInt32());
        Assert.DoesNotContain(partial.Artifacts.OfType<AlgorithmMeasurementArtifact>().SelectMany(a => a.Measurements), m => m.Name == "maximum_trailing_width");
        var summary = AnalysisWorkbenchMeasurement.Summary(partial).Split(Environment.NewLine);
        Assert.Contains("—", summary[0]);
        Assert.Matches(@"P1\s+N/A", summary[1]);
        Assert.Matches(@"P2\s+1 px", summary[1]);
        using var missing = await Measure(image, new());
        Assert.Equal(AlgorithmResultStatus.Failed, missing.Status);
    }

    private static async Task<AlgorithmResult> Measure(AlgorithmImageBuffer image, TrailingWidthParameters parameters, RectangleAlgorithmRoi? roi = null) =>
        await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.TrailingWidth, parameters, roi),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local
                | (roi == null ? AlgorithmHostCapabilities.None : AlgorithmHostCapabilities.Roi)
        });
}
