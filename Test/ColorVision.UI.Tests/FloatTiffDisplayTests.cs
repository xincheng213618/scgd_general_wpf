using ColorVision.Engine.Media;
using ColorVision.ImageEditor.Tif;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class FloatTiffDisplayTests
{
    [Fact]
    public async Task LargeFrozenTiffUsesOneRangeAcrossAllPreviewRows()
    {
        const int width = 2051, height = 2053;
        const float minimum = -1001.125f, maximum = 8096.75f;
        double range = (double)maximum - minimum;
        float[] source = new float[width * height];
        for (int index = 0; index < source.Length; index++)
        {
            float boundary = (float)(minimum + range * (index % ushort.MaxValue + 0.5) / ushort.MaxValue);
            source[index] = (index & 1) == 0 ? MathF.BitIncrement(boundary) : MathF.BitDecrement(boundary);
        }
        source[0] = minimum;
        source[width + 1] = float.NaN;
        source[source.Length / 2] = float.NegativeInfinity;
        source[^2] = float.PositiveInfinity;
        source[^1] = maximum;

        string path = Path.Combine(Path.GetTempPath(), $"colorvision-large-float-{Guid.NewGuid():N}.tiff");
        try
        {
            BitmapSource frame = WpfTestHost.Invoke(() =>
            {
                BitmapSource pixels = BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray32Float, null, source, width * sizeof(float));
                CalibratedImageExport.Save(pixels, null, path);
                using FileStream stream = File.OpenRead(path);
                BitmapFrame decoded = new TiffBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                decoded.Freeze();
                return decoded;
            });

            WriteableBitmap display = await WpfTestHost.Invoke(() => Opentif.PrepareDisplayBitmapAsync(frame, 96, 96, true, CancellationToken.None));
            ushort[] actual = new ushort[source.Length];
            WpfTestHost.Invoke(() =>
            {
                Assert.Equal(PixelFormats.Gray16, display.Format);
                display.CopyPixels(actual, width * sizeof(ushort), 0);
            });
            ushort[] expected = new ushort[source.Length];
            for (int index = 0; index < source.Length; index++)
            {
                float value = source[index];
                if (float.IsFinite(value)) expected[index] = (ushort)(Math.Clamp(((double)value - minimum) / range, 0, 1) * ushort.MaxValue);
            }
            Assert.Equal(expected, actual);
        }
        finally { File.Delete(path); }
    }
}
