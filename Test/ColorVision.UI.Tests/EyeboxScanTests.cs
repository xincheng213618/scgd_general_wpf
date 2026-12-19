using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using System.Buffers.Binary;

namespace ColorVision.UI.Tests;

public sealed class EyeboxScanTests
{
    [Theory]
    [InlineData(32, 32)]
    [InlineData(4096, 2160)]
    public async Task MovingFramesKeepTheirOwnRatiosWhenTheReferenceIsInTheMiddle(int width, int height)
    {
        byte[] intensities = [64, 192, 96, 240];
        AlgorithmImageBuffer[] frames = intensities.Select(value =>
            new AlgorithmImageBuffer(width, height, width, AlgorithmImageFormat.Gray8, Enumerable.Repeat(value, width * height).ToArray())).ToArray();
        try
        {
            using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
            {
                Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.Eyebox,
                    new EyeboxScanParameters { Columns = 2, Rows = 2, ReferenceIndex = 1, MinimumMeanRatio = 0.5, MinimumPixelRatio = 0.5 }),
                Inputs = frames.Select((frame, i) => new AlgorithmInput
                {
                    Name = $"sample-{i}",
                    Image = frame,
                    ColorSpace = "encoded-device-values",
                }).ToArray(),
                RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
            });

            Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(Environment.NewLine, result.Failures.Select(failure => failure.Message)));
            IReadOnlyList<IReadOnlyDictionary<string, System.Text.Json.JsonElement>> rows =
                result.GetArtifact<AlgorithmTableArtifact>("eyebox-scan")!.Rows;
            Assert.Equal(4, rows.Count);
            for (int i = 0; i < rows.Count; i++)
            {
                Assert.Equal(intensities[i] / 192d, rows[i]["meanOverReference"].GetDouble(), 7);
                Assert.Equal(i != 0, rows[i]["accepted"].GetBoolean());
                Assert.False(frames[i].Data.Span.ContainsAnyExcept(intensities[i]));
            }
            Assert.Equal(new byte[] { 0, 255, 255, 255 }, result.GetArtifact<AlgorithmImageArtifact>("eyebox-sample-grid")!.Image.Data.ToArray());
        }
        finally
        {
            foreach (AlgorithmImageBuffer frame in frames) frame.Dispose();
        }
    }

    [Theory]
    [InlineData(AlgorithmImageFormat.Bgr48, false)]
    [InlineData(AlgorithmImageFormat.Bgra64, false)]
    [InlineData(AlgorithmImageFormat.Bgra64, true)]
    [InlineData(AlgorithmImageFormat.Bgra32, false)]
    [InlineData(AlgorithmImageFormat.Bgra32, true)]
    public async Task PaddedIntegerColorFramesMeasureTheSelectedChannelWithinTheReferenceFootprint(AlgorithmImageFormat format, bool transparent)
    {
        bool wide = format.BitsPerChannel() == 16;
        int width = format == AlgorithmImageFormat.Bgra64 ? 521 : 321;
        int height = format == AlgorithmImageFormat.Bgra64 ? 521 : 257;
        int pixelBytes = format.BytesPerPixel(), stride = width * pixelBytes + 3;
        ushort[] firstHalf = [12000, 38000, 40000, 55000];
        ushort[] secondHalf = [12000, 22000, 40000, 55000];
        AlgorithmImageBuffer[] frames = Enumerable.Range(0, 4).Select(index =>
        {
            var data = new byte[stride * height];
            Array.Fill(data, byte.MaxValue);
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    ushort green = x < 64 ? firstHalf[index] : x < 128 ? secondHalf[index]
                        : index == 2 ? (ushort)800 : ushort.MaxValue;
                    int pixelOffset = y * stride + x * pixelBytes;
                    if (wide)
                        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(pixelOffset + sizeof(ushort)), green);
                    else
                        data[pixelOffset + 1] = (byte)(green >> 8);
                }
            if (transparent && index == 0)
                data[(height - 1) * stride + width * pixelBytes - 1] = 0;
            return new AlgorithmImageBuffer(width, height, stride, format, data);
        }).ToArray();

        try
        {
            using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
            {
                Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.Eyebox, new EyeboxScanParameters
                {
                    Columns = 2, Rows = 2, ReferenceIndex = 2, Channel = 1, DecodeExponent = 2,
                    MinimumMeanRatio = 0.5, MinimumPixelRatio = 0.5, MinimumCoverage = 0.75,
                }),
                Inputs = frames.Select((image, index) => new AlgorithmInput
                {
                    Name = $"sample-{index}", Image = image, ColorSpace = "encoded-device-values",
                }).ToArray(),
                RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
            });

            if (transparent)
            {
                Assert.Equal(AlgorithmResultStatus.Failed, result.Status);
                Assert.Equal("transparent_input", Assert.Single(result.Failures).Code);
                return;
            }

            Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(Environment.NewLine, result.Failures.Select(failure => failure.Message)));
            var rows = result.GetArtifact<AlgorithmTableArtifact>("eyebox-scan")!.Rows;
            Assert.Equal(4, rows.Count);
            double[] expectedCoverage = [0, 0.5, 1, 1];
            for (int i = 0; i < rows.Count; i++)
            {
                double expectedRatio = (Decode(firstHalf[i]) + Decode(secondHalf[i])) / (2 * Decode(firstHalf[2]));
                Assert.Equal(expectedRatio, rows[i]["meanOverReference"].GetDouble(), 12);
                Assert.Equal(expectedCoverage[i], rows[i]["coverage"].GetDouble());
                Assert.Equal(i >= 2, rows[i]["accepted"].GetBoolean());
            }
            var summary = result.GetArtifact<AlgorithmMeasurementArtifact>("summary-1")!;
            Assert.Equal(128 * height, summary.Measurements.Single(measurement => measurement.Name == "reference_valid_pixels").Value);
            Assert.Equal(new byte[] { 0, 0, 255, 255 }, result.GetArtifact<AlgorithmImageArtifact>("eyebox-sample-grid")!.Image.Data.ToArray());
        }
        finally
        {
            foreach (AlgorithmImageBuffer frame in frames) frame.Dispose();
        }

        double Decode(ushort code) => (float)Math.Pow(wide ? code / (double)ushort.MaxValue : (code >> 8) / (double)byte.MaxValue, 2);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LinearBgr48UsesTheExactDoubleCoverageCutoffInPackedBlocksAndTail(bool large, bool fullScale)
    {
        int width = large ? 1031 : 521;
        int height = large ? 1025 : 513;
        int stride = width * 6 + 3;
        const int channel = 2;
        ushort referenceCode = fullScale ? ushort.MaxValue : (ushort)32768;
        ushort belowCode = fullScale ? (ushort)(ushort.MaxValue - 1) : (ushort)16384;
        ushort aboveCode = fullScale ? ushort.MaxValue : (ushort)16385;
        double ratio = 1;
        if (!fullScale)
        {
            float reference = (float)(referenceCode / 65535d);
            float below = (float)(belowCode / 65535d);
            ratio = Math.BitIncrement((double)below / reference);
            while (reference * ratio <= below) ratio = Math.BitIncrement(ratio);
            Assert.Equal(below, (float)(reference * ratio));
        }
        int[] includedColumns = [7, 8, 79, width - 1];

        AlgorithmImageBuffer[] frames = Enumerable.Range(0, 4).Select(index =>
        {
            var data = new byte[stride * height];
            for (int y = 0; y < height; y++)
                foreach (int x in includedColumns)
                {
                    ushort code = index switch
                    {
                        0 => belowCode, 1 => aboveCode, 2 => referenceCode,
                        _ => x == 7 || x == width - 1 ? aboveCode : belowCode,
                    };
                    BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(y * stride + x * 6 + channel * sizeof(ushort)), code);
                }
            return new AlgorithmImageBuffer(width, height, stride, AlgorithmImageFormat.Bgr48, data);
        }).ToArray();

        try
        {
            using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
            {
                Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.Eyebox, new EyeboxScanParameters
                {
                    Rows = 2, Columns = 2, ReferenceIndex = 2, Channel = channel,
                    MinimumPixelRatio = ratio,
                }),
                Inputs = frames.Select((image, index) => new AlgorithmInput
                {
                    Name = $"sample-{index}", Image = image, ColorSpace = "linear",
                }).ToArray(),
                RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
            });

            Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
            var rows = result.GetArtifact<AlgorithmTableArtifact>("eyebox-scan")!.Rows;
            Assert.Equal(new[] { 0d, 1d, 1d, 0.5d }, rows.Select(row => row["coverage"].GetDouble()));
            var summary = result.GetArtifact<AlgorithmMeasurementArtifact>("summary-1")!;
            Assert.Equal(4 * height, summary.Measurements.Single(measurement => measurement.Name == "reference_valid_pixels").Value);
        }
        finally
        {
            foreach (AlgorithmImageBuffer frame in frames) frame.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PackedLinearBgr48PreservesTheRasterSumWhenLowCodesAppearInTheLastRowTail(bool lowCodesInReference)
    {
        const int width = 2051, height = 1025, stride = width * 6 + 3, tailCount = width % 8;
        const int validPixels = width * height;
        byte[] brightPixels = new byte[stride * height];
        Array.Fill(brightPixels, byte.MaxValue);
        byte[] darkTailPixels = (byte[])brightPixels.Clone();
        for (int x = width - tailCount; x < width; x++)
            BinaryPrimitives.WriteUInt16LittleEndian(darkTailPixels.AsSpan((height - 1) * stride + x * 6), 1);

        using var reference = new AlgorithmImageBuffer(width, height, stride, AlgorithmImageFormat.Bgr48, brightPixels);
        using var darkTail = new AlgorithmImageBuffer(width, height, stride, AlgorithmImageFormat.Bgr48, darkTailPixels);
        AlgorithmImageBuffer[] frames = [reference, darkTail, reference, reference];
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.Eyebox,
                new EyeboxScanParameters
                {
                    Rows = 2, Columns = 2, Channel = 0,
                    ReferenceIndex = lowCodesInReference ? 1 : 0,
                    ReferenceSignalFloor = lowCodesInReference ? 1e-6 : 0.01,
                }),
            Inputs = frames.Select((image, index) => new AlgorithmInput
            {
                Name = $"sample-{index}", Image = image, ColorSpace = "linear",
            }).ToArray(),
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var row = result.GetArtifact<AlgorithmTableArtifact>("eyebox-scan")!.Rows[lowCodesInReference ? 0 : 1];
        double low = (float)(1d / ushort.MaxValue);
        double rasterSum = validPixels - tailCount;
        double regroupedSum = rasterSum + tailCount * low;
        for (int index = 0; index < tailCount; index++) rasterSum += low;
        Assert.NotEqual(regroupedSum, rasterSum);
        double expectedRatio = lowCodesInReference ? validPixels / rasterSum : rasterSum / validPixels;
        double expectedCoverage = lowCodesInReference ? 1 : (validPixels - tailCount) / (double)validPixels;
        Assert.Equal(expectedRatio, row["meanOverReference"].GetDouble());
        Assert.Equal(expectedCoverage, row["coverage"].GetDouble());
    }
}
