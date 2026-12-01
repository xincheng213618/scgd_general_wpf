#pragma warning disable OCVS002
using ColorVision.Core;
using OpenCvSharp.WpfExtensions;
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Conoscope.Core
{
    public sealed class ConoscopePseudoColorRenderResult
    {
        public ConoscopePseudoColorRenderResult(WriteableBitmap bitmap, ExportChannel channel, double minValue, double maxValue)
        {
            Bitmap = bitmap;
            Channel = channel;
            MinValue = minValue;
            MaxValue = maxValue;
        }

        public WriteableBitmap Bitmap { get; }
        public ExportChannel Channel { get; }
        public double MinValue { get; }
        public double MaxValue { get; }
    }

    public static class ConoscopePseudoColorRenderer
    {
        private const double ContrastDisplayUpperPercentile = 0.995;
        private const int MaximumPercentileSamples = 1_000_000;

        public static ConoscopePseudoColorRenderResult Render(
            OpenCvSharp.Mat xMat,
            OpenCvSharp.Mat yMat,
            OpenCvSharp.Mat zMat,
            ExportChannel channel,
            ColormapTypes colormap,
            Func<OpenCvSharp.Mat> createColorDifferenceMat,
            Func<OpenCvSharp.Mat> createContrastMat,
            bool usePseudoColor,
            OpenCvSharp.Mat? rangeMask = null,
            OpenCvSharp.Mat? rangeOutsideMask = null)
        {
            return Render(
                xMat,
                yMat,
                zMat,
                channel,
                colormap,
                createColorDifferenceMat,
                createContrastMat,
                usePseudoColor,
                rangeMask,
                rangeOutsideMask,
                null);
        }

        internal static ConoscopePseudoColorRenderResult Render(
            OpenCvSharp.Mat xMat,
            OpenCvSharp.Mat yMat,
            OpenCvSharp.Mat zMat,
            ExportChannel channel,
            ColormapTypes colormap,
            Func<OpenCvSharp.Mat> createColorDifferenceMat,
            Func<OpenCvSharp.Mat> createContrastMat,
            bool usePseudoColor,
            OpenCvSharp.Mat? rangeMask,
            OpenCvSharp.Mat? rangeOutsideMask,
            ConoscopeHorizontalVerticalProjection? horizontalVerticalProjection)
        {
            OpenCvSharp.Mat channelMat = GetDisplayChannelMat(xMat, yMat, zMat, channel, createColorDifferenceMat, createContrastMat, out bool ownsChannelMat);
            try
            {
                using OpenCvSharp.Mat gray8 = new OpenCvSharp.Mat();
                OpenCvSharp.Mat? effectiveRangeMask = IsUsableMask(rangeMask, channelMat) ? rangeMask : null;
                OpenCvSharp.Mat? effectiveOutsideMask = IsUsableMask(rangeOutsideMask, channelMat) ? rangeOutsideMask : null;

                GetDisplayRange(channelMat, channel, effectiveRangeMask, out double minValue, out double maxValue);
                ConvertToGray8(channelMat, gray8, minValue, maxValue, effectiveOutsideMask);

                using OpenCvSharp.Mat? projectedGray8 = horizontalVerticalProjection?.RemapGray8(gray8);
                OpenCvSharp.Mat bitmapSource = projectedGray8 ?? gray8;

                OpenCvSharp.Mat? outsideMask = horizontalVerticalProjection != null
                    ? horizontalVerticalProjection.InvalidMask
                    : effectiveOutsideMask;
                WriteableBitmap bitmap = usePseudoColor
                    ? CreatePseudoColorBitmap(bitmapSource, colormap, outsideMask)
                    : bitmapSource.ToWriteableBitmap();

                bitmap.Freeze();

                return new ConoscopePseudoColorRenderResult(bitmap, channel, minValue, maxValue);
            }
            finally
            {
                if (ownsChannelMat)
                {
                    channelMat.Dispose();
                }
            }
        }

        private static WriteableBitmap CreatePseudoColorBitmap(OpenCvSharp.Mat indices, ColormapTypes colormap, OpenCvSharp.Mat? outsideMask)
        {
            int width = indices.Cols;
            int height = indices.Rows;
            var bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr24, null);
            bitmap.Lock();
            try
            {
                // OpenCV writes straight into the locked, possibly padded BGR24 rows.
                nint target = bitmap.BackBuffer;
                int stride = bitmap.BackBufferStride;
                using OpenCvSharp.Mat colors = OpenCvSharp.Mat.FromPixelData(height, width, OpenCvSharp.MatType.CV_8UC3, target, stride);
                OpenCvSharp.Cv2.ApplyColorMap(indices, colors, ResolveOpenCvColormap(colormap));
                if (outsideMask != null)
                    colors.SetTo(OpenCvSharp.Scalar.All(0), outsideMask);

                if (colors.Data != target || colors.Step() != stride)
                    return colors.ToWriteableBitmap();

                bitmap.AddDirtyRect(new Int32Rect(0, 0, width, height));
                return bitmap;
            }
            finally { bitmap.Unlock(); }
        }

        private static void GetDisplayRange(OpenCvSharp.Mat channelMat, ExportChannel channel, OpenCvSharp.Mat? rangeMask, out double minValue, out double maxValue)
        {
            GetRawDisplayRange(channelMat, rangeMask, out minValue, out maxValue);

            if (channel != ExportChannel.Contrast)
            {
                return;
            }

            double robustUpper = GetMaskedPercentile(channelMat, rangeMask, ContrastDisplayUpperPercentile);
            if (double.IsFinite(robustUpper) && robustUpper > minValue && robustUpper < maxValue)
            {
                maxValue = robustUpper;
            }
        }

        private static void GetRawDisplayRange(OpenCvSharp.Mat channelMat, OpenCvSharp.Mat? rangeMask, out double minValue, out double maxValue)
        {
            if (rangeMask == null)
            {
                OpenCvSharp.Cv2.MinMaxLoc(channelMat, out minValue, out maxValue);
                return;
            }

            OpenCvSharp.Cv2.MinMaxLoc(channelMat, out minValue, out maxValue, out _, out _, rangeMask);
        }

        internal static unsafe double GetMaskedPercentile(OpenCvSharp.Mat source, OpenCvSharp.Mat? mask, double percentile)
        {
            if (!double.IsFinite(percentile))
            {
                return double.NaN;
            }

            percentile = Math.Max(0, Math.Min(1, percentile));
            int rows = source.Rows;
            int columns = source.Cols;
            int blocksPerRow = columns > 0 ? 1 + (columns - 1) / 32 : 0;
            if (Avx2.IsSupported && Bmi2.IsSupported && columns >= 32 && (long)rows * columns >= 1_048_576
                && (long)rows * blocksPerRow <= Array.MaxLength
                && source.Dims == 2 && source.Type() == OpenCvSharp.MatType.CV_32FC1
                && (mask == null || (mask.Dims == 2 && mask.Type() == OpenCvSharp.MatType.CV_8UC1
                    && mask.Rows == rows && mask.Cols == columns)))
            {
                return GetPackedPercentile(source, mask, percentile, rows, columns, blocksPerRow);
            }

            long finiteCount = CountFinitePixels(source, mask, rows, columns);
            if (finiteCount == 0)
            {
                return double.NaN;
            }

            int desiredSampleCount = (int)Math.Min(finiteCount, MaximumPercentileSamples);
            float[] values = ArrayPool<float>.Shared.Rent(desiredSampleCount);
            int sampleCount = 0;

            try
            {
                long finiteIndex = 0;
                long nextSampleIndex = GetUniformSampleIndex(0, finiteCount, desiredSampleCount);
                for (int row = 0; row < rows && sampleCount < desiredSampleCount; row++)
                {
                    float* sourceRow = (float*)source.Ptr(row);
                    byte* maskRow = mask == null ? null : (byte*)mask.Ptr(row);
                    for (int column = 0; column < columns && sampleCount < desiredSampleCount; column++)
                    {
                        if (maskRow != null && maskRow[column] == 0)
                        {
                            continue;
                        }

                        float value = sourceRow[column];
                        if (!float.IsFinite(value))
                        {
                            continue;
                        }

                        if (finiteIndex == nextSampleIndex)
                        {
                            values[sampleCount++] = value;
                            if (sampleCount < desiredSampleCount)
                            {
                                nextSampleIndex = GetUniformSampleIndex(sampleCount, finiteCount, desiredSampleCount);
                            }
                        }

                        finiteIndex++;
                    }
                }

                return SamplePercentile(values, sampleCount, percentile);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(values);
            }
        }

        private static double SamplePercentile(float[] values, int sampleCount, double percentile)
        {
            int quantileIndex = (int)Math.Round((sampleCount - 1) * percentile);
            quantileIndex = Math.Clamp(quantileIndex, 0, sampleCount - 1);
            if (sampleCount > 1024)
            {
                ReadOnlySpan<float> samples = values.AsSpan(0, sampleCount);
                // Array.Sort compares both signs of zero as equal. Preserve its
                // tie behavior for samples containing negative zero.
                if (!MemoryMarshal.Cast<float, int>(samples).Contains(int.MinValue))
                    return SelectFiniteSample(samples, quantileIndex);
            }

            Array.Sort(values, 0, sampleCount);
            return values[quantileIndex];
        }

        private static unsafe double GetPackedPercentile(OpenCvSharp.Mat source, OpenCvSharp.Mat? mask,
            double percentile, int rows, int columns, int blocksPerRow)
        {
            // Each word describes valid positions in a 32-pixel span.
            uint[] storage = ArrayPool<uint>.Shared.Rent(checked(rows * blocksPerRow));
            try
            {
                long finiteCount = BuildValidBlocks(source, mask, rows, columns, blocksPerRow, storage);
                if (finiteCount == 0)
                    return double.NaN;

                int sampleCount = (int)Math.Min(finiteCount, MaximumPercentileSamples);
                float[] values = ArrayPool<float>.Shared.Rent(sampleCount);
                try
                {
                    long visited = 0;
                    long next = GetUniformSampleIndex(0, finiteCount, sampleCount);
                    int index = 0;
                    for (int row = 0; row < rows && index < sampleCount; row++)
                    {
                        float* pixels = (float*)source.Ptr(row);
                        int start = row * blocksPerRow;
                        for (int group = 0; group < blocksPerRow && index < sampleCount; group++)
                        {
                            uint active = storage[start + group];
                            long end = visited + BitOperations.PopCount(active);
                            while (index < sampleCount && next < end)
                            {
                                int ordinal = (int)(next - visited);
                                // Map the ordinal among valid bits back to its original pixel offset.
                                int within = active == uint.MaxValue ? ordinal
                                    : BitOperations.TrailingZeroCount(Bmi2.ParallelBitDeposit(1u << ordinal, active));
                                values[index++] = pixels[group * 32 + within];
                                if (index < sampleCount)
                                    next = GetUniformSampleIndex(index, finiteCount, sampleCount);
                            }

                            visited = end;
                        }
                    }

                    return SamplePercentile(values, index, percentile);
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(values);
                }
            }
            finally
            {
                ArrayPool<uint>.Shared.Return(storage);
            }
        }

        private static unsafe long BuildValidBlocks(OpenCvSharp.Mat source, OpenCvSharp.Mat? mask,
            int rows, int columns, int blocksPerRow, Span<uint> storage)
        {
            Vector256<int> exponent = Vector256.Create(0x7F800000);
            long count = 0;
            for (int row = 0; row < rows; row++)
            {
                int* pixels = (int*)source.Ptr(row);
                byte* allowedBytes = mask == null ? null : (byte*)mask.Ptr(row);
                int block = row * blocksPerRow;
                int column = 0;
                for (; column <= columns - 32; column += 32)
                {
                    uint active = allowedBytes == null ? uint.MaxValue
                        : ~Vector256.Equals(Vector256.Load(allowedBytes + column), Vector256<byte>.Zero).ExtractMostSignificantBits();
                    if (active != 0)
                    {
                        int* values = pixels + column;
                        uint nonFinite = NonFiniteFlags(values, exponent)
                            | (NonFiniteFlags(values + 8, exponent) << 8)
                            | (NonFiniteFlags(values + 16, exponent) << 16)
                            | (NonFiniteFlags(values + 24, exponent) << 24);
                        active &= ~nonFinite;
                    }

                    storage[block++] = active;
                    count += BitOperations.PopCount(active);
                }

                if (column < columns)
                {
                    uint active = 0;
                    for (int x = column; x < columns; x++)
                    {
                        if ((allowedBytes == null || allowedBytes[x] != 0) && (pixels[x] & 0x7F800000) != 0x7F800000)
                            active |= 1u << (x - column);
                    }
                    storage[block] = active;
                    count += BitOperations.PopCount(active);
                }
            }
            return count;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe uint NonFiniteFlags(int* values, Vector256<int> exponent)
        {
            return Vector256.Equals(Vector256.Load(values) & exponent, exponent).ExtractMostSignificantBits();
        }

        private static float SelectFiniteSample(ReadOnlySpan<float> values, int rank)
        {
            // Transform finite IEEE-754 bits into keys that increase with the float
            // values, then count only keys in the chosen prefix at each byte.
            const uint signBit = 0x80000000u;
            ReadOnlySpan<uint> rawValues = MemoryMarshal.Cast<float, uint>(values);
            Span<int> counts = stackalloc int[256];
            uint prefix = 0;
            uint prefixMask = 0;
            for (int shift = 24; shift >= 0; shift -= 8)
            {
                counts.Clear();
                foreach (uint raw in rawValues)
                {
                    uint key = (raw & signBit) == 0 ? raw ^ signBit : ~raw;
                    if ((key & prefixMask) == prefix)
                        counts[(int)((key >> shift) & 0xffu)]++;
                }

                int bucket = 0;
                while (rank >= counts[bucket])
                    rank -= counts[bucket++];
                prefix |= (uint)bucket << shift;
                prefixMask |= 0xffu << shift;
            }

            uint selectedBits = (prefix & signBit) == 0 ? ~prefix : prefix ^ signBit;
            return BitConverter.UInt32BitsToSingle(selectedBits);
        }

        private static unsafe long CountFinitePixels(OpenCvSharp.Mat source, OpenCvSharp.Mat? mask, int rows, int columns)
        {
            long count = 0;
            for (int row = 0; row < rows; row++)
            {
                float* sourceRow = (float*)source.Ptr(row);
                byte* maskRow = mask == null ? null : (byte*)mask.Ptr(row);
                for (int column = 0; column < columns; column++)
                {
                    if ((maskRow == null || maskRow[column] != 0) && float.IsFinite(sourceRow[column]))
                    {
                        count++;
                    }
                }
            }

            return count;
        }

        private static long GetUniformSampleIndex(int sampleIndex, long valueCount, int sampleCount)
        {
            return ((2L * sampleIndex + 1) * valueCount) / (2L * sampleCount);
        }

        private static void ConvertToGray8(OpenCvSharp.Mat channelMat, OpenCvSharp.Mat gray8, double minValue, double maxValue, OpenCvSharp.Mat? rangeOutsideMask)
        {
            double range = maxValue - minValue;
            if (!double.IsFinite(range) || range <= double.Epsilon)
            {
                gray8.Create(channelMat.Rows, channelMat.Cols, OpenCvSharp.MatType.CV_8UC1);
                gray8.SetTo(OpenCvSharp.Scalar.All(0));
            }
            else
            {
                double scale = 255.0 / range;
                channelMat.ConvertTo(gray8, OpenCvSharp.MatType.CV_8UC1, scale, -minValue * scale);
            }

            if (rangeOutsideMask != null)
            {
                gray8.SetTo(OpenCvSharp.Scalar.All(0), rangeOutsideMask);
            }
        }

        public static WriteableBitmap CreateHeightMapBitmap(
            OpenCvSharp.Mat xMat,
            OpenCvSharp.Mat yMat,
            OpenCvSharp.Mat zMat,
            ExportChannel channel,
            Func<OpenCvSharp.Mat> createColorDifferenceMat,
            Func<OpenCvSharp.Mat> createContrastMat,
            Point? maskCenter = null,
            double? maskRadius = null)
        {
            OpenCvSharp.Mat channelMat = GetDisplayChannelMat(xMat, yMat, zMat, channel, createColorDifferenceMat, createContrastMat, out bool ownsChannelMat);
            try
            {
                using OpenCvSharp.Mat normalized = new OpenCvSharp.Mat();
                using OpenCvSharp.Mat gray8 = new OpenCvSharp.Mat();

                OpenCvSharp.Cv2.Normalize(channelMat, normalized, 0, 255, OpenCvSharp.NormTypes.MinMax);
                normalized.ConvertTo(gray8, OpenCvSharp.MatType.CV_8UC1);

                if (maskCenter.HasValue && maskRadius.HasValue && double.IsFinite(maskRadius.Value) && maskRadius.Value > 0)
                {
                    return CreateMaskedHeightMapBitmap(gray8, maskCenter.Value, maskRadius.Value);
                }

                WriteableBitmap bitmap = gray8.ToWriteableBitmap();
                bitmap.Freeze();
                return bitmap;
            }
            finally
            {
                if (ownsChannelMat)
                {
                    channelMat.Dispose();
                }
            }
        }

        private static unsafe WriteableBitmap CreateMaskedHeightMapBitmap(OpenCvSharp.Mat gray8, Point center, double radius)
        {
            int width = gray8.Cols;
            int height = gray8.Rows;
            double radiusSquared = radius * radius;
            using OpenCvSharp.Mat bgra = new OpenCvSharp.Mat(height, width, OpenCvSharp.MatType.CV_8UC4);
            Parallel.For(0, height, row =>
            {
                byte* grayRow = (byte*)gray8.Ptr(row);
                byte* bgraRow = (byte*)bgra.Ptr(row);
                double deltaY = row - center.Y;
                double deltaYSquared = deltaY * deltaY;
                for (int column = 0; column < width; column++)
                {
                    byte gray = grayRow[column];
                    int pixelOffset = column * 4;
                    bgraRow[pixelOffset] = gray;
                    bgraRow[pixelOffset + 1] = gray;
                    bgraRow[pixelOffset + 2] = gray;
                    double deltaX = column - center.X;
                    bgraRow[pixelOffset + 3] = deltaX * deltaX + deltaYSquared <= radiusSquared ? (byte)255 : (byte)0;
                }
            });

            WriteableBitmap bitmap = bgra.ToWriteableBitmap();
            bitmap.Freeze();
            return bitmap;
        }

        private static OpenCvSharp.Mat GetDisplayChannelMat(
            OpenCvSharp.Mat xMat,
            OpenCvSharp.Mat yMat,
            OpenCvSharp.Mat zMat,
            ExportChannel channel,
            Func<OpenCvSharp.Mat> createColorDifferenceMat,
            Func<OpenCvSharp.Mat> createContrastMat,
            out bool ownsResult)
        {
            OpenCvSharp.Mat result = channel switch
            {
                ExportChannel.X => xMat,
                ExportChannel.Y => yMat,
                ExportChannel.Z => zMat,
                ExportChannel.ColorDifference => createColorDifferenceMat(),
                ExportChannel.Contrast => createContrastMat(),
                _ => ConoscopeColorimetry.CreateChannelMat(xMat, yMat, zMat, channel)
            };
            ownsResult = !ReferenceEquals(result, xMat)
                && !ReferenceEquals(result, yMat)
                && !ReferenceEquals(result, zMat);
            return result;
        }

        private static OpenCvSharp.ColormapTypes ResolveOpenCvColormap(ColormapTypes colormapType)
        {
            int value = (int)colormapType;
            return Enum.IsDefined(typeof(OpenCvSharp.ColormapTypes), value)
                ? (OpenCvSharp.ColormapTypes)value
                : OpenCvSharp.ColormapTypes.Jet;
        }

        private static bool IsUsableMask(OpenCvSharp.Mat? mask, OpenCvSharp.Mat source)
        {
            return mask != null
                && !mask.Empty()
                && mask.Width == source.Width
                && mask.Height == source.Height
                && mask.Type() == OpenCvSharp.MatType.CV_8UC1;
        }
    }
}
