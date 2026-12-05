using ColorVision.Algorithms;
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;

namespace ColorVision.ImageEditor.Algorithms
{
    internal readonly record struct BinaryAnalysisMaskSummary(long RoiPixels, long ForegroundPixels, long InvalidPixels);

    /// <summary>Single normalization boundary shared by binary industrial-analysis providers.</summary>
    internal static class BinaryAnalysisMaskBuilder
    {
        public static BinaryAnalysisMaskSummary Build(
            AlgorithmImageBuffer image,
            AlgorithmPixelRoi roi,
            double nominalThreshold,
            bool brightForeground,
            byte[] mask,
            CancellationToken cancellationToken,
            Action<double>? reportProgress = null,
            bool cropToRoi = false)
        {
            ArgumentNullException.ThrowIfNull(image);
            ArgumentNullException.ThrowIfNull(roi);
            ArgumentNullException.ThrowIfNull(mask);
            int maskLeft = cropToRoi ? roi.MinimumX : 0;
            int maskTop = cropToRoi ? roi.MinimumY : 0;
            int width = roi.MaximumXExclusive - roi.MinimumX;
            int height = roi.MaximumYExclusive - roi.MinimumY;
            int maskWidth = cropToRoi ? Math.Max(0, width) : image.Width;
            int maskHeight = cropToRoi ? Math.Max(0, height) : image.Height;
            if (mask.Length != checked(maskWidth * maskHeight))
                throw new ArgumentException("The mask must contain exactly one byte per pixel in its bounds.", nameof(mask));

            long roiPixels = 0;
            long foregroundPixels = 0;
            long invalidPixels = 0;
            int channels = image.Format.Channels();
            int bytesPerChannel = image.Format.BitsPerChannel() / 8;
            int pixelBytes = channels * bytesPerChannel;
            double scale = AlgorithmIntensitySampler.NominalPeak / AlgorithmIntensitySampler.NativePeak(image.Format);
            bool rectangular = !roi.IsEmpty && roi.Geometry.Kind == AlgorithmGeometryKind.Rectangle
                && roi.Contains(roi.MinimumX, roi.MinimumY)
                && roi.Contains(roi.MaximumXExclusive - 1, roi.MaximumYExclusive - 1);
            // Build runs only for the original clipped bounds. A caller-supplied
            // prepared ROI may already restrict membership to different bounds.
            var prepared = !rectangular && roi.CircleScanlines == null && roi.PreparedPolygon == null
                ? roi.WithCircleScanlines(cancellationToken).WithPolygonScanlines(cancellationToken) : null;
            var circleRows = prepared?.CircleScanlines;
            var polygon = prepared?.PreparedPolygon;
            bool gray8 = image.Format == AlgorithmImageFormat.Gray8
                && nominalThreshold is >= 0 and <= byte.MaxValue;
            // Integer-valued Gray8 samples preserve the inclusive comparison at fractional thresholds.
            byte gray8Threshold = gray8
                ? (byte)(brightForeground ? Math.Ceiling(nominalThreshold) : Math.Floor(nominalThreshold))
                : (byte)0;
            bool gray16 = image.Format == AlgorithmImageFormat.Gray16
                && BitConverter.IsLittleEndian && width >= Vector256<byte>.Count
                && nominalThreshold >= 0 && nominalThreshold <= ushort.MaxValue * scale;
            ushort gray16Threshold = gray16 ? FindGray16Threshold(nominalThreshold, brightForeground, scale) : (ushort)0;
            bool bgr48 = image.Format == AlgorithmImageFormat.Bgr48
                && Avx.IsSupported && Ssse3.IsSupported && Sse41.IsSupported;
            for (int y = roi.MinimumY; y < roi.MaximumYExclusive; y++)
            {
                if (((y - roi.MinimumY) & 15) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    reportProgress?.Invoke((y - roi.MinimumY) / (double)height);
                }
                if (width <= 0) continue;
                ReadOnlySpan<byte> row = image.Data.Span[(y * image.Stride)..];
                Span<byte> destination = mask.AsSpan((y - maskTop) * maskWidth, maskWidth);
                if (circleRows != null)
                {
                    var (start, end) = circleRows[y - roi.MinimumY];
                    ThresholdRun(row, destination, start, end, true, y);
                }
                else if (polygon != null)
                {
                    foreach (var (start, end) in polygon.GetRuns(y))
                        ThresholdRun(row, destination, start, end, true, y);
                }
                else ThresholdRun(row, destination, roi.MinimumX, roi.MaximumXExclusive, rectangular, y);
            }
            cancellationToken.ThrowIfCancellationRequested();
            reportProgress?.Invoke(1);
            return new BinaryAnalysisMaskSummary(roiPixels, foregroundPixels, invalidPixels);

            void ThresholdRun(ReadOnlySpan<byte> row, Span<byte> destination, int start, int end, bool inside, int y)
            {
                int count = end - start;
                if (count <= 0) return;
                Span<byte> target = destination.Slice(start - maskLeft, count);
                if (inside && gray8)
                {
                    roiPixels += count;
                    foregroundPixels += ThresholdGray8Row(row.Slice(start, count), target,
                        gray8Threshold, brightForeground);
                    return;
                }
                if (inside && gray16)
                {
                    roiPixels += count;
                    var samples = MemoryMarshal.Cast<byte, ushort>(row.Slice(start * sizeof(ushort), count * sizeof(ushort)));
                    foregroundPixels += ThresholdGray16Row(samples, target,
                        gray16Threshold, brightForeground);
                    return;
                }
                if (inside && bgr48 && count >= 4)
                {
                    roiPixels += count;
                    foregroundPixels += ThresholdBgr48Row(row.Slice(start * pixelBytes, count * pixelBytes),
                        target, nominalThreshold, brightForeground, scale);
                    return;
                }
                int offset = start * pixelBytes;
                for (int x = start; x < end; x++, offset += pixelBytes)
                {
                    if (!inside && !roi.Contains(x, y)) continue;
                    roiPixels++;
                    double intensity = AlgorithmIntensitySampler.ReadLuminanceNominal(row, offset, channels, bytesPerChannel, scale);
                    if (!double.IsFinite(intensity))
                    {
                        invalidPixels++;
                        continue;
                    }
                    bool foreground = brightForeground ? intensity >= nominalThreshold : intensity <= nominalThreshold;
                    if (!foreground) continue;
                    target[x - start] = byte.MaxValue;
                    foregroundPixels++;
                }
            }
        }

        private static readonly (Vector128<byte> First, Vector128<byte> Last) BlueBytes = Bgr48ChannelBytes(0);
        private static readonly (Vector128<byte> First, Vector128<byte> Last) GreenBytes = Bgr48ChannelBytes(2);
        private static readonly (Vector128<byte> First, Vector128<byte> Last) RedBytes = Bgr48ChannelBytes(4);

        private static (Vector128<byte>, Vector128<byte>) Bgr48ChannelBytes(int channelOffset)
        {
            const byte Zero = 0x80;
            Span<byte> first = stackalloc byte[Vector128<byte>.Count];
            Span<byte> last = stackalloc byte[Vector128<byte>.Count];
            first.Fill(Zero);
            last.Fill(Zero);
            for (int pixel = 0; pixel < 4; pixel++)
            {
                int offset = 6 * pixel + channelOffset;
                Span<byte> mask = offset < 16 ? first : last;
                int sourceOffset = offset < 16 ? offset : offset - 8;
                mask[2 * pixel] = (byte)sourceOffset;
                mask[2 * pixel + 1] = (byte)(sourceOffset + 1);
            }
            return (Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(first)),
                Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(last)));
        }

        private static int ThresholdBgr48Row(ReadOnlySpan<byte> source, Span<byte> destination, double threshold,
            bool brightForeground, double scale)
        {
            var blueWeight = Vector256.Create(0.114);
            var greenWeight = Vector256.Create(0.587);
            var redWeight = Vector256.Create(0.299);
            var nominalScale = Vector256.Create(scale);
            var cutoff = Vector256.Create(threshold);
            int foreground = 0;
            int x = 0;
            ref byte input = ref MemoryMarshal.GetReference(source);
            for (; x <= destination.Length - 4; x += 4)
            {
                int offset = x * 6;
                // Two overlapping 16-byte loads cover exactly four packed BGR48 pixels.
                var first = Vector128.LoadUnsafe(ref input, (nuint)offset);
                var last = Vector128.LoadUnsafe(ref input, (nuint)(offset + 8));
                var blue = Decode(first, last, BlueBytes);
                var green = Decode(first, last, GreenBytes);
                var red = Decode(first, last, RedBytes);
                // Match the scalar sampler's double operations and inclusive cutoff.
                var nominal = (blue * blueWeight + green * greenWeight + red * redWeight) * nominalScale;
                uint matches = (brightForeground ? Vector256.GreaterThanOrEqual(nominal, cutoff)
                    : Vector256.LessThanOrEqual(nominal, cutoff)).ExtractMostSignificantBits();
                foreground += BitOperations.PopCount(matches);
                if (matches == 15)
                {
                    destination.Slice(x, 4).Fill(byte.MaxValue);
                    continue;
                }
                while (matches != 0)
                {
                    destination[x + BitOperations.TrailingZeroCount(matches)] = byte.MaxValue;
                    matches &= matches - 1;
                }
            }
            for (; x < destination.Length; x++)
            {
                double nominal = AlgorithmIntensitySampler.ReadLuminanceNominal(source, x * 6, 3, 2, scale);
                if (!(brightForeground ? nominal >= threshold : nominal <= threshold)) continue;
                destination[x] = byte.MaxValue;
                foreground++;
            }
            return foreground;

            static Vector256<double> Decode(Vector128<byte> first, Vector128<byte> last,
                (Vector128<byte> First, Vector128<byte> Last) selectors)
            {
                var samples = (Ssse3.Shuffle(first, selectors.First) | Ssse3.Shuffle(last, selectors.Last)).AsUInt16();
                return Avx.ConvertToVector256Double(Sse41.ConvertToVector128Int32(samples));
            }
        }

        private static ushort FindGray16Threshold(double nominalThreshold, bool brightForeground, double scale)
        {
            // Search using the same multiplication as the scalar sampler, including its rounding at the cut.
            int low = 0;
            int high = ushort.MaxValue + 1;
            while (low < high)
            {
                int middle = (low + high) / 2;
                double intensity = middle * scale;
                if (brightForeground ? intensity < nominalThreshold : intensity <= nominalThreshold)
                    low = middle + 1;
                else
                    high = middle;
            }
            return (ushort)(brightForeground ? low : low - 1);
        }

        private static int ThresholdGray16Row(ReadOnlySpan<ushort> source, Span<byte> destination, ushort threshold, bool brightForeground)
        {
            int foreground = 0;
            int x = 0;
            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<ushort> limits = Vector256.Create(threshold);
                ref ushort input = ref MemoryMarshal.GetReference(source);
                ref byte output = ref MemoryMarshal.GetReference(destination);
                for (; x <= source.Length - Vector256<byte>.Count; x += Vector256<byte>.Count)
                {
                    Vector256<ushort> low = Vector256.LoadUnsafe(ref input, (nuint)x);
                    Vector256<ushort> high = Vector256.LoadUnsafe(ref input, (nuint)(x + Vector256<ushort>.Count));
                    Vector256<byte> matches = brightForeground
                        ? Vector256.Narrow(Vector256.GreaterThanOrEqual(low, limits), Vector256.GreaterThanOrEqual(high, limits))
                        : Vector256.Narrow(Vector256.LessThanOrEqual(low, limits), Vector256.LessThanOrEqual(high, limits));
                    (Vector256.LoadUnsafe(ref output, (nuint)x) | matches).StoreUnsafe(ref output, (nuint)x);
                    foreground += BitOperations.PopCount(matches.ExtractMostSignificantBits());
                }
            }
            for (; x < source.Length; x++)
            {
                ushort pixel = source[x];
                if (!(brightForeground ? pixel >= threshold : pixel <= threshold)) continue;
                destination[x] = byte.MaxValue;
                foreground++;
            }
            return foreground;
        }

        private static int ThresholdGray8Row(ReadOnlySpan<byte> source, Span<byte> destination, byte threshold, bool brightForeground)
        {
            int foreground = 0;
            int x = 0;
            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<byte> limits = Vector256.Create(threshold);
                ref byte input = ref MemoryMarshal.GetReference(source);
                ref byte output = ref MemoryMarshal.GetReference(destination);
                for (; x <= source.Length - Vector256<byte>.Count; x += Vector256<byte>.Count)
                {
                    Vector256<byte> pixels = Vector256.LoadUnsafe(ref input, (nuint)x);
                    Vector256<byte> matches = brightForeground ? Vector256.GreaterThanOrEqual(pixels, limits) : Vector256.LessThanOrEqual(pixels, limits);
                    // As on the scalar path, leave the destination value alone when the pixel does not match.
                    (Vector256.LoadUnsafe(ref output, (nuint)x) | matches).StoreUnsafe(ref output, (nuint)x);
                    foreground += BitOperations.PopCount(matches.ExtractMostSignificantBits());
                }
            }
            for (; x < source.Length; x++)
            {
                byte pixel = source[x];
                if (!(brightForeground ? pixel >= threshold : pixel <= threshold)) continue;
                destination[x] = byte.MaxValue;
                foreground++;
            }
            return foreground;
        }
    }
}
