using Conoscope.Core;
using OpenCvSharp;
using System.Runtime.InteropServices;
using System.Windows.Media;

namespace Conoscope.Tests;

public class ConoscopePseudoColorRendererTests
{
    [Fact]
    public void PercentileIsExactForSmallMaskedInputAndIgnoresNonFiniteValues()
    {
        using Mat values = Mat.FromArray(new float[,]
        {
            { 50, float.NaN, 10, 40, float.PositiveInfinity, 20, 30 }
        });
        using Mat mask = Mat.FromArray(new byte[,]
        {
            { 255, 255, 0, 255, 255, 255, 255 }
        });

        double median = ConoscopePseudoColorRenderer.GetMaskedPercentile(values, mask, 0.5);

        Assert.Equal(40, median);
    }

    [Fact]
    public void PercentileReturnsNaNWhenMaskContainsNoFinitePixels()
    {
        using Mat values = Mat.FromArray(new float[,] { { 1, 2, 3 } });
        using Mat mask = Mat.Zeros(1, 3, MatType.CV_8UC1);

        double result = ConoscopePseudoColorRenderer.GetMaskedPercentile(values, mask, 0.995);

        Assert.True(double.IsNaN(result));
    }

    [Fact]
    public void LargeStridedPercentileMatchesTheSortedFiniteRanksWithinTheMask()
    {
        const int width = 131;
        const int height = 83;
        const int offsetX = 3;
        const int offsetY = 2;
        float[,] source = new float[height + 7, width + 11];
        byte[,] included = new byte[height + 5, width + 9];
        List<float> expected = [];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float value = ((x + y * width) % 17) switch
                {
                    0 => float.NaN,
                    1 => float.PositiveInfinity,
                    2 => float.NegativeInfinity,
                    3 => float.MaxValue,
                    4 => float.MinValue,
                    5 => float.Epsilon,
                    6 => -float.Epsilon,
                    _ => ((x * 721 + y * 97) % 293 - 100) * 0.4f
                };
                source[y + offsetY, x + offsetX] = value;
                if ((x + y) % 5 == 0)
                    continue;
                included[y + offsetY, x + offsetX] = 255;
                if (float.IsFinite(value))
                    expected.Add(value);
            }
        }

        using Mat values = Mat.FromArray(source);
        using Mat mask = Mat.FromArray(included);
        Rect bounds = new(offsetX, offsetY, width, height);
        using Mat valueView = values[bounds];
        using Mat maskView = mask[bounds];
        expected.Sort();

        foreach (double percentile in new[] { 0, 0.11, 0.5, 0.995, 1 })
        {
            int rank = (int)Math.Round((expected.Count - 1) * percentile);
            Assert.Equal((double)expected[rank], ConoscopePseudoColorRenderer.GetMaskedPercentile(valueView, maskView, percentile));
        }
    }

    [Fact]
    public void PackedPercentileKeepsUniformSampleRanksForStridedMaskAboveTheSampleCap()
    {
        const int width = 1361, height = 1025, sampleCap = 1_000_000;
        using Mat sourceStorage = new(height + 3, width + 7, MatType.CV_32FC1);
        using Mat maskStorage = new(height + 5, width + 13, MatType.CV_8UC1);
        using Mat source = sourceStorage.SubMat(new Rect(3, 1, width, height));
        using Mat mask = maskStorage.SubMat(new Rect(5, 2, width, height));
        var pixels = source.AsRows<float>();
        var included = mask.AsRows<byte>();
        List<float> eligible = new(width * height);
        for (int row = 0; row < height; row++)
        {
            for (int column = 0; column < width; column++)
            {
                int index = row * width + column;
                float value = (index % 23) switch
                {
                    0 => float.NaN,
                    1 => float.PositiveInfinity,
                    2 => float.NegativeInfinity,
                    _ => ((index * 7919L % 1048573) - 524271) / 16384f
                };
                byte maskValue = index % 17 == 0 ? (byte)0 : (byte)(1 + index % 255);
                pixels[row][column] = value;
                included[row][column] = maskValue;
                if (maskValue != 0 && float.IsFinite(value))
                    eligible.Add(value);
            }
        }

        Assert.True(eligible.Count > sampleCap);
        float[] sampled = new float[sampleCap];
        for (int i = 0; i < sampled.Length; i++)
            sampled[i] = eligible[(int)(((2L * i + 1) * eligible.Count) / (2L * sampled.Length))];
        Array.Sort(sampled);

        foreach (double percentile in new[] { 0, 0.2234, 0.995, 1 })
        {
            int rank = (int)Math.Round((sampled.Length - 1) * percentile);
            Assert.Equal(BitConverter.DoubleToInt64Bits(sampled[rank]),
                BitConverter.DoubleToInt64Bits(ConoscopePseudoColorRenderer.GetMaskedPercentile(source, mask, percentile)));
        }
    }

    [Fact]
    public void LargeMixedZeroPercentileKeepsTheExistingSortTieBit()
    {
        const int count = 3_048;
        float[,] source = new float[1, count];
        float[] expected = new float[count];
        float negativeZero = BitConverter.Int32BitsToSingle(int.MinValue);
        for (int index = 0; index < count; index++)
        {
            float value = index % 3 == 0 ? negativeZero : 0;
            source[0, index] = expected[index] = value;
        }

        Array.Sort(expected);
        using Mat values = Mat.FromArray(source);
        const double percentile = 0.995;
        int rank = (int)Math.Round((count - 1) * percentile);
        Assert.Equal(
            BitConverter.DoubleToInt64Bits(expected[rank]),
            BitConverter.DoubleToInt64Bits(ConoscopePseudoColorRenderer.GetMaskedPercentile(values, null, percentile)));
    }

    [Fact]
    public void HeightMapMaskPreservesFractionalCircleBoundary()
    {
        const int width = 4;
        const int height = 4;
        System.Windows.Point center = new(0.5, 0.5);
        const double radius = 1.5;
        using Mat x = new(height, width, MatType.CV_32FC1, Scalar.All(1));
        using Mat y = new(height, width, MatType.CV_32FC1, Scalar.All(2));
        using Mat z = new(height, width, MatType.CV_32FC1, Scalar.All(3));

        var bitmap = ConoscopePseudoColorRenderer.CreateHeightMapBitmap(
            x,
            y,
            z,
            ExportChannel.Y,
            () => throw new InvalidOperationException(),
            () => throw new InvalidOperationException(),
            center,
            radius);

        byte[] pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        double radiusSquared = radius * radius;
        for (int row = 0; row < height; row++)
        {
            for (int column = 0; column < width; column++)
            {
                double deltaX = column - center.X;
                double deltaY = row - center.Y;
                byte expectedAlpha = deltaX * deltaX + deltaY * deltaY <= radiusSquared ? (byte)255 : (byte)0;
                Assert.Equal(expectedAlpha, pixels[(row * width + column) * 4 + 3]);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PseudoColorBitmapMatchesMaskedOpenCvRowsWithBgrPadding(bool projected)
    {
        const int width = 7, height = 9;
        using Mat samples = new(height, width, MatType.CV_32FC1);
        float[] values = Enumerable.Range(0, width * height).Select(i => (float)(i * 3 % 19 - 6)).ToArray();
        Marshal.Copy(values, 0, samples.Data, values.Length);
        using Mat area = new(height, width, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Circle(area, new OpenCvSharp.Point(3, 4), 3, Scalar.All(255), -1, LineTypes.Link8);
        using Mat outside = new();
        Cv2.BitwiseNot(area, outside);
        using ConoscopeHorizontalVerticalProjection? projection = projected
            ? ConoscopeHorizontalVerticalProjection.Create(width, height, new System.Windows.Point(3.5, 4.5),
                0.05, 60, ConoscopeCoordinateSystem.HorizontalVertical)
            : null;

        Cv2.MinMaxLoc(samples, out double minimum, out double maximum, out _, out _, area);
        double scale = 255.0 / (maximum - minimum);
        using Mat indices = new();
        samples.ConvertTo(indices, MatType.CV_8UC1, scale, -minimum * scale);
        indices.SetTo(Scalar.All(0), outside);
        using Mat? projectedIndices = projection?.RemapGray8(indices);
        using Mat expected = new();
        Cv2.ApplyColorMap(projectedIndices ?? indices, expected, OpenCvSharp.ColormapTypes.Jet);
        expected.SetTo(Scalar.All(0), projection?.InvalidMask ?? outside);

        var result = ConoscopePseudoColorRenderer.Render(samples, samples, samples, ExportChannel.Y,
            ColorVision.Core.ColormapTypes.COLORMAP_JET, () => samples, () => samples, true, area, outside, projection);

        Assert.Equal((minimum, maximum, ExportChannel.Y), (result.MinValue, result.MaxValue, result.Channel));
        Assert.True(result.Bitmap.IsFrozen);
        Assert.Equal(PixelFormats.Bgr24, result.Bitmap.Format);
        Assert.Equal((96.0, 96.0), (result.Bitmap.DpiX, result.Bitmap.DpiY));
        Assert.Equal((expected.Cols, expected.Rows), (result.Bitmap.PixelWidth, result.Bitmap.PixelHeight));
        int stride = expected.Cols * 3;
        byte[] expectedPixels = new byte[expected.Rows * stride];
        byte[] bitmapPixels = new byte[expectedPixels.Length];
        Marshal.Copy(expected.Data, expectedPixels, 0, expectedPixels.Length);
        result.Bitmap.CopyPixels(bitmapPixels, stride, 0);
        Assert.Equal(expectedPixels, bitmapPixels);
    }

    [Fact]
    public void DerivedChannelFallbackDoesNotDisposeSourceMat()
    {
        using Mat x = new(2, 2, MatType.CV_32FC1, Scalar.All(1));
        using Mat y = new(2, 2, MatType.CV_32FC1, Scalar.All(2));
        using Mat z = new(2, 2, MatType.CV_32FC1, Scalar.All(3));

        _ = ConoscopePseudoColorRenderer.Render(
            x,
            y,
            z,
            ExportChannel.Contrast,
            ColorVision.Core.ColormapTypes.COLORMAP_JET,
            () => y,
            () => y,
            usePseudoColor: false,
            rangeMask: null,
            rangeOutsideMask: null,
            horizontalVerticalProjection: null);

        Assert.Equal(2, y.At<float>(0, 0));
    }
}
