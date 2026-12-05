using ColorVision.ImageEditor.Output;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class SnapshotStaBackgroundTests
{
    [Fact]
    public void HalfRgb48DownscalePreservesRoundedHighBytesAcrossPaddedRows()
    {
        const int width = 67, height = 3;
        const int inputStride = width * 12 + 4, outputStride = width * 4 + 12;
        byte[] source = new byte[inputStride * height * 2];
        new Random(735).NextBytes(source);
        byte[] actual = Enumerable.Repeat((byte)0xCC, outputStride * height).ToArray();
        byte[] expected = (byte[])actual.Clone();
        for (int y = 1; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int first = y * 2 * inputStride + x * 12;
                for (int channel = 0; channel < 3; channel++)
                {
                    int component = first + 5 - channel * 2;
                    int sum = source[component] + source[component + 6]
                        + source[component + inputStride] + source[component + inputStride + 6];
                    expected[y * outputStride + x * 4 + channel] = (byte)((sum + 2) / 4);
                }
                expected[y * outputStride + x * 4 + 3] = byte.MaxValue;
            }
        }

        GCHandle input = GCHandle.Alloc(source, GCHandleType.Pinned);
        GCHandle output = GCHandle.Alloc(actual, GCHandleType.Pinned);
        try
        {
            SnapshotImageBufferLease.CopyHalfRgb48Rows(input.AddrOfPinnedObject(), inputStride,
                output.AddrOfPinnedObject(), outputStride, width, 1, height);
            Assert.Equal(expected, actual);
        }
        finally
        {
            output.Free();
            input.Free();
        }
    }

    [Fact]
    public async Task ReusedBackgroundDoesNotChangePreviouslyRenderedPixels()
    {
        (RenderTargetBitmap first, RenderTargetBitmap second) = await SnapshotStaWorker.RunAsync(() =>
        {
            try
            {
                WriteableBitmap scratch = Assert.IsType<WriteableBitmap>(SnapshotStaWorker.TakeOpaqueBackground(1, 1, 96, 96));
                RenderTargetBitmap first = RenderPixel(scratch, [3, 17, 29, 255]);
                SnapshotStaWorker.ReturnOpaqueBackground(scratch);
                Assert.Same(scratch, SnapshotStaWorker.TakeOpaqueBackground(1, 1, 96, 96));
                RenderTargetBitmap second = RenderPixel(scratch, [65, 37, 9, 255]);

                SnapshotStaWorker.ReturnOpaqueBackground(scratch);
                Assert.Null(SnapshotStaWorker.TakeOpaqueBackground(8193, 8192, 96, 96));
                Assert.NotSame(scratch, SnapshotStaWorker.TakeOpaqueBackground(1, 1, 96, 96));

                SnapshotStaWorker.ReturnOpaqueBackground(scratch);
                Assert.NotSame(scratch, SnapshotStaWorker.TakeOpaqueBackground(1, 1, 120, 96));

                return (first, second);
            }
            finally
            {
                SnapshotStaWorker.ReleaseOpaqueBackground();
            }
        }, default);

        byte[] pixel = new byte[4];
        first.CopyPixels(pixel, 4, 0);
        Assert.Equal(new byte[] { 3, 17, 29, 255 }, pixel);
        second.CopyPixels(pixel, 4, 0);
        Assert.Equal(new byte[] { 65, 37, 9, 255 }, pixel);
    }

    private static RenderTargetBitmap RenderPixel(WriteableBitmap scratch, byte[] pixel)
    {
        scratch.WritePixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
        ImageDrawing image = new(scratch, new Rect(0, 0, 1, 1));
        DrawingVisual visual = new();
        using (DrawingContext context = visual.RenderOpen())
            context.DrawDrawing(image);

        RenderTargetBitmap bitmap = new(1, 1, 96, 96, PixelFormats.Pbgra32);
        try
        {
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }
        finally
        {
            image.ImageSource = null;
        }
    }
}
