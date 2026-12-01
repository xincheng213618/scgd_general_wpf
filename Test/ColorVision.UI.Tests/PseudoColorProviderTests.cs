using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using OpenCvSharp;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public sealed class PseudoColorProviderTests
{
    [Theory]
    [InlineData(AlgorithmImageFormat.Gray8)]
    [InlineData(AlgorithmImageFormat.Gray16)]
    [InlineData(AlgorithmImageFormat.Bgr24)]
    [InlineData(AlgorithmImageFormat.Bgr48)]
    [InlineData(AlgorithmImageFormat.Bgra32)]
    [InlineData(AlgorithmImageFormat.Bgra64)]
    [InlineData(AlgorithmImageFormat.Gray32Float)]
    [InlineData(AlgorithmImageFormat.Bgr96Float)]
    [InlineData(AlgorithmImageFormat.Bgra128Float)]
    public async Task PaddedSourcesMatchExistingColorSemanticsAndKeepIndependentOutput(AlgorithmImageFormat format)
    {
        using AlgorithmImageBuffer input = CreateInput(format);
        byte[] original = input.Data.ToArray();
        using AlgorithmImageMatLease source = AlgorithmImageInterop.BorrowReadOnly(input);
        OpenCvAlgorithmProvider provider = new();
        foreach (int channel in new[] { -1, format.Channels() - 1, 3 }.Distinct())
        foreach (PseudoColorParameters parameters in Parameters(channel))
        {
            using Mat expected = PseudoColorReference.Apply(source.Mat, parameters);
            using AlgorithmResult result = await RunAsync(provider, input, parameters);
            AlgorithmImageBuffer output = Output(result);
            Assert.Equal((input.Width, input.Height, input.Width * 3, AlgorithmImageFormat.Bgr24, input.DpiX, input.DpiY),
                (output.Width, output.Height, output.Stride, output.Format, output.DpiX, output.DpiY));
            Assert.Equal(Bytes(expected), output.Data.ToArray());
            Assert.Equal(original, input.Data.ToArray());
            Assert.True(MemoryMarshal.TryGetArray(input.Data, out ArraySegment<byte> sourceArray));
            Assert.True(MemoryMarshal.TryGetArray(output.Data, out ArraySegment<byte> outputArray));
            Assert.NotSame(sourceArray.Array, outputArray.Array);
            using AlgorithmImageBuffer retained = output.RetainReadOnly();
            result.Dispose();
            Assert.True(output.IsDisposed);
            Assert.Equal(Bytes(expected), retained.Data.ToArray());
        }
    }

    [Fact]
    public async Task EveryUshortValuePreservesTwoStageRoundingAndThresholdBoundaries()
    {
        ushort[] values = Enumerable.Range(0, 65536).Select(x => (ushort)x).ToArray();
        using AlgorithmImageBuffer input = new(256, 256, 512, AlgorithmImageFormat.Gray16, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        using AlgorithmImageMatLease source = AlgorithmImageInterop.BorrowReadOnly(input);
        OpenCvAlgorithmProvider provider = new();
        foreach (PseudoColorParameters p in Parameters(-1))
        {
            using Mat expected = PseudoColorReference.Apply(source.Mat, p);
            byte[] expectedPixels = Bytes(expected);
            // The first two calls establish the cache entry. The third must use the same mapping.
            for (int repeat = 0; repeat < 3; repeat++)
            {
                using AlgorithmResult result = await RunAsync(provider, input, p);
                Assert.Equal(expectedPixels, Output(result).Data.ToArray());
            }
        }
    }

    [Fact]
    public async Task EverySupportedColorMapMatchesTheExistingPalette()
    {
        using AlgorithmImageBuffer input = new(256, 1, 256, AlgorithmImageFormat.Gray8, Enumerable.Range(0, 256).Select(x => (byte)x).ToArray());
        using AlgorithmImageMatLease source = AlgorithmImageInterop.BorrowReadOnly(input);
        OpenCvAlgorithmProvider provider = new();
        foreach (StandardPseudoColorMap map in Enum.GetValues<StandardPseudoColorMap>())
        {
            PseudoColorParameters p = new() { Colormap = map };
            using Mat expected = PseudoColorReference.Apply(source.Mat, p);
            using AlgorithmResult result = await RunAsync(provider, input, p);
            Assert.Equal(Bytes(expected), Output(result).Data.ToArray());
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void AutoRangeForALargeSelectedChannelMatchesDetachedSamples(int channels)
    {
        const int width = 2051, height = 1025;
        using Mat pixels = new(height + 2, width + 4, MatType.MakeType(MatType.CV_16U, channels), new Scalar(0, 65535, 65535, 0));
        using Mat source = new(pixels, new OpenCvSharp.Rect(2, 1, width, height));
        source.SetTo(new Scalar(0, 65535, 45000, 0));
        using Mat first = new(source, new OpenCvSharp.Rect(width - 1, 0, 1, 1));
        using Mat last = new(source, new OpenCvSharp.Rect(width - 1, height - 1, 1, 1));
        first.SetTo(new Scalar(0, 65535, 1000, 0));
        last.SetTo(new Scalar(0, 65535, 65000, 0));
        using Mat original = source.Clone();

        using Mat samples = new();
        Cv2.ExtractChannel(source, samples, 2);
        Cv2.MinMaxLoc(samples, out double minimum, out double maximum);
        using Mat indices = new();
        double scale = byte.MaxValue / (maximum - minimum);
        samples.ConvertTo(indices, MatType.CV_8U, scale, -minimum * byte.MaxValue / (maximum - minimum));
        using Mat expected = new();
        Cv2.ApplyColorMap(indices, expected, ColormapTypes.Jet);

        using Mat actual = new();
        var range = PseudoColorProcessor.RenderSampleRange(source, actual, ImageColorChannel.Red,
            StandardPseudoColorMap.Jet, autoRange: true, minimum: 0, maximum: 0);

        Assert.Equal((1000d, 65000d), range);
        Assert.Equal(0d, Cv2.Norm(expected, actual, NormTypes.INF));
        Assert.Equal(0d, Cv2.Norm(original, source, NormTypes.INF));
    }

    [Theory]
    [InlineData(2048, true)]
    [InlineData(2048, false)]
    [InlineData(2049, true)]
    public void LargeCompositePreservesDetachedGrayscaleResultsAndOutputRowBoundaries(int width, bool autoRange)
    {
        const int height = 1025;
        var region = new OpenCvSharp.Rect(2, 1, width, height);
        using Mat input = new(height + 2, width + 4, MatType.CV_16UC4, new Scalar(1000, 32000, 45000, 60000));
        using Mat source = new(input, region);
        using Mat first = source.RowRange(0, 1);
        using Mat last = source.RowRange(height - 1, height);
        first.SetTo(new Scalar(100, 200, 300, 65535));
        last.SetTo(new Scalar(33000, 48000, 56000, 0));
        using Mat original = source.Clone();
        using Mat gray = new();
        Cv2.CvtColor(source, gray, ColorConversionCodes.BGRA2GRAY);

        using Mat outputOwner = new(height + 2, width + 4, MatType.CV_8UC3, Scalar.All(73));
        using Mat expectedOwner = outputOwner.Clone();
        using Mat output = new(outputOwner, region);
        using Mat expected = new(expectedOwner, region);
        var expectedRange = PseudoColorProcessor.RenderSampleRange(gray, expected, ImageColorChannel.Gray,
            StandardPseudoColorMap.Jet, autoRange, minimum: 1000, maximum: 45000);
        var actualRange = PseudoColorProcessor.RenderSampleRange(source, output, ImageColorChannel.Gray,
            StandardPseudoColorMap.Jet, autoRange, minimum: 1000, maximum: 45000);

        Assert.Equal(expectedRange, actualRange);
        Assert.Equal(0d, Cv2.Norm(expectedOwner, outputOwner, NormTypes.INF));
        Assert.Equal(0d, Cv2.Norm(original, source, NormTypes.INF));
    }

    [Fact]
    public void CacheUsesSnapshotIdentityAndEvictionDoesNotInvalidateActiveReaders()
    {
        PseudoColorProcessor processor = new();
        using AlgorithmImageBuffer input = CreateInput(AlgorithmImageFormat.Bgr48);
        using AlgorithmImageMatLease source = AlgorithmImageInterop.BorrowReadOnly(input);
        using AlgorithmImageBuffer first = processor.AcquireGray(source.Mat, input, -1, default)!;
        using AlgorithmImageBuffer retainedInput = input.RetainReadOnly();
        using AlgorithmImageBuffer hit = processor.AcquireGray(source.Mat, retainedInput, -1, default)!;
        Assert.Equal(first.StorageId, hit.StorageId);
        byte[] expected = first.Data.ToArray();

        Assert.Null(processor.AcquireGray(source.Mat, input, 1, default));
        using AlgorithmImageBuffer afterChannelChange = processor.AcquireGray(source.Mat, input, -1, default)!;
        Assert.NotEqual(first.StorageId, afterChannelChange.StorageId);
        Assert.Equal(expected, first.Data.ToArray());

        using AlgorithmImageBuffer replacement = CreateInput(AlgorithmImageFormat.Bgr48, seed: 81);
        using AlgorithmImageMatLease replacementSource = AlgorithmImageInterop.BorrowReadOnly(replacement);
        using AlgorithmImageBuffer changed = processor.AcquireGray(replacementSource.Mat, replacement, -1, default)!;
        using Mat expectedChanged = OpenCvAlgorithmProvider.ConvertToGray(replacementSource.Mat);
        Assert.Equal(Bytes(expectedChanged), changed.Data.ToArray());
        Assert.NotEqual(afterChannelChange.StorageId, changed.StorageId);
        Assert.Equal(expected, first.Data.ToArray());

        PseudoColorProcessor capped = new(cacheByteLimit: 1);
        Assert.Null(capped.AcquireGray(source.Mat, input, -1, default));
        using AlgorithmImageBuffer fallback = capped.Execute(source.Mat, input, new(), default);
        using Mat fallbackExpected = PseudoColorReference.Apply(source.Mat, new());
        Assert.Equal(Bytes(fallbackExpected), fallback.Data.ToArray());
    }

    [Fact]
    public async Task ConcurrentDocumentsAndChannelsDoNotSharePixelsOrResults()
    {
        OpenCvAlgorithmProvider provider = new();
        using AlgorithmImageBuffer first = CreateInput(AlgorithmImageFormat.Bgr48, seed: 3);
        using AlgorithmImageBuffer second = CreateInput(AlgorithmImageFormat.Bgr48, seed: 53);
        await Task.WhenAll(new[] { (first, -1), (second, -1), (first, 2), (second, 1) }.Select(pair => Task.Run(async () =>
        {
            PseudoColorParameters p = new() { UseNominalRange = false, Minimum = 6000, Maximum = 40000, Channel = pair.Item2 };
            using AlgorithmImageMatLease source = AlgorithmImageInterop.BorrowReadOnly(pair.Item1);
            using Mat expected = PseudoColorReference.Apply(source.Mat, p);
            using AlgorithmResult result = await RunAsync(provider, pair.Item1, p);
            Assert.Equal(Bytes(expected), Output(result).Data.ToArray());
        })));
    }

    [Fact]
    public void PreCancelledRenderLeavesCallerOwnedDestinationAndInputUntouched()
    {
        using Mat source = new(4, 7, MatType.CV_16UC3, Scalar.All(12500));
        using Mat destination = new(4, 7, MatType.CV_8UC3, Scalar.All(37));
        byte[] before = Bytes(destination);
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => PseudoColorProcessor.Render(source, destination, new(), cancellation.Token));
        Assert.Equal(before, Bytes(destination));
        Assert.Equal(12500, source.At<Vec3w>(0, 0).Item0);
    }

    private static IEnumerable<PseudoColorParameters> Parameters(int channel)
    {
        yield return new() { Channel = channel };
        yield return new() { Channel = channel, UseNominalRange = false, Maximum = 65535 };
        yield return new() { Channel = channel, UseNominalRange = false, Minimum = 5000, Maximum = 40000 };
        yield return new() { Channel = channel, UseNominalRange = false, Minimum = 6003, Maximum = 40009, AutoRange = true, DataMinimum = 1001, DataMaximum = 50003 };
        yield return new() { Channel = channel, UseNominalRange = false, Minimum = 128, Maximum = 128 };
    }

    private static async Task<AlgorithmResult> RunAsync(OpenCvAlgorithmProvider provider, AlgorithmImageBuffer input, PseudoColorParameters p)
    {
        using AlgorithmExecutionScheduler scheduler = new(cpuConcurrency: 1);
        AlgorithmRunner runner = new(StandardAlgorithmCatalog.Create(), [provider], scheduler);
        return await runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.PseudoColor, p),
            Inputs = [new AlgorithmInput { Name = "source", Image = input }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local,
        });
    }

    private static AlgorithmImageBuffer Output(AlgorithmResult result)
    {
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Empty(result.Failures);
        return Assert.IsType<AlgorithmImageArtifact>(Assert.Single(result.Artifacts)).Image;
    }

    private static AlgorithmImageBuffer CreateInput(AlgorithmImageFormat format, int seed = 17)
    {
        const int width = 19, height = 7;
        int stride = width * format.BytesPerPixel() + 8;
        byte[] bytes = Enumerable.Repeat((byte)0xCD, stride * height).ToArray();
        for (int y = 0; y < height; y++)
        {
            Span<byte> row = bytes.AsSpan(y * stride, width * format.BytesPerPixel());
            for (int i = 0; i < width * format.Channels(); i++)
            {
                int value = (i * 113 + y * 257 + seed) * 19;
                if (format.BitsPerChannel() == 8) row[i] = (byte)value;
                else if (format.BitsPerChannel() == 16) MemoryMarshal.Cast<byte, ushort>(row)[i] = (ushort)value;
                else MemoryMarshal.Cast<byte, float>(row)[i] = (value % 137 - 17) / 71f;
            }
        }
        return new(width, height, stride, format, bytes, 144, 120);
    }

    private static byte[] Bytes(Mat mat)
    {
        byte[] result = new byte[checked((int)(mat.Total() * mat.ElemSize()))];
        Marshal.Copy(mat.Data, result, 0, result.Length);
        return result;
    }
}
