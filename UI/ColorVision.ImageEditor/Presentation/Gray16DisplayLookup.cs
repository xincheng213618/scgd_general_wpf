using System;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.Presentation;

internal static class Gray16DisplayLookup
{
    private static uint[]? _colors;

    internal static bool IsInitialized => Volatile.Read(ref _colors) != null;

    internal static ReadOnlyMemory<uint> Colors
        => LazyInitializer.EnsureInitialized(ref _colors, Create);

    private static unsafe uint[] Create()
    {
        // Use this system's WIC gray transfer table, including its rounding at 8-bit boundaries.
        const int side = 256;
        var samples = new ushort[side * side];
        for (int i = 0; i < samples.Length; i++) samples[i] = (ushort)i;
        WriteableBitmap bitmap = new(side, side, 96, 96, PixelFormats.Gray16, null);
        Int32Rect bounds = new(0, 0, side, side);
        bitmap.WritePixels(bounds, samples, side * sizeof(ushort), 0);
        var colors = new uint[samples.Length];
        fixed (uint* pixels = colors)
            new FormatConvertedBitmap(bitmap, PixelFormats.Bgr32, null, 0).CopyPixels(bounds, (IntPtr)pixels, colors.Length * sizeof(uint), side * sizeof(uint));
        return colors;
    }
}
