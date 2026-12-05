using ColorVision.Common.Utilities;
using ColorVision.ImageEditor;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class ImageHistogramTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void OptimizeKeepsAUsableScaleWhenThereIsOnlyOnePositiveCount(bool color, bool uniform)
    {
        WpfTestHost.Invoke(() =>
        {
            int[] histogram = new int[256];
            if (uniform) Array.Fill(histogram, 2);
            else histogram[128] = 2;
            var window = color ? new HistogramChartWindow(histogram, histogram, histogram) : new HistogramChartWindow(histogram);
            try
            {
                Button optimize = Assert.IsType<Button>(window.FindName("OptimizeButton"));
                optimize.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var plot = Assert.IsType<ScottPlot.WPF.WpfPlot>(window.FindName("WpfPlot"));

                Assert.Equal("Normal", optimize.Content);
                Assert.Equal(0, plot.Plot.Axes.GetLimits().Bottom);
                Assert.Equal(color ? 2.4 : 2.2, plot.Plot.Axes.GetLimits().Top, 12);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData("Rgb24")]
    [InlineData("Bgra32")]
    [InlineData("Rgba64")]
    [InlineData("Indexed8")]
    public void CountsDisplayedColorChannelsForAdditionalImageFormats(string formatName)
    {
        StaTest.Run(() =>
        {
            BitmapPalette? palette = null;
            PixelFormat format;
            byte[] pixels;
            switch (formatName)
            {
                case "Rgb24":
                    format = PixelFormats.Rgb24;
                    pixels = [11, 22, 33, 44, 55, 66];
                    break;
                case "Bgra32":
                    format = PixelFormats.Bgra32;
                    pixels = [33, 22, 11, 0, 66, 55, 44, 255];
                    break;
                case "Rgba64":
                    format = PixelFormats.Rgba64;
                    pixels = [1, 11, 2, 22, 3, 33, 255, 255, 4, 44, 5, 55, 6, 66, 255, 255];
                    break;
                default:
                    format = PixelFormats.Indexed8;
                    palette = new BitmapPalette([Color.FromRgb(11, 22, 33), Color.FromRgb(44, 55, 66)]);
                    pixels = [1, 0];
                    break;
            }
            BitmapSource source = BitmapSource.Create(2, 1, 96, 96, format, palette, pixels, pixels.Length);

            var (red, green, blue) = ImageUtils.RenderHistogram(source);

            Assert.Equal([11, 44], OccupiedBins(red));
            Assert.Equal([22, 55], OccupiedBins(green));
            Assert.Equal([33, 66], OccupiedBins(blue));
        });
    }

    [Theory]
    [InlineData("Bgr24", 11)]
    [InlineData("Rgb24", 11)]
    [InlineData("Bgr32", 11)]
    [InlineData("Bgra32", 11)]
    [InlineData("Bgr24", 521)]
    public void PackedColorCountsMatchAcrossChunksAndOddTails(string formatName, int height)
    {
        StaTest.Run(() =>
        {
            const int width = 4097;
            PixelFormat format = formatName switch
            {
                "Bgr24" => PixelFormats.Bgr24,
                "Rgb24" => PixelFormats.Rgb24,
                "Bgr32" => PixelFormats.Bgr32,
                _ => PixelFormats.Bgra32,
            };
            bool rgb = format == PixelFormats.Rgb24;
            int pixelBytes = format.BitsPerPixel / 8;
            int stride = width * pixelBytes + 3;
            byte[] pixels = new byte[height * stride];
            int[] expectedRed = new int[256], expectedGreen = new int[256], expectedBlue = new int[256];
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                byte redValue = (byte)(x * 17 + y);
                byte greenValue = (byte)(x / 20 + y * 13);
                byte blueValue = (byte)(x % 5 + y * 29);
                int offset = y * stride + x * pixelBytes;
                pixels[offset + (rgb ? 0 : 2)] = redValue;
                pixels[offset + 1] = greenValue;
                pixels[offset + (rgb ? 2 : 0)] = blueValue;
                if (pixelBytes == 4) pixels[offset + 3] = (byte)((x & 1) * 255);
                expectedRed[redValue]++;
                expectedGreen[greenValue]++;
                expectedBlue[blueValue]++;
            }
            BitmapSource source = BitmapSource.Create(width, height, 96, 96, format, null, pixels, stride);

            var (red, green, blue) = ImageUtils.RenderHistogram(source);

            Assert.Equal(expectedRed, red);
            Assert.Equal(expectedGreen, green);
            Assert.Equal(expectedBlue, blue);
        });
    }

    [Fact]
    public void Rgb48CountsHighBytesInRgbOrderIncludingFinalPartialChunk()
    {
        StaTest.Run(() =>
        {
            const int width = 1093;
            const int height = 11;
            const int stride = width * 6 + 2;
            byte[] pixels = new byte[height * stride];
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int offset = y * stride + x * 6;
                pixels[offset] = 255;
                pixels[offset + 1] = (byte)y;
                pixels[offset + 2] = 254;
                pixels[offset + 3] = 83;
                pixels[offset + 4] = 253;
                pixels[offset + 5] = (byte)(240 + y);
            }
            BitmapSource source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Rgb48, null, pixels, stride);

            var (red, green, blue) = ImageUtils.RenderHistogram(source);

            Assert.Equal(width * height, green[83]);
            for (int y = 0; y < height; y++)
            {
                Assert.Equal(width, red[y]);
                Assert.Equal(width, blue[240 + y]);
            }
            Assert.Equal(width * height, red.Sum());
            Assert.Equal(width * height, green.Sum());
            Assert.Equal(width * height, blue.Sum());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GrayscaleCountsEverySampleAcrossChunksAndPartialGroups(bool gray16)
    {
        StaTest.Run(() =>
        {
            const int width = 257;
            const int height = 259;
            int sampleBytes = gray16 ? 2 : 1;
            int stride = width * sampleBytes + 3;
            byte[] pixels = new byte[height * stride];
            int[] expected = new int[256];

            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                byte bin = (byte)((x + y * 17) % 251);
                int offset = y * stride + x * sampleBytes;
                pixels[offset] = gray16 ? (byte)255 : bin;
                if (gray16)
                    pixels[offset + 1] = bin;
                expected[bin]++;
            }

            PixelFormat format = gray16 ? PixelFormats.Gray16 : PixelFormats.Gray8;
            BitmapSource source = BitmapSource.Create(width, height, 96, 96, format, null, pixels, stride);
            var (red, green, blue) = ImageUtils.RenderHistogram(source);

            int[] expectedOtherChannels = gray16 ? new int[256] : expected;
            Assert.Equal(expected, red);
            Assert.Equal(expectedOtherChannels, green);
            Assert.Equal(expectedOtherChannels, blue);
        });
    }

    [Theory]
    [InlineData("Gray8", false)]
    [InlineData("Gray8", true)]
    [InlineData("Gray16", false)]
    [InlineData("Gray16", true)]
    [InlineData("Bgr24", false)]
    [InlineData("Bgr24", true)]
    [InlineData("Rgb48", false)]
    [InlineData("Rgb48", true)]
    public void CountsFrozenBitmapsAcrossWorkerRanges(string formatName, bool padded)
    {
        StaTest.Run(() =>
        {
            var (format, packedWidth, redOffset, greenOffset, blueOffset) = formatName switch
            {
                "Gray8" => (PixelFormats.Gray8, 2052, 0, 0, 0),
                "Gray16" => (PixelFormats.Gray16, 2050, 1, 0, 0),
                "Bgr24" => (PixelFormats.Bgr24, 2052, 2, 1, 0),
                _ => (PixelFormats.Rgb48, 2050, 1, 3, 5),
            };
            int width = padded ? packedWidth + 1 : packedWidth;
            bool gray = format == PixelFormats.Gray8 || format == PixelFormats.Gray16;
            const int height = 1025;
            int pixelBytes = format.BitsPerPixel / 8;
            int stride = width * pixelBytes;
            byte[] pixels = new byte[height * stride];
            int[] expectedRed = new int[256], expectedGreen = new int[256], expectedBlue = new int[256];

            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int offset = y * stride + x * pixelBytes;
                byte red = (byte)(17 * y + x);
                pixels[offset + redOffset] = red;
                expectedRed[red]++;
                if (gray) continue;
                byte green = (byte)(7 * y + 3 * x);
                byte blue = (byte)(y + 5 * x);
                pixels[offset + greenOffset] = green;
                pixels[offset + blueOffset] = blue;
                expectedGreen[green]++;
                expectedBlue[blue]++;
            }

            var source = new WriteableBitmap(width, height, 96, 96, format, null);
            source.WritePixels(new Int32Rect(0, 0, width, height), pixels, stride, 0);
            source.Freeze();
            Assert.Equal(padded, source.BackBufferStride > stride);

            var (redBins, greenBins, blueBins) = ImageUtils.RenderHistogram(source);

            Assert.Equal(expectedRed, redBins);
            Assert.Equal(format == PixelFormats.Gray8 ? expectedRed : expectedGreen, greenBins);
            Assert.Equal(format == PixelFormats.Gray8 ? expectedRed : expectedBlue, blueBins);
        });
    }

    private static int[] OccupiedBins(int[] histogram) => [.. histogram.SelectMany((count, bin) => Enumerable.Repeat(bin, count))];
}
