using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using OpenCvSharp;
using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public sealed class DustDetectionTests
{
    [Fact]
    public async Task DenseDustRetainsEveryAcceptedSpotInTheTableAndMask()
    {
        const int size = 640, side = 48;
        byte[] pixels = new byte[size * size];
        Array.Fill(pixels, (byte)200);
        for (int row = 0; row < side; row++)
        for (int col = 0; col < side; col++)
        for (int dy = -2; dy <= 2; dy++)
            pixels.AsSpan((32 + row * 12 + dy) * size + 32 + col * 12 - 2, 5).Fill(45);

        using var image = new AlgorithmImageBuffer(size, size, size, AlgorithmImageFormat.Gray8, pixels);
        using AlgorithmResult result = await RunDust(image, new() { BorderMargin = 12, ContrastPercent = 8, BackgroundKernel = 121 });
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var rows = result.GetArtifact<AlgorithmTableArtifact>("灰尘候选")!.Rows;
        Assert.Equal(side * side, rows.Count);
        Assert.Equal(side * side, rows[^1]["编号"].GetInt32());
        var mask = result.GetArtifact<AlgorithmImageArtifact>("灰尘候选掩膜")!.Image;
        for (int row = 0; row < side; row++)
        for (int col = 0; col < side; col++)
            Assert.Equal(byte.MaxValue, mask.Data.Span[(32 + row * 12) * mask.Stride + 32 + col * 12]);
    }

    [Theory]
    [InlineData(AlgorithmImageFormat.Gray32Float)]
    [InlineData(AlgorithmImageFormat.Bgr96Float)]
    public async Task FloatingInputAcceptsTheClosedUnitIntervalAndIgnoresStridePadding(AlgorithmImageFormat format)
    {
        const int width = 101, height = 85;
        int channels = format.Channels(), stride = width * format.BytesPerPixel() + sizeof(float);
        var pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            Span<float> row = MemoryMarshal.Cast<byte, float>(pixels.AsSpan(y * stride, stride));
            for (int x = 0; x < width; x++)
            {
                float signal = (x - 50) * (x - 50) + (y - 42) * (y - 42) <= 25 ? float.NegativeZero : 1f;
                row.Slice(x * channels, channels).Fill(signal);
            }
            row[^1] = float.NaN;
        }

        using var image = new AlgorithmImageBuffer(width, height, stride, format, pixels);
        using AlgorithmResult result = await RunDust(image, new() { BorderMargin = 12, BackgroundKernel = 121 });
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("灰尘候选")!.Rows);
        AlgorithmImageBuffer mask = result.GetArtifact<AlgorithmImageArtifact>("灰尘候选掩膜")!.Image;
        Assert.Equal(byte.MaxValue, mask.Data.Span[42 * mask.Stride + 50]);
    }

    [Fact]
    public async Task InvalidFloatInAnUnselectedChannelIsRejectedBeforeResizing()
    {
        const int width = 320, height = 180, stride = width * 3 * sizeof(float);
        foreach (float invalid in new[] { -float.Epsilon, MathF.BitIncrement(1f), float.NaN, float.NegativeInfinity, float.PositiveInfinity })
        {
            var pixels = new byte[stride * height];
            MemoryMarshal.Cast<byte, float>(pixels.AsSpan()).Fill(0.75f);
            BinaryPrimitives.WriteSingleLittleEndian(pixels.AsSpan(pixels.Length - sizeof(float)), invalid);
            using var image = new AlgorithmImageBuffer(width, height, stride, AlgorithmImageFormat.Bgr96Float, pixels);
            using AlgorithmResult result = await RunDust(image, new() { MaximumAnalysisDimension = 256, BorderMargin = 12 });
            Assert.Equal(AlgorithmResultStatus.Failed, result.Status);
            Assert.Equal("invalid_signal", Assert.Single(result.Failures).Code);
        }
    }

    [Theory]
    [InlineData(61, 61, false)] // Only the padded box crosses the curved edge.
    [InlineData(65, 65, true)]
    [InlineData(92, 0, true)]   // The nearest excluded neighbor is outside the component box.
    public async Task CircularApertureRejectsOnlySpotsThatTouchTheExcludedEdge(int offsetX, int offsetY, bool touchesEdge)
    {
        const int size = 321, center = size / 2;
        var pixels = new byte[size * size];
        for (int y = -center; y <= center; y++)
        for (int x = -center; x <= center; x++)
        {
            if (x * x + y * y > 120 * 120) continue;
            int dx = x - offsetX, dy = y - offsetY;
            pixels[(center + y) * size + center + x] = dx * dx + dy * dy <= 100 ? (byte)45 : (byte)200;
        }

        using var image = new AlgorithmImageBuffer(size, size, size, AlgorithmImageFormat.Gray8, pixels);
        using AlgorithmResult result = await RunDust(image, new() { BorderMargin = 20, ContrastPercent = 8, BackgroundKernel = 121 });
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var rows = result.GetArtifact<AlgorithmTableArtifact>("灰尘候选")!.Rows;
        Assert.Equal(touchesEdge ? 0 : 1, rows.Count);
        var report = result.GetArtifact<AlgorithmStructuredDataArtifact>("dust-analysis")!.Data;
        Assert.Equal(touchesEdge ? 1 : 0, report.GetProperty("rejectedBoundary").GetInt32());
        AlgorithmImageBuffer accepted = result.GetArtifact<AlgorithmImageArtifact>("灰尘候选掩膜")!.Image;
        int spot = (center + offsetY) * accepted.Stride + center + offsetX;
        Assert.Equal(touchesEdge ? (byte)0 : byte.MaxValue, accepted.Data.Span[spot]);
    }

    private static ValueTask<AlgorithmResult> RunDust(AlgorithmImageBuffer image, DustDetectionParameters parameters)
        => ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.Dust, parameters),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local,
        });

    [Fact]
    public async Task FullFrameApertureCountsDistanceFromThePhysicalImageEdges()
    {
        const int width = 95, height = 73, stride = width + 5, margin = 11;
        byte[] pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
            pixels.AsSpan(y * stride, width).Fill(190);

        using var input = new AlgorithmImageBuffer(width, height, stride, AlgorithmImageFormat.Gray8, pixels);
        using AlgorithmResult result = await RunDust(input, new() { BorderMargin = margin, BackgroundKernel = 121 });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        AlgorithmImageBuffer mask = result.GetArtifact<AlgorithmImageArtifact>("有效成像区域")!.Image;
        Assert.Equal((width, height), (mask.Width, mask.Height));

        byte[] expected = new byte[width * height];
        for (int y = margin; y < height - margin; y++)
            expected.AsSpan(y * width + margin, width - 2 * margin).Fill(byte.MaxValue);
        Assert.Equal(expected, mask.Data.ToArray());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CandidateMaskReportsOnlyAcceptedSpotsWithFullImageBackground(bool resizeColorInput, bool rejectByArea)
    {
        const int width = 331, height = 273;
        const int strongX = 98, strongY = 90, weakX = 79, weakY = 150;
        int scale = resizeColorInput ? 2 : 1;
        int sourceWidth = width * scale, sourceHeight = height * scale;
        AlgorithmImageFormat format = resizeColorInput ? AlgorithmImageFormat.Bgr48 : AlgorithmImageFormat.Gray8;
        int pixelBytes = format.BytesPerPixel(), stride = sourceWidth * pixelBytes + 4;
        var pixels = new byte[stride * sourceHeight];
        for (int y = 0; y < sourceHeight; y++)
        for (int x = 0; x < sourceWidth; x++)
        {
            int analysisX = x / scale, analysisY = y / scale;
            int value = analysisX is >= 57 and <= 267 && analysisY is >= 37 and <= 239 ? 190 : 5;
            if (InsideSpot(analysisX - strongX, analysisY - strongY)) value -= 65;
            if (InsideSpot(analysisX - weakX, analysisY - weakY)) value -= 18;
            int offset = y * stride + x * pixelBytes;
            if (resizeColorInput)
                BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(offset + sizeof(ushort)), (ushort)(value * 257));
            else
                pixels[offset] = (byte)value;
        }

        using var image = new AlgorithmImageBuffer(sourceWidth, sourceHeight, stride, format, pixels);
        using AlgorithmResult result = await RunDust(image, new()
        {
            BorderMargin = 12, ContrastPercent = 8, MaximumAnalysisDimension = width,
            MinimumArea = rejectByArea ? 1_000 : 8,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var rows = result.GetArtifact<AlgorithmTableArtifact>("灰尘候选")!.Rows;
        AlgorithmImageBuffer mask = result.GetArtifact<AlgorithmImageArtifact>("灰尘候选掩膜")!.Image;
        Assert.Equal((width, height), (mask.Width, mask.Height));
        if (rejectByArea)
        {
            Assert.Empty(rows);
            Assert.Equal(-1, mask.Data.Span.IndexOfAnyExcept((byte)0));
        }
        else
        {
            // The dim aperture exterior lowers the full-image background around the weak spot.
            // Reflecting at the valid mask bounds would incorrectly report both spots.
            var row = Assert.Single(rows);
            double left = row["原图X_px"].GetDouble(), top = row["原图Y_px"].GetDouble();
            Assert.True(left <= strongX * scale && strongX * scale < left + row["原图宽_px"].GetDouble());
            Assert.True(top <= strongY * scale && strongY * scale < top + row["原图高_px"].GetDouble());
            Assert.InRange(row["最大暗差_%"].GetDouble(), 32, 34);
            Assert.Equal(byte.MaxValue, mask.Data.Span[strongY * mask.Stride + strongX]);
            Assert.Equal(0, mask.Data.Span[weakY * mask.Stride + weakX]);
        }

        byte[] expected = mask.Data.ToArray();
        using AlgorithmImageBufferLease retained = mask.AcquireReadOnlyLease();
        result.Dispose();
        Assert.True(mask.IsDisposed);
        Assert.Equal(expected, retained.Data.ToArray());

        static bool InsideSpot(int dx, int dy) => dx * dx + dy * dy <= 25;
    }

    [Fact]
    public void FusedDustScoreMatchesNativeFloatsAcrossTheBackgroundFloorAndRowTail()
    {
        const int width = 19, height = 4, sourceStride = width + 5;
        float[] levels = [0f, float.Epsilon, MathF.BitDecrement(1e-6f), 1e-6f, MathF.BitIncrement(1e-6f), 0.2f, 0.8f];
        float[] source = new float[sourceStride * height];
        float[] background = new float[width * height];
        float[] initialScore = new float[background.Length];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int index = y * width + x;
                source[y * sourceStride + x + 3] = levels[(index * 3) % levels.Length];
                background[index] = levels[(index + 2) % levels.Length];
                initialScore[index] = index % 3 == 0 ? 0.25f : 0;
            }

        using Mat parent = Mat.FromPixelData(height, sourceStride, MatType.CV_32FC1, source);
        using Mat region = new(parent, new Rect(3, 0, width, height));
        using Mat backdrop = Mat.FromPixelData(height, width, MatType.CV_32FC1, background);
        using Mat initial = Mat.FromPixelData(height, width, MatType.CV_32FC1, initialScore);
        using Mat expected = initial.Clone();
        using Mat actual = initial.Clone();
        using Mat denominator = backdrop.Clone();
        using Mat delta = new();
        Cv2.Subtract(backdrop, region, delta);
        Cv2.Max(denominator, 1e-6, denominator);
        Cv2.Divide(delta, denominator, delta);
        Cv2.Max(expected, delta, expected);

        var accumulate = typeof(DisplayMetrologyProvider).GetMethod("AccumulateDustScore", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Action<Mat, Mat, Mat, CancellationToken>>();
        accumulate(region, backdrop, actual, CancellationToken.None);

        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                Assert.Equal(BitConverter.SingleToInt32Bits(expected.At<float>(y, x)), BitConverter.SingleToInt32Bits(actual.At<float>(y, x)));
    }
}
