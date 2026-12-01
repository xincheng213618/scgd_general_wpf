using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public sealed class BinaryAnalysisMaskBuilderTests
{
    [Theory]
    [InlineData(128, true)]
    [InlineData(128.5, true)]
    [InlineData(128.5, false)]
    [InlineData(0, false)]
    [InlineData(255, true)]
    public void Gray8RectangleKeepsInclusiveThresholdAndRespectsStride(double threshold, bool bright)
    {
        const int width = 71, height = 4, stride = 77;
        const int left = 3, top = 1, roiWidth = 65, roiHeight = 2;
        byte[] samples = [0, 127, 128, 129, 254, 255];
        byte[] pixels = new byte[stride * height];
        for (int index = 0; index < pixels.Length; index++) pixels[index] = samples[index % samples.Length];
        using AlgorithmImageBuffer image = new(width, height, stride, AlgorithmImageFormat.Gray8, pixels);
        AlgorithmPixelRoi roi = AlgorithmPixelRoi.Create(new RectangleAlgorithmRoi(left, top, roiWidth, roiHeight), image);
        byte[] mask = new byte[width * height];
        Array.Fill(mask, (byte)17);
        byte[] expected = (byte[])mask.Clone();
        int foreground = 0;
        for (int y = top; y < top + roiHeight; y++)
        for (int x = left; x < left + roiWidth; x++)
        {
            byte pixel = pixels[y * stride + x];
            if (!(bright ? pixel >= threshold : pixel <= threshold)) continue;
            expected[y * width + x] = byte.MaxValue;
            foreground++;
        }

        BinaryAnalysisMaskSummary result = BinaryAnalysisMaskBuilder.Build(image, roi, threshold, bright, mask, default);

        Assert.Equal(new BinaryAnalysisMaskSummary(roiWidth * roiHeight, foreground, 0), result);
        Assert.Equal(expected, mask);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Gray16RectanglePreservesRoundedCutsInPaddedRows(bool bright)
    {
        const int width = 73, height = 4, stride = width * sizeof(ushort) + 3;
        const int left = 3, top = 1, roiWidth = 65, roiHeight = 2;
        const ushort boundary = 32123;
        const double scale = 255.0 / ushort.MaxValue;
        const double nominalBoundary = boundary * scale;
        ushort[] samples = [0, boundary - 1, boundary, boundary + 1, ushort.MaxValue];
        byte[] pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(y * stride + x * sizeof(ushort)),
                    samples[(x + y) % samples.Length]);
        using AlgorithmImageBuffer image = new(width, height, stride, AlgorithmImageFormat.Gray16, pixels);
        AlgorithmPixelRoi roi = AlgorithmPixelRoi.Create(new RectangleAlgorithmRoi(left, top, roiWidth, roiHeight), image);

        foreach (double threshold in new[] { 0, Math.BitDecrement(nominalBoundary), nominalBoundary, Math.BitIncrement(nominalBoundary), ushort.MaxValue * scale })
        {
            byte[] mask = new byte[width * height];
            Array.Fill(mask, (byte)17);
            byte[] expected = (byte[])mask.Clone();
            int foreground = 0;
            for (int y = top; y < top + roiHeight; y++)
                for (int x = left; x < left + roiWidth; x++)
                {
                    double intensity = samples[(x + y) % samples.Length] * scale;
                    if (!(bright ? intensity >= threshold : intensity <= threshold)) continue;
                    expected[y * width + x] = byte.MaxValue;
                    foreground++;
                }

            BinaryAnalysisMaskSummary result = BinaryAnalysisMaskBuilder.Build(image, roi, threshold, bright, mask, default);

            Assert.Equal(new BinaryAnalysisMaskSummary(roiWidth * roiHeight, foreground, 0), result);
            Assert.Equal(expected, mask);
        }
    }

    [Theory]
    [InlineData(0, 6, 4)]
    [InlineData(0.5, 2, 2)]
    public void RectangleIncludesOnlyItsPixelCentersWithinPaddedRows(double origin, int included, int foreground)
    {
        ushort[] rows = [0, 32896, 65535, 65535, 0, 65535, 32896, 65535];
        using AlgorithmImageBuffer image = new(3, 2, 8, AlgorithmImageFormat.Gray16, MemoryMarshal.AsBytes(rows.AsSpan()).ToArray());
        AlgorithmPixelRoi roi = AlgorithmPixelRoi.Create(new RectangleAlgorithmRoi(origin, origin, 3 - origin, 2 - origin), image);
        byte[] mask = new byte[6];

        BinaryAnalysisMaskSummary summary = BinaryAnalysisMaskBuilder.Build(image, roi, 128, true, mask, default);

        Assert.Equal(new BinaryAnalysisMaskSummary(included, foreground, 0), summary);
        Assert.Equal(origin == 0 ? new byte[] { 0, 255, 255, 0, 255, 255 } : new byte[] { 0, 0, 0, 0, 255, 255 }, mask);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ClippedShapeRunsMatchPerPixelMembership(bool polygon, bool bright)
    {
        const int width = 127, height = 103, stride = width * sizeof(ushort) + 3;
        const ushort boundary = 32123;
        const double scale = 255.0 / ushort.MaxValue;
        double threshold = Math.BitIncrement(boundary * scale);
        ushort[] samples = [0, boundary - 1, boundary, boundary + 1, ushort.MaxValue];
        byte[] pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(y * stride + x * sizeof(ushort)),
                    samples[(x + 3 * y) % samples.Length]);
        using AlgorithmImageBuffer image = new(width, height, stride, AlgorithmImageFormat.Gray16, pixels);
        AlgorithmRoi shape = polygon
            ? new PolygonAlgorithmRoi([new(-5, 15), new(100, 15), new(100, 87), new(76, 87),
                new(76, 48), new(30, 48), new(30, 87), new(-5, 87)])
            : new CircleAlgorithmRoi(new(60.25, 45.125), 56.75);
        AlgorithmPixelRoi roi = AlgorithmPixelRoi.Create(shape, image);
        Assert.True(roi.WasClipped);
        byte[] mask = new byte[width * height];
        Array.Fill(mask, (byte)17);
        byte[] expected = (byte[])mask.Clone();
        int included = 0, foreground = 0;
        for (int y = roi.MinimumY; y < roi.MaximumYExclusive; y++)
            for (int x = roi.MinimumX; x < roi.MaximumXExclusive; x++)
            {
                if (!roi.Contains(x, y)) continue;
                included++;
                double nominal = samples[(x + 3 * y) % samples.Length] * scale;
                if (!(bright ? nominal >= threshold : nominal <= threshold)) continue;
                expected[y * width + x] = byte.MaxValue;
                foreground++;
            }

        BinaryAnalysisMaskSummary summary = BinaryAnalysisMaskBuilder.Build(image, roi, threshold, bright, mask, default);

        Assert.Equal(new BinaryAnalysisMaskSummary(included, foreground, 0), summary);
        Assert.Equal(expected, mask);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Bgr48LuminanceKeepsDoubleCutsAndPaddedTails(bool bright)
    {
        const int width = 73, height = 4, stride = 6 * width + 5;
        const int left = 3, top = 1, roiWidth = 65, roiHeight = 2;
        (ushort B, ushort G, ushort R)[] samples =
        [
            (0, 0, 0), (1237, 15788, 9223), (45300, 12357, 4677), (555, 48800, 35200),
            (65535, 65535, 65535),
        ];
        byte[] pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                var (blue, green, red) = samples[(x + 3 * y) % samples.Length];
                int offset = y * stride + x * 6;
                BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(offset, 2), blue);
                BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(offset + 2, 2), green);
                BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(offset + 4, 2), red);
            }
        using AlgorithmImageBuffer image = new(width, height, stride, AlgorithmImageFormat.Bgr48, pixels);
        AlgorithmPixelRoi roi = AlgorithmPixelRoi.Create(new RectangleAlgorithmRoi(left, top, roiWidth, roiHeight), image);

        double cutoff = Luminance(samples[2]);
        foreach (double threshold in new[] { 0, Math.BitDecrement(cutoff), cutoff, Math.BitIncrement(cutoff), 255 })
        {
            byte[] mask = new byte[width * height];
            Array.Fill(mask, (byte)17);
            byte[] expected = (byte[])mask.Clone();
            int foreground = 0;
            for (int y = top; y < top + roiHeight; y++)
                for (int x = left; x < left + roiWidth; x++)
                {
                    double nominal = Luminance(samples[(x + 3 * y) % samples.Length]);
                    if (!(bright ? nominal >= threshold : nominal <= threshold)) continue;
                    expected[y * width + x] = byte.MaxValue;
                    foreground++;
                }

            BinaryAnalysisMaskSummary summary = BinaryAnalysisMaskBuilder.Build(image, roi, threshold, bright, mask, default);

            Assert.Equal(new BinaryAnalysisMaskSummary(roiWidth * roiHeight, foreground, 0), summary);
            Assert.Equal(expected, mask);
        }

        static double Luminance((ushort B, ushort G, ushort R) pixel)
            => (0.114 * pixel.B + 0.587 * pixel.G + 0.299 * pixel.R) * (255.0 / ushort.MaxValue);
    }
}
