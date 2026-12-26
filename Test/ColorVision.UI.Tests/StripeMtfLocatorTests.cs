using ColorVision.Algorithms;
using ColorVision.Core;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Algorithms.Mtf;
using OpenCvSharp;

namespace ColorVision.UI.Tests;

public sealed class StripeMtfLocatorTests
{
    [Theory]
    [InlineData(StripeMtfMethod.PeriodProfile)]
    [InlineData(StripeMtfMethod.TailMean)]
    [InlineData(StripeMtfMethod.TrimmedExtrema)]
    public void CalibratedFourPartPreservesFractionalPeaksAndChildCoordinates(StripeMtfMethod method)
    {
        using Mat raw = PatternWithDarkTexture();
        using Mat y = new();
        raw.ConvertTo(y, MatType.CV_32F, 1d / 512, .125);
        using var plane = AlgorithmImageInterop.FromMat(y);
        var input = new AlgorithmInput { Name = "source", Image = plane, ColorSpace = AlgorithmInput.CieLuminance };
        StripeMtfParameters options = new() { Method = method };
        var result = StripeMtfAnalyzer.CalculateLuminance(input, options, [new("P1", 10, 4, y.Cols - 20, y.Rows - 8)]);
        Assert.Equal(4, result["result"]!.Count());
        foreach (var row in result["result"]!)
        {
            var roi = new MtfRoi("P1", row.Value<int>("x"), row.Value<int>("y"), row.Value<int>("w"), row.Value<int>("h"));
            var trace = StripeMtfAnalyzer.InspectLuminance(input, roi, options);
            const double low = 10000d / 512 + .125, high = 50000d / 512 + .125;
            Assert.Equal((high - low) / (high + low), trace.Contrast, 12);
            Assert.Equal(row.Value<double>("mtfValue"), trace.Contrast, 12);
            if (trace is StripeProfile profile)
            {
                Assert.Equal(low, profile.Levels.Min());
                Assert.Equal(high, profile.Levels.Max());
            }
            else
            {
                var histogram = Assert.IsType<StripeHistogram>(trace);
                Assert.Equal(roi.w * roi.h, histogram.Counts.Sum());
                Assert.Equal((low, high), (histogram.Low, histogram.High));
            }
        }
    }

    [Fact]
    public void UntaggedFloatOrNonfiniteYCannotMasqueradeAsCalibratedMtf()
    {
        using Mat invalid = new(2, 10, MatType.CV_32FC1, Scalar.All(1));
        invalid.Set(0, 1, float.NaN);
        using var plane = AlgorithmImageInterop.FromMat(invalid);
        var options = new StripeMtfParameters { Pattern = StripeMtfPattern.Horizontal, Method = StripeMtfMethod.TrimmedExtrema };
        MtfRoi[] roi = [new("P1", 0, 0, 10, 2)];
        Assert.Throws<ArgumentException>(() => StripeMtfAnalyzer.CalculateLuminance(new() { Name = "source", Image = plane }, options, roi));
        Assert.Throws<InvalidOperationException>(() => StripeMtfAnalyzer.CalculateLuminance(new() { Name = "source", Image = plane, ColorSpace = AlgorithmInput.CieLuminance }, options, roi));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProfileAveragesCompleteCyclesAndIgnoresPartialEnds(bool transpose)
    {
        byte[] levels = [10, 120, 120, 30, 30, 180, 180, 60, 60, 120, 120, 20, 20];
        using Mat image = new(transpose ? levels.Length : 2, transpose ? 2 : levels.Length, MatType.CV_8UC1);
        for (int i = 0; i < levels.Length; i++)
            for (int j = 0; j < 2; j++)
                image.Set(transpose ? i : j, transpose ? j : i, (byte)(levels[i] + (j == 0 ? -5 : 5)));

        StripeMtfParameters options = new() { Pattern = transpose ? StripeMtfPattern.Vertical : StripeMtfPattern.Horizontal };
        var result = StripeMtfAnalyzer.Calculate(Borrow(image), options, [new("Center", 0, 0, image.Cols, image.Rows)]);
        // Two complete cycles, (120-30)/150 and (180-60)/240.
        Assert.Equal(.55, result["result"]![0]!.Value<double>("mtfValue"), 12);
        var trace = Assert.IsType<StripeProfile>(StripeMtfAnalyzer.Inspect(Borrow(image), new("Center", 0, 0, image.Cols, image.Rows), options, ColorConversionCodes.BGR2GRAY));
        Assert.Equal(transpose, trace.AlongY);
        Assert.Equal(levels.Select(v => (double)v), trace.Levels);
        Assert.Equal(.55, trace.Contrast, 12);
        Assert.Equal([new StripePeriod(1, 5, 1, 3, .6), new StripePeriod(5, 9, 5, 7, .5)], trace.Periods);
    }

    [Theory]
    [InlineData("000000000000")]
    [InlineData("011001100000")]
    [InlineData("0110011000000001100")]
    public void ProfileIdentifiesTheRegionWithMissingOrIrregularCycles(string pattern)
    {
        using Mat image = new(1, pattern.Length, MatType.CV_16UC1);
        for (int x = 0; x < pattern.Length; x++)
            image.Set(0, x, (ushort)(pattern[x] == '1' ? 50000 : 10000));
        var error = Assert.Throws<InvalidOperationException>(() => StripeMtfAnalyzer.Calculate(Borrow(image),
            new() { Pattern = StripeMtfPattern.Horizontal }, [new("RightDown", 0, 0, image.Cols, 1)]));
        Assert.Contains("RightDown", error.Message);
    }

    [Fact]
    public void SavedHistogramSettingsKeepTheirOriginalSampling()
    {
        using Mat image = new(1, 20, MatType.CV_8UC1, Scalar.All(100));
        image.Set(0, 0, (byte)10);
        image.Set(0, 1, (byte)30);
        image.Set(0, 18, (byte)170);
        image.Set(0, 19, (byte)190);
        double Measure(string json)
        {
            var options = StripeMtfParameters.FromJson(json);
            var result = StripeMtfAnalyzer.Calculate(Borrow(image), options, [new("Legacy", 0, 0, 20, 1)]);
            return result["result"]![0]!.Value<double>("mtfValue");
        }
        Assert.Equal(.8, Measure("""{"pattern":1}"""), 12);
        Assert.Equal(.8, Measure("""{"pattern":1,"CalcMethod":0}"""), 12);
        Assert.Equal(.9, Measure("""{"pattern":1,"CalcMethod":1}"""), 12);
    }

    [Fact]
    public void ReviewUsesTheLocatedChildWithoutRelocatingOrApplyingPercentageTwice()
    {
        using Mat image = PatternWithDarkTexture();
        StripeMtfParameters options = new() { PercentageDisplay = true, FirstIsHorizontal = false };
        var result = StripeMtfAnalyzer.Calculate(Borrow(image), options, [new("P1", 0, 0, image.Cols, image.Rows)]);
        foreach (var row in result["result"]!)
        {
            var roi = new MtfRoi("P1", row.Value<int>("x"), row.Value<int>("y"), row.Value<int>("w"), row.Value<int>("h"));
            var trace = Assert.IsType<StripeProfile>(StripeMtfAnalyzer.Inspect(Borrow(image), roi, options, ColorConversionCodes.BGR2GRAY));
            Assert.Equal(row.Value<double>("mtfValue"), trace.Contrast * 100, 12);
            Assert.Equal(row.Value<int>("id") % 2 == 0, trace.AlongY);
            Assert.All(trace.Periods, cycle =>
            {
                Assert.Equal(50000, trace.Levels[cycle.Peak]);
                Assert.Equal(10000, trace.Levels[cycle.Valley]);
            });
        }
    }

    [Theory]
    [InlineData(StripeMtfMethod.TailMean, 2, 25, 175)]
    [InlineData(StripeMtfMethod.TrimmedExtrema, 1, 20, 180)]
    public void HistogramReviewShowsTheSameTrimmedSamplesEvenWithoutPeriodicStripes(StripeMtfMethod method, int count, int low, int high)
    {
        using Mat image = new(1, 20, MatType.CV_16UC1, Scalar.All(100));
        foreach (var (x, value) in new[] { (0, 0), (1, 20), (2, 30), (17, 170), (18, 180), (19, 65535) })
            image.Set(0, x, (ushort)value);
        StripeMtfParameters options = new() { Pattern = StripeMtfPattern.Vertical, Method = method, WhiteNoiseRatio = .05, BlackNoiseRatio = .05 };
        MtfRoi roi = new("P1", 0, 0, 20, 1);
        var trace = Assert.IsType<StripeHistogram>(StripeMtfAnalyzer.Inspect(Borrow(image), roi, options, ColorConversionCodes.BGR2GRAY));
        Assert.Equal((count, (double)low, (double)high), (trace.TakenPerTail, trace.Low, trace.High));
        Assert.Equal(20, trace.Counts.Sum());
        Assert.Equal(14, trace.Counts[100]);
        var result = StripeMtfAnalyzer.Calculate(Borrow(image), options, [roi]);
        Assert.Equal(trace.Contrast, result["result"]![0]!.Value<double>("mtfValue"));
        Assert.Equal(["resultType", "result"], result.Properties().Select(p => p.Name));
    }

    [Fact]
    public void CompletePatternSurvivesBackgroundAmplificationAtSearchBoundary()
    {
        using Mat image = PatternWithDarkTexture();
        using Mat before = image.Clone();
        var result = StripeMtfAnalyzer.Calculate(Borrow(image), new(), [new("Target", 0, 0, image.Cols, image.Rows)]);
        Assert.Equal(4, result["result"]!.Count());
        foreach (var row in result["result"]!)
        {
            Assert.InRange(row.Value<int>("x"), 80, 220);
            Assert.InRange(row.Value<int>("y"), 40, 180);
            Assert.InRange(row.Value<double>("mtfValue"), .6, .7);
        }
        Assert.Equal(0, Cv2.Norm(before, image, NormTypes.INF));
    }

    [Fact]
    public void CroppedPatternStillFailsInsteadOfProducingFourMeasurements()
    {
        using Mat image = PatternWithDarkTexture();
        Assert.Throws<InvalidOperationException>(() => StripeMtfAnalyzer.Calculate(Borrow(image), new(), [new("Cropped", 180, 40, 140, 200)]));
    }

    [Theory]
    [InlineData(8, 1, 5000)]
    [InlineData(16, .02, 5000)]
    [InlineData(16, 1, 65535)]
    [InlineData(16, 1, 0)]
    public void AutomaticLocationHandlesBitDepthExposureAndUnsuitableReferenceThreshold(int bits, double exposure, int threshold)
    {
        using Mat image = PatternWithDarkTexture(bits, exposure);
        var result = StripeMtfAnalyzer.Calculate(Borrow(image), new() { Threshold = threshold }, [new("Target", 0, 0, image.Cols, image.Rows)]);
        Assert.Equal(4, result["result"]!.Count());
        foreach (var row in result["result"]!) Assert.Equal(2.0 / 3, row.Value<double>("mtfValue"), 12);
    }

    [Fact]
    public void LargeBatchMeasuresEveryRegionInRequestedOrder()
    {
        const int rowCount = 257;
        using Mat image = new(rowCount, 2, MatType.CV_8UC1, Scalar.All(10));
        for (int y = 0; y < rowCount; y++) image.Set(y, 1, (byte)50);
        MtfRoi[] regions = Enumerable.Range(0, rowCount).Reverse()
            .Select(y => new MtfRoi($"Row {y}", 0, y, 2, 1)).ToArray();

        var result = StripeMtfAnalyzer.Calculate(Borrow(image), new() { Pattern = StripeMtfPattern.Vertical, Method = StripeMtfMethod.TailMean }, regions);
        var rows = result["result"]!;
        Assert.Equal(regions.Select(region => region.name), rows.Select(row => row.Value<string>("name")));
        foreach (var row in rows) Assert.Equal(2.0 / 3, row.Value<double>("mtfValue"), 12);

        regions[^1] = regions[0];
        Assert.Throws<ArgumentException>(() => StripeMtfAnalyzer.ValidateRegions(regions, image.Cols, image.Rows));
    }

    [Fact]
    public void BatchPreservesRequestedOrderAndReportsTheFirstInvalidRegion()
    {
        const int width = 400, height = 300;
        using Mat chart = PatternWithDarkTexture(columns: width, rows: height, target: new Rect(100, 50, 200, 200));
        using Mat image = new(height * 3, width * 3, MatType.CV_16UC1);
        MtfRoi[] regions = Enumerable.Range(0, 9)
            .Select(index => new MtfRoi($"Target {index}", index % 3 * width, index / 3 * height, width, height))
            .Reverse().ToArray();
        foreach (MtfRoi region in regions)
        {
            using Mat tile = new(image, new Rect(region.x, region.y, region.w, region.h));
            chart.CopyTo(tile);
        }

        HImage frame = Borrow(image);
        StripeMtfParameters options = new() { Threshold = 40000 };
        var result = StripeMtfAnalyzer.Calculate(frame, options, regions);
        Assert.Equal(regions.SelectMany(region => Enumerable.Repeat(region.name, 4)),
            result["result"]!.Select(row => row.Value<string>("name")));
        Assert.Equal(regions.Select(region => region.name),
            result["resultChild"]!.Select(group => group.Value<string>("name")));

        using (Mat ring = new(image, new Rect(regions[1].x, regions[1].y, width, height)))
        {
            ring.SetTo(Scalar.All(0));
            Cv2.Rectangle(ring, new Rect(78, 54, 244, 192), Scalar.All(65535), 6);
        }
        using (Mat blank = new(image, new Rect(regions[6].x, regions[6].y, width, height)))
            blank.SetTo(Scalar.All(0));

        var first = Assert.Throws<InvalidOperationException>(() => StripeMtfAnalyzer.Calculate(frame, options, [regions[1]]));
        var later = Assert.Throws<InvalidOperationException>(() => StripeMtfAnalyzer.Calculate(frame, options, [regions[6]]));
        var batch = Assert.Throws<InvalidOperationException>(() => StripeMtfAnalyzer.Calculate(frame, options, regions));
        Assert.NotEqual(first.Message, later.Message);
        Assert.Equal(first.Message, batch.Message);
    }

    private static Mat PatternWithDarkTexture(int bits = 16, double exposure = 1, int columns = 340, int rows = 280, Rect? target = null)
    {
        using Mat source = new(rows, columns, MatType.CV_16UC1);
        Rect bounds = target ?? new Rect(80, 40, 200, 200);
        for (int y = 0; y < rows; y++)
            for (int x = 0; x < columns; x++)
            {
                bool inside = bounds.X <= x && x < bounds.Right && bounds.Y <= y && y < bounds.Bottom;
                bool horizontal = (x < bounds.X + bounds.Width / 2) == (y < bounds.Y + bounds.Height / 2);
                source.Set(y, x, (ushort)(inside ? ((horizontal ? y : x) / 6 % 2 == 0 ? 50000 : 10000) : 500 + (x * 73 + y * 37) % 1000));
            }
        Mat image = new();
        source.ConvertTo(image, bits == 8 ? MatType.CV_8U : MatType.CV_16U, exposure / (bits == 8 ? 256 : 1));
        return image;
    }

    private static HImage Borrow(Mat image) => new()
    {
        cols = image.Cols, rows = image.Rows, depth = image.Depth() == MatType.CV_8U ? 8 : 16, channels = 1,
        stride = checked((int)image.Step()), pData = image.Data
    };
}
