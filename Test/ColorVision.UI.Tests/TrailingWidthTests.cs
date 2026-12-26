using ColorVision.Algorithms;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class TrailingWidthTests
{
    [Fact]
    public async Task NineUnequalBlocksMeasureFourEdgesInOriginalPixels()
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
            Assert.Equal(1, rows[i]["top_px"].GetInt32());
            Assert.Equal(1, rows[i]["bottom_px"].GetInt32());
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

    private static AlgorithmImageBuffer FourEdgeRampImage()
    {
        const int width = 200, height = 180;
        var pixels = new byte[width * height];
        for (int y = 25; y <= 165; y++)
            for (int x = 50; x <= 140; x++)
            {
                int horizontal = Math.Min((x - 50) * 24, (140 - x) * 12);
                int vertical = Math.Min((y - 25) * 8, (165 - y) * 6);
                pixels[y * width + x] = (byte)Math.Min(240, Math.Min(horizontal, vertical));
            }
        return new AlgorithmImageBuffer(width, height, width, AlgorithmImageFormat.Gray8, pixels);
    }

    [Fact]
    public async Task EachEdgeUsesItsOwnTransitionAndOriginalImageCoordinates()
    {
        using var image = FourEdgeRampImage();
        using var result = await Measure(image, new() { Rows = 1, Columns = 1, SampleHeightRatio = 0.25 },
            new RectangleAlgorithmRoi(30, 15, 132, 160));
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var row = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("trailing-width")!.Rows);
        Assert.Equal((5, 10, 15, 20), (row["left_px"].GetInt32(), row["right_px"].GetInt32(),
            row["top_px"].GetInt32(), row["bottom_px"].GetInt32()));
        Assert.Equal((34, 49, 133, 153), (row["top30_y"].GetInt32(), row["top80_y"].GetInt32(),
            row["bottom80_y"].GetInt32(), row["bottom30_y"].GetInt32()));
        Assert.Equal(20, row["max_px"].GetInt32());
        Assert.Contains("20 px", AnalysisWorkbenchMeasurement.Summary(result));
        var metrics = result.Artifacts.OfType<AlgorithmMeasurementArtifact>().SelectMany(a => a.Measurements).ToDictionary(m => m.Name);
        Assert.Equal(15, metrics["maximum_top_width"].Value);
        Assert.Equal(20, metrics["maximum_bottom_width"].Value);
        Assert.Equal(20, metrics["maximum_trailing_width"].Value);
        var geometry = result.GetArtifact<AlgorithmGeometryArtifact>("trailing-blocks")!.Geometries;
        Assert.Equal(8, geometry.Count(g => g.Kind == AlgorithmGeometryKind.Line));
        var bottom = geometry.Single(g => g.Id == "P1-B-30");
        Assert.Equal(new AlgorithmPoint(84, 153), bottom.Points[0]);
        Assert.Equal(new AlgorithmPoint(106, 153), bottom.Points[1]);
        Assert.Equal("P1 20 px", result.GetArtifact<AlgorithmOverlayArtifact>("trailing-edges")!.Items.Single(o => o.GeometryId == "P1").Style.Label);
    }

    [Fact]
    public async Task ProfileReviewSamplesOnlyTheMeasuredStripsAndRejectsAChangedSource()
    {
        using var source = FourEdgeRampImage();
        var roi = new RectangleAlgorithmRoi(30, 15, 132, 160);
        var parameters = new TrailingWidthParameters { Rows = 1, Columns = 1, SampleHeightRatio = 0.25, LowRatio = 0.2, HighRatio = 0.9 };
        using var result = await Measure(source, parameters, roi);
        var measurement = TrailingWidthSummary.From(result)!.Measurement;
        var block = Assert.Single(measurement.Blocks);
        await WpfTestHost.Invoke(async () =>
        {
            using var view = CalibratedRawDisplayTests.CreateView();
            var bitmap = BitmapSource.Create(source.Width, source.Height, 96, 96, PixelFormats.Gray8, null, source.Data.ToArray(), source.Stride);
            view.SetImageSource(bitmap, false, false);
            var image = view.EditorContext.ProcessingContext;
            var scope = TransientRoiSelectionSession.CaptureSourceScope(image)!;
            var review = new PointProfileReview(new(image, scope), AlgorithmPixelRoi.Create(roi, source), source.Format, false);
            var (x, y) = await review.ReadAsync(measurement, 0, CancellationToken.None);
            Assert.Equal((30, 132), (x.First, x.Samples.Length));
            Assert.Equal((15, 160), (y.First, y.Samples.Length));
            Assert.Equal(block.Peak!.Value, x.Samples.Max(), 7);
            Assert.Equal(block.VerticalPeak!.Value, y.Samples.Max(), 7);
            Assert.Equal(0.2, x.Samples[block.Left30X!.Value - x.First] / block.Peak.Value, 6);
            Assert.Equal(0.9, x.Samples[block.Right80X!.Value - x.First] / block.Peak.Value, 6);
            Assert.Equal(0.2, y.Samples[block.Top30Y!.Value - y.First] / block.VerticalPeak.Value, 6);
            Assert.Equal(0.9, y.Samples[block.Bottom80Y!.Value - y.First] / block.VerticalPeak.Value, 6);
            view.SetImageSource(new WriteableBitmap(bitmap), false, false);
            await Assert.ThrowsAsync<InvalidOperationException>(() => review.ReadAsync(measurement, 0, CancellationToken.None));
        });
    }

    [Fact]
    public async Task UncalibratedColorUsesLinearGreenEvenWithLegacyChannelSettings()
    {
        using var source = FourEdgeRampImage();
        var bgr = source.Data.ToArray().SelectMany(g => new byte[] { 0, g, 255 }).ToArray();
        using var image = new AlgorithmImageBuffer(source.Width, source.Height, source.Width * 3, AlgorithmImageFormat.Bgr24, bgr);
        using var result = await Measure(image, new() { Rows = 1, Columns = 1, SampleHeightRatio = 0.25, Channel = 0, DecodeExponent = 2 });
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var row = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("trailing-width")!.Rows);
        Assert.Equal(240.0 / 255, row["peak"].GetDouble(), 6);
        Assert.Equal((5, 10, 15, 20), (row["left_px"].GetInt32(), row["right_px"].GetInt32(),
            row["top_px"].GetInt32(), row["bottom_px"].GetInt32()));
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(1f / 65536)]
    public async Task CalibratedYUsesLocalSpanForDetectionAndAbsolutePeakForAllFourEdges(float scale)
    {
        using var source = FourEdgeRampImage();
        var pixels = source.Data.ToArray().Select(code => (code == 0 ? -16 : code) * scale).ToArray();
        pixels[0] = 50000; // A much brighter light outside the selected area must not set the minimum contrast.
        using var image = new AlgorithmImageBuffer(source.Width, source.Height, source.Width * sizeof(float),
            AlgorithmImageFormat.Gray32Float, MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray());
        foreach (bool usePoi in new[] { false, true })
        {
            using var result = await Measure(image, new()
            {
                Rows = 1, Columns = 1, SampleHeightRatio = 0.25, PoiPoints = usePoi ? [new(90, 95)] : null
            }, new RectangleAlgorithmRoi(30, 15, 132, 160), calibrated: true);
            Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
            var row = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("trailing-width")!.Rows);
            Assert.Equal(240.0 * scale, row["peak"].GetDouble());
            Assert.Equal(240.0 * scale, row["verticalPeak"].GetDouble());
            Assert.Equal((5, 10, 15, 20), (row["left_px"].GetInt32(), row["right_px"].GetInt32(),
                row["top_px"].GetInt32(), row["bottom_px"].GetInt32()));
            Assert.Equal((34, 49, 133, 153), (row["top30_y"].GetInt32(), row["top80_y"].GetInt32(),
                row["bottom80_y"].GetInt32(), row["bottom30_y"].GetInt32()));
        }
    }

    [Fact]
    public async Task CalibratedPoiUsesOnlyMarkedCoresAsContrastReferenceInDrawingOrder()
    {
        const int width = 150, height = 80;
        var pixels = new float[width * height];
        for (int y = 20; y < 50; y++)
        {
            Array.Fill(pixels, 0.002f, y * width + 20, 30);
            Array.Fill(pixels, 0.003f, y * width + 80, 30);
            Array.Fill(pixels, 500f, y * width + 130, 8);
        }
        using var image = new AlgorithmImageBuffer(width, height, width * sizeof(float),
            AlgorithmImageFormat.Gray32Float, MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray());
        // Full frame contains the stronger unmarked light. The tight ROI is over half bright pixels.
        foreach (var roi in new RectangleAlgorithmRoi?[] { null, new(17, 17, 96, 36) })
        {
            using var result = await Measure(image, new() { PoiPoints = [new(95, 35), new(35, 35)] }, roi, calibrated: true);
            Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
            var rows = result.GetArtifact<AlgorithmTableArtifact>("trailing-width")!.Rows;
            Assert.Equal(new[] { 0.003f, 0.002f }, rows.Select(r => r["peak"].GetSingle()));
            Assert.All(rows, r => Assert.Equal(1, r["max_px"].GetInt32()));
        }
    }

    [Fact]
    public async Task CalibratedGridSeparatesHalosFromDarkGapsDespiteStreaksAndSmallBrightSpots()
    {
        using var image = CalibratedGridWithFlare();
        using var result = await Measure(image, new(), calibrated: true);
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var rows = result.GetArtifact<AlgorithmTableArtifact>("trailing-width")!.Rows;
        Assert.Equal(9, rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            Assert.Equal(40 + 10 * i, rows[i]["peak"].GetDouble());
            Assert.Equal(120 + 66 * (i % 3), rows[i]["left80_x"].GetInt32());
            Assert.Equal(28 + 72 * (i / 3), rows[i]["top80_y"].GetInt32());
            Assert.Equal(1, rows[i]["max_px"].GetInt32());
        }
    }

    [Theory]
    [InlineData(90f, false, 0)] // A tenth bright square.
    [InlineData(4f, false, 0)]  // A tenth square visible only at the original contrast.
    [InlineData(0f, true, 0)]   // One square missing.
    [InlineData(0f, false, 34)] // Equally sized squares but a misplaced column.
    public async Task CalibratedGridRejectsCompetingSquaresOrInconsistentGeometry(float extra, bool missing, int columnShift)
    {
        using var image = CalibratedGridWithFlare(extra, missing, columnShift);
        using var result = await Measure(image, new(), calibrated: true);
        Assert.Equal(AlgorithmResultStatus.Failed, result.Status);
        Assert.Null(result.GetArtifact<AlgorithmTableArtifact>("trailing-width"));
    }

    private static AlgorithmImageBuffer CalibratedGridWithFlare(float extra = 0, bool missing = false, int columnShift = 0)
    {
        const int width = 340, height = 240, stride = width + 3;
        var values = new float[stride * height];
        void Fill(int left, int top, int w, int h, float level)
        {
            for (int y = top; y < top + h; y++) Array.Fill(values, level, y * stride + left, w);
        }
        for (int r = 0; r < 3; r++)
        {
            int top = 28 + 72 * r;
            Fill(120, top + 2, 156 + columnShift, 20, 4); // Joins each row above the minimum contrast.
            for (int c = 0; c < 3; c++)
            {
                if (missing && r == 2 && c == 2) continue;
                Fill(120 + 66 * c + (c == 2 ? columnShift : 0), top, 24, 24, 40 + 10 * (3 * r + c));
            }
        }
        Fill(10, 90, 80, 6, 30);
        Fill(60, 34, 8, 6, 90);
        Fill(16, 32, 24, 24, extra);
        return new AlgorithmImageBuffer(width, height, stride * sizeof(float),
            AlgorithmImageFormat.Gray32Float, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    }

    [Fact]
    public void CalibratedStripReviewRetainsSignedYAndIgnoresRowPadding()
    {
        float[] values = [-2, 100, 200, float.NaN, -4, 0, 100, float.NaN];
        using var strip = new AlgorithmImageBuffer(3, 2, 4 * sizeof(float),
            AlgorithmImageFormat.Gray32Float, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        Assert.Equal(new[] { -3.0, 50, 150 }, DisplayMetrologyProvider.ReadTrailingStrip(strip, false, true, CancellationToken.None));
        Assert.Equal(new[] { 298.0 / 3, 32 }, DisplayMetrologyProvider.ReadTrailingStrip(strip, true, true, CancellationToken.None));
    }

    [Fact]
    public async Task CustomThresholdsMoveAllFourCrossingsWithOrWithoutPoi()
    {
        using var image = FourEdgeRampImage();
        foreach (bool usePoi in new[] { false, true })
        {
            using var result = await Measure(image, new()
            {
                Rows = 1, Columns = 1, SampleHeightRatio = 0.25, LowRatio = 0.2, HighRatio = 0.9,
                PoiPoints = usePoi ? [new(90, 95, "中心")] : null
            });
            Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
            var row = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("trailing-width")!.Rows);
            Assert.Equal((7, 14, 21, 28), (row["left_px"].GetInt32(), row["right_px"].GetInt32(),
                row["top_px"].GetInt32(), row["bottom_px"].GetInt32()));
            Assert.Equal((31, 52, 129, 157), (row["top_low_y"].GetInt32(), row["top_high_y"].GetInt32(),
                row["bottom_high_y"].GetInt32(), row["bottom_low_y"].GetInt32()));
            Assert.Equal((0.2, 0.9), (row["low_ratio"].GetDouble(), row["high_ratio"].GetDouble()));
            var geometry = result.GetArtifact<AlgorithmGeometryArtifact>("trailing-blocks")!.Geometries;
            Assert.Equal(157, geometry.Single(g => g.Id == "P1-B-low").Points[0].Y);
        }
    }

    [Fact]
    public async Task PoiSelectsOnlyMarkedCoresInDrawingOrderDespiteStrayLightAndConnectedTails()
    {
        const int width = 150, height = 80;
        var pixels = new byte[width * height];
        for (int y = 20; y < 50; y++)
        {
            Array.Fill(pixels, (byte)200, y * width + 20, 30);
            Array.Fill(pixels, (byte)10, y * width + 50, 30); // Connected above the automatic contrast threshold.
            Array.Fill(pixels, (byte)240, y * width + 80, 30);
            Array.Fill(pixels, (byte)255, y * width + 130, 8);
        }
        using var image = new AlgorithmImageBuffer(width, height, width, AlgorithmImageFormat.Gray8, pixels);
        using var result = await Measure(image, new() { PoiPoints = [new(95, 35, "右"), new(35, 35, "左")] });
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var m = AlgorithmJson.Deserialize<TrailingWidthMeasurement>(result.GetArtifact<AlgorithmStructuredDataArtifact>("trailing-measurement")!.Data);
        Assert.True(m.UsePoi);
        Assert.Equal(new[] { "右", "左" }, m.Blocks.Select(b => b.PoiName));
        Assert.Equal(new[] { 80, 20 }, m.Blocks.Select(b => b.X));
        Assert.All(m.Blocks, b => Assert.Equal((1, 1, 1, 1), (b.LeftPx, b.RightPx, b.TopPx, b.BottomPx)));

        // Invalid explicit selections must not silently switch to the automatic detector.
        TrailingWidthPoi[][] invalid = [[], [new(-1, 35)], [new(5, 10)], [new(30, 35), new(36, 31)]];
        foreach (var points in invalid)
        {
            using var bad = await Measure(image, new() { PoiPoints = points });
            Assert.NotEqual(AlgorithmResultStatus.Succeeded, bad.Status);
            Assert.Null(bad.GetArtifact<AlgorithmStructuredDataArtifact>("trailing-measurement"));
        }
    }

    [Theory]
    [InlineData(0, 0.8)]
    [InlineData(0.5, 0.5)]
    [InlineData(0.8, 0.3)]
    [InlineData(0.3, 1.1)]
    [InlineData(double.NaN, 0.8)]
    public void ThresholdsMustBeOrderedPeakFractions(double low, double high)
    {
        Assert.False(new TrailingWidthParameters { LowRatio = low, HighRatio = high }.Validate().IsValid);
    }

    [Fact]
    public async Task IncompleteBottomTransitionCannotUseTheNextBlockOrReportAnOverallMax()
    {
        const int width = 80, height = 70;
        var pixels = new byte[width * height];
        for (int y = 10; y < 54; y++)
            Array.Fill(pixels, (byte)(y < 30 ? 200 : y < 34 ? 70 : 250), y * width + 30, 20);
        using var image = new AlgorithmImageBuffer(width, height, width, AlgorithmImageFormat.Gray8, pixels);
        using var result = await Measure(image, new() { Rows = 2, Columns = 1, MinimumContrast = 0.32 });
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var rows = result.GetArtifact<AlgorithmTableArtifact>("trailing-width")!.Rows;
        Assert.Equal("incomplete_transition", rows[0]["reason"].GetString());
        Assert.Equal(JsonValueKind.Null, rows[0]["bottom_px"].ValueKind);
        Assert.Equal(JsonValueKind.Null, rows[0]["max_px"].ValueKind);
        Assert.Equal(1, rows[1]["max_px"].GetInt32());
        Assert.DoesNotContain(result.Artifacts.OfType<AlgorithmMeasurementArtifact>().SelectMany(a => a.Measurements),
            m => m.Name == "maximum_trailing_width");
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

    private static async Task<AlgorithmResult> Measure(AlgorithmImageBuffer image, TrailingWidthParameters parameters,
        RectangleAlgorithmRoi? roi = null, bool calibrated = false) =>
        await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.TrailingWidth, parameters, roi),
            Inputs = [new AlgorithmInput { Name = "source", Image = image, ColorSpace = calibrated ? AlgorithmInput.CieLuminance : null }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local
                | (roi == null ? AlgorithmHostCapabilities.None : AlgorithmHostCapabilities.Roi)
        });
}
