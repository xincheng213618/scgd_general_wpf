using ColorVision.Algorithms;
using ColorVision.Core;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class ImageAlgorithmPixelFormatTests
{
    [Theory]
    [InlineData(false, ImageProfileInterpolation.Nearest, ImageProfileBoundaryMode.Reject, 2.5, 1)]
    [InlineData(true, ImageProfileInterpolation.Bilinear, ImageProfileBoundaryMode.Reject, 3.25, 2)]
    [InlineData(false, ImageProfileInterpolation.Bilinear, ImageProfileBoundaryMode.Clamp, 9, 1)]
    [InlineData(true, ImageProfileInterpolation.Bilinear, ImageProfileBoundaryMode.Skip, -0.25, 2)]
    public void AxisProfileSliceMatchesFullBitmapWithOriginalCoordinates(bool vertical,
        ImageProfileInterpolation interpolation, ImageProfileBoundaryMode boundary, double axisCoordinate, int copiedLines)
    {
        const int width = 9, height = 7;
        PixelFormat format = vertical ? PixelFormats.Rgb48 : PixelFormats.Indexed8;
        BitmapPalette? palette = vertical ? null : new BitmapPalette([Colors.Gold, Colors.Purple, Colors.Transparent]);
        int stride = width * format.BitsPerPixel / 8;
        byte[] pixels = Enumerable.Range(0, stride * height).Select(value => (byte)(vertical ? value : value % 3)).ToArray();
        BitmapSource bitmap = BitmapSource.Create(width, height, 144, 120, format, palette, pixels, stride);
        ImageSelectionScope scope = new(Guid.NewGuid(), 1, width, height, bitmap.DpiX, bitmap.DpiY);
        PolylineAlgorithmRoi path = vertical
            ? new([new(axisCoordinate, 0), new(axisCoordinate, height - 1)])
            : new([new(0, axisCoordinate), new(width - 1, axisCoordinate)]);
        ImageProfileParameters parameters = new() { Interpolation = interpolation, BoundaryMode = boundary, SampleSpacingPixels = 0.75 };
        Int32Rect bounds = Assert.IsType<Int32Rect>(ImageProfileAlgorithmProvider.GetDisplaySlice(path, parameters, scope));
        Assert.Equal(copiedLines, vertical ? bounds.Width : bounds.Height);
        AssertDisplaySliceMatchesFullBitmap(bitmap, scope, path, parameters, bounds);
    }

    [Theory]
    [InlineData(ImageProfileInterpolation.Nearest, ImageProfileBoundaryMode.Reject, false, 2, 2, 3, 4)]
    [InlineData(ImageProfileInterpolation.Bilinear, ImageProfileBoundaryMode.Clamp, true, 2, 0, 7, 5)]
    [InlineData(ImageProfileInterpolation.Bilinear, ImageProfileBoundaryMode.Skip, true, 2, 0, 7, 5)]
    [InlineData(ImageProfileInterpolation.Bilinear, ImageProfileBoundaryMode.Reject, true, 2, 0, 7, 5)]
    public void PolylineProfileSliceMatchesFullBitmapWithOriginalCoordinates(ImageProfileInterpolation interpolation,
        ImageProfileBoundaryMode boundary, bool crossesBoundary, int x, int y, int width, int height)
    {
        const int imageWidth = 12, imageHeight = 8, stride = imageWidth * 6;
        byte[] pixels = Enumerable.Range(0, stride * imageHeight).Select(value => unchecked((byte)value)).ToArray();
        BitmapSource bitmap = BitmapSource.Create(imageWidth, imageHeight, 144, 120, PixelFormats.Rgb48, null, pixels, stride);
        ImageSelectionScope scope = new(Guid.NewGuid(), 1, imageWidth, imageHeight, bitmap.DpiX, bitmap.DpiY);
        PolylineAlgorithmRoi path = crossesBoundary
            ? new([new(5.5, 1.25), new(7.75, -1), new(2.25, 3.5)])
            : new([new(1.5, 1.5), new(4, 3), new(2.25, 5)]);
        ImageProfileParameters parameters = new()
        {
            Interpolation = interpolation, BoundaryMode = boundary, ClosePath = crossesBoundary, SampleSpacingPixels = 0.75,
        };

        Int32Rect bounds = Assert.IsType<Int32Rect>(ImageProfileAlgorithmProvider.GetDisplaySlice(path, parameters, scope));
        Assert.Equal(new Int32Rect(x, y, width, height), bounds);
        AssertDisplaySliceMatchesFullBitmap(bitmap, scope, path, parameters, bounds);
    }

    [Theory]
    [InlineData("Rgb48", ImageProfileInterpolation.Bilinear, ImageProfileBoundaryMode.Clamp)]
    [InlineData("Pbgra32", ImageProfileInterpolation.Nearest, ImageProfileBoundaryMode.Skip)]
    [InlineData("Bgr24", ImageProfileInterpolation.Bilinear, ImageProfileBoundaryMode.Reject)]
    public void SparseProfileMatchesDenseSnapshotAcrossImageBoundaries(string formatName, ImageProfileInterpolation interpolation,
        ImageProfileBoundaryMode boundary)
    {
        const int width = 2305, height = 1825;
        PixelFormat format = formatName switch
        {
            "Rgb48" => PixelFormats.Rgb48,
            "Pbgra32" => PixelFormats.Pbgra32,
            "Bgr24" => PixelFormats.Bgr24,
            _ => throw new ArgumentOutOfRangeException(nameof(formatName)),
        };
        int stride = width * format.BitsPerPixel / 8;
        byte[] pixels = GC.AllocateUninitializedArray<byte>(stride * height);
        new Random(318).NextBytes(pixels);
        BitmapSource bitmap = BitmapSource.Create(width, height, 144, 120, format, null, pixels, stride);
        ImageSelectionScope scope = new(Guid.NewGuid(), 1, width, height, bitmap.DpiX, bitmap.DpiY);
        PolylineAlgorithmRoi path = new([new(0, 0), new(width - 1, height - 1), new(-1, height - 0.5)]);
        ImageProfileParameters parameters = new() { Interpolation = interpolation, BoundaryMode = boundary, SampleSpacingPixels = 97.5 };
        AlgorithmInvocation invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImageProfile, parameters, path);
        Assert.Null(ImageProfileAlgorithmProvider.GetDisplaySlice(path, parameters, scope));
        var snapshot = Assert.IsType<ImageProfileAlgorithmProvider.DisplaySampleSnapshot>(
            ImageProfileAlgorithmProvider.TryCaptureDisplaySamples(bitmap, path, parameters, scope, null));
        Assert.InRange(snapshot.Data.Length, 1, 2048);
        var writable = new WriteableBitmap(bitmap);
        if (format == PixelFormats.Rgb48 || format == PixelFormats.Bgr24)
            Assert.True(writable.BackBufferStride > stride);
        var writableSnapshot = Assert.IsType<ImageProfileAlgorithmProvider.DisplaySampleSnapshot>(
            ImageProfileAlgorithmProvider.TryCaptureDisplaySamples(writable, path, parameters, scope, null));
        Assert.Equal(snapshot.Data, writableSnapshot.Data);
        writable.Freeze();
        var frozenSnapshot = Assert.IsType<ImageProfileAlgorithmProvider.DisplaySampleSnapshot>(
            ImageProfileAlgorithmProvider.TryCaptureDisplaySamples(writable, path, parameters, scope, null));
        Assert.Equal(snapshot.Data, frozenSnapshot.Data);

        ImageProfileAlgorithmProvider provider = new();
        Int32Rect full = new(0, 0, width, height);
        using AlgorithmImageBuffer dense = ImageAlgorithmInputFactory.Copy(bitmap);
        using AlgorithmResult expected = provider.ExecuteDisplaySlice(invocation, parameters, dense, full, scope, default);
        using AlgorithmResult actual = provider.ExecuteDisplaySamples(invocation, parameters, snapshot, scope, default);
        Assert.Equal(expected.Status, actual.Status);
        Assert.Equal(expected.Failures, actual.Failures);
        Assert.Equal(expected.Diagnostics.Messages, actual.Diagnostics.Messages);
        Assert.Equal(expected.Artifacts.Select(Serialize), actual.Artifacts.Select(Serialize));

        static string Serialize(AlgorithmArtifact artifact) => JsonSerializer.Serialize(artifact, artifact.GetType(), AlgorithmJson.Options);
    }

    private static void AssertDisplaySliceMatchesFullBitmap(BitmapSource bitmap, ImageSelectionScope scope,
        PolylineAlgorithmRoi path, ImageProfileParameters parameters, Int32Rect bounds)
    {
        AlgorithmInvocation invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImageProfile, parameters, path);
        ImageProfileAlgorithmProvider provider = new();

        Assert.True(ImageAlgorithmPlatform.Catalog.TryResolve(StandardAlgorithmIds.ImageProfile, out var descriptor));
        using AlgorithmImageBuffer full = ImageAlgorithmInputFactory.Copy(bitmap);
        using AlgorithmResult expected = provider.ExecuteAsync(new AlgorithmExecutionContext
        {
            Descriptor = descriptor!, Invocation = invocation, Parameters = parameters,
            Inputs = [new AlgorithmInput { Name = "source", Image = full }],
        }, default).GetAwaiter().GetResult();

        using AlgorithmImageBuffer slice = ImageAlgorithmInputFactory.Copy(bitmap, bounds);
        using AlgorithmResult actual = provider.ExecuteDisplaySlice(invocation, parameters, slice, bounds, scope, default);
        Assert.Equal(bounds.Width * bounds.Height * full.Format.BytesPerPixel(), slice.Data.Length);
        Assert.Equal(expected.Status, actual.Status);
        Assert.Equal(expected.Failures.Select(failure => failure.Code), actual.Failures.Select(failure => failure.Code));
        Assert.Equal(expected.Artifacts.Select(Serialize), actual.Artifacts.Select(Serialize));

        static string Serialize(AlgorithmArtifact artifact) => JsonSerializer.Serialize(artifact, artifact.GetType(), AlgorithmJson.Options);
    }

    [Fact]
    public void Rgb24NormalizesToCanonicalBgr24()
    {
        WriteableBitmap source = Bitmap(PixelFormats.Rgb24, [10, 20, 30, 40, 50, 60], 2, 1, 6);

        using AlgorithmImageBuffer normalized = ImageAlgorithmInputFactory.Copy(source);
        WriteableBitmap roundTrip = ImageAlgorithmInputFactory.ToWriteableBitmap(normalized);

        Assert.Equal(AlgorithmImageFormat.Bgr24, normalized.Format);
        Assert.Equal(new byte[] { 30, 20, 10, 60, 50, 40 }, normalized.Data.ToArray());
        Assert.Equal(PixelFormats.Bgr24, roundTrip.Format);
        Assert.Equal(normalized.Data.ToArray(), Pixels(roundTrip, 6));
    }

    [Fact]
    public void Rgb24RegionSwapsEveryPixelAcrossPackedRowsAndTheTail()
    {
        const int sourceStride = 32;
        byte[] pixels = new byte[sourceStride * 5];
        new Random(741).NextBytes(pixels);
        WriteableBitmap source = Bitmap(PixelFormats.Rgb24, pixels, 10, 5, sourceStride);
        var bounds = new System.Windows.Int32Rect(2, 1, 7, 3);
        byte[] expected = new byte[bounds.Width * bounds.Height * 3];
        for (int y = 0; y < bounds.Height; y++)
        for (int x = 0; x < bounds.Width; x++)
        {
            int input = (bounds.Y + y) * sourceStride + (bounds.X + x) * 3;
            int output = (y * bounds.Width + x) * 3;
            expected[output] = pixels[input + 2];
            expected[output + 1] = pixels[input + 1];
            expected[output + 2] = pixels[input];
        }

        using AlgorithmImageBuffer normalized = ImageAlgorithmInputFactory.Copy(source, bounds);

        Assert.Equal(AlgorithmImageFormat.Bgr24, normalized.Format);
        Assert.Equal(21, normalized.Stride);
        Assert.Equal(expected, normalized.Data.ToArray());
    }

    [Fact]
    public void Rgb48NormalizesToBgr48AndRoundTripsWithoutChannelLoss()
    {
        byte[] rgb = [0x02, 0x01, 0x04, 0x03, 0x06, 0x05];
        WriteableBitmap source = Bitmap(PixelFormats.Rgb48, rgb, 1, 1, 6);

        using AlgorithmImageBuffer normalized = ImageAlgorithmInputFactory.Copy(source);
        WriteableBitmap roundTrip = ImageAlgorithmInputFactory.ToWriteableBitmap(normalized);

        Assert.Equal(AlgorithmImageFormat.Bgr48, normalized.Format);
        Assert.Equal(new byte[] { 0x06, 0x05, 0x04, 0x03, 0x02, 0x01 }, normalized.Data.ToArray());
        Assert.Equal(PixelFormats.Rgb48, roundTrip.Format);
        Assert.Equal(rgb, Pixels(roundTrip, 6));
    }

    [Fact]
    public void Bgr32UnusedByteBecomesOpaqueStraightAlpha()
    {
        WriteableBitmap source = Bitmap(PixelFormats.Bgr32,
            [10, 20, 30, 7, 11, 21, 31, 0, 12, 22, 32, 1, 13, 23, 33, 128, 14, 24, 34, 255], 5, 1, 20);

        using AlgorithmImageBuffer normalized = ImageAlgorithmInputFactory.Copy(source);

        Assert.Equal(AlgorithmImageFormat.Bgra32, normalized.Format);
        Assert.Equal(new byte[] { 10, 20, 30, 255, 11, 21, 31, 255, 12, 22, 32, 255, 13, 23, 33, 255, 14, 24, 34, 255 },
            normalized.Data.ToArray());
        Assert.Equal(PixelFormats.Bgra32, ImageAlgorithmInputFactory.ToWriteableBitmap(normalized).Format);
    }

    [Fact]
    public void Bgra32PreservesStraightAlpha()
    {
        WriteableBitmap source = Bitmap(PixelFormats.Bgra32, [10, 20, 30, 40], 1, 1, 4);

        using AlgorithmImageBuffer normalized = ImageAlgorithmInputFactory.Copy(source);

        Assert.Equal(AlgorithmImageFormat.Bgra32, normalized.Format);
        Assert.Equal(new byte[] { 10, 20, 30, 40 }, normalized.Data.ToArray());
    }

    [Fact]
    public void Pbgra32UnpremultipliesToStraightBgraAndClearsTransparentColor()
    {
        WriteableBitmap source = Bitmap(PixelFormats.Pbgra32,
            [30, 20, 10, 85, 9, 8, 7, 0, 255, 127, 6, 128, 2, 128, 254, 255], 4, 1, 16);

        using AlgorithmImageBuffer normalized = ImageAlgorithmInputFactory.Copy(source);

        Assert.Equal(AlgorithmImageFormat.Bgra32, normalized.Format);
        Assert.Equal(new byte[] { 90, 60, 30, 85, 0, 0, 0, 0, 255, 253, 12, 128, 2, 128, 254, 255 }, normalized.Data.ToArray());
    }

    [Fact]
    public void Indexed8ExpandsPaletteColorsAndAlpha()
    {
        BitmapPalette palette = new([
            Color.FromArgb(255, 10, 20, 30),
            Color.FromArgb(128, 40, 50, 60),
        ]);
        WriteableBitmap source = new(2, 1, 144, 120, PixelFormats.Indexed8, palette);
        source.WritePixels(new System.Windows.Int32Rect(0, 0, 2, 1), new byte[] { 1, 0 }, 2, 0);

        using AlgorithmImageBuffer normalized = ImageAlgorithmInputFactory.Copy(source);

        Assert.Equal(AlgorithmImageFormat.Bgra32, normalized.Format);
        Assert.Equal(144, normalized.DpiX);
        Assert.Equal(120, normalized.DpiY);
        Assert.Equal(new byte[] { 60, 50, 40, 128, 30, 20, 10, 255 }, normalized.Data.ToArray());
    }

    [Fact]
    public void Indexed8RegionExpandsAllIndicesInRowOrder()
    {
        BitmapPalette palette = new([Color.FromArgb(91, 2, 3, 4), Color.FromArgb(63, 5, 6, 7), Color.FromArgb(0, 8, 9, 10)]);
        WriteableBitmap source = new(5, 4, 96, 96, PixelFormats.Indexed8, palette);
        byte[] rows =
        [
            0, 0, 0, 0, 0, 255,
            0, 2, 1, 0, 0, 255,
            0, 1, 0, 2, 0, 255,
            0, 0, 0, 0, 0, 255,
        ];
        source.WritePixels(new System.Windows.Int32Rect(0, 0, 5, 4), rows, 6, 0);

        using AlgorithmImageBuffer normalized = ImageAlgorithmInputFactory.Copy(source, new System.Windows.Int32Rect(1, 1, 3, 2));

        Assert.Equal(12, normalized.Stride);
        Assert.Equal(new byte[] { 10, 9, 8, 0, 7, 6, 5, 63, 4, 3, 2, 91, 7, 6, 5, 63, 4, 3, 2, 91, 10, 9, 8, 0 },
            normalized.Data.ToArray());
    }

    [Fact]
    public void Rgba64NormalizesToStraightBgra64AndRoundTrips()
    {
        byte[] rgba = [0x02, 0x01, 0x04, 0x03, 0x06, 0x05, 0x08, 0x07];
        WriteableBitmap source = Bitmap(PixelFormats.Rgba64, rgba, 1, 1, 8);

        using AlgorithmImageBuffer normalized = ImageAlgorithmInputFactory.Copy(source);
        WriteableBitmap roundTrip = ImageAlgorithmInputFactory.ToWriteableBitmap(normalized);

        Assert.Equal(AlgorithmImageFormat.Bgra64, normalized.Format);
        Assert.Equal(new byte[] { 0x06, 0x05, 0x04, 0x03, 0x02, 0x01, 0x08, 0x07 }, normalized.Data.ToArray());
        Assert.Equal(PixelFormats.Rgba64, roundTrip.Format);
        Assert.Equal(rgba, Pixels(roundTrip, 8));
    }

    [Theory]
    [InlineData(AlgorithmImageFormat.Bgr48, 2)]
    [InlineData(AlgorithmImageFormat.Bgr48, 3)]
    [InlineData(AlgorithmImageFormat.Bgr48, 4)]
    [InlineData(AlgorithmImageFormat.Bgra64, 3)]
    public void SixteenBitInputNormalizesPrivateSnapshotAtVectorAndTailBoundaries(AlgorithmImageFormat format, int width)
    {
        bool hasAlpha = format == AlgorithmImageFormat.Bgra64;
        int pixelBytes = hasAlpha ? 8 : 6;
        byte[] sourceRows = hasAlpha
            ? [
                0x34, 0x12, 0x78, 0x56, 0xBC, 0x9A, 0xF0, 0xDE,
                0xDC, 0xFE, 0x98, 0xBA, 0x54, 0x76, 0x10, 0x32,
                0x01, 0x00, 0x00, 0x01, 0xFF, 0xFF, 0x00, 0x00,
                0x57, 0x13, 0x68, 0x24, 0xCD, 0xAB, 0x01, 0x00,
                0xEF, 0x89, 0x45, 0x67, 0x01, 0x23, 0x00, 0x80,
                0xFF, 0xFF, 0x00, 0x00, 0x34, 0x12, 0xFF, 0xFF,
            ]
            : [
                0x34, 0x12, 0x78, 0x56, 0xBC, 0x9A,
                0xDC, 0xFE, 0x98, 0xBA, 0x54, 0x76,
                0x01, 0x00, 0x00, 0x01, 0xFF, 0xFF,
                0x10, 0x32, 0x54, 0x76, 0x98, 0xBA,
                0x57, 0x13, 0x68, 0x24, 0xCD, 0xAB,
                0xEF, 0x89, 0x45, 0x67, 0x01, 0x23,
                0xFF, 0xFF, 0x00, 0x00, 0x34, 0x12,
                0x68, 0x24, 0xCD, 0xAB, 0x01, 0xEF,
            ];
        byte[] expectedRows = hasAlpha
            ? [
                0xBC, 0x9A, 0x78, 0x56, 0x34, 0x12, 0xF0, 0xDE,
                0x54, 0x76, 0x98, 0xBA, 0xDC, 0xFE, 0x10, 0x32,
                0xFF, 0xFF, 0x00, 0x01, 0x01, 0x00, 0x00, 0x00,
                0xCD, 0xAB, 0x68, 0x24, 0x57, 0x13, 0x01, 0x00,
                0x01, 0x23, 0x45, 0x67, 0xEF, 0x89, 0x00, 0x80,
                0x34, 0x12, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF,
            ]
            : [
                0xBC, 0x9A, 0x78, 0x56, 0x34, 0x12,
                0x54, 0x76, 0x98, 0xBA, 0xDC, 0xFE,
                0xFF, 0xFF, 0x00, 0x01, 0x01, 0x00,
                0x98, 0xBA, 0x54, 0x76, 0x10, 0x32,
                0xCD, 0xAB, 0x68, 0x24, 0x57, 0x13,
                0x01, 0x23, 0x45, 0x67, 0xEF, 0x89,
                0x34, 0x12, 0x00, 0x00, 0xFF, 0xFF,
                0x01, 0xEF, 0xCD, 0xAB, 0x68, 0x24,
            ];
        int stride = width * pixelBytes;
        byte[] sourcePixels = [.. sourceRows.AsSpan(0, stride), .. sourceRows.AsSpan(24, stride)];
        byte[] expected = [.. expectedRows.AsSpan(0, stride), .. expectedRows.AsSpan(24, stride)];
        WriteableBitmap source = new(width, 2, 144, 120, hasAlpha ? PixelFormats.Rgba64 : PixelFormats.Rgb48, null);
        source.WritePixels(new Int32Rect(0, 0, width, 2), sourcePixels, stride, 0);

        using AlgorithmImageBuffer normalized = ImageAlgorithmInputFactory.Copy(source);

        Assert.Equal(format, normalized.Format);
        Assert.Equal(width, normalized.Width);
        Assert.Equal(2, normalized.Height);
        Assert.Equal(stride, normalized.Stride);
        Assert.Equal(144, normalized.DpiX);
        Assert.Equal(120, normalized.DpiY);
        Assert.Equal(expected, normalized.Data.ToArray());
        Assert.Equal(sourcePixels, Pixels(source, stride));

        byte[] replacement = hasAlpha
            ? [0xFE, 0xCA, 0xBE, 0xBA, 0xEF, 0xBE, 0x78, 0x56]
            : [0xFE, 0xCA, 0xBE, 0xBA, 0xEF, 0xBE];
        source.WritePixels(new Int32Rect(0, 0, 1, 1), replacement, pixelBytes, 0);
        replacement.CopyTo(sourcePixels, 0);

        Assert.Equal(sourcePixels, Pixels(source, stride));
        Assert.Equal(expected, normalized.Data.ToArray());
    }

    [Theory]
    [InlineData(AlgorithmImageFormat.Bgr48, 8)]
    [InlineData(AlgorithmImageFormat.Bgr48, 7)]
    [InlineData(AlgorithmImageFormat.Bgra64, 8)]
    [InlineData(AlgorithmImageFormat.Bgra64, 7)]
    public void SixteenBitOutputPreservesPaddedRowsAndReturnsIndependentWritablePixels(AlgorithmImageFormat format, int rowPadding)
    {
        bool hasAlpha = format == AlgorithmImageFormat.Bgra64;
        int pixelBytes = hasAlpha ? 8 : 6;
        int rowBytes = 3 * pixelBytes;
        int sourceStride = rowBytes + rowPadding;
        byte[] rowsWithEightBytePadding = hasAlpha
            ? [
                0x34, 0x12, 0x78, 0x56, 0xBC, 0x9A, 0xF0, 0xDE,
                0xDC, 0xFE, 0x98, 0xBA, 0x54, 0x76, 0x10, 0x32,
                0x01, 0x00, 0x00, 0x01, 0xFF, 0xFF, 0x00, 0x00,
                0xA1, 0xB2, 0xC3, 0xD4, 0xE5, 0xF6, 0x07, 0x18,
                0x57, 0x13, 0x68, 0x24, 0xCD, 0xAB, 0x01, 0x00,
                0xEF, 0x89, 0x45, 0x67, 0x01, 0x23, 0x00, 0x80,
                0xFF, 0xFF, 0x00, 0x00, 0x34, 0x12, 0xFF, 0xFF,
                0x29, 0x3A, 0x4B, 0x5C, 0x6D, 0x7E, 0x8F, 0x90,
            ]
            : [
                0x34, 0x12, 0x78, 0x56, 0xBC, 0x9A,
                0xDC, 0xFE, 0x98, 0xBA, 0x54, 0x76,
                0x01, 0x00, 0x00, 0x01, 0xFF, 0xFF,
                0xA1, 0xB2, 0xC3, 0xD4, 0xE5, 0xF6, 0x07, 0x18,
                0x57, 0x13, 0x68, 0x24, 0xCD, 0xAB,
                0xEF, 0x89, 0x45, 0x67, 0x01, 0x23,
                0xFF, 0xFF, 0x00, 0x00, 0x34, 0x12,
                0x29, 0x3A, 0x4B, 0x5C, 0x6D, 0x7E, 0x8F, 0x90,
            ];
        byte[] sourcePixels = [
            .. rowsWithEightBytePadding.AsSpan(0, sourceStride),
            .. rowsWithEightBytePadding.AsSpan(rowBytes + 8, sourceStride),
        ];
        byte[] expected = hasAlpha
            ? [
                0xBC, 0x9A, 0x78, 0x56, 0x34, 0x12, 0xF0, 0xDE,
                0x54, 0x76, 0x98, 0xBA, 0xDC, 0xFE, 0x10, 0x32,
                0xFF, 0xFF, 0x00, 0x01, 0x01, 0x00, 0x00, 0x00,
                0xCD, 0xAB, 0x68, 0x24, 0x57, 0x13, 0x01, 0x00,
                0x01, 0x23, 0x45, 0x67, 0xEF, 0x89, 0x00, 0x80,
                0x34, 0x12, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF,
            ]
            : [
                0xBC, 0x9A, 0x78, 0x56, 0x34, 0x12,
                0x54, 0x76, 0x98, 0xBA, 0xDC, 0xFE,
                0xFF, 0xFF, 0x00, 0x01, 0x01, 0x00,
                0xCD, 0xAB, 0x68, 0x24, 0x57, 0x13,
                0x01, 0x23, 0x45, 0x67, 0xEF, 0x89,
                0x34, 0x12, 0x00, 0x00, 0xFF, 0xFF,
            ];
        byte[] sourceBefore = sourcePixels.ToArray();
        using AlgorithmImageBuffer source = new(3, 2, sourceStride, format, sourcePixels, 144, 120);

        WriteableBitmap output = ImageAlgorithmInputFactory.ToWriteableBitmap(source);

        Assert.Equal(hasAlpha ? PixelFormats.Rgba64 : PixelFormats.Rgb48, output.Format);
        Assert.Equal(3, output.PixelWidth);
        Assert.Equal(2, output.PixelHeight);
        Assert.Equal(144, output.DpiX);
        Assert.Equal(120, output.DpiY);
        Assert.NotEqual(sourceStride, output.BackBufferStride);
        Assert.Equal(expected, Pixels(output, rowBytes));
        Assert.False(output.IsFrozen);

        byte[] replacement = hasAlpha
            ? [0xFE, 0xCA, 0xBE, 0xBA, 0xEF, 0xBE, 0x78, 0x56]
            : [0xFE, 0xCA, 0xBE, 0xBA, 0xEF, 0xBE];
        output.WritePixels(new Int32Rect(0, 0, 1, 1), replacement, pixelBytes, 0);
        replacement.CopyTo(expected, 0);

        Assert.Equal(expected, Pixels(output, rowBytes));
        Assert.Equal(sourceBefore, source.Data.ToArray());
    }

    [Theory]
    [InlineData(21, 1)]
    [InlineData(22, 1)]
    [InlineData(43, 3)]
    public void Rgb24ConversionPreservesCompletePixelsAcrossWideBlocksAndRowPadding(int width, int height)
    {
        const int pixelBytes = 3;
        int rowBytes = width * pixelBytes;
        int paddedStride = rowBytes + 5;
        byte[] source = new byte[paddedStride * height];
        new Random(4332).NextBytes(source);
        byte[] expected = new byte[rowBytes * height];
        for (int row = 0; row < height; row++)
        for (int column = 0; column < rowBytes; column += pixelBytes)
        {
            int input = row * paddedStride + column;
            int output = row * rowBytes + column;
            expected[output] = source[input + 2];
            expected[output + 1] = source[input + 1];
            expected[output + 2] = source[input];
        }

        BitmapSource bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Rgb24, null, source, paddedStride);
        using AlgorithmImageBuffer normalized = ImageAlgorithmInputFactory.Copy(bitmap);

        Assert.Equal(expected, normalized.Data.ToArray());
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void Bgr48PackedRowsPreservePixelsAtVectorReadAndTailBoundaries(int width)
    {
        byte[] sourceRows = [
            0x34, 0x12, 0x78, 0x56, 0xBC, 0x9A,
            0xDC, 0xFE, 0x98, 0xBA, 0x54, 0x76,
            0x01, 0x00, 0x00, 0x01, 0xFF, 0xFF,
            0x10, 0x32, 0x54, 0x76, 0x98, 0xBA,
            0x57, 0x13, 0x68, 0x24, 0xCD, 0xAB,
            0xEF, 0x89, 0x45, 0x67, 0x01, 0x23,
            0xFF, 0xFF, 0x00, 0x00, 0x34, 0x12,
            0x68, 0x24, 0xCD, 0xAB, 0x01, 0xEF,
        ];
        byte[] expectedRows = [
            0xBC, 0x9A, 0x78, 0x56, 0x34, 0x12,
            0x54, 0x76, 0x98, 0xBA, 0xDC, 0xFE,
            0xFF, 0xFF, 0x00, 0x01, 0x01, 0x00,
            0x98, 0xBA, 0x54, 0x76, 0x10, 0x32,
            0xCD, 0xAB, 0x68, 0x24, 0x57, 0x13,
            0x01, 0x23, 0x45, 0x67, 0xEF, 0x89,
            0x34, 0x12, 0x00, 0x00, 0xFF, 0xFF,
            0x01, 0xEF, 0xCD, 0xAB, 0x68, 0x24,
        ];
        int stride = width * 6;
        byte[] sourcePixels = [.. sourceRows.AsSpan(0, stride), .. sourceRows.AsSpan(24, stride)];
        byte[] expected = [.. expectedRows.AsSpan(0, stride), .. expectedRows.AsSpan(24, stride)];
        byte[] sourceBefore = sourcePixels.ToArray();
        using AlgorithmImageBuffer source = new(width, 2, stride, AlgorithmImageFormat.Bgr48, sourcePixels);

        WriteableBitmap output = ImageAlgorithmInputFactory.ToWriteableBitmap(source);

        Assert.Equal(expected, Pixels(output, stride));
        Assert.Equal(sourceBefore, source.Data.ToArray());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(8)]
    public void HImageConversionRequiresMatchingExplicitCanonicalFormat(int stride)
    {
        int physicalStride = stride == 0 ? 6 : stride;
        byte[] pixels = new byte[physicalStride * 2];
        new byte[] { 1, 2, 3, 4, 5, 6 }.CopyTo(pixels, 0);
        new byte[] { 7, 8, 9, 10, 11, 12 }.CopyTo(pixels, physicalStride);
        HImage image = new()
        {
            rows = 2,
            cols = 2,
            channels = 3,
            depth = 8,
            stride = stride,
            pData = Marshal.AllocCoTaskMem(pixels.Length),
        };
        try
        {
            Marshal.Copy(pixels, 0, image.pData, pixels.Length);
            using AlgorithmImageBuffer normalized = ImageAlgorithmInputFactory.Copy(image, AlgorithmImageFormat.Bgr24);

            Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }, normalized.Data.ToArray());
            Assert.Throws<ArgumentException>(() => ImageAlgorithmInputFactory.Copy(image, AlgorithmImageFormat.Bgra32));
        }
        finally
        {
            image.Dispose();
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    public void HImageConversionRejectsInvalidStrideInsteadOfAssumingPackedRows(int stride)
    {
        HImage image = new()
        {
            rows = 2, cols = 2, channels = 3, depth = 8, stride = stride,
            pData = Marshal.AllocCoTaskMem(12),
        };
        try
        {
            Marshal.Copy(new byte[12], 0, image.pData, 12);
            Assert.Throws<ArgumentException>(() => ImageAlgorithmInputFactory.Copy(image, AlgorithmImageFormat.Bgr24));
        }
        finally { image.Dispose(); }
    }

    [Fact]
    public void PixelFormatProjectionReportsCanonicalLayouts()
    {
        Assert.Equal(AlgorithmImageFormat.Bgr24, ImageAlgorithmInputFactory.FromPixelFormat(PixelFormats.Rgb24));
        Assert.Equal(AlgorithmImageFormat.Bgra32, ImageAlgorithmInputFactory.FromPixelFormat(PixelFormats.Bgr32));
        Assert.Equal(AlgorithmImageFormat.Bgra32, ImageAlgorithmInputFactory.FromPixelFormat(PixelFormats.Pbgra32));
        Assert.Equal(AlgorithmImageFormat.Bgra32, ImageAlgorithmInputFactory.FromPixelFormat(PixelFormats.Indexed8));
    }

    [Fact]
    public void ImageViewAcquisitionUsesWpfSemanticsInsteadOfHImageDepthAndChannels()
    {
        ImageView view = WpfTestHost.Invoke(() =>
        {
            EnsureImageViewTestResources();
            ImageView created = new();
            created.SetImageSource(
                Bitmap(PixelFormats.Rgb24, [10, 20, 30], 1, 1, 3),
                enableEditorImageServices: false,
                configureDefaultLayerController: false);
            return created;
        });

        try
        {
            AlgorithmInput input = WpfTestHost.Invoke(() =>
                ImageAlgorithmInputFactory.Acquire(view.EditorContext.ProcessingContext));
            using (input.Image)
            {
                Assert.Equal(AlgorithmImageFormat.Bgr24, input.Image.Format);
                Assert.Equal(new byte[] { 30, 20, 10 }, input.Image.Data.ToArray());
                Assert.Equal(view.ImageRevision.ToString(System.Globalization.CultureInfo.InvariantCulture), input.SourceRevision);
            }
        }
        finally
        {
            WpfTestHost.Invoke(view.Dispose);
        }
    }

    private static WriteableBitmap Bitmap(PixelFormat format, byte[] pixels, int width, int height, int stride)
    {
        WriteableBitmap bitmap = new(width, height, 96, 96, format, null);
        bitmap.WritePixels(new System.Windows.Int32Rect(0, 0, width, height), pixels, stride, 0);
        return bitmap;
    }

    private static byte[] Pixels(BitmapSource bitmap, int stride)
    {
        byte[] pixels = new byte[checked(stride * bitmap.PixelHeight)];
        bitmap.CopyPixels(pixels, stride, 0);
        return pixels;
    }

    private static void EnsureImageViewTestResources()
    {
        Application application = Application.Current ?? new Application();
        application.Resources["TextBox.Small"] = new Style(typeof(TextBox));
        application.Resources["ComboBox.Small"] = new Style(typeof(ComboBox));
        application.Resources["ToolBarBaseStyle"] = new Style(typeof(ToolBar));
        application.Resources["ToolBarImage"] = new Style(typeof(Image));
        application.Resources["BaseStyle"] = new Style(typeof(Control));
        application.Resources["RangeSliderBaseStyle"] = new Style(typeof(HandyControl.Controls.RangeSlider));
        application.Resources["bool2VisibilityConverter"] = new BooleanToVisibilityConverter();
    }
}
