using ColorVision.Core;
using ColorVision.ImageEditor.Presentation;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.Output
{
    internal sealed class SnapshotImageBufferLease : IDisposable
    {
        private const int ParallelConversionMinimumBytes = 128 * 1024 * 1024;
        private static readonly log4net.ILog log = log4net.LogManager.GetLogger(typeof(SnapshotImageBufferLease));
        private static readonly Lazy<bool> MatchesHalfRgb48Scaler = new(ValidateHalfRgb48Scaler);

        private readonly SnapshotImageBufferPool owner;
        private readonly PixelFormat format;
        private readonly Color[]? paletteColors;
        private readonly int generation;
        private HImage? image;
        private int disposed;

        internal SnapshotImageBufferLease(
            SnapshotImageBufferPool owner,
            HImage image,
            PixelFormat format,
            Color[]? paletteColors,
            int generation)
        {
            this.owner = owner;
            this.image = image;
            this.format = format;
            this.paletteColors = paletteColors;
            this.generation = generation;
        }

        internal HImage Image => image ?? throw new ObjectDisposedException(nameof(SnapshotImageBufferLease));

        internal BitmapSource ToFrozenBitmap(double dpiX, double dpiY)
        {
            HImage buffer = Image;
            BitmapPalette? palette = paletteColors == null ? null : new BitmapPalette(paletteColors);
            int bytesPerRow = GetPackedRowBytes(buffer.cols, format.BitsPerPixel);
            if (buffer.stride < bytesPerRow)
                throw new InvalidOperationException("Snapshot image buffer stride is invalid.");

            int bufferSize = checked(buffer.stride * buffer.rows);
            BitmapSource bitmap;
            if (format.BitsPerPixel % 8 == 0)
            {
                // This factory copies the leased pixels into independently owned WIC storage.
                bitmap = BitmapSource.Create(buffer.cols, buffer.rows, dpiX, dpiY, format, palette,
                    buffer.pData, bufferSize, buffer.stride);
            }
            else
            {
                // Preserve WritePixels handling of unused bits at the ends of packed rows.
                WriteableBitmap packed = new(buffer.cols, buffer.rows, dpiX, dpiY, format, palette);
                if (packed.BackBufferStride < bytesPerRow)
                    throw new InvalidOperationException("Snapshot image buffer stride is invalid.");
                packed.WritePixels(new Int32Rect(0, 0, buffer.cols, buffer.rows), buffer.pData, bufferSize, buffer.stride);
                bitmap = packed;
            }
            bitmap.Freeze();
            GC.KeepAlive(this);
            return bitmap;
        }

        internal BitmapSource? TryCreateOpaqueRgb48Bitmap(int width, int height, double dpiX, double dpiY, bool freezeForEncoding)
        {
            HImage buffer = Image;
            if (format != PixelFormats.Rgb48 || !Ssse3.IsSupported || Environment.ProcessorCount < 2
                || buffer.cols != width || buffer.rows != height || buffer.stride < width * 6L
                || (long)buffer.stride * height < ParallelConversionMinimumBytes
                || width * 4L * height > int.MaxValue)
                return null;

            try
            {
                WriteableBitmap? scratch = SnapshotStaWorker.TakeOpaqueBackground(width, height, dpiX, dpiY);
                WriteableBitmap bitmap = scratch ?? new(width, height, dpiX, dpiY, PixelFormats.Pbgra32, null);
                bitmap.Lock();
                try
                {
                    nint target = bitmap.BackBuffer;
                    int targetStride = bitmap.BackBufferStride;
                    ImageRenderProxy.CopyRgb48InTwoBands(buffer.pData, buffer.stride, target, targetStride, width, height);
                    bitmap.AddDirtyRect(new Int32Rect(0, 0, width, height));
                }
                finally { bitmap.Unlock(); }
                if (scratch == null || freezeForEncoding)
                    bitmap.Freeze();
                return bitmap;
            }
            catch (Exception ex) when (ex is OutOfMemoryException or COMException or ArgumentException)
            {
                log.Warn("Unable to prepare the opaque RGB48 snapshot. Falling back to the original pixels.", ex);
                return null;
            }
            finally { GC.KeepAlive(this); }
        }

        internal BitmapSource? TryCreateHalfRgb48Bitmap(int width, int height)
        {
            HImage buffer = Image;
            if (format != PixelFormats.Rgb48 || buffer.cols != width || buffer.rows != height
                || buffer.stride < width * 6L || (long)buffer.stride * height < ParallelConversionMinimumBytes
                || ((width | height) & 1) != 0 || Environment.ProcessorCount < 2)
                return null;

            try
            {
                if (!MatchesHalfRgb48Scaler.Value)
                    return null;

                // WIC reduces RGB48 to its high bytes before the exact 2:1 Fant scale.
                int outputWidth = width / 2;
                int outputHeight = height / 2;
                WriteableBitmap half = new(outputWidth, outputHeight, 96, 96, PixelFormats.Pbgra32, null);
                half.Lock();
                try
                {
                    nint target = half.BackBuffer;
                    int targetStride = half.BackBufferStride;
                    int middle = outputHeight / 2;
                    Parallel.Invoke(new ParallelOptions { MaxDegreeOfParallelism = 2, TaskScheduler = TaskScheduler.Default },
                        () => CopyHalfRgb48Rows(buffer.pData, buffer.stride, target, targetStride, outputWidth, 0, middle),
                        () => CopyHalfRgb48Rows(buffer.pData, buffer.stride, target, targetStride, outputWidth, middle, outputHeight));
                    half.AddDirtyRect(new Int32Rect(0, 0, outputWidth, outputHeight));
                }
                finally { half.Unlock(); }
                half.Freeze();
                return half;
            }
            catch (Exception ex) when (ex is OutOfMemoryException or COMException or ArgumentException or NotSupportedException)
            {
                log.Warn("Unable to scale the packed RGB48 snapshot. Falling back to the original pixels.", ex);
                return null;
            }
            finally { GC.KeepAlive(this); }
        }

        private static unsafe bool ValidateHalfRgb48Scaler()
        {
            try
            {
                const int width = 514, height = 8;
                byte[] packed = new byte[width * height * 6];
                new Random(359).NextBytes(packed);
                BitmapSource original = BitmapSource.Create(width, height, 96, 96, PixelFormats.Rgb48, null, packed, width * 6);
                BitmapSource reference = new TransformedBitmap(original, new ScaleTransform(0.5, 0.5));
                if (reference.Format != PixelFormats.Pbgra32 || reference.PixelWidth != width / 2 || reference.PixelHeight != height / 2)
                    return false;

                byte[] expected = new byte[width * height];
                byte[] actual = new byte[expected.Length];
                reference.CopyPixels(expected, width * 2, 0);
                fixed (byte* input = packed, output = actual)
                    CopyHalfRgb48Rows((nint)input, width * 6, (nint)output, width * 2, width / 2, 0, height / 2);
                return expected.AsSpan().SequenceEqual(actual);
            }
            catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException
                or NotSupportedException or NotImplementedException or OutOfMemoryException)
            {
                return false;
            }
        }

        internal static unsafe void CopyHalfRgb48Rows(nint source, int sourceStride, nint target, int targetStride,
            int width, int firstRow, int endRow)
        {
            var firstPair = Vector128.Create((byte)5, 11, 3, 9, 1, 7, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128);
            var lastPair = Vector128.Create((byte)128, 128, 128, 128, 128, 128, 128, 128, 9, 15, 7, 13, 5, 11, 128, 128);
            var ones = Vector128.Create((sbyte)1);
            var round = Vector128.Create((short)2);
            var opaque = Vector128.Create(0xFF000000u).AsByte();
            for (int y = firstRow; y < endRow; y++)
            {
                byte* top = (byte*)source + 2L * y * sourceStride;
                byte* bottom = top + sourceStride;
                uint* output = (uint*)((byte*)target + (long)y * targetStride);
                int x = 0;
                if (Ssse3.IsSupported)
                {
                    for (; x <= width - 2; x += 2, top += 24, bottom += 24)
                    {
                        // Two destination pixels use exactly 24 bytes from each source row.
                        // Shuffle the high color bytes into adjacent pairs before summing them.
                        var topPairs = Ssse3.Shuffle(Sse2.LoadVector128(top), firstPair)
                            | Ssse3.Shuffle(Sse2.LoadVector128(top + 8), lastPair);
                        var bottomPairs = Ssse3.Shuffle(Sse2.LoadVector128(bottom), firstPair)
                            | Ssse3.Shuffle(Sse2.LoadVector128(bottom + 8), lastPair);
                        var sum = Ssse3.MultiplyAddAdjacent(topPairs, ones) + Ssse3.MultiplyAddAdjacent(bottomPairs, ones) + round;
                        var average = Sse2.ShiftRightLogical(sum.AsUInt16(), 2).AsInt16();
                        var packed = Sse2.PackUnsignedSaturate(average, Vector128<short>.Zero) | opaque;
                        Unsafe.WriteUnaligned(output + x, packed.AsUInt64().GetElement(0));
                    }
                }
                for (; x < width; x++, top += 12, bottom += 12)
                {
                    uint b = (uint)(top[5] + top[11] + bottom[5] + bottom[11] + 2) >> 2;
                    uint g = (uint)(top[3] + top[9] + bottom[3] + bottom[9] + 2) >> 2;
                    uint r = (uint)(top[1] + top[7] + bottom[1] + bottom[7] + 2) >> 2;
                    output[x] = 0xFF000000u | (r << 16) | (g << 8) | b;
                }
            }
        }

        private static int GetPackedRowBytes(int width, int bitsPerPixel)
        {
            return checked((width * bitsPerPixel + 7) / 8);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            HImage? buffer = image;
            image = null;
            if (buffer.HasValue)
                owner.Return(buffer.Value, format, generation);
            GC.SuppressFinalize(this);
        }

        ~SnapshotImageBufferLease() => Dispose();
    }

    internal sealed class SnapshotImageBufferPool : IDisposable
    {
        private const int ParallelCopyMinimumBytes = 128 * 1024 * 1024;
        private static long nextId;
        private readonly object sync = new();
        private HImage? cachedImage;
        private PixelFormat cachedFormat;
        private int generation;
        private long activeBytes;
        private long pendingReleaseBytes;
        private int activeCount;
        private long hitCount;
        private bool isClosed;
        private string sourceName = string.Empty;

        internal long Id { get; }

        internal SnapshotImageBufferPool()
        {
            Id = Interlocked.Increment(ref nextId);
            SnapshotBufferCache.Register(this);
        }

        internal void SetSourceName(string value)
        {
            lock (sync) sourceName = value;
        }

        internal SnapshotBufferCacheEntry GetSnapshot()
        {
            lock (sync)
                return new(Id, sourceName, cachedImage.HasValue ? GetBytes(cachedImage.Value) : 0, activeBytes,
                    pendingReleaseBytes, activeCount, hitCount, cachedImage?.cols ?? 0, cachedImage?.rows ?? 0,
                    cachedImage.HasValue ? cachedFormat.ToString() : string.Empty, isClosed);
        }

        internal SnapshotImageBufferLease Capture(WriteableBitmap source)
        {
            HImage? buffer = null;
            Color[]? paletteColors = source.Palette == null ? null : [.. source.Palette.Colors];
            int leaseGeneration;
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(isClosed, this);
                if (cachedImage.HasValue && IsCompatible(cachedImage.Value, cachedFormat, source))
                {
                    buffer = cachedImage;
                    cachedImage = null;
                    hitCount++;
                }
                else if (cachedImage.HasValue)
                {
                    HImage staleImage = cachedImage.Value;
                    cachedImage = null;
                    staleImage.Dispose();
                }
                buffer ??= AllocateBuffer(source);
                activeBytes += GetBytes(buffer.Value);
                activeCount++;
                leaseGeneration = generation;
            }

            HImage image = buffer.Value;
            try
            {
                CopyToBuffer(source, image);
                return new SnapshotImageBufferLease(
                    this,
                    image,
                    source.Format,
                    paletteColors,
                    leaseGeneration);
            }
            catch
            {
                Return(image, source.Format, leaseGeneration, reusable: false);
                throw;
            }
        }

        internal void Return(HImage image, PixelFormat format, int leaseGeneration, bool reusable = true)
        {
            lock (sync)
            {
                activeBytes -= GetBytes(image);
                activeCount--;
                if (leaseGeneration != generation) pendingReleaseBytes -= GetBytes(image);
                if (reusable && !isClosed && leaseGeneration == generation && !cachedImage.HasValue)
                {
                    cachedImage = image;
                    cachedFormat = format;
                    return;
                }
            }
            image.Dispose();
        }

        internal SnapshotBufferReleaseResult Release()
        {
            lock (sync)
            {
                return ReleaseCore();
            }
        }

        private SnapshotBufferReleaseResult ReleaseCore()
        {
            generation++;
            pendingReleaseBytes = activeBytes;
            long released = cachedImage.HasValue ? GetBytes(cachedImage.Value) : 0;
            if (cachedImage.HasValue)
            {
                HImage value = cachedImage.Value;
                cachedImage = null;
                value.Dispose();
            }
            return new(released, pendingReleaseBytes);
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (isClosed) return;
                isClosed = true;
                ReleaseCore();
            }
            GC.SuppressFinalize(this);
        }

        ~SnapshotImageBufferPool() => Dispose();

        private static long GetBytes(HImage image) => (long)image.stride * image.rows;

        private static bool IsCompatible(HImage image, PixelFormat format, WriteableBitmap source)
        {
            return image.rows == source.PixelHeight
                && image.cols == source.PixelWidth
                && image.stride == GetPackedRowBytes(source.PixelWidth, source.Format.BitsPerPixel)
                && format.Equals(source.Format);
        }

        private static HImage AllocateBuffer(WriteableBitmap source)
        {
            int stride = GetPackedRowBytes(source.PixelWidth, source.Format.BitsPerPixel);
            int length = checked(stride * source.PixelHeight);
            return new HImage
            {
                rows = source.PixelHeight,
                cols = source.PixelWidth,
                channels = 1,
                depth = 8,
                stride = stride,
                pData = Marshal.AllocCoTaskMem(length),
            };
        }

        private static void CopyToBuffer(WriteableBitmap source, HImage image)
        {
            int bytesPerRow = GetPackedRowBytes(source.PixelWidth, source.Format.BitsPerPixel);
            if (source.BackBufferStride < bytesPerRow || image.stride < bytesPerRow)
                throw new InvalidOperationException("Snapshot image buffer stride is invalid.");

            int bufferSize = checked(image.stride * image.rows);
            if (!TryCopyLargeRgb48(source, image, bufferSize))
                source.CopyPixels(Int32Rect.Empty, image.pData, bufferSize, image.stride);
        }

        private static unsafe bool TryCopyLargeRgb48(WriteableBitmap source, HImage image, int bufferSize)
        {
            if (bufferSize < ParallelCopyMinimumBytes || Environment.ProcessorCount < 2 || source.IsFrozen
                || source.Format != PixelFormats.Rgb48 || source.BackBufferStride != image.stride
                || !source.TryLock(new Duration(TimeSpan.Zero)))
                return false;

            try
            {
                // Keep the read-only back buffer locked until both copies finish.
                nint pixels = source.BackBuffer;
                nint target = image.pData;
                int first = bufferSize / 2;
                int second = bufferSize - first;
                Parallel.Invoke(new ParallelOptions { MaxDegreeOfParallelism = 2, TaskScheduler = TaskScheduler.Default },
                    () => Buffer.MemoryCopy(pixels.ToPointer(), target.ToPointer(), first, first),
                    () => Buffer.MemoryCopy((pixels + first).ToPointer(), (target + first).ToPointer(), second, second));
                return true;
            }
            finally { source.Unlock(); }
        }

        private static int GetPackedRowBytes(int width, int bitsPerPixel)
        {
            return checked((width * bitsPerPixel + 7) / 8);
        }
    }

}
