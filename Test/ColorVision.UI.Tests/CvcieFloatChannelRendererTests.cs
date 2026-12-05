using ColorVision.Engine.Media;
using ColorVision.FileIO;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class CvcieFloatChannelRendererTests
{
    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    public void RenderUsesGrayMinMaxAndLeavesMeasurementDataUnchanged(int bpp)
    {
        StaTest.Run(() =>
        {
            using CVCIEFile file = CreatePlane(bpp, -10, 0, 10);
            byte[] original = (byte[])file.Data.Clone();

            WriteableBitmap bitmap = MediaHelper.RenderFloatChannel(file);

            Assert.Equal(PixelFormats.Gray8, bitmap.Format);
            Assert.True(bitmap.IsFrozen);
            Assert.Equal(new byte[] { 0, 128, 255 }, ReadPixels(bitmap));
            Assert.Equal(original, file.Data);
        });
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    public void RenderRoundsMidpointsToEvenAcrossRowsAndTails(int bpp)
    {
        StaTest.Run(() =>
        {
            const int width = 19;
            const int height = 2;
            double[] samples = [-0.0, 1, 3, 255, 510];
            byte[] levels = [0, 0, 2, 128, 255];
            double[] values = Enumerable.Range(0, width * height).Select(index => samples[index % samples.Length]).ToArray();
            values[0] = 0;
            using CVCIEFile file = CreatePlane(bpp, values);
            file.Cols = width;
            file.Rows = height;
            byte[] expected = Enumerable.Range(0, values.Length).Select(index => levels[index % levels.Length]).ToArray();

            Assert.Equal(expected, ReadPixels(MediaHelper.RenderFloatChannel(file)));
        });
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    public void RenderConstantChannelAsBlack(int bpp)
    {
        StaTest.Run(() =>
        {
            using CVCIEFile file = CreatePlane(bpp, 7, 7, 7, 7, 7, 7);
            file.Cols = 3;
            file.Rows = 2;

            Assert.Equal(new byte[6], ReadPixels(MediaHelper.RenderFloatChannel(file)));
        });
    }

    [Fact]
    public void RenderHandlesFiniteDoubleExtremesWithoutOverflow()
    {
        StaTest.Run(() =>
        {
            using CVCIEFile file = CreatePlane(64, -double.MaxValue, 0, double.MaxValue);

            Assert.Equal(new byte[] { 0, 128, 255 }, ReadPixels(MediaHelper.RenderFloatChannel(file)));
        });
    }

    [Fact]
    public void RenderHandlesSubnormalRangeWithoutInfiniteScale()
    {
        StaTest.Run(() =>
        {
            using CVCIEFile file = CreatePlane(64, 0, double.Epsilon, double.Epsilon * 2);

            Assert.Equal(new byte[] { 0, 128, 255 }, ReadPixels(MediaHelper.RenderFloatChannel(file)));
        });
    }

    [Theory]
    [InlineData(32, double.NaN)]
    [InlineData(32, double.PositiveInfinity)]
    [InlineData(64, double.NegativeInfinity)]
    public void RenderRejectsNonFiniteValues(int bpp, double value)
    {
        using CVCIEFile file = CreatePlane(bpp, 1, value);

        Assert.Throws<InvalidDataException>(() => MediaHelper.RenderFloatChannel(file));
    }

    [Fact]
    public void RenderHonorsCancellationBeforeAllocatingBitmap()
    {
        using CVCIEFile file = CreatePlane(32, 1, 2);
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() => MediaHelper.RenderFloatChannel(file, cancellation.Token));
    }

    [Fact]
    public void RenderRejectsShortArrayForLargeImageBeforeAllocatingOutput()
    {
        using CVCIEFile file = CreatePlane(32, 1);
        file.Cols = 14208;
        file.Rows = 10640;

        Assert.Throws<InvalidDataException>(() => MediaHelper.RenderFloatChannel(file));
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    public void ParallelRenderMatchesSerialReferenceForEveryPixel(int bpp)
    {
        StaTest.Run(() =>
        {
            const int width = 2049;
            const int height = 513;
            double[] values = new double[width * height];
            for (int index = 0; index < values.Length; index++)
                values[index] = ((index * 104729L) % 1000003 - 500001) * 0.125;
            using CVCIEFile file = CreatePlane(bpp, values);
            file.Cols = width;
            file.Rows = height;
            double minimum = values.Min();
            double range = values.Max() - minimum;
            byte[] expected = values.Select(value => (byte)Math.Round(Math.Clamp((value - minimum) / range, 0, 1) * 255)).ToArray();

            WriteableBitmap bitmap = MediaHelper.RenderFloatChannel(file);

            Assert.Equal(expected, ReadPixels(bitmap));
        });
    }

    [Fact]
    public void ParallelRenderKeepsNonFiniteValidationException()
    {
        using CVCIEFile file = new()
        {
            FileExtType = CVType.Raw,
            Rows = 1024, Cols = 1024, Channels = 1, Bpp = 32,
            Data = new byte[1024 * 1024 * sizeof(float)]
        };
        BitConverter.TryWriteBytes(file.Data.AsSpan(file.Data.Length - sizeof(float)), float.NaN);

        Assert.Throws<InvalidDataException>(() => MediaHelper.RenderFloatChannel(file));
    }

    [Fact]
    public void DiskYRejectsATruncatedXyzPayloadEvenWhenYIsComplete()
    {
        string path = Path.Combine(Path.GetTempPath(), $"cv-short-gray-{Guid.NewGuid():N}.cvcie");
        try
        {
            using CVCIEFile file = CreatePlane(32, 1, 2, 3, 4, 5, 6);
            file.FileExtType = CVType.CIE;
            file.Version = 2;
            file.Channels = 3;
            file.Cols = 2;
            file.Exp = [1, 1, 1];
            Assert.True(CVFileUtil.WriteCIEFile(path, file));
            using (FileStream stream = new(path, FileMode.Open, FileAccess.Write, FileShare.None))
                stream.SetLength(stream.Length - sizeof(float));

            Assert.Throws<InvalidDataException>(() => CvRawLayerController.LoadSourceForDisplay(path, out _, out _));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargeDiskFloat64RenderReleasesFileAfterSuccessOrInvalidSample(bool invalidLastSample)
    {
        const int width = 1025;
        const int height = 1024;
        string path = Path.Combine(Path.GetTempPath(), $"cv-gray-release-{Guid.NewGuid():N}.cvcie");
        try
        {
            using CVCIEFile file = new()
            {
                FileExtType = CVType.CIE, Version = 2, Channels = 1, Bpp = 64,
                Cols = width, Rows = height, Exp = [1],
            };
            Assert.True(CVFileUtil.WriteCIEFile(path, file, (long)width * height * sizeof(double), stream =>
            {
                byte[] row = new byte[width * sizeof(double)];
                Span<double> samples = MemoryMarshal.Cast<byte, double>(row.AsSpan());
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                        samples[x] = (y * width + x) % 256 - 128;
                    if (invalidLastSample && y == height - 1)
                        samples[^1] = double.NaN;
                    stream.Write(row);
                }
            }));

            StaTest.Run(() =>
            {
                WriteableBitmap? bitmap = null;
                if (invalidLastSample)
                {
                    Assert.Throws<InvalidDataException>(() => CvRawLayerController.LoadFileChannel(path, 0, out _, CancellationToken.None));
                }
                else
                {
                    using CVCIEFile plane = CvRawLayerController.LoadFileChannel(path, 0, out WriteableBitmap? rendered, CancellationToken.None);
                    bitmap = Assert.IsType<WriteableBitmap>(rendered);
                    Assert.True(bitmap.IsFrozen);
                }

                using FileStream stream = new(path, FileMode.Open, FileAccess.Write, FileShare.None);
                stream.SetLength(0);
                if (bitmap != null)
                    Assert.Equal(Enumerable.Range(0, width * height).Select(index => (byte)(index % 256)).ToArray(), ReadPixels(bitmap));
            });
        }
        finally { File.Delete(path); }
    }

    private static CVCIEFile CreatePlane(int bpp, params double[] values)
    {
        byte[] data = new byte[values.Length * (bpp / 8)];
        for (int index = 0; index < values.Length; index++)
        {
            if (bpp == 32) BitConverter.TryWriteBytes(data.AsSpan(index * sizeof(float)), (float)values[index]);
            else BitConverter.TryWriteBytes(data.AsSpan(index * sizeof(double)), values[index]);
        }
        return new CVCIEFile
        {
            FileExtType = CVType.Raw,
            Rows = 1, Cols = values.Length, Channels = 1, Bpp = bpp, Data = data
        };
    }

    private static byte[] ReadPixels(WriteableBitmap bitmap)
    {
        byte[] pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth, 0);
        return pixels;
    }
}
