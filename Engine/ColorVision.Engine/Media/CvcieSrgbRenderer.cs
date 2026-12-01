using ColorVision.Engine.Services.POI;
using ColorVision.FileIO;
using ColorVision.ImageEditor.Presentation;
using System;
using System.Buffers;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.Engine.Media
{
    internal static class CvcieSrgbRenderer
    {
        private const int ChunkSize = 65536;
        private const int LargeImagePixelCount = 1024 * 1024;
        private const int MaxFileWorkers = 16;
        private const int SrgbBucketCount = 1 << 14;
        private const double SrgbLinearCutoff = 0.0031308;
        // D65 XYZ -> linear sRGB, consistent with CieBackgroundRenderer.
        private const double RedX = 3.2404542, RedY = 1.5371385, RedZ = 0.4985314;
        private const double GreenX = -0.9692660, GreenY = 1.8760108, GreenZ = 0.0415560;
        private const double BlueX = 0.0556434, BlueY = 0.2040259, BlueZ = 1.0572252;
        private static readonly int[] SrgbBuckets = BuildSrgbBuckets();

        public static bool Supports(int channels, int bpp) => channels == 3 && (bpp == 32 || bpp == 64);

        public static WriteableBitmap Render(CVCIEFile file, CvcieBrightnessMode brightnessMode, double referenceWhiteLuminance, CancellationToken cancellationToken = default)
            => PrepareMemoryRender(file, brightnessMode, referenceWhiteLuminance, cancellationToken).CreateFrozen(cancellationToken);

        private static RenderPlan PrepareMemoryRender(CVCIEFile file, CvcieBrightnessMode brightnessMode, double referenceWhiteLuminance,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(file);
            cancellationToken.ThrowIfCancellationRequested();
            int pixelCount = ValidateRender(file.Cols, file.Rows, file.Channels, file.Bpp, brightnessMode, referenceWhiteLuminance);
            long expectedLength = GetXyzByteLength(pixelCount, file.Bpp);
            byte[]? data = file.Data;
            if (data == null || data.LongLength != expectedLength)
                throw new InvalidOperationException($"CVCIE XYZ 数据长度不匹配：需要 {expectedLength} 字节，实际 {data?.LongLength ?? 0} 字节。请检查文件是否完整。");

            return PrepareRender(new XyzInput(data, null), file.Cols, file.Rows, file.Bpp, pixelCount,
                brightnessMode, referenceWhiteLuminance, cancellationToken);
        }

        public static WriteableBitmap RenderFile(string filePath, CvcieBrightnessMode brightnessMode, double referenceWhiteLuminance, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using FileStream stream = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using FileRenderPlan prepared = PrepareFileRender(stream, filePath, brightnessMode, referenceWhiteLuminance, cancellationToken);
            return prepared.Plan.CreateFrozen(cancellationToken);
        }

        internal static async Task<WriteableBitmap> RenderFileForDisplayAsync(string filePath, CvcieBrightnessMode brightnessMode,
            double referenceWhiteLuminance, Dispatcher dispatcher, long cacheBudgetBytes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using FileStream stream = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using FileRenderPlan prepared = PrepareFileRender(stream, filePath, brightnessMode, referenceWhiteLuminance, cancellationToken);
            return await prepared.Plan.CreateForDisplayAsync(dispatcher, cacheBudgetBytes, cancellationToken);
        }

        internal static Task<WriteableBitmap> RenderForDisplayAsync(CVCIEFile file, CvcieBrightnessMode brightnessMode,
            double referenceWhiteLuminance, Dispatcher dispatcher, long cacheBudgetBytes, CancellationToken cancellationToken)
            => PrepareMemoryRender(file, brightnessMode, referenceWhiteLuminance, cancellationToken)
                .CreateForDisplayAsync(dispatcher, cacheBudgetBytes, cancellationToken);

        internal static Task<WriteableBitmap> RenderRawForDisplayAsync(RawColorMeasurementSource source, CvcieBrightnessMode brightnessMode,
            double referenceWhiteLuminance, Dispatcher dispatcher, long cacheBudgetBytes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            const int xyzBpp = 32;
            int pixelCount = ValidateRender(source.Width, source.Height, source.Channels, xyzBpp, brightnessMode, referenceWhiteLuminance);
            return PrepareRender(new XyzInput(null, null, source), source.Width, source.Height, xyzBpp, pixelCount,
                brightnessMode, referenceWhiteLuminance, cancellationToken).CreateForDisplayAsync(dispatcher, cacheBudgetBytes, cancellationToken);
        }

        private static FileRenderPlan PrepareFileRender(FileStream stream, string filePath, CvcieBrightnessMode brightnessMode,
            double referenceWhiteLuminance, CancellationToken cancellationToken)
        {
            int offset = CVFileUtil.ReadCIEFileHeader(stream, out CVCIEFile header, maximumChannels: 3);
            using (header)
            {
                if (offset <= 0 || !Supports(header.Channels, header.Bpp))
                    throw new InvalidDataException($"读取 CVCIE 内嵌 XYZ 失败：{filePath}");
                int pixelCount = ValidateRender(header.Cols, header.Rows, header.Channels, header.Bpp, brightnessMode, referenceWhiteLuminance);
                long payloadBytes = GetXyzByteLength(pixelCount, header.Bpp);
                CvcieDiskPixels pixels = CvcieDiskPixels.Locate(stream, header, offset, payloadBytes, requireExactLength: true);
                CvcieDiskPixels.MappedPlane? mapping = pixelCount >= LargeImagePixelCount ? pixels.TryMapFixedVolume(payloadBytes) : null;
                try
                {
                    RenderPlan plan = PrepareRender(new XyzInput(null, pixels, Mapping: mapping), header.Cols, header.Rows, header.Bpp, pixelCount,
                        brightnessMode, referenceWhiteLuminance, cancellationToken);
                    return new FileRenderPlan(plan, mapping);
                }
                catch
                {
                    mapping?.Dispose();
                    throw;
                }
            }
        }

        private static int ValidateRender(int width, int height, int channels, int bpp, CvcieBrightnessMode brightnessMode, double referenceWhiteLuminance)
        {
            if (!Supports(channels, bpp))
                throw new InvalidOperationException("XYZ 真彩显示仅支持三通道的 32 位或 64 位浮点测量数据。");
            if (width <= 0 || height <= 0)
                throw new InvalidOperationException("图像尺寸无效，无法生成 XYZ 真彩显示。");
            if (brightnessMode != CvcieBrightnessMode.Auto && brightnessMode != CvcieBrightnessMode.ReferenceWhite)
                throw new InvalidOperationException("CVCIE 真彩亮度映射模式无效。");
            if (brightnessMode == CvcieBrightnessMode.ReferenceWhite && (!double.IsFinite(referenceWhiteLuminance) || referenceWhiteLuminance <= 0))
                throw new InvalidOperationException("CVCIE 真彩参考白亮度必须为大于 0 的有限数值。");

            try
            {
                int pixelCount = checked(width * height);
                _ = checked(pixelCount * 3); // Bgr24 output must fit an int-sized image buffer.
                return pixelCount;
            }
            catch (OverflowException ex)
            {
                throw new InvalidOperationException("CVCIE 图像尺寸或数据长度过大，无法生成 XYZ 真彩显示。", ex);
            }
        }

        private static long GetXyzByteLength(int pixelCount, int bpp) => (long)pixelCount * (bpp / 8) * 3;

        private static RenderPlan PrepareRender(XyzInput input, int width, int height, int bpp, int pixelCount,
            CvcieBrightnessMode brightnessMode, double referenceWhiteLuminance, CancellationToken cancellationToken)
        {
            // One divisor for the whole image preserves the relative XYZ/linear RGB values.
            // Measured XYZ already includes calibration: exposure and gain are not applied here.
            Action<IntPtr, int> writePixels = bpp == 32
                ? PreparePixelWriter<float>(input, width, pixelCount, brightnessMode, referenceWhiteLuminance, cancellationToken)
                : PreparePixelWriter<double>(input, width, pixelCount, brightnessMode, referenceWhiteLuminance, cancellationToken);
            return new RenderPlan(width, height, writePixels);
        }

        private static Action<IntPtr, int> PreparePixelWriter<T>(XyzInput input, int width, int pixelCount,
            CvcieBrightnessMode brightnessMode, double referenceWhiteLuminance, CancellationToken cancellationToken)
            where T : unmanaged, IFloatingPointIeee754<T>
        {
            int chunkCount = (pixelCount + ChunkSize - 1) / ChunkSize;
            int workers = Math.Max(1, Environment.ProcessorCount / 2);
            if (input.Data == null) workers = Math.Min(workers, MaxFileWorkers);
            double divisor = referenceWhiteLuminance;
            if (brightnessMode == CvcieBrightnessMode.Auto)
            {
                double[] maxima = new double[chunkCount];
                RunChunks(chunkCount, pixelCount, workers, cancellationToken, chunk =>
                    maxima[chunk] = FindChunkMaximum<T>(input, pixelCount, chunk, cancellationToken));
                double maximum = 0;
                foreach (double value in maxima) maximum = Math.Max(maximum, value);
                divisor = maximum > 0 ? maximum : 1;
            }

            return (buffer, stride) =>
                RunChunks(chunkCount, pixelCount, workers, cancellationToken,
                    chunk => WriteChunk<T>(input, pixelCount, chunk, buffer, width, stride, divisor, cancellationToken));
        }

        // Keep the view open through range discovery and bitmap writes, including dispatcher work.
        private readonly record struct FileRenderPlan(RenderPlan Plan, CvcieDiskPixels.MappedPlane? Mapping) : IDisposable
        {
            public void Dispose() => Mapping?.Dispose();
        }

        private readonly record struct RenderPlan(int Width, int Height, Action<IntPtr, int> WritePixels)
        {
            internal WriteableBitmap CreateFrozen(CancellationToken token)
                => MediaHelper.CreateFrozenDisplayBitmap(Width, Height, PixelFormats.Bgr24, WritePixels, token);

            internal Task<WriteableBitmap> CreateForDisplayAsync(Dispatcher dispatcher, long cacheBudgetBytes, CancellationToken token)
            {
                if (CvRawLayerController.GetDisplayBitmapBytes(Width, Height, PixelFormats.Bgr24.BitsPerPixel) <= cacheBudgetBytes)
                    return Task.FromResult(CreateFrozen(token));

                // Oversized layers cannot be cached. Fill the final editable bitmap on a worker.
                int width = Width;
                int height = Height;
                Action<IntPtr, int> writePixels = WritePixels;
                return dispatcher.InvokeAsync(() => EditableBitmapCopy.CreateAsync(width, height, 96, 96,
                    PixelFormats.Bgr24, null, writePixels, token), DispatcherPriority.Normal, token).Task.Unwrap();
            }
        }

        private static void RunChunks(int chunkCount, int pixelCount, int workers, CancellationToken cancellationToken, Action<int> action)
        {
            if (pixelCount < LargeImagePixelCount || workers == 1)
            {
                for (int chunk = 0; chunk < chunkCount; chunk++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    action(chunk);
                }
                return;
            }

            try
            {
                // Bound CPU usage and keep cancellation responsive between small chunks.
                Parallel.For(0, chunkCount, new ParallelOptions
                {
                    CancellationToken = cancellationToken,
                    MaxDegreeOfParallelism = workers,
                }, action);
            }
            catch (AggregateException ex)
            {
                // Preserve the same readable validation error as the sequential path.
                ExceptionDispatchInfo.Capture(ex.Flatten().InnerExceptions[0]).Throw();
                throw;
            }
        }

        private static double FindChunkMaximum<T>(XyzInput input, int pixelCount, int chunk, CancellationToken token)
            where T : unmanaged, IFloatingPointIeee754<T>
        {
            int start = chunk * ChunkSize;
            using var planes = new XyzChunk<T>(input, pixelCount, start, token);
            int index = 0;
            double maximum = 0;
            if (Avx.IsSupported && planes.X.Length >= 64)
                maximum = ScanVectorMaximum(planes.X, planes.Y, planes.Z, out index);
            for (; index < planes.X.Length; index++)
            {
                var (red, green, blue) = ToLinearRgb(planes.X[index], planes.Y[index], planes.Z[index], start + index);
                maximum = Math.Max(maximum, Math.Max(red, Math.Max(green, blue)));
            }
            return maximum;
        }

        private static double ScanVectorMaximum<T>(ReadOnlySpan<T> samplesX, ReadOnlySpan<T> samplesY, ReadOnlySpan<T> samplesZ, out int index)
            where T : unmanaged
        {
            ref T firstX = ref MemoryMarshal.GetReference(samplesX);
            ref T firstY = ref MemoryMarshal.GetReference(samplesY);
            ref T firstZ = ref MemoryMarshal.GetReference(samplesZ);
            Vector256<double> maximum = Vector256<double>.Zero;
            Vector256<double> finiteLimit = Vector256.Create(double.MaxValue);
            int lanes = Vector256<double>.Count;
            for (index = 0; index <= samplesX.Length - lanes; index += lanes)
            {
                // Let the scalar scan identify the first invalid pixel in this block.
                if (!TryReadLinearRgbVector(ref firstX, ref firstY, ref firstZ, index, finiteLimit,
                    out Vector256<double> red, out Vector256<double> green, out Vector256<double> blue)) break;
                maximum = Avx.Max(maximum, Avx.Max(red, Avx.Max(green, blue)));
            }

            double result = 0;
            for (int lane = 0; lane < lanes; lane++)
                result = Math.Max(result, maximum.GetElement(lane));
            return result;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadLinearRgbVector<T>(ref T firstX, ref T firstY, ref T firstZ, int index,
            Vector256<double> finiteLimit, out Vector256<double> red, out Vector256<double> green, out Vector256<double> blue)
            where T : unmanaged
        {
            Vector256<double> x = LoadDoubleVector(ref firstX, index);
            Vector256<double> y = LoadDoubleVector(ref firstY, index);
            Vector256<double> z = LoadDoubleVector(ref firstZ, index);
            if (!AllFinite(x, y, z, finiteLimit))
            {
                red = green = blue = default;
                return false;
            }

            red = RedX * x - RedY * y - RedZ * z;
            green = GreenX * x + GreenY * y + GreenZ * z;
            blue = BlueX * x - BlueY * y + BlueZ * z;
            // Finite float samples cannot overflow these double-precision products.
            return typeof(T) != typeof(double) || AllFinite(red, green, blue, finiteLimit);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<double> LoadDoubleVector<T>(ref T first, int index) where T : unmanaged
            => typeof(T) == typeof(float)
                ? Avx.ConvertToVector256Double(Vector128.LoadUnsafe(ref Unsafe.As<T, float>(ref first), (nuint)index))
                : Vector256.LoadUnsafe(ref Unsafe.As<T, double>(ref first), (nuint)index);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool AllFinite(Vector256<double> first, Vector256<double> second,
            Vector256<double> third, Vector256<double> limit)
        {
            Vector256<double> finite = Vector256.LessThanOrEqual(Vector256.Abs(first), limit)
                & Vector256.LessThanOrEqual(Vector256.Abs(second), limit)
                & Vector256.LessThanOrEqual(Vector256.Abs(third), limit);
            return finite.ExtractMostSignificantBits() == 0b1111;
        }

        private static unsafe void WriteChunk<T>(XyzInput input, int pixelCount, int chunk, IntPtr buffer, int width, int stride, double divisor, CancellationToken token)
            where T : unmanaged, IFloatingPointIeee754<T>
        {
            int start = chunk * ChunkSize;
            using var planes = new XyzChunk<T>(input, pixelCount, start, token);
            int end = start + planes.X.Length;
            ref T firstX = ref MemoryMarshal.GetReference(planes.X);
            ref T firstY = ref MemoryMarshal.GetReference(planes.Y);
            ref T firstZ = ref MemoryMarshal.GetReference(planes.Z);
            bool useVectors = Avx.IsSupported && width >= 64;
            Vector256<double> divisorVector = Vector256.Create(divisor);
            Vector256<double> finiteLimit = Vector256.Create(double.MaxValue);
            fixed (int* buckets = SrgbBuckets)
            {
                for (int index = start; index < end;)
                {
                    int row = Math.DivRem(index, width, out int column);
                    int count = Math.Min(width - column, end - index);
                    Span<byte> pixels = new((byte*)buffer + (long)row * stride + column * 3, count * 3);
                    int x = 0;
                    if (useVectors)
                    {
                        int lanes = Vector256<double>.Count;
                        for (; x <= count - lanes; x += lanes)
                        {
                            int local = index + x - start;
                            if (!TryReadLinearRgbVector(ref firstX, ref firstY, ref firstZ, local, finiteLimit,
                                out Vector256<double> red, out Vector256<double> green, out Vector256<double> blue)) break;
                            WriteVectorPixels(pixels[(x * 3)..], blue / divisorVector, green / divisorVector, red / divisorVector, buckets);
                        }
                    }
                    for (; x < count; x++)
                    {
                        int local = index + x - start;
                        var (red, green, blue) = ToLinearRgb(planes.X[local], planes.Y[local], planes.Z[local], index + x);
                        int offset = x * 3;
                        pixels[offset] = EncodeSrgb(blue / divisor);
                        pixels[offset + 1] = EncodeSrgb(green / divisor);
                        pixels[offset + 2] = EncodeSrgb(red / divisor);
                    }
                    index += count;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void WriteVectorPixels(Span<byte> pixels, Vector256<double> blue, Vector256<double> green,
            Vector256<double> red, int* buckets)
        {
            if (Avx2.IsSupported && Ssse3.IsSupported)
            {
                var encodedBlue = ReadSrgbBuckets(blue, buckets);
                var encodedGreen = ReadSrgbBuckets(green, buckets);
                var encodedRed = ReadSrgbBuckets(red, buckets);
                // Negative entries mark buckets that still need exact sRGB quantization.
                if (Sse.MoveMask((encodedBlue | encodedGreen | encodedRed).AsSingle()) == 0)
                {
                    var components = encodedBlue | Sse2.ShiftLeftLogical(encodedGreen, 8) | Sse2.ShiftLeftLogical(encodedRed, 16);
                    var packed = Ssse3.Shuffle(components.AsByte(), Vector128.Create(
                        (byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80));
                    ref byte first = ref MemoryMarshal.GetReference(pixels);
                    Unsafe.WriteUnaligned(ref first, packed.AsUInt64().GetElement(0));
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref first, 8), packed.AsUInt32().GetElement(2));
                    return;
                }
            }

            for (int lane = 0; lane < Vector256<double>.Count; lane++)
            {
                int offset = lane * 3;
                pixels[offset] = EncodeSrgb(blue.GetElement(lane));
                pixels[offset + 1] = EncodeSrgb(green.GetElement(lane));
                pixels[offset + 2] = EncodeSrgb(red.GetElement(lane));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe Vector128<int> ReadSrgbBuckets(Vector256<double> linear, int* buckets)
        {
            var bounded = Avx.Min(Avx.Max(linear, Vector256<double>.Zero), Vector256.Create(1.0));
            var indices = Avx.ConvertToVector128Int32WithTruncation(bounded * Vector256.Create((double)SrgbBucketCount));
            return Avx2.GatherVector128(buckets, indices, sizeof(int));
        }

        private readonly record struct XyzInput(byte[]? Data, CvcieDiskPixels? File,
            RawColorMeasurementSource? Raw = null, CvcieDiskPixels.MappedPlane? Mapping = null);

        private readonly ref struct XyzChunk<T> where T : unmanaged
        {
            private readonly CvcieDiskPixels.Chunk<T> _rented;
            private readonly T[]? _rawSamples;
            public ReadOnlySpan<T> X { get; }
            public ReadOnlySpan<T> Y { get; }
            public ReadOnlySpan<T> Z { get; }

            public XyzChunk(XyzInput input, int pixelCount, int start, CancellationToken token)
            {
                int count = Math.Min(ChunkSize, pixelCount - start);
                if (input.Data is byte[] data)
                {
                    ReadOnlySpan<T> planes = MemoryMarshal.Cast<byte, T>(data);
                    X = planes.Slice(start, count);
                    Y = planes.Slice(pixelCount + start, count);
                    Z = planes.Slice(2 * pixelCount + start, count);
                    return;
                }

                if (input.Mapping is { } mapping)
                {
                    X = mapping.GetSamples<T>(start, count);
                    Y = mapping.GetSamples<T>(pixelCount + start, count);
                    Z = mapping.GetSamples<T>(2 * pixelCount + start, count);
                    return;
                }

                if (input.Raw is { } raw)
                {
                    T[] rented = ArrayPool<T>.Shared.Rent(count * 3);
                    try
                    {
                        Span<T> samples = rented.AsSpan(0, count * 3);
                        // RAW calibration always produces float XYZ, one bounded block at a time.
                        raw.ReadXyzChunk(start, MemoryMarshal.Cast<T, float>(samples), token);
                        _rawSamples = rented;
                        X = samples[..count];
                        Y = samples.Slice(count, count);
                        Z = samples.Slice(2 * count, count);
                    }
                    catch
                    {
                        ArrayPool<T>.Shared.Return(rented);
                        throw;
                    }
                    return;
                }

                _rented = new CvcieDiskPixels.Chunk<T>(input.File!.Value, pixelCount, 3, start, count, token);
                ReadOnlySpan<T> block = _rented.Samples;
                X = block[..count];
                Y = block.Slice(count, count);
                Z = block.Slice(2 * count, count);
            }

            public void Dispose()
            {
                _rented.Dispose();
                if (_rawSamples != null) ArrayPool<T>.Shared.Return(_rawSamples);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static (double Red, double Green, double Blue) ToLinearRgb<T>(T sampleX, T sampleY, T sampleZ, int pixelIndex)
            where T : unmanaged, IFloatingPointIeee754<T>
        {
            double x = double.CreateChecked(sampleX);
            double y = double.CreateChecked(sampleY);
            double z = double.CreateChecked(sampleZ);
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
                throw new InvalidOperationException($"CVCIE 第 {pixelIndex + 1} 个像素的 XYZ 包含 NaN 或无穷值，无法生成真彩显示。请检查校正结果和文件数据。");

            double red = RedX * x - RedY * y - RedZ * z;
            double green = GreenX * x + GreenY * y + GreenZ * z;
            double blue = BlueX * x - BlueY * y + BlueZ * z;
            if (!double.IsFinite(red) || !double.IsFinite(green) || !double.IsFinite(blue))
                throw new InvalidOperationException($"CVCIE 第 {pixelIndex + 1} 个像素的 XYZ 数值超出真彩转换范围。请检查校正结果和文件数据。");
            return (red, green, blue);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte EncodeSrgb(double linear)
        {
            double clamped = Math.Clamp(linear, 0, 1);
            int code = SrgbBuckets[(int)(clamped * SrgbBucketCount)];
            return code >= 0 ? (byte)code : QuantizeSrgb(clamped);
        }

        private static int[] BuildSrgbBuckets()
        {
            var buckets = new int[SrgbBucketCount + 1];
            int cutoffBucket = (int)(SrgbLinearCutoff * SrgbBucketCount);
            byte lower = QuantizeSrgb(0);
            for (int bucket = 0; bucket < SrgbBucketCount; bucket++)
            {
                // The power-of-two scale gives exact bucket edges. Keep the original transfer
                // function when the endpoints round differently or the bucket crosses the cutoff.
                byte upper = QuantizeSrgb((double)(bucket + 1) / SrgbBucketCount);
                buckets[bucket] = bucket != cutoffBucket && lower == upper ? lower : -1;
                lower = upper;
            }
            buckets[SrgbBucketCount] = byte.MaxValue;
            return buckets;
        }

        private static byte QuantizeSrgb(double clamped)
        {
            double encoded = clamped <= SrgbLinearCutoff ? 12.92 * clamped : 1.055 * Math.Pow(clamped, 1 / 2.4) - 0.055;
            return (byte)Math.Round(Math.Clamp(encoded, 0, 1) * 255);
        }
    }
}
