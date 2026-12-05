using log4net;
using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.Presentation;

/// <summary>
/// Prepares the composition-ready copy of a frozen frame off the UI thread. WPF otherwise converts
/// these formats on the UI thread when the bitmap first reaches the compositor, which stalls input
/// for a full-frame conversion on every large frame. Only drawing uses the copy; every pixel consumer
/// keeps reading the original source and its bit depth.
/// </summary>
internal static class ImageRenderProxy
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(ImageRenderProxy));

    private static bool IsRequired(PixelFormat format)
        => format == PixelFormats.Bgr24 || format == PixelFormats.Rgb24 || format == PixelFormats.Gray16 || format == PixelFormats.Rgb48;

    internal static BitmapSource? TryCreate(WriteableBitmap source)
    {
        PixelFormat format = source.Format;
        if (!IsRequired(format)) return null;
        int width = source.PixelWidth;
        int height = source.PixelHeight;
        if (width * 4L * height > int.MaxValue) return null;

        try
        {
            if (format == PixelFormats.Bgr24 && HasFrozenBackBuffer(source))
            {
                // Materialize the converted pixels on this thread for the compositor.
                var converted = new FormatConvertedBitmap(source, PixelFormats.Bgr32, null, 0);
                var cached = new CachedBitmap(converted, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                cached.Freeze();
                return cached;
            }

            if (format == PixelFormats.Rgb48 && HasFrozenBackBuffer(source)
                && source.DpiX == 96 && source.DpiY == 96 && (long)width * height >= 16 * 1024 * 1024)
            {
                try { return CreateRgb48SectionProxy(source, width, height); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
                {
                    // Preserve the existing renderer when a section cannot be created.
                }
            }

            WriteableBitmap proxy = new(width, height, source.DpiX, source.DpiY, PixelFormats.Bgr32, null);
            Int32Rect all = new(0, 0, width, height);
            proxy.Lock();
            try
            {
                if (format == PixelFormats.Bgr24 || (format == PixelFormats.Rgb24 && source.IsFrozen))
                    Copy24(source, proxy, sourceIsRgb: format == PixelFormats.Rgb24);
                else if (format == PixelFormats.Rgb48 && HasFrozenBackBuffer(source)) CopyRgb48(source, proxy.BackBuffer, proxy.BackBufferStride);
                else if (format == PixelFormats.Gray16 && HasFrozenBackBuffer(source)) CopyGray16(source, proxy);
                else new FormatConvertedBitmap(source, PixelFormats.Bgr32, null, 0).CopyPixels(all, proxy.BackBuffer, proxy.BackBufferStride * height, proxy.BackBufferStride);
                proxy.AddDirtyRect(all);
            }
            finally { proxy.Unlock(); }
            proxy.Freeze();
            return proxy;
        }
        catch (Exception ex) when (ex is OutOfMemoryException or COMException or ArgumentException)
        {
            // The source stays displayable; only the conversion returns to the compositor path.
            Log.Warn("Unable to prepare a display copy for a continuous frame.", ex);
            return null;
        }
    }

    private static bool HasFrozenBackBuffer(WriteableBitmap source)
        => source.IsFrozen && source.GetType() == typeof(WriteableBitmap);

    private static unsafe void Copy24(WriteableBitmap source, WriteableBitmap target, bool sourceIsRgb)
    {
        nint sourceBase = source.BackBuffer;
        nint targetBase = target.BackBuffer;
        int sourceStride = source.BackBufferStride;
        int targetStride = target.BackBufferStride;
        int width = source.PixelWidth;
        int height = source.PixelHeight;
        Vector128<byte> shuffle = sourceIsRgb
            ? Vector128.Create((byte)2, 1, 0, 128, 5, 4, 3, 128, 8, 7, 6, 128, 11, 10, 9, 128)
            : Vector128.Create((byte)0, 1, 2, 128, 3, 4, 5, 128, 6, 7, 8, 128, 9, 10, 11, 128);
        int redOffset = sourceIsRgb ? 0 : 2;
        const int PixelsPerBand = 512 * 1024;
        int workers = Math.Min(height, Environment.ProcessorCount);
        long pixels = (long)width * height;
        int minimumParallelPixels = (sourceIsRgb ? 4 : 2) * PixelsPerBand;
        if (pixels < minimumParallelPixels || workers == 1)
            CopyRows(0, height);
        else if (sourceIsRgb)
        {
            int bands = Math.Min((int)(pixels / PixelsPerBand), Math.Min(workers, 8));
            Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = bands, TaskScheduler = TaskScheduler.Default },
                band => CopyRows((int)((long)band * height / bands), (int)((long)(band + 1) * height / bands)));
        }
        else
        {
            // Large BGR frames already benefit from the row scheduler's higher concurrency.
            Parallel.For(0, height, y =>
                Copy24Row((byte*)(sourceBase + (long)y * sourceStride), (byte*)(targetBase + (long)y * targetStride), width, shuffle, redOffset: 2));
        }
        GC.KeepAlive(source);

        void CopyRows(int first, int end)
        {
            for (int y = first; y < end; y++)
                Copy24Row((byte*)(sourceBase + (long)y * sourceStride), (byte*)(targetBase + (long)y * targetStride), width, shuffle, redOffset);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Copy24Row(byte* from, byte* destination, int width, Vector128<byte> shuffle, int redOffset)
    {
        uint* to = (uint*)destination;
        int x = 0;
        if (Ssse3.IsSupported)
        {
            Vector128<byte> opaque = Vector128.Create(0xFF000000u).AsByte();
            // A 16-byte read fits within the row when at least six 24-bit pixels remain.
            for (; x <= width - 6; x += 4, from += 12)
            {
                Vector128<byte> pixels = Sse2.LoadVector128(from);
                Sse2.Store((byte*)(to + x), Sse2.Or(Ssse3.Shuffle(pixels, shuffle), opaque));
            }
        }
        int blueOffset = 2 - redOffset;
        for (; x < width; x++, from += 3)
            to[x] = 0xFF000000u | (uint)from[redOffset] << 16 | (uint)from[1] << 8 | from[blueOffset];
    }

    private static unsafe BitmapSource CreateRgb48SectionProxy(WriteableBitmap source, int width, int height)
    {
        int stride = checked(width * 4);
        using MemoryMappedFile section = MemoryMappedFile.CreateNew(null, (long)stride * height);
        using (MemoryMappedViewAccessor view = section.CreateViewAccessor())
        {
            byte* pixels = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref pixels);
            try { CopyRgb48(source, (nint)(pixels + view.PointerOffset), stride); }
            finally { view.SafeMemoryMappedViewHandle.ReleasePointer(); }
        }

        // The WIC bitmap maps its own read view. The writer and section handle can close before publication.
        BitmapSource proxy = Imaging.CreateBitmapSourceFromMemorySection(section.SafeMemoryMappedFileHandle.DangerousGetHandle(),
            width, height, PixelFormats.Bgr32, stride, 0);
        proxy.Freeze();
        return proxy;
    }

    private static void CopyRgb48(WriteableBitmap source, nint target, int targetStride)
    {
        int width = source.PixelWidth;
        int height = source.PixelHeight;
        if ((long)width * height >= 1024 * 1024 && height > 1 && Environment.ProcessorCount > 1)
            CopyRgb48InTwoBands(source.BackBuffer, source.BackBufferStride, target, targetStride, width, height);
        else
            CopyRgb48Rows(source.BackBuffer, source.BackBufferStride, target, targetStride, width, 0, height);
        GC.KeepAlive(source);
    }

    // The caller retains the source and keeps the target locked until both bands finish.
    internal static void CopyRgb48InTwoBands(nint source, int sourceStride, nint target, int targetStride, int width, int height)
    {
        int middle = height / 2;
        Parallel.Invoke(new ParallelOptions { MaxDegreeOfParallelism = 2, TaskScheduler = TaskScheduler.Default },
            () => CopyRgb48Rows(source, sourceStride, target, targetStride, width, 0, middle),
            () => CopyRgb48Rows(source, sourceStride, target, targetStride, width, middle, height));
    }

    internal static unsafe void CopyRgb48Rows(nint source, int sourceStride, nint target, int targetStride,
        int width, int firstRow, int rowEnd)
    {
        byte* sourceBase = (byte*)source;
        byte* targetBase = (byte*)target;
        // WIC keeps the high byte of each 16-bit sample. Select and reorder those bytes directly.
        Vector128<byte> firstTwo = Vector128.Create((byte)5, 3, 1, 128, 11, 9, 7, 128, 128, 128, 128, 128, 128, 128, 128, 128);
        Vector128<byte> lastTwo = Vector128.Create((byte)128, 128, 128, 128, 128, 128, 128, 128, 9, 7, 5, 128, 15, 13, 11, 128);
        Vector128<byte> opaque = Vector128.Create(0xFF000000u).AsByte();
        for (int y = firstRow; y < rowEnd; y++)
        {
            byte* from = sourceBase + (long)y * sourceStride;
            uint* to = (uint*)(targetBase + (long)y * targetStride);
            int x = 0;
            if (Ssse3.IsSupported)
            {
                for (; x <= width - 4; x += 4, from += 24)
                {
                    Vector128<byte> low = Ssse3.Shuffle(Sse2.LoadVector128(from), firstTwo);
                    Vector128<byte> high = Ssse3.Shuffle(Sse2.LoadVector128(from + 8), lastTwo);
                    Sse2.Store((byte*)(to + x), Sse2.Or(Sse2.Or(low, high), opaque));
                }
            }
            for (; x < width; x++, from += 6)
                to[x] = 0xFF000000u | (uint)from[1] << 16 | (uint)from[3] << 8 | from[5];
        }
    }

    private static void CopyGray16(WriteableBitmap source, WriteableBitmap target)
    {
        nint sourceBase = source.BackBuffer;
        nint targetBase = target.BackBuffer;
        int sourceStride = source.BackBufferStride;
        int targetStride = target.BackBufferStride;
        int width = source.PixelWidth;
        int height = source.PixelHeight;
        ReadOnlyMemory<uint> colors = Gray16DisplayLookup.Colors;
        if ((long)width * height >= 1024 * 1024 && height > 1 && Environment.ProcessorCount > 1)
        {
            int middle = height / 2;
            Parallel.Invoke(new ParallelOptions { MaxDegreeOfParallelism = 2, TaskScheduler = TaskScheduler.Default },
                () => CopyGray16Rows(sourceBase, sourceStride, targetBase, targetStride, width, 0, middle, colors.Span),
                () => CopyGray16Rows(sourceBase, sourceStride, targetBase, targetStride, width, middle, height, colors.Span));
        }
        else
            CopyGray16Rows(sourceBase, sourceStride, targetBase, targetStride, width, 0, height, colors.Span);
        GC.KeepAlive(source);
    }

    private static unsafe void CopyGray16Rows(nint source, int sourceStride, nint target, int targetStride,
        int width, int firstRow, int rowEnd, ReadOnlySpan<uint> colors)
    {
        // The WIC table has exactly one entry for every possible ushort sample.
        fixed (uint* lookup = colors)
        {
            for (int y = firstRow; y < rowEnd; y++)
            {
                ushort* from = (ushort*)(source + (long)y * sourceStride);
                uint* to = (uint*)(target + (long)y * targetStride);
                for (int x = 0; x < width; x++)
                    to[x] = lookup[from[x]];
            }
        }
    }
}
