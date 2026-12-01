using ColorVision.ImageEditor.Presentation;
using ColorVision.ImageEditor.Tif;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class CommonImageOpenDecodeTests
{
    private const int Width = 6;
    private const int Height = 4;
    private const byte Blue = 32;
    private const byte Green = 96;
    private const byte Red = 224;
    private const string Manufacturer = "ColorVision Test Camera";
    private const string Model = "CV-JPEG-1";

    [Fact]
    public void DecodeImageJpegMetadataProbePreservesMetadataAndLoadedPixels()
    {
        string filePath = Path.Combine(Path.GetTempPath(), $"{nameof(CommonImageOpenDecodeTests)}-{Guid.NewGuid():N}.jpg");
        try
        {
            WpfTestHost.Invoke(() => WriteJpeg(filePath));

            DecodedState decoded = WpfTestHost.Invoke(() => Decode(filePath));

            File.Delete(filePath);
            Assert.False(File.Exists(filePath));
            Assert.Equal(Width, decoded.Bitmap.PixelWidth);
            Assert.Equal(Height, decoded.Bitmap.PixelHeight);
            Assert.Equal(Manufacturer, decoded.CameraManufacturer);
            Assert.Equal(Model, decoded.CameraModel);

            BitmapSource bgr = new FormatConvertedBitmap(decoded.Bitmap, PixelFormats.Bgr24, null, 0.0);
            byte[] pixels = new byte[Width * Height * 3];
            bgr.CopyPixels(pixels, Width * 3, 0);
            for (int offset = 0; offset < pixels.Length; offset += 3)
            {
                Assert.InRange(pixels[offset], Blue - 3, Blue + 3);
                Assert.InRange(pixels[offset + 1], Green - 3, Green + 3);
                Assert.InRange(pixels[offset + 2], Red - 3, Red + 3);
            }
        }
        finally
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
    }

    [Fact]
    public async Task LargeClassicBmpPreservesBgr32PixelsAndReleasesTheDecodeStream()
    {
        const int width = 2049, height = 1400;
        const int stride = width * 4;
        string path = Path.Combine(Path.GetTempPath(), $"colorvision-classic-bmp-{Guid.NewGuid():N}.bmp");
        try
        {
            WriteTopDownBmp(path, width, height);
            BitmapSource expected = WpfTestHost.Invoke(() =>
            {
                using FileStream stream = File.OpenRead(path);
                BitmapImage bitmap = new();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            });

            WriteableBitmap display;
            using (IDisposable decoded = (IDisposable)WpfTestHost.Invoke(() => DecodeInstance(path)))
            {
                var source = Assert.IsAssignableFrom<BitmapSource>(decoded.GetType().GetProperty("BitmapSource")?.GetValue(decoded));
                Assert.IsType<FileStream>(decoded.GetType().GetProperty("SourceStream")?.GetValue(decoded));
                using (File.OpenRead(path)) { }
                Assert.Throws<IOException>(() =>
                {
                    using FileStream exclusive = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                });
                display = await WpfTestHost.Invoke(() => EditableBitmapCopy.CreateAsync(source, CancellationToken.None))
                    .WaitAsync(TimeSpan.FromSeconds(20));
            }
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
            File.Delete(path);

            WpfTestHost.Invoke(() =>
            {
                Assert.Equal(PixelFormats.Bgr32, display.Format);
                Assert.Equal((width, height, expected.DpiX, expected.DpiY, stride),
                    (display.PixelWidth, display.PixelHeight, display.DpiX, display.DpiY, display.BackBufferStride));
                Assert.False(display.IsFrozen);
                byte[] reference = new byte[stride * height];
                byte[] actual = new byte[reference.Length];
                expected.CopyPixels(reference, stride, 0);
                display.CopyPixels(actual, stride, 0);
                Assert.True(reference.AsSpan().SequenceEqual(actual));
            });
        }
        finally { File.Delete(path); }
    }

    private static void WriteTopDownBmp(string filePath, int width, int height)
    {
        const int headerBytes = 54;
        int stride = (width * 3 + 3) & ~3;
        int payload = stride * height;
        using BinaryWriter writer = new(File.Create(filePath));
        writer.Write("BM"u8);
        writer.Write(headerBytes + payload);
        writer.Write(0);
        writer.Write(headerBytes);
        writer.Write(40);
        writer.Write(width);
        writer.Write(-height);
        writer.Write((ushort)1);
        writer.Write((ushort)24);
        writer.Write(0);
        writer.Write(payload);
        writer.Write(4724);
        writer.Write(3779);
        writer.Write(0);
        writer.Write(0);
        byte[] row = new byte[stride];
        for (int index = 0; index < width * 3; index++) row[index] = (byte)(index * 29);
        row[^1] = 0xd3;
        for (int y = 0; y < height; y++)
        {
            row[0] = (byte)y;
            row[^2] = (byte)(y * 17);
            writer.Write(row);
        }
    }

    private static void WriteJpeg(string filePath)
    {
        byte[] pixels = new byte[Width * Height * 3];
        for (int offset = 0; offset < pixels.Length; offset += 3)
        {
            pixels[offset] = Blue;
            pixels[offset + 1] = Green;
            pixels[offset + 2] = Red;
        }

        BitmapSource source = BitmapSource.Create(
            Width,
            Height,
            96,
            96,
            PixelFormats.Bgr24,
            null,
            pixels,
            Width * 3);
        BitmapMetadata metadata = new("jpg")
        {
            CameraManufacturer = Manufacturer,
            CameraModel = Model,
        };
        JpegBitmapEncoder encoder = new() { QualityLevel = 100 };
        encoder.Frames.Add(BitmapFrame.Create(source, null, metadata, null));
        using FileStream stream = File.Create(filePath);
        encoder.Save(stream);
    }

    private static DecodedState Decode(string filePath)
    {
        using IDisposable decoded = (IDisposable)DecodeInstance(filePath);
        Type decodedType = decoded.GetType();
        BitmapSource bitmap = (BitmapSource)(decodedType.GetProperty("BitmapSource")?.GetValue(decoded)
            ?? throw new InvalidOperationException("Decoded bitmap was missing."));
        object metadata = decodedType.GetProperty("Metadata")?.GetValue(decoded)
            ?? throw new InvalidOperationException("Decoded metadata was missing.");
        Type metadataType = metadata.GetType();
        return new DecodedState(
            bitmap,
            metadataType.GetProperty("CameraManufacturer")?.GetValue(metadata) as string,
            metadataType.GetProperty("CameraModel")?.GetValue(metadata) as string);
    }

    private static object DecodeInstance(string filePath)
    {
        MethodInfo decodeImage = typeof(CommonImageOpen).GetMethod("DecodeImage", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingMethodException(typeof(CommonImageOpen).FullName, "DecodeImage");
        return decodeImage.Invoke(null, [filePath]) ?? throw new InvalidOperationException("DecodeImage returned null.");
    }

    private sealed record DecodedState(BitmapSource Bitmap, string? CameraManufacturer, string? CameraModel);
}
