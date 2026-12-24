// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Algorithms;
using OpenCvSharp;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;
using System.Threading;

namespace ColorVision.ImageEditor.Algorithms;

public sealed partial class DisplayMetrologyProvider
{
    private sealed record Target(bool Valid, string Reason, double X = 0, double Y = 0)
    {
        public AlgorithmPoint InImage(MeasurementRegion region) => new(region.X + X, region.Y + Y);
    }

    private struct TargetScratch
    {
        public float[]? Values;
        public byte[]? Mask;
        public int[]? Queue;
    }

    private static Target LocateTarget(float[] image, int width, Rect tile, double contrast, double threshold, CancellationToken token, ref TargetScratch scratch)
    {
        float[] values = GetTargetValues(tile, ref scratch);
        for (int y = 0; y < tile.Height; y++) Array.Copy(image, (tile.Y + y) * width + tile.X, values, y * tile.Width, tile.Width);
        return AnalyzeTarget(values, tile, contrast, threshold, token, ref scratch);
    }

    private static Target LocateIntegerRgbTarget(MeasurementRegion image, int channel, float[] decoder,
        Rect tile, double contrast, double threshold, CancellationToken token, ref TargetScratch scratch)
    {
        if (image.Format == AlgorithmImageFormat.Bgr48 && tile.Width * tile.Height >= 128 * 1024
            && Avx2.IsSupported && Ssse3.IsSupported && Sse41.IsSupported)
            return LocatePackedRgb48Target(image, channel, decoder, tile, contrast, threshold, token, ref scratch);

        float[] values = GetTargetValues(tile, ref scratch);
        int bytes = image.Format.BitsPerChannel() / 8;
        int pixelBytes = 3 * bytes;
        int tileOffset = tile.X * pixelBytes + channel * bytes;
        ReadOnlySpan<byte> source = image.Data.Span;
        for (int y = 0; y < tile.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            int offset = (tile.Y + y) * image.Stride + tileOffset;
            Span<float> destination = values.AsSpan(y * tile.Width, tile.Width);
            if (bytes == 1)
            {
                for (int x = 0; x < destination.Length; x++, offset += pixelBytes)
                    destination[x] = decoder[source[offset]];
            }
            else
            {
                for (int x = 0; x < destination.Length; x++, offset += pixelBytes)
                    destination[x] = decoder[BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(offset, sizeof(ushort)))];
            }
        }
        return AnalyzeTarget(values, tile, contrast, threshold, token, ref scratch);
    }

    private static Target LocatePackedRgb48Target(MeasurementRegion image, int channel, float[] decoder,
        Rect tile, double contrast, double threshold, CancellationToken token, ref TargetScratch scratch)
    {
        var source = new Rgb48TargetTile(image, channel, tile);
        var (minimumCode, maximumCode) = source.FindExtrema(token);
        float minimum = decoder[minimumCode];
        float range = decoder[maximumCode] - minimum;
        if (range < contrast) return new(false, "low_contrast");

        // Find the first code that meets the same inclusive double threshold after
        // rounded Float32 subtraction, including nonlinear decoder output.
        double cutoff = range * threshold;
        int low = minimumCode, high = maximumCode;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (decoder[middle] - minimum >= cutoff) high = middle;
            else low = middle + 1;
        }

        int tilePixels = tile.Width * tile.Height;
        if (scratch.Mask == null || scratch.Mask.Length < tilePixels)
            scratch.Mask = new byte[tilePixels];
        byte[] mask = scratch.Mask;
        if (scratch.Values == null || scratch.Values.Length < tilePixels)
            scratch.Values = GC.AllocateUninitializedArray<float>(tilePixels);
        float[] values = scratch.Values;
        int foreground = source.MarkForeground((ushort)low, mask, decoder, minimum, values, token);
        return FinishTarget(values, mask, tile, foreground, token, ref scratch);
    }

    private readonly ref struct Rgb48TargetTile
    {
        private readonly ReadOnlySpan<byte> _data;
        private readonly int _stride, _start, _width, _height, _channelOffset;
        private readonly Vector128<byte> _firstMask, _secondMask, _thirdMask;

        public Rgb48TargetTile(MeasurementRegion image, int channel, Rect tile)
        {
            _data = image.Data.Span;
            _stride = image.Stride;
            _start = tile.Y * _stride + tile.X * 6;
            _width = tile.Width;
            _height = tile.Height;
            _channelOffset = channel * sizeof(ushort);
            _firstMask = SelectBgr48ChannelBytes(_channelOffset, 0);
            _secondMask = SelectBgr48ChannelBytes(_channelOffset, Vector128<byte>.Count);
            _thirdMask = SelectBgr48ChannelBytes(_channelOffset, Vector128<byte>.Count * 2);
        }

        private ReadOnlySpan<byte> Row(int y) => _data.Slice(_start + y * _stride, _width * 6);

        private Vector128<ushort> ReadCodes(ref byte input, int offset)
        {
            var first = Ssse3.Shuffle(Vector128.LoadUnsafe(ref input, (nuint)offset), _firstMask);
            var second = Ssse3.Shuffle(Vector128.LoadUnsafe(ref input, (nuint)(offset + 16)), _secondMask);
            var third = Ssse3.Shuffle(Vector128.LoadUnsafe(ref input, (nuint)(offset + 32)), _thirdMask);
            return (first | second | third).AsUInt16();
        }

        public void AccumulateColumnMaxima(int y, Span<ushort> maxima)
        {
            maxima = maxima[.._width];
            ReadOnlySpan<byte> row = Row(y);
            ref byte source = ref MemoryMarshal.GetReference(row);
            ref ushort output = ref MemoryMarshal.GetReference(maxima);
            int x = 0;
            for (; x <= maxima.Length - Vector128<ushort>.Count; x += Vector128<ushort>.Count)
            {
                var current = Vector128.LoadUnsafe(ref output, (nuint)x);
                Sse41.Max(current, ReadCodes(ref source, x * 6)).StoreUnsafe(ref output, (nuint)x);
            }
            for (; x < maxima.Length; x++)
                maxima[x] = Math.Max(maxima[x], BinaryPrimitives.ReadUInt16LittleEndian(row[(x * 6 + _channelOffset)..]));
        }

        public (ushort Minimum, ushort Maximum) FindExtrema(CancellationToken token)
        {
            Vector128<ushort> minima = Vector128.Create(ushort.MaxValue), maxima = Vector128<ushort>.Zero;
            ushort minimum = ushort.MaxValue, maximum = 0;
            int lanes = Vector128<ushort>.Count;
            for (int y = 0; y < _height; y++)
            {
                token.ThrowIfCancellationRequested();
                ReadOnlySpan<byte> row = Row(y);
                ref byte source = ref MemoryMarshal.GetReference(row);
                int x = 0;
                for (; x <= _width - lanes; x += lanes)
                {
                    Vector128<ushort> codes = ReadCodes(ref source, x * 6);
                    minima = Sse41.Min(minima, codes);
                    maxima = Sse41.Max(maxima, codes);
                }
                for (; x < _width; x++)
                {
                    ushort code = BinaryPrimitives.ReadUInt16LittleEndian(row[(x * 6 + _channelOffset)..]);
                    minimum = Math.Min(minimum, code);
                    maximum = Math.Max(maximum, code);
                }
            }
            for (int lane = 0; lane < lanes; lane++)
            {
                minimum = Math.Min(minimum, minima.GetElement(lane));
                maximum = Math.Max(maximum, maxima.GetElement(lane));
            }
            return (minimum, maximum);
        }

        public unsafe int MarkForeground(ushort firstCode, byte[] mask, float[] decoder, float minimum, float[] values, CancellationToken token)
        {
            int foreground = 0, lanes = Vector128<ushort>.Count;
            Vector128<ushort> cutoff = Vector128.Create(firstCode);
            var background = Vector256.Create(minimum);
            ref float signal = ref MemoryMarshal.GetArrayDataReference(values);
            ref byte firstMask = ref MemoryMarshal.GetArrayDataReference(mask);
            fixed (float* lookup = decoder)
            for (int y = 0; y < _height; y++)
            {
                token.ThrowIfCancellationRequested();
                ReadOnlySpan<byte> row = Row(y);
                ref byte source = ref MemoryMarshal.GetReference(row);
                int destination = y * _width;
                int x = 0;
                for (; x <= _width - lanes; x += lanes)
                {
                    Vector128<ushort> codes = ReadCodes(ref source, x * 6);
                    var included = Vector128.Equals(Sse41.Max(codes, cutoff), codes).AsInt16();
                    Vector128<byte> markers = Sse2.PackSignedSaturate(included, Vector128<short>.Zero).AsByte();
                    uint marks = markers.ExtractMostSignificantBits();
                    if (marks == 0) continue;
                    int start = destination + x;
                    var adjusted = Avx2.GatherVector256(lookup, Avx2.ConvertToVector256Int32(codes), sizeof(float)) - background;
                    adjusted.StoreUnsafe(ref signal, (nuint)start);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref firstMask, start), markers.AsUInt64().ToScalar());
                    foreground += BitOperations.PopCount(marks);
                }
                for (; x < _width; x++)
                {
                    ushort code = BinaryPrimitives.ReadUInt16LittleEndian(row[(x * 6 + _channelOffset)..]);
                    if (code < firstCode) continue;
                    mask[destination + x] = byte.MaxValue;
                    values[destination + x] = decoder[code] - minimum;
                    foreground++;
                }
            }
            return foreground;
        }
    }

    private static float[] GetTargetValues(Rect tile, ref TargetScratch scratch)
    {
        int tilePixels = tile.Width * tile.Height;
        if (scratch.Values == null || scratch.Values.Length < tilePixels)
            scratch.Values = new float[tilePixels];
        return scratch.Values;
    }

    private static (float Minimum, float Maximum) FindTargetExtrema(ReadOnlySpan<float> values)
    {
        float minimum = values[0], maximum = values[0];
        int i = 1;
        // The decoder validates that every sample is finite.
        if (Vector256.IsHardwareAccelerated && values.Length >= Vector256<float>.Count)
        {
            ref float first = ref MemoryMarshal.GetReference(values);
            Vector256<float> minima = Vector256.LoadUnsafe(ref first);
            Vector256<float> maxima = minima;
            for (i = Vector256<float>.Count; i <= values.Length - Vector256<float>.Count; i += Vector256<float>.Count)
            {
                Vector256<float> sample = Vector256.LoadUnsafe(ref first, (nuint)i);
                minima = Vector256.MinNative(minima, sample);
                maxima = Vector256.MaxNative(maxima, sample);
            }
            for (int lane = 0; lane < Vector256<float>.Count; lane++)
            {
                minimum = Math.Min(minimum, minima.GetElement(lane));
                maximum = Math.Max(maximum, maxima.GetElement(lane));
            }
        }
        for (; i < values.Length; i++)
        {
            if (values[i] < minimum) minimum = values[i];
            if (values[i] > maximum) maximum = values[i];
        }
        return (minimum, maximum);
    }

    private static Target AnalyzeTarget(float[] values, Rect tile, double contrast, double threshold, CancellationToken token, ref TargetScratch scratch)
    {
        int tilePixels = tile.Width * tile.Height;
        var (minimum, maximum) = FindTargetExtrema(values.AsSpan(0, tilePixels));
        float range = maximum - minimum;
        if (range < contrast) return new(false, "low_contrast");
        if (scratch.Mask == null || scratch.Mask.Length < tilePixels)
            scratch.Mask = new byte[tilePixels];
        byte[] mask = scratch.Mask;
        int foreground = MarkTargetForeground(values, mask, tilePixels, minimum, range * threshold);
        return FinishTarget(values, mask, tile, foreground, token, ref scratch);
    }

    private static Target FinishTarget(float[] values, byte[] mask, Rect tile, int foreground,
        CancellationToken token, ref TargetScratch scratch)
    {
        int tilePixels = tile.Width * tile.Height;
        if (scratch.Queue == null || scratch.Queue.Length < foreground)
        {
            int capacity = Math.Max(foreground, Math.Min(tilePixels, (scratch.Queue?.Length ?? 0) * 2));
            scratch.Queue = new int[capacity];
        }

        // Components clears the mask before it is used by another tile.
        Component? target = null;
        double nextSum = 0;
        foreach (var blob in Components(mask, values, tile.Width, tile.Height, token, scratch.Queue))
        {
            if (blob.Area < 3) continue;
            if (target == null || blob.Sum > target.Sum)
            {
                nextSum = target?.Sum ?? 0;
                target = blob;
            }
            else if (blob.Sum > nextSum)
                nextSum = blob.Sum;
        }
        if (target == null) return new(false, "target_missing");
        if (nextSum > target.Sum * 0.05) return new(false, "ambiguous_targets");
        if (target.Bounds.X <= 1 || target.Bounds.Y <= 1 || target.Bounds.Right >= tile.Width - 1 || target.Bounds.Bottom >= tile.Height - 1)
            return new(false, "target_clipped");
        return new(true, "", target.X + tile.X, target.Y + tile.Y);
    }

    private static int MarkTargetForeground(float[] values, byte[] mask, int count, float minimum, double cutoff)
    {
        int foreground = 0;
        int i = 0;
        if (Vector256.IsHardwareAccelerated && count >= Vector256<float>.Count)
        {
            // Preserve the inclusive comparison against the original double threshold.
            float leastIncluded = (float)cutoff;
            if (leastIncluded < cutoff) leastIncluded = MathF.BitIncrement(leastIncluded);
            var cutoffVector = Vector256.Create(leastIncluded);
            var background = Vector256.Create(minimum);
            ref float source = ref MemoryMarshal.GetArrayDataReference(values);
            for (; i <= count - Vector256<float>.Count; i += Vector256<float>.Count)
            {
                var adjusted = Vector256.LoadUnsafe(ref source, (nuint)i) - background;
                uint marks = Vector256.GreaterThanOrEqual(adjusted, cutoffVector).ExtractMostSignificantBits();
                if (marks == 0) continue;
                // The flood fill only reads values at marked pixels.
                adjusted.StoreUnsafe(ref source, (nuint)i);
                if (marks == byte.MaxValue)
                {
                    mask.AsSpan(i, Vector256<float>.Count).Fill(byte.MaxValue);
                    foreground += Vector256<float>.Count;
                    continue;
                }
                foreground += BitOperations.PopCount(marks);
                do
                {
                    mask[i + BitOperations.TrailingZeroCount(marks)] = byte.MaxValue;
                    marks &= marks - 1;
                }
                while (marks != 0);
            }
        }
        for (; i < count; i++)
        {
            float adjusted = values[i] - minimum;
            if (adjusted >= cutoff)
            {
                values[i] = adjusted;
                mask[i] = byte.MaxValue;
                foreground++;
            }
        }
        return foreground;
    }

    private static void MeasureRgb(AlgorithmExecutionContext context, RgbRegistrationParameters p, List<AlgorithmArtifact> artifacts, CancellationToken token)
    {
        var input = new MeasurementRegion(context.Inputs[0].Image, context.Invocation.Roi);
        // Integer BGR needs no full-image signal validation before locating targets.
        float[]? decoder = CreateIntegerSignalDecoder(input.Format, p.DecodeExponent, input.Width * input.Height);
        float[]? green = decoder == null ? ReadSignal(input, 1, p.DecodeExponent, token) : null;
        var rows = new List<IReadOnlyDictionary<string, JsonElement>>();
        var shapes = new List<AlgorithmGeometry>();
        var errors = new List<double>();
        var referenceTargets = new Target?[p.Rows * p.Columns];
        TargetScratch scratch = default;
        float[]? moving = null;
        foreach (int channel in new[] { 2, 0 })
        {
            if (decoder == null) moving = ReadSignal(input, channel, p.DecodeExponent, token, moving);
            foreach (var (index, bounds) in Grid(input.Width, input.Height, p))
            {
                token.ThrowIfCancellationRequested();
                Target reference = referenceTargets[index] ??= decoder == null
                    ? LocateTarget(green!, input.Width, bounds, p.MinimumContrast, p.TargetThreshold, token, ref scratch)
                    : LocateIntegerRgbTarget(input, 1, decoder, bounds, p.MinimumContrast, p.TargetThreshold, token, ref scratch);
                Target target = decoder == null
                    ? LocateTarget(moving!, input.Width, bounds, p.MinimumContrast, p.TargetThreshold, token, ref scratch)
                    : LocateIntegerRgbTarget(input, channel, decoder, bounds, p.MinimumContrast, p.TargetThreshold, token, ref scratch);
                bool valid = reference.Valid && target.Valid;
                double dx = target.X - reference.X, dy = target.Y - reference.Y;
                var anchor = reference.InImage(input);
                string pair = channel == 2 ? "R-G" : "B-G";
                rows.Add(Row(("cell", index), ("pair", pair), ("valid", valid), ("reason", !reference.Valid ? "G:" + reference.Reason : target.Reason),
                    ("referenceX_px", reference.Valid ? anchor.X : null), ("referenceY_px", reference.Valid ? anchor.Y : null),
                    ("dx_px", valid ? dx : null), ("dy_px", valid ? dy : null), ("distance_px", valid ? Math.Sqrt(dx * dx + dy * dy) : null)));
                if (!valid) continue;
                errors.Add(Math.Sqrt(dx * dx + dy * dy));
                shapes.Add(new AlgorithmGeometry($"{pair}-{index}", AlgorithmGeometryKind.Line, [anchor, target.InImage(input)]));
            }
        }
        if (errors.Count == 0) throw new MeasurementException("no_valid_targets", "没有可测目标。每个网格中必须有一个完整、独立的亮目标。");
        Table(artifacts, "RGB-displacement", ["cell", "pair", "valid", "reason", "referenceX_px", "referenceY_px", "dx_px", "dy_px", "distance_px"], rows);
        Metrics(artifacts, ("valid_pairs", errors.Count, "count"), ("invalid_pairs", rows.Count - errors.Count, "count"),
            ("maximum_color_displacement", errors.Max(), "px"), ("rms_color_displacement", Math.Sqrt(errors.Average(v => v * v)), "px"));
        Overlay(artifacts, shapes);
    }

    private static double TileMean(float[] image, int width, Rect tile)
    {
        double sum = 0;
        for (int y = tile.Y; y < tile.Bottom; y++)
            for (int x = tile.X; x < tile.Right; x++) sum += image[y * width + x];
        return sum / ((long)tile.Width * tile.Height);
    }

    private static (double Blue, double Green, double Red) IntegerColorTileMeans(MeasurementRegion image,
        Rect tile, float[] decoder, CancellationToken token)
    {
        double blue = 0, green = 0, red = 0;
        // Each channel follows the original decoded float summation order.
        bool byteSamples = decoder.Length == 256;
        int pixelBytes = byteSamples ? 3 : 6;
        ReadOnlySpan<byte> data = image.Data.Span;
        int rowBytes = tile.Width * pixelBytes;
        for (int y = tile.Y; y < tile.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            var row = data.Slice(y * image.Stride + tile.X * pixelBytes, rowBytes);
            if (byteSamples)
            {
                for (int x = 0; x < row.Length; x += 3)
                {
                    blue += decoder[row[x]];
                    green += decoder[row[x + 1]];
                    red += decoder[row[x + 2]];
                }
            }
            else
            {
                for (int x = 0; x < row.Length; x += 6)
                {
                    blue += decoder[BinaryPrimitives.ReadUInt16LittleEndian(row[x..])];
                    green += decoder[BinaryPrimitives.ReadUInt16LittleEndian(row[(x + 2)..])];
                    red += decoder[BinaryPrimitives.ReadUInt16LittleEndian(row[(x + 4)..])];
                }
            }
        }
        long area = (long)tile.Width * tile.Height;
        return (blue / area, green / area, red / area);
    }

    private static (double Left, double Right)[,]? BinocularIntegerColorMeans(MeasurementRegion left,
        MeasurementRegion right, BinocularQualityParameters p, CancellationToken token)
    {
        float[]? decoder = CreateIntegerSignalDecoder(left.Format, p.DecodeExponent, left.Width * left.Height);
        if (decoder == null) return null;

        var means = new (double Left, double Right)[p.Rows * p.Columns, 3];
        foreach (var (index, bounds) in Grid(left.Width, left.Height, p))
        {
            var l = IntegerColorTileMeans(left, bounds, decoder, token);
            var r = IntegerColorTileMeans(right, bounds, decoder, token);
            means[index, 0] = (l.Blue, r.Blue);
            means[index, 1] = (l.Green, r.Green);
            means[index, 2] = (l.Red, r.Red);
        }
        return means;
    }

    private static (Target Target, (double Blue, double Green, double Red) Means) MeasureIntegerColorTarget(MeasurementRegion image,
        Rect tile, float[] decoder, BinocularQualityParameters p, CancellationToken token, ref TargetScratch scratch)
    {
        float[] values = GetTargetValues(tile, ref scratch);
        int channel = p.Channel;
        double blue = 0, green = 0, red = 0;
        // Preserve summation order and fill the target tile in the same source scan.
        bool byteSamples = decoder.Length == 256;
        int pixelBytes = byteSamples ? 3 : 6;
        ReadOnlySpan<byte> data = image.Data.Span;
        int rowBytes = tile.Width * pixelBytes;
        for (int y = 0; y < tile.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            var row = data.Slice((tile.Y + y) * image.Stride + tile.X * pixelBytes, rowBytes);
            int index = y * tile.Width;
            if (byteSamples)
            {
                for (int x = 0; x < row.Length; x += 3)
                {
                    float b = decoder[row[x]], g = decoder[row[x + 1]], r = decoder[row[x + 2]];
                    blue += b;
                    green += g;
                    red += r;
                    values[index++] = channel == 0 ? b : channel == 1 ? g : r;
                }
            }
            else
            {
                for (int x = 0; x < row.Length; x += 6)
                {
                    float b = decoder[BinaryPrimitives.ReadUInt16LittleEndian(row[x..])];
                    float g = decoder[BinaryPrimitives.ReadUInt16LittleEndian(row[(x + 2)..])];
                    float r = decoder[BinaryPrimitives.ReadUInt16LittleEndian(row[(x + 4)..])];
                    blue += b;
                    green += g;
                    red += r;
                    values[index++] = channel == 0 ? b : channel == 1 ? g : r;
                }
            }
        }
        long area = (long)tile.Width * tile.Height;
        var target = AnalyzeTarget(values, tile, p.MinimumContrast, 0.5, token, ref scratch);
        return (target, (blue / area, green / area, red / area));
    }

    private static void MeasureBinocular(AlgorithmExecutionContext context, BinocularQualityParameters p, List<AlgorithmArtifact> artifacts, CancellationToken token)
    {
        if (context.Inputs[0].Name != "left" || context.Inputs[1].Name != "right")
            throw new MeasurementException("invalid_input_names", "按 left、right 顺序提供左右眼图像。");
        // Project once so different DPI metadata never shifts the right-hand sampling grid.
        var leftInput = new MeasurementRegion(context.Inputs[0].Image, context.Invocation.Roi);
        var rightInput = new MeasurementRegion(context.Inputs[1].Image, leftInput);
        bool color = leftInput.Format.Channels() >= 3;
        float[]? alignmentDecoder = color && p.MeasureAlignment
            ? CreateIntegerSignalDecoder(leftInput.Format, p.DecodeExponent, leftInput.Width * leftInput.Height) : null;
        var channelMeans = alignmentDecoder != null
            ? new (double Left, double Right)[p.Rows * p.Columns, 3]
            : color && !p.MeasureAlignment ? BinocularIntegerColorMeans(leftInput, rightInput, p, token) : null;
        float[]? left = channelMeans == null ? ReadSignal(leftInput, p.Channel, p.DecodeExponent, token) : null;
        float[]? right = channelMeans == null ? ReadSignal(rightInput, p.Channel, p.DecodeExponent, token) : null;
        var rows = new List<IReadOnlyDictionary<string, JsonElement>>();
        var pairs = new List<(Target Left, Target Right)>();
        var shapes = new List<AlgorithmGeometry>();
        var ratios = new List<double>();
        TargetScratch scratch = default;
        foreach (var (index, bounds) in Grid(leftInput.Width, leftInput.Height, p))
        {
            token.ThrowIfCancellationRequested();
            Target a, b;
            if (alignmentDecoder != null)
            {
                (a, var l) = MeasureIntegerColorTarget(leftInput, bounds, alignmentDecoder, p, token, ref scratch);
                (b, var r) = MeasureIntegerColorTarget(rightInput, bounds, alignmentDecoder, p, token, ref scratch);
                channelMeans![index, 0] = (l.Blue, r.Blue);
                channelMeans[index, 1] = (l.Green, r.Green);
                channelMeans[index, 2] = (l.Red, r.Red);
            }
            else
            {
                a = p.MeasureAlignment ? LocateTarget(left!, leftInput.Width, bounds, p.MinimumContrast, 0.5, token, ref scratch) : new(false, "alignment_disabled");
                b = p.MeasureAlignment ? LocateTarget(right!, leftInput.Width, bounds, p.MinimumContrast, 0.5, token, ref scratch) : new(false, "alignment_disabled");
            }
            bool valid = a.Valid && b.Valid;
            (double meanLeft, double meanRight) = channelMeans != null
                ? channelMeans[index, p.Channel]
                : (TileMean(left!, leftInput.Width, bounds), TileMean(right!, leftInput.Width, bounds));
            double? ratio = meanLeft > 1e-8 ? meanRight / meanLeft : null;
            if (ratio.HasValue) ratios.Add(ratio.Value);
            rows.Add(Row(("cell", index), ("alignmentValid", valid), ("reason", !a.Valid ? a.Reason : b.Reason),
                ("dx_px", valid ? b.X - a.X : null), ("dy_px", valid ? b.Y - a.Y : null),
                ("leftSignal", meanLeft), ("rightSignal", meanRight), ("rightOverLeft", ratio)));
            if (valid)
            {
                pairs.Add((a, b));
                shapes.Add(new AlgorithmGeometry($"L-R-{index}", AlgorithmGeometryKind.Line, [a.InImage(leftInput), b.InImage(rightInput)]));
            }
        }
        if (p.MeasureAlignment)
        {
            if (pairs.Count < 3) throw new MeasurementException("insufficient_binocular_targets", "左右眼至少需要三个有效、非共线的对应目标。");
            double lx = pairs.Average(v => v.Left.X), ly = pairs.Average(v => v.Left.Y);
            double rx = pairs.Average(v => v.Right.X), ry = pairs.Average(v => v.Right.Y);
            double xx = 0, yy = 0, xy = 0, dot = 0, cross = 0;
            foreach (var v in pairs)
            {
                double x = v.Left.X - lx, y = v.Left.Y - ly, u = v.Right.X - rx, w = v.Right.Y - ry;
                xx += x * x; yy += y * y; xy += x * y; dot += x * u + y * w; cross += x * w - y * u;
            }
            if (xx * yy - xy * xy <= 1e-8 * (xx + yy) * (xx + yy))
                throw new MeasurementException("degenerate_binocular_geometry", "对应目标共线，无法可靠评价视场倍率和旋转。");
            double a = dot / (xx + yy), b = cross / (xx + yy), tx = rx - a * lx + b * ly, ty = ry - b * lx - a * ly;
            double residual = Math.Sqrt(pairs.Average(v => Math.Pow(a * v.Left.X - b * v.Left.Y + tx - v.Right.X, 2)
                + Math.Pow(b * v.Left.X + a * v.Left.Y + ty - v.Right.Y, 2)));
            Metrics(artifacts, ("valid_alignment_cells", pairs.Count, "count"), ("invalid_alignment_cells", rows.Count - pairs.Count, "count"),
                ("mean_horizontal_disparity", rx - lx, "px"), ("mean_vertical_disparity", ry - ly, "px"),
                ("right_over_left_scale", Math.Sqrt(a * a + b * b), "ratio"), ("right_rotation_clockwise", Math.Atan2(b, a) * 180 / Math.PI, "degree"),
                ("similarity_residual_rms", residual, "px"));
            // Keep the centered fit and its residual in local coordinates. Report t + originRight - A * originLeft.
            tx += rightInput.X - a * leftInput.X + b * leftInput.Y;
            ty += rightInput.Y - b * leftInput.X - a * leftInput.Y;
            artifacts.Add(new AlgorithmStructuredDataArtifact("left-to-right-fit", "colorvision.display.binocular-fit/v1", AlgorithmJson.ToElement(new
            { matrix = new[] { a, -b, tx, b, a, ty, 0, 0, 1 }, semantics = "left-pixel-center-to-right-pixel-center", imagesWarped = false })));
        }
        if (ratios.Count == 0) throw new MeasurementException("zero_reference_signal", "左眼所有分区信号为零，不能计算比值。");
        Metrics(artifacts, ("mean_right_over_left_signal", ratios.Average(), "ratio"), ("valid_signal_cells", ratios.Count, "count"));
        Table(artifacts, "binocular-field", ["cell", "alignmentValid", "reason", "dx_px", "dy_px", "leftSignal", "rightSignal", "rightOverLeft"], rows);
        if (color)
        {
            var channelRows = new List<IReadOnlyDictionary<string, JsonElement>>();
            float[]? extraLeft = null, extraRight = null;
            for (int channel = 0; channel < 3; channel++)
            {
                float[]? l = left, r = right;
                if (channelMeans == null && channel != p.Channel)
                {
                    extraLeft = ReadSignal(leftInput, channel, p.DecodeExponent, token, extraLeft);
                    extraRight = ReadSignal(rightInput, channel, p.DecodeExponent, token, extraRight);
                    l = extraLeft;
                    r = extraRight;
                }
                foreach (var (index, bounds) in Grid(leftInput.Width, leftInput.Height, p))
                {
                    token.ThrowIfCancellationRequested();
                    (double a, double b) = channelMeans != null
                        ? channelMeans[index, channel]
                        : (TileMean(l!, leftInput.Width, bounds), TileMean(r!, leftInput.Width, bounds));
                    channelRows.Add(Row(("cell", index), ("channel", channel == 0 ? "B" : channel == 1 ? "G" : "R"),
                        ("leftSignal", a), ("rightSignal", b), ("rightOverLeft", a > 1e-8 ? b / a : null)));
                }
            }
            Table(artifacts, "binocular-channel-consistency", ["cell", "channel", "leftSignal", "rightSignal", "rightOverLeft"], channelRows);
        }
        Overlay(artifacts, shapes);
    }
}
