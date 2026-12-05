using ColorVision.Algorithms;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using System.Buffers.Binary;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class RoiStatisticsBadPixelTests
{
    [Fact]
    public async Task LargeRoiKeepsTheGlobalStrongestCandidatesAndBothCounts()
    {
        const int width = 1025, height = 513, stride = width * 6 + 3;
        byte[] pixels = new byte[stride * height];
        Spike(13, 31, 2, ushort.MaxValue);
        Spike(13, 31, 0, 42000);
        Spike(25, 89, 1, 50000);
        Spike(17, 204, 0, 65000);
        Spike(11, 310, 2, ushort.MaxValue);
        Spike(31, 410, 0, 40000);

        using AlgorithmImageBuffer image = new(width, height, stride, AlgorithmImageFormat.Bgr48, pixels);
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.RoiStatistics,
                new RoiStatisticsParameters { MaximumBadPixelCandidates = 3 }, new RectangleAlgorithmRoi(0, 0, width, height)),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var candidates = result.GetArtifact<AlgorithmTableArtifact>("bad-pixel-candidates")!;
        Assert.Equal([(13, 31, 2), (11, 310, 2), (17, 204, 0)], candidates.Rows.Select(row =>
            (row["X"].GetInt32(), row["Y"].GetInt32(), row["Channel"].GetInt32())));
        var summary = result.GetArtifact<AlgorithmTableArtifact>("roi-statistics-summary")!;
        Assert.Equal([3, 1, 2], summary.Rows.Select(row => row["BadPixelCandidateCount"].GetInt32()));
        var measurements = result.GetArtifact<AlgorithmMeasurementArtifact>("roi-statistics")!.Measurements;
        Assert.Equal(5, Assert.Single(measurements, measurement => measurement.Name == "roi.bad_pixel_candidate_count").Value);

        void Spike(int x, int y, int channel, ushort value)
            => BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(y * stride + x * 6 + channel * 2), value);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task LargeUnorderedFloatRoiMatchesSortedPercentileRanks(bool mixedZeroSamples, bool negativeZeroPercentile, bool largerRegion)
    {
        const int width = 183, stride = width * sizeof(float) + 3;
        int height = largerRegion ? 193 : 103;
        byte[] pixels = new byte[stride * height];
        List<float> finite = new(width * height);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int index = y * width + x;
            float value = (index % 99) switch
            {
                0 => float.NaN,
                1 => float.PositiveInfinity,
                2 => float.NegativeInfinity,
                _ => ((y * 161 + x * 91) % 1431 - 715) * .25f,
            };
            if (mixedZeroSamples && float.IsFinite(value) && value < 30)
                value = index == 3 ? 1f : index % 2 == 0 ? 0f : -0f;
            BinaryPrimitives.WriteSingleLittleEndian(pixels.AsSpan(y * stride + x * sizeof(float)), value);
            if (float.IsFinite(value)) finite.Add(value);
        }
        finite.Sort();
        double[] percentiles = [97.25, 0, 95.125, 25, 25.001, 50, 100, 99.999];
        if (negativeZeroPercentile) percentiles[1] = BitConverter.Int64BitsToDouble(long.MinValue);
        using AlgorithmImageBuffer image = new(width, height, stride, AlgorithmImageFormat.Gray32Float, pixels);
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.RoiStatistics,
                new RoiStatisticsParameters { Percentiles = percentiles, HistogramBins = 31, DetectBadPixelCandidates = false },
                new RectangleAlgorithmRoi(0, 0, width, height)),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var summary = result.GetArtifact<AlgorithmTableArtifact>("roi-statistics-summary")!;
        var row = Assert.Single(summary.Rows);
        long[] expected = percentiles.Select(percentile =>
        {
            double rank = percentile / 100 * (finite.Count - 1);
            int lower = (int)Math.Floor(rank), upper = (int)Math.Ceiling(rank);
            double value = finite[lower] + ((double)finite[upper] - finite[lower]) * (rank - lower);
            return BitConverter.DoubleToInt64Bits(value);
        }).ToArray();
        Assert.Equal(expected, summary.Columns.TakeLast(percentiles.Length)
            .Select(column => BitConverter.DoubleToInt64Bits(row[column.Name].GetDouble())));
        Assert.Equal(expected, result.GetArtifact<AlgorithmMeasurementArtifact>("roi-statistics")!.Measurements
            .Where(measurement => measurement.Name == "channel.percentile").Select(measurement => BitConverter.DoubleToInt64Bits(measurement.Value)));
        Assert.Equal(finite.Count, row["ValidCount"].GetInt32());
        Assert.Equal(width * height - finite.Count, row["InvalidCount"].GetInt32());
        Assert.Equal((long)finite.Count, result.GetArtifact<AlgorithmTableArtifact>("roi-histogram")!.Rows.Sum(bin => bin["Count"].GetInt64()));
    }

    [Fact]
    public async Task SparseFloatRankPrefixesKeepExactBinsAndPaddedRowTails()
    {
        const int width = 1027, height = 1025, stride = width * sizeof(float) + 3, bins = 17;
        const float minimum = -1f, maximum = 42.25f;
        const double range = (double)maximum - minimum;
        float boundary = (float)(minimum + range * 9 / bins);
        float[] insideBins = [2, 12, 22, 32];
        byte[] pixels = new byte[stride * height];
        long[] expectedHistogram = new long[bins];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int index = y * width + x;
            float value = index switch
            {
                0 => minimum,
                1 => BitConverter.Int32BitsToSingle(int.MaxValue),
                2 => float.NegativeInfinity,
                width - 1 => MathF.BitDecrement(boundary),
                width => boundary,
                width + 1 => MathF.BitIncrement(boundary),
                width * height - 1 => maximum,
                _ => insideBins[index % insideBins.Length],
            };
            BinaryPrimitives.WriteSingleLittleEndian(pixels.AsSpan(y * stride + x * sizeof(float)), value);
            if (float.IsFinite(value))
                expectedHistogram[(int)Math.Min(bins - 1, ((double)value - minimum) / range * bins)]++;
        }

        using AlgorithmImageBuffer image = new(width, height, stride, AlgorithmImageFormat.Gray32Float, pixels);
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.RoiStatistics,
                new RoiStatisticsParameters { HistogramBins = bins, Percentiles = [0, 100], DetectBadPixelCandidates = false },
                new RectangleAlgorithmRoi(0, 0, width, height)),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Equal(expectedHistogram, result.GetArtifact<AlgorithmTableArtifact>("roi-histogram")!.Rows
            .Select(bin => bin["Count"].GetInt64()));
        Assert.Equal([(double)minimum, (double)maximum], result.GetArtifact<AlgorithmMeasurementArtifact>("roi-statistics")!.Measurements
            .Where(measurement => measurement.Name == "channel.percentile").Select(measurement => measurement.Value));
        var summary = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("roi-statistics-summary")!.Rows);
        Assert.Equal(2, summary["InvalidCount"].GetInt32());
    }

    [Fact]
    public async Task UniformFloatRowsMatchPerSampleMomentsAndSaturation()
    {
        const int width = 192, height = 160, stride = width * sizeof(float);
        byte[] pixels = new byte[stride * height];
        double mean = 0, m2 = 0;
        int valid = 0, low = 0, high = 0;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            float sample = y switch
            {
                < 100 => (y & 1) == 0 ? 0f : -0f,
                100 => float.Epsilon,
                101 => -float.Epsilon,
                102 => float.NaN,
                103 => float.PositiveInfinity,
                104 => float.NegativeInfinity,
                159 when x == width - 1 => 1f,
                _ => 0.75f,
            };
            BinaryPrimitives.WriteSingleLittleEndian(pixels.AsSpan(y * stride + x * sizeof(float)), sample);
            if (!float.IsFinite(sample)) continue;
            double value = sample;
            valid++;
            double delta = value - mean;
            mean += delta / valid;
            m2 += delta * (value - mean);
            if (sample <= 0) low++;
            if (sample >= 1) high++;
        }

        using AlgorithmImageBuffer image = new(width, height, stride, AlgorithmImageFormat.Gray32Float, pixels);
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.RoiStatistics,
                new RoiStatisticsParameters { DetectBadPixelCandidates = false },
                new RectangleAlgorithmRoi(0, 0, width, height)),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var summary = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("roi-statistics-summary")!.Rows);
        Assert.Equal(valid, summary["ValidCount"].GetInt32());
        Assert.Equal(height * width - valid, summary["InvalidCount"].GetInt32());
        Assert.Equal(low, summary["LowSaturatedCount"].GetInt32());
        Assert.Equal(high, summary["HighSaturatedCount"].GetInt32());
        Assert.Equal(mean, summary["Mean"].GetDouble());
        Assert.Equal(Math.Sqrt(m2 / valid), summary["StdDevPopulation"].GetDouble());
    }

    [Fact]
    public async Task LargeFloatCircleMatchesSortedValuesWithPaddedRowsAndSeparateChannels()
    {
        const int width = 1437, height = 1441, stride = width * 12 + 3;
        const int centerX = 714, centerY = 718, radius = 700, bins = 37;
        byte[] pixels = new byte[stride * height];
        List<float> finite = new();
        int included = 0, nan = 0, positiveInfinity = 0, negativeInfinity = 0;
        Random random = new(171);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            float value = ((y * width + x) % 991) switch
            {
                0 => float.NaN,
                1 => float.PositiveInfinity,
                2 => float.NegativeInfinity,
                3 => float.Epsilon,
                4 => -float.Epsilon,
                _ => (random.NextSingle() - 0.37f) * 14.7f,
            };
            int offset = y * stride + x * 12;
            BinaryPrimitives.WriteSingleLittleEndian(pixels.AsSpan(offset), value);
            BinaryPrimitives.WriteSingleLittleEndian(pixels.AsSpan(offset + 4), 2.25f);
            BinaryPrimitives.WriteSingleLittleEndian(pixels.AsSpan(offset + 8), float.NaN);
            if ((x - centerX) * (x - centerX) + (y - centerY) * (y - centerY) > radius * radius) continue;
            included++;
            if (float.IsFinite(value)) finite.Add(value);
            else if (float.IsNaN(value)) nan++;
            else if (value > 0) positiveInfinity++;
            else negativeInfinity++;
        }

        finite.Sort();
        double[] percentiles = [97.25, 0, 25.001, 50, 100, 10];
        using AlgorithmImageBuffer image = new(width, height, stride, AlgorithmImageFormat.Bgr96Float, pixels);
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.RoiStatistics,
                new RoiStatisticsParameters { Percentiles = percentiles, HistogramBins = bins, DetectBadPixelCandidates = false },
                new CircleAlgorithmRoi(new AlgorithmPoint(centerX, centerY), radius)),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var summary = result.GetArtifact<AlgorithmTableArtifact>("roi-statistics-summary")!;
        Assert.All(summary.Rows, row => Assert.Equal(included, row["IncludedCount"].GetInt32()));
        var variable = summary.Rows[0];
        Assert.Equal(finite.Count, variable["ValidCount"].GetInt32());
        Assert.Equal(nan, variable["NaNCount"].GetInt32());
        Assert.Equal(positiveInfinity, variable["PositiveInfinityCount"].GetInt32());
        Assert.Equal(negativeInfinity, variable["NegativeInfinityCount"].GetInt32());
        Assert.Equal(finite.Count(value => value <= 0), variable["LowSaturatedCount"].GetInt32());
        Assert.Equal(finite.Count(value => value >= 1), variable["HighSaturatedCount"].GetInt32());
        Assert.Equal(percentiles.Select(percentile =>
        {
            double rank = percentile / 100 * (finite.Count - 1);
            int lower = (int)Math.Floor(rank), upper = (int)Math.Ceiling(rank);
            return finite[lower] + ((double)finite[upper] - finite[lower]) * (rank - lower);
        }), summary.Columns.TakeLast(percentiles.Length).Select(column => variable[column.Name].GetDouble()));
        Assert.Equal(2.25, summary.Rows[1]["P50"].GetDouble());
        Assert.Equal(JsonValueKind.Null, summary.Rows[2]["P50"].ValueKind);

        long[] expectedBins = new long[bins];
        double minimum = finite[0], range = finite[^1] - minimum;
        foreach (float value in finite)
            expectedBins[Math.Min(bins - 1, (int)((value - minimum) / range * bins))]++;
        var histogram = result.GetArtifact<AlgorithmTableArtifact>("roi-histogram")!.Rows;
        Assert.Equal(expectedBins, histogram.Where(row => row["Channel"].GetInt32() == 0).Select(row => row["Count"].GetInt64()));
        Assert.Equal(included, Assert.Single(histogram, row => row["Channel"].GetInt32() == 1)["Count"].GetInt32());
        Assert.DoesNotContain(histogram, row => row["Channel"].GetInt32() == 2);
    }

    [Fact]
    public async Task ColorHistogramKeepsEveryBinAndColumnInOrderAcrossEncodingBlocks()
    {
        const int bins = 513;
        byte[] pixels = [0, 30, 255, 52, 30, 255, 52, 30, 0, 255, 0, 90];
        using AlgorithmImageBuffer image = new(4, 1, 12, AlgorithmImageFormat.Bgr24, pixels);
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.RoiStatistics,
                new RoiStatisticsParameters { HistogramBins = bins, DetectBadPixelCandidates = false }, new RectangleAlgorithmRoi(0, 0, 4, 1)),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        AlgorithmTableArtifact histogram = result.GetArtifact<AlgorithmTableArtifact>("roi-histogram")!;
        Assert.Equal(bins * 3, histogram.Rows.Count);
        string[] columns = ["Channel", "ChannelName", "BinIndex", "LowerInclusive", "Upper", "UpperInclusive", "Count"];
        Assert.Equal(columns, histogram.Columns.Select(column => column.Name));
        for (int channel = 0; channel < 3; channel++)
        {
            int[] counts = new int[bins];
            for (int offset = channel; offset < pixels.Length; offset += 3)
                counts[pixels[offset] * bins / 256]++;
            for (int bin = 0; bin < bins; bin++)
            {
                var row = histogram.Rows[channel * bins + bin];
                Assert.Equal(columns, row.Keys);
                Assert.Equal(channel, row["Channel"].GetInt32());
                Assert.Equal("BGR"[channel].ToString(), row["ChannelName"].GetString());
                Assert.Equal(bin, row["BinIndex"].GetInt32());
                Assert.Equal(bin * 256.0 / bins, row["LowerInclusive"].GetDouble());
                Assert.Equal((bin + 1) * 256.0 / bins, row["Upper"].GetDouble());
                Assert.Equal(bin == bins - 1, row["UpperInclusive"].GetBoolean());
                Assert.Equal(counts[bin], row["Count"].GetInt64());
            }
        }
    }

    [Fact]
    public async Task UnsortedPercentilesInterpolateAcrossUnoccupiedGray16Bins()
    {
        using AlgorithmImageBuffer image = new(2, 1, 4, AlgorithmImageFormat.Gray16, [0, 0, 255, 255]);
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.RoiStatistics,
                new RoiStatisticsParameters { Percentiles = [75, 0, 25, 100, 50], DetectBadPixelCandidates = false },
                new RectangleAlgorithmRoi(0, 0, 2, 1)),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        AlgorithmTableArtifact table = result.GetArtifact<AlgorithmTableArtifact>("roi-statistics-summary")!;
        Assert.Equal(new[] { "P75", "P0", "P25", "P100", "P50" }, table.Columns.TakeLast(5).Select(column => column.Name));
        var row = Assert.Single(table.Rows);
        double[] expected = [49151.25, 0, 16383.75, 65535, 32767.5];
        Assert.Equal(expected, table.Columns.TakeLast(5).Select(column => row[column.Name].GetDouble()));
        Assert.Equal(expected, result.GetArtifact<AlgorithmMeasurementArtifact>("roi-statistics")!.Measurements
            .Where(measurement => measurement.Name == "channel.percentile").Select(measurement => measurement.Value));
    }

    [Fact]
    public async Task NearlyConstantGray16RetainsExactIntegerMoments()
    {
        const int width = 4096, height = 32, count = width * height;
        byte[] pixels = new byte[count * sizeof(ushort)];
        Array.Fill(pixels, byte.MaxValue);
        for (int index = 0; index < count - 1; index++) pixels[index * sizeof(ushort)] = 254;
        using AlgorithmImageBuffer image = new(width, height, width * sizeof(ushort), AlgorithmImageFormat.Gray16, pixels);
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.RoiStatistics,
                new RoiStatisticsParameters { Percentiles = [0, 50, 100], DetectBadPixelCandidates = false },
                new RectangleAlgorithmRoi(0, 0, width, height)),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var summary = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("roi-statistics-summary")!.Rows);
        Assert.Equal(count, summary["ValidCount"].GetInt64());
        Assert.Equal(65534 + 1d / count, summary["Mean"].GetDouble());
        Assert.Equal(Math.Sqrt(count - 1d) / count, summary["StdDevPopulation"].GetDouble(), precision: 15);
        Assert.Equal(1, summary["HighSaturatedCount"].GetInt64());
        Assert.Equal(65534, summary["P0"].GetDouble());
        Assert.Equal(65534, summary["P50"].GetDouble());
        Assert.Equal(65535, summary["P100"].GetDouble());
        var histogram = result.GetArtifact<AlgorithmTableArtifact>("roi-histogram")!.Rows;
        Assert.Equal(count, histogram[^1]["Count"].GetInt64());
        Assert.All(histogram.Take(histogram.Count - 1), row => Assert.Equal(0, row["Count"].GetInt64()));
    }

    [Theory]
    [InlineData(32768)]
    [InlineData(49152)]
    public async Task LargePaddedBgr48PolygonMergesExactChannelStatistics(int redBoundary)
    {
        const int width = 2305, height = 1551, stride = width * 6 + 3;
        const int notchX = 2048, notchTop = 512, notchBottom = 1024;
        byte[] pixels = new byte[stride * height];
        Array.Fill(pixels, byte.MaxValue);
        for (int y = 0; y < height; y++)
        {
            ushort blue = y < height / 2 ? (ushort)0 : ushort.MaxValue;
            ushort red = (ushort)((y & 1) == 0 ? redBoundary - 1 : redBoundary);
            for (int x = 0; x < width; x++)
            {
                Span<byte> pixel = pixels.AsSpan(y * stride + x * 6, 6);
                BinaryPrimitives.WriteUInt16LittleEndian(pixel, blue);
                BinaryPrimitives.WriteUInt16LittleEndian(pixel[2..], x < width / 2 ? (ushort)16383 : (ushort)16384);
                BinaryPrimitives.WriteUInt16LittleEndian(pixel[4..], red);
            }
        }

        AlgorithmRoi roi = new PolygonAlgorithmRoi([
            new(0, 0), new(width, 0), new(width, notchTop - 0.5), new(notchX - 0.5, notchTop - 0.5),
            new(notchX - 0.5, notchBottom - 0.5), new(width, notchBottom - 0.5), new(width, height), new(0, height),
        ]);
        using AlgorithmImageBuffer image = new(width, height, stride, AlgorithmImageFormat.Bgr48, pixels);
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.RoiStatistics,
                new RoiStatisticsParameters { HistogramBins = 4, Percentiles = [0, 50, 100], DetectBadPixelCandidates = false },
                roi),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        const int notchWidth = width - notchX, notchHeight = notchBottom - notchTop;
        const long count = (long)width * height - notchWidth * notchHeight;
        // Count each channel's lower code by subtracting only pixels that fall inside the notch.
        long blueLow = (height / 2) * width - (height / 2 - notchTop) * notchWidth;
        long greenLow = (width / 2) * height;
        long redLow = (height / 2 + 1) * width - (notchHeight / 2) * notchWidth;
        var summary = result.GetArtifact<AlgorithmTableArtifact>("roi-statistics-summary")!.Rows;
        int[] lowerCodes = [0, 16383, redBoundary - 1], upperCodes = [65535, 16384, redBoundary];
        long[] lowerCounts = [blueLow, greenLow, redLow];
        Assert.Equal(3, summary.Count);
        for (int channel = 0; channel < summary.Count; channel++)
        {
            var row = summary[channel];
            int low = lowerCodes[channel], high = upperCodes[channel];
            long lower = lowerCounts[channel], upper = count - lower;
            Assert.Equal(count, row["IncludedCount"].GetInt64());
            Assert.Equal(count, row["ValidCount"].GetInt64());
            Assert.Equal(low, row["P0"].GetDouble());
            Assert.Equal(lower > upper ? low : high, row["P50"].GetDouble());
            Assert.Equal(high, row["P100"].GetDouble());
            Assert.Equal((double)(low * lower + high * upper) / count, row["Mean"].GetDouble());
            double expectedDeviation = (high - low) * Math.Sqrt((double)lower * upper) / count;
            Assert.InRange(Math.Abs(expectedDeviation - row["StdDevPopulation"].GetDouble()), 0, 1e-10);
        }
        Assert.Equal(blueLow, summary[0]["LowSaturatedCount"].GetInt64());
        Assert.Equal(count - blueLow, summary[0]["HighSaturatedCount"].GetInt64());
        long[] expectedHistogram = [blueLow, 0, 0, count - blueLow, greenLow, count - greenLow, 0, 0, 0, 0, 0, 0];
        int redUpperBin = 8 + redBoundary / 16384;
        expectedHistogram[redUpperBin - 1] = redLow;
        expectedHistogram[redUpperBin] = count - redLow;
        Assert.Equal(expectedHistogram, result.GetArtifact<AlgorithmTableArtifact>("roi-histogram")!.Rows
            .Select(row => row["Count"].GetInt64()));
    }

    [Fact]
    public async Task IntegerRectangleMatchesTheSamePixelsInAPolygonWithPaddedRows()
    {
        const int width = 15, height = 13, stride = width * 6 + 3;
        byte[] data = new byte[stride * height];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int offset = y * stride + x * 6;
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset), (ushort)(x == 4 && y == 3 ? ushort.MaxValue : 83 * x + 167 * y));
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset + 2), (ushort)(x == 5 && y == 4 ? 0 : 331 * x + 13 * y));
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset + 4), 30000);
        }
        using AlgorithmImageBuffer image = new(width, height, stride, AlgorithmImageFormat.Bgr48, data);
        using AlgorithmResult rectangle = await Run(new RectangleAlgorithmRoi(1, 1, 11, 9));
        using AlgorithmResult polygon = await Run(new PolygonAlgorithmRoi([new(.5, .5), new(11.5, .5), new(11.5, 9.5), new(.5, 9.5)]));

        Assert.Equal(AlgorithmResultStatus.Succeeded, rectangle.Status);
        Assert.Equal(rectangle.Status, polygon.Status);
        Assert.Equal(rectangle.Artifacts.Where(IsNumeric).Select(Serialize), polygon.Artifacts.Where(IsNumeric).Select(Serialize));

        ValueTask<AlgorithmResult> Run(AlgorithmRoi roi) => ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.RoiStatistics, new RoiStatisticsParameters(), roi),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi,
        });

        static bool IsNumeric(AlgorithmArtifact artifact) => artifact is AlgorithmMeasurementArtifact or AlgorithmTableArtifact;
        static string Serialize(AlgorithmArtifact artifact) => JsonSerializer.Serialize(artifact, artifact.GetType(), AlgorithmJson.Options);
    }

    [Theory]
    [InlineData("rectangle")]
    [InlineData("integer rectangle")]
    [InlineData("physical circle")]
    [InlineData("clipped polygon")]
    public async Task DisplayRegionKeepsStatisticsAndBadPixelCoordinatesInTheFullImage(string shape)
    {
        const int width = 67, height = 9, stride = width * 6 + 2;
        const double dpiX = 120, dpiY = 144;
        byte[] pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            Span<byte> pixel = pixels.AsSpan(y * stride + x * 6, 6);
            BinaryPrimitives.WriteUInt16LittleEndian(pixel, x == 6 && y == 4 ? ushort.MaxValue : (ushort)(150 + x + y));
            BinaryPrimitives.WriteUInt16LittleEndian(pixel[2..], 500);
            BinaryPrimitives.WriteUInt16LittleEndian(pixel[4..], 900);
        }

        AlgorithmRoi roi = shape switch
        {
            "rectangle" => new RectangleAlgorithmRoi(3.25, 2.25, 6, 5),
            "integer rectangle" => new RectangleAlgorithmRoi(4, 3, 57, 5),
            "physical circle" => new CircleAlgorithmRoi(new(6 * 25.4 / dpiX, 4 * 25.4 / dpiY), 0.48)
                { CoordinateSpace = AlgorithmCoordinateSpace.Physical },
            _ => new PolygonAlgorithmRoi([new(4, -1), new(10, 3), new(9, 7), new(4, 7)]),
        };
        ImageSelectionScope scope = new(Guid.NewGuid(), 17, width, height, dpiX, dpiY);
        AlgorithmPixelRoi region = Assert.IsType<AlgorithmPixelRoi>(RoiStatisticsAlgorithmProvider.GetDisplayRegion(roi, scope));
        Int32Rect bounds = new(region.MinimumX, region.MinimumY,
            region.MaximumXExclusive - region.MinimumX, region.MaximumYExclusive - region.MinimumY);
        var (full, cropped) = WpfTestHost.Invoke(() =>
        {
            BitmapSource bitmap = BitmapSource.Create(width, height, dpiX, dpiY, PixelFormats.Rgb48, null, pixels, stride);
            return (ImageAlgorithmInputFactory.Copy(bitmap), ImageAlgorithmInputFactory.Copy(bitmap, bounds));
        });
        using (full)
        using (cropped)
        {
            Assert.Equal(bounds.Width * bounds.Height * 6, cropped.Data.Length);
            Assert.True(cropped.Data.Length < full.Data.Length);
            AlgorithmInvocation invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.RoiStatistics, new RoiStatisticsParameters(), roi);
            using AlgorithmResult expected = await ImageAlgorithmPlatform.Runner.RunAsync(Request(full));
            using AlgorithmResult actual = await RoiStatisticsAlgorithmProvider.CreateDisplayRegionRunner(ImageAlgorithmPlatform.Runtime, region, scope)
                .RunAsync(Request(cropped));

            Assert.Equal(AlgorithmResultStatus.Succeeded, actual.Status);
            Assert.Equal(expected.Diagnostics.ProviderId, actual.Diagnostics.ProviderId);
            Assert.Equal(expected.Artifacts.Select(Serialize), actual.Artifacts.Select(Serialize));
            Assert.Contains(actual.GetArtifact<AlgorithmTableArtifact>("bad-pixel-candidates")!.Rows,
                row => row["X"].GetInt32() == 6 && row["Y"].GetInt32() == 4);

            AlgorithmRunRequest Request(AlgorithmImageBuffer image) => new()
            {
                Invocation = invocation,
                Inputs = [new AlgorithmInput { Name = "source", Image = image }],
                RequiredCapabilities = AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi,
            };
        }

        static string Serialize(AlgorithmArtifact artifact) => JsonSerializer.Serialize(artifact, artifact.GetType(), AlgorithmJson.Options);
    }

    [Fact]
    public async Task ConcavePolygonKeepsItsClippedEdgesAndDisjointRowRuns()
    {
        const int width = 80, height = 53, stride = width * 2 + 3;
        byte[] data = new byte[stride * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                bool bright = (x, y) is (0, 6) or (26, 21) or (26, 22) or (53, 47);
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(y * stride + x * 2), bright ? ushort.MaxValue : (ushort)12000);
            }

        const double top = 6 + 5e-12;
        var roi = new PolygonAlgorithmRoi([
            new(-4.25, top), new(70, top), new(70, 47), new(53, 47), new(53, 21),
            new(25, 21), new(25, 21), new(25, 47), new(-4.25, 47),
        ]);
        using AlgorithmImageBuffer image = new(width, height, stride, AlgorithmImageFormat.Gray16, data);
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.RoiStatistics, new RoiStatisticsParameters(), roi),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Contains(result.Diagnostics.Messages, message => message.Code == "roi_clipped");
        var metrics = result.GetArtifact<AlgorithmMeasurementArtifact>("roi-statistics")!.Measurements;
        Assert.Equal(2280, metrics.Single(value => value.Name == "roi.pixel_count").Value);
        Assert.Equal(3, metrics.Single(value => value.Name == "channel.high_saturated_count").Value);
        var candidates = result.GetArtifact<AlgorithmTableArtifact>("bad-pixel-candidates")!.Rows
            .Select(row => (X: row["X"].GetInt32(), Y: row["Y"].GetInt32())).OrderBy(point => point.X);
        Assert.Equal(new[] { (0, 6), (26, 21), (53, 47) }, candidates);
    }

    [Fact]
    public void TallConcavePolygonScanlinesMatchPixelCenterMembership()
    {
        const int width = 117, height = 187;
        const double top = 4 + 5e-12;
        var points = new List<AlgorithmPoint> { new(-8, top), new(115, top) };
        for (int y = 6; y < 182; y += 3)
        {
            points.Add(new(y % 2 == 0 ? 123 : 101, y));
            if (y == 42) points.Add(points[^1]);
        }
        points.AddRange([new(115, 194), new(79, 194), new(79, 154), new(33, 154), new(33, 194), new(-8, 194)]);
        for (int y = 181; y > 4; y -= 3) points.Add(new(y % 2 == 0 ? -8 : 9, y));

        var roi = AlgorithmPixelRoi.Create(new PolygonAlgorithmRoi(points), width, height, 96, 96);
        Assert.True(roi.WasClipped);
        PolygonScanlines scanlines = Assert.IsType<PolygonScanlines>(roi.WithPolygonScanlines(CancellationToken.None).PreparedPolygon);
        long included = 0;
        for (int y = roi.MinimumY; y < roi.MaximumYExclusive; y++)
        {
            for (int x = roi.MinimumX; x < roi.MaximumXExclusive; x++)
            {
                bool expected = roi.Contains(x, y);
                Assert.Equal(expected, scanlines.Contains(x, y));
                if (expected) included++;
            }
        }
        Assert.Equal(included, scanlines.PixelCount);
    }

    [Fact]
    public async Task ClippedPhysicalCircleKeepsTheIncludedTangentPixelAndItsNeighbors()
    {
        const int width = 70, height = 55, stride = width * 2 + 3;
        const double dpiX = 120, dpiY = 180;
        byte[] data = new byte[stride * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                bool bright = (x, y) is (10, 26) or (10, 25) or (50, 26);
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(y * stride + x * 2), bright ? ushort.MaxValue : (ushort)12000);
            }

        using AlgorithmImageBuffer image = new(width, height, stride, AlgorithmImageFormat.Gray16, data, dpiX, dpiY);
        var roi = new CircleAlgorithmRoi(new(30 * 25.4 / dpiX, 26 * 25.4 / dpiY), (20 - 4e-9) * 25.4 / dpiX)
            { CoordinateSpace = AlgorithmCoordinateSpace.Physical };
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.RoiStatistics, new RoiStatisticsParameters(), roi),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Contains(result.Diagnostics.Messages, message => message.Code == "roi_clipped");
        var metrics = result.GetArtifact<AlgorithmMeasurementArtifact>("roi-statistics")!.Measurements;
        Assert.Equal(1824, metrics.Single(value => value.Name == "roi.pixel_count").Value);
        Assert.Equal(1, metrics.Single(value => value.Name == "channel.high_saturated_count").Value);
        var candidate = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("bad-pixel-candidates")!.Rows);
        Assert.Equal(10, candidate["X"].GetInt32());
        Assert.Equal(26, candidate["Y"].GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IntegerInteriorChecksBothMiddleNeighborsAtMinimumDeviation(bool gray16)
    {
        const int width = 8, height = 3;
        int bytesPerPixel = gray16 ? 2 : 1;
        int stride = width * bytesPerPixel + 3;
        int scale = gray16 ? 257 : 1;
        byte[] pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int sample = (x, y) switch
            {
                (2, 1) => 30,
                (4 or 5 or 6, 0) or (4 or 5, 1) => 60,
                _ => 20,
            };
            int offset = y * stride + x * bytesPerPixel;
            if (gray16) BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(offset, 2), (ushort)(sample * scale));
            else pixels[offset] = (byte)sample;
        }

        using AlgorithmImageBuffer image = new(width, height, stride,
            gray16 ? AlgorithmImageFormat.Gray16 : AlgorithmImageFormat.Gray8, pixels);
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.RoiStatistics,
                new RoiStatisticsParameters { BadPixelMinimumDeviationFraction = 10d / byte.MaxValue, BadPixelSigmaThreshold = 0.1 },
                new RectangleAlgorithmRoi(0, 0, width, height)),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var candidates = result.GetArtifact<AlgorithmTableArtifact>("bad-pixel-candidates")!.Rows;
        Assert.DoesNotContain(candidates, row => row["X"].GetInt32() == 2 && row["Y"].GetInt32() == 1);
        var candidate = Assert.Single(candidates, row => row["X"].GetInt32() == 5 && row["Y"].GetInt32() == 1);
        Assert.Equal(40 * scale, candidate["LocalMedian"].GetDouble());
        Assert.Equal(20 * scale, candidate["Deviation"].GetDouble());
    }

    [Theory]
    [InlineData(AlgorithmImageFormat.Gray8)]
    [InlineData(AlgorithmImageFormat.Gray16)]
    [InlineData(AlgorithmImageFormat.Bgr24)]
    [InlineData(AlgorithmImageFormat.Bgr48)]
    [InlineData(AlgorithmImageFormat.Bgra32)]
    [InlineData(AlgorithmImageFormat.Bgra64)]
    public async Task IntegerRectangleRetainsNearThresholdCandidatesAcrossPackedRows(AlgorithmImageFormat format)
    {
        const int width = 107, height = 9;
        int channels = format.Channels();
        int sampleBytes = format.BytesPerPixel() / channels;
        int scale = sampleBytes == 1 ? 1 : 257;
        int stride = width * format.BytesPerPixel() + 3;
        byte[] samples = new byte[stride * height];
        int[] background = [240, 12, 160, 100];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        for (int channel = 0; channel < channels; channel++)
            Write(x, y, channel, 0);

        (int X, int Y, int Channel, int Delta)[] spikes =
        [
            (6, 3, 0, 5),
            (22, 3, channels - 1, 5),
            (38, 4, channels / 2, -5),
            (55, 4, 0, 4),
            (70, 4, channels - 1, 5),
            (99, 5, channels - 1, -5),
        ];
        foreach (var (x, y, channel, delta) in spikes)
            Write(x, y, channel, delta);

        using AlgorithmImageBuffer image = new(width, height, stride, format, samples);
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.RoiStatistics,
                new RoiStatisticsParameters { BadPixelMinimumDeviationFraction = 4.5 / (255 * scale) },
                new RectangleAlgorithmRoi(5, 1, 95, 7)),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var candidates = result.GetArtifact<AlgorithmTableArtifact>("bad-pixel-candidates")!;
        Assert.Equal(spikes.Where(spike => Math.Abs(spike.Delta) == 5).Select(spike => (spike.X, spike.Y, spike.Channel)).Order(),
            candidates.Rows.Select(row => (row["X"].GetInt32(), row["Y"].GetInt32(), row["Channel"].GetInt32())).Order());

        void Write(int x, int y, int channel, int delta)
        {
            int offset = y * stride + (x * channels + channel) * sampleBytes;
            int value = background[channel] * scale + delta;
            if (sampleBytes == 1) samples[offset] = (byte)value;
            else BinaryPrimitives.WriteUInt16LittleEndian(samples.AsSpan(offset, 2), (ushort)value);
        }
    }

    [Theory]
    [InlineData(false, 1d, 4d)]
    [InlineData(true, 0d, 3d)]
    public async Task CandidateThresholdUsesMiddleDeviationRanks(bool omitNeighbor, double median, double mad)
    {
        float[] samples = [-10, -4, -2, 0, 90, 2, 3, 6, omitNeighbor ? float.NaN : 15];
        byte[] pixels = new byte[samples.Length * sizeof(float)];
        for (int index = 0; index < samples.Length; index++)
            BinaryPrimitives.WriteSingleLittleEndian(pixels.AsSpan(index * sizeof(float)), samples[index]);

        using AlgorithmImageBuffer image = new(3, 3, 3 * sizeof(float), AlgorithmImageFormat.Gray32Float, pixels);
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.RoiStatistics,
                new RoiStatisticsParameters { BadPixelMinimumDeviationFraction = 0, BadPixelSigmaThreshold = 2 },
                new RectangleAlgorithmRoi(0, 0, 3, 3)),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var candidate = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("bad-pixel-candidates")!.Rows,
            row => row["X"].GetInt32() == 1 && row["Y"].GetInt32() == 1);
        Assert.Equal(median, candidate["LocalMedian"].GetDouble());
        Assert.Equal(2 * (1.4826 * mad), candidate["Threshold"].GetDouble());
    }

    [Fact]
    public async Task MinimumDeviationIsExclusiveAndKeepsStrongerOutliersWithPaddedFloatRows()
    {
        const int width = 8;
        const int height = 3;
        const int stride = width * sizeof(float) + 4;
        byte[] pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            WritePixel(x, y, 0.25f);

        WritePixel(0, 0, float.NaN);
        WritePixel(1, 1, 0.5f);
        WritePixel(4, 0, 0);
        WritePixel(5, 0, 0.5f);
        WritePixel(5, 1, 0.75f);

        using AlgorithmImageBuffer image = new(width, height, stride, AlgorithmImageFormat.Gray32Float, pixels);
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = new AlgorithmInvocation
            {
                AlgorithmId = StandardAlgorithmIds.RoiStatistics,
                Roi = new RectangleAlgorithmRoi(0, 0, width, height),
                Parameters = AlgorithmJson.ToElement(new RoiStatisticsParameters { BadPixelMinimumDeviationFraction = 0.25 }),
            },
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var candidate = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("bad-pixel-candidates")!.Rows);
        Assert.Equal(5, candidate["X"].GetInt32());
        Assert.Equal(1, candidate["Y"].GetInt32());
        Assert.Equal(0.25, candidate["LocalMedian"].GetDouble());
        Assert.Equal(0.5, candidate["Deviation"].GetDouble());
        Assert.Equal(0.25, candidate["Threshold"].GetDouble());

        void WritePixel(int x, int y, float value)
            => BinaryPrimitives.WriteSingleLittleEndian(pixels.AsSpan(y * stride + x * sizeof(float)), value);
    }
}
