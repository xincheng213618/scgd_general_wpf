using ColorVision.Algorithms;
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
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
            Action<double>? reportProgress = null)
        {
            ArgumentNullException.ThrowIfNull(image);
            ArgumentNullException.ThrowIfNull(roi);
            ArgumentNullException.ThrowIfNull(mask);
            if (mask.Length != checked(image.Width * image.Height))
                throw new ArgumentException("The mask must contain exactly one byte per source pixel.", nameof(mask));

            long roiPixels = 0;
            long foregroundPixels = 0;
            long invalidPixels = 0;
            int channels = image.Format.Channels();
            int bytesPerChannel = image.Format.BitsPerChannel() / 8;
            int pixelBytes = channels * bytesPerChannel;
            double scale = AlgorithmIntensitySampler.NominalPeak / AlgorithmIntensitySampler.NativePeak(image.Format);
            int width = roi.MaximumXExclusive - roi.MinimumX;
            int height = Math.Max(1, roi.MaximumYExclusive - roi.MinimumY);
            bool rectangular = !roi.IsEmpty && roi.Geometry.Kind == AlgorithmGeometryKind.Rectangle
                && roi.Contains(roi.MinimumX, roi.MinimumY)
                && roi.Contains(roi.MaximumXExclusive - 1, roi.MaximumYExclusive - 1);
            bool gray8Rectangle = rectangular && image.Format == AlgorithmImageFormat.Gray8
                && nominalThreshold is >= 0 and <= byte.MaxValue;
            // Integer-valued Gray8 samples preserve the inclusive comparison at fractional thresholds.
            byte gray8Threshold = gray8Rectangle
                ? (byte)(brightForeground ? Math.Ceiling(nominalThreshold) : Math.Floor(nominalThreshold))
                : (byte)0;
            for (int y = roi.MinimumY; y < roi.MaximumYExclusive; y++)
            {
                if (((y - roi.MinimumY) & 15) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    reportProgress?.Invoke((y - roi.MinimumY) / (double)height);
                }
                if (width <= 0) continue;
                ReadOnlySpan<byte> row = image.Data.Span[(y * image.Stride)..];
                Span<byte> destination = mask.AsSpan(y * image.Width, image.Width);
                if (gray8Rectangle)
                {
                    roiPixels += width;
                    foregroundPixels += ThresholdGray8Row(row.Slice(roi.MinimumX, width), destination.Slice(roi.MinimumX, width),
                        gray8Threshold, brightForeground);
                    continue;
                }

                int offset = roi.MinimumX * pixelBytes;
                for (int x = roi.MinimumX; x < roi.MaximumXExclusive; x++, offset += pixelBytes)
                {
                    if (!rectangular && !roi.Contains(x, y)) continue;
                    roiPixels++;
                    double intensity = AlgorithmIntensitySampler.ReadLuminanceNominal(row, offset, channels, bytesPerChannel, scale);
                    if (!double.IsFinite(intensity))
                    {
                        invalidPixels++;
                        continue;
                    }
                    bool foreground = brightForeground ? intensity >= nominalThreshold : intensity <= nominalThreshold;
                    if (!foreground) continue;
                    destination[x] = byte.MaxValue;
                    foregroundPixels++;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            reportProgress?.Invoke(1);
            return new BinaryAnalysisMaskSummary(roiPixels, foregroundPixels, invalidPixels);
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
