// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Algorithms;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;
using System.Threading;

namespace ColorVision.ImageEditor.Algorithms;

public sealed partial class DisplayMetrologyProvider
{
    private static void MeasureEyebox(AlgorithmExecutionContext context, EyeboxScanParameters p, List<AlgorithmArtifact> artifacts, CancellationToken token)
    {
        if (context.Inputs.Count != p.Columns * p.Rows)
            throw new MeasurementException("scan_count_mismatch", "输入数量必须等于扫描行数 × 列数，不能填补缺失位置。");
        for (int i = 0; i < context.Inputs.Count; i++)
            if (context.Inputs[i].Name != $"sample-{i}") throw new MeasurementException("scan_order_mismatch", "扫描帧须按 sample-0、sample-1… 行优先命名与排序。");
        var reference = context.Inputs[p.ReferenceIndex].Image;
        token.ThrowIfCancellationRequested();
        int pixelCount = checked(reference.Width * reference.Height);
        float[]? decoder = reference.Format == AlgorithmImageFormat.Bgra64
            ? CreateIntegerSignalDecoder(reference.Format, p.DecodeExponent, pixelCount / 4, validateAlphaSeparately: true)
            : null;
        bool vectorLinear = reference.Format == AlgorithmImageFormat.Bgr48 && p.DecodeExponent == 1
            && BitConverter.IsLittleEndian && Avx2.IsSupported && Ssse3.IsSupported && reference.Width >= Vector256<float>.Count
            && pixelCount >= 262_144;
        float[]? baseline = null;
        ushort[]? linearCutoffs = null;
        int validPixels = 0;
        double baselineSum = 0;
        if (vectorLinear && pixelCount >= 1024 * 1024)
        {
            linearCutoffs = GC.AllocateUninitializedArray<ushort>(pixelCount);
            (validPixels, baselineSum) = PreparePackedEyeboxCutoffs(reference, linearCutoffs, p, token);
        }
        else
        {
            baseline = decoder != null
                ? ReadOpaqueUInt16Signal(new(reference), p.Channel, decoder, token, new float[pixelCount])
                : ReadSignal(new(reference), p.Channel, p.DecodeExponent, token);
            if (vectorLinear)
                (validPixels, baselineSum) = PrepareLinearEyeboxCutoffs(baseline, p.ReferenceSignalFloor, p.MinimumPixelRatio, token);
            else
            {
                foreach (float value in baseline)
                {
                    if (value >= p.ReferenceSignalFloor)
                    {
                        validPixels++;
                        baselineSum += value;
                    }
                }
            }
        }
        if (validPixels == 0) throw new MeasurementException("invalid_scan_reference", "参考帧没有高于有效信号下限的像素。");
        var rows = new List<IReadOnlyDictionary<string, JsonElement>>();
        var accepted = new bool[context.Inputs.Count];
        var map = new byte[context.Inputs.Count];
        int decoderBudget = (int)Math.Min(pixelCount, (long)validPixels * (context.Inputs.Count - 1));
        if (!vectorLinear)
            decoder ??= CreateIntegerSignalDecoder(reference.Format, p.DecodeExponent, decoderBudget,
                validateAlphaSeparately: reference.Format == AlgorithmImageFormat.Bgra32);
        float[]? movingSignal = null;
        for (int index = 0; index < context.Inputs.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            context.Progress?.Report(new AlgorithmProgress((double)index / context.Inputs.Count, "eyebox.sample", $"扫描点 {index + 1}/{context.Inputs.Count}"));
            double sum;
            int covered;
            if (index == p.ReferenceIndex)
            {
                // The validated pixel ratio is at most one, so every valid reference pixel covers itself.
                (sum, covered) = (baselineSum, validPixels);
            }
            else if (linearCutoffs != null)
                (sum, covered) = MeasureEyeboxPackedBgr48Frame(context.Inputs[index].Image, linearCutoffs, p.Channel, validPixels, token);
            else if (vectorLinear)
                (sum, covered) = MeasureEyeboxLinearBgr48Frame(context.Inputs[index].Image, baseline!, p.Channel, token);
            else if (decoder != null)
                (sum, covered) = MeasureEyeboxIntegerFrame(context.Inputs[index].Image, baseline!, decoder, p, token);
            else
            {
                movingSignal = ReadSignal(new(context.Inputs[index].Image), p.Channel, p.DecodeExponent, token, movingSignal);
                (sum, covered) = MeasureEyeboxDecodedFrame(movingSignal, baseline!, p, token);
            }
            double meanRatio = sum / baselineSum, coverage = (double)covered / validPixels;
            accepted[index] = meanRatio >= p.MinimumMeanRatio && coverage >= p.MinimumCoverage;
            map[index] = accepted[index] ? (byte)255 : (byte)0;
            rows.Add(Row(("sample", index), ("x_mm", (index % p.Columns - p.ReferenceIndex % p.Columns) * p.StepXMillimeters),
                ("y_mm", (index / p.Columns - p.ReferenceIndex / p.Columns) * p.StepYMillimeters),
                ("meanOverReference", meanRatio), ("coverage", coverage), ("accepted", accepted[index])));
        }
        int acceptedCells = 0;
        for (int y = 0; y + 1 < p.Rows; y++)
            for (int x = 0; x + 1 < p.Columns; x++)
            {
                int i = y * p.Columns + x;
                if (accepted[i] && accepted[i + 1] && accepted[i + p.Columns] && accepted[i + p.Columns + 1]) acceptedCells++;
            }
        Table(artifacts, "eyebox-scan", ["sample", "x_mm", "y_mm", "meanOverReference", "coverage", "accepted"], rows);
        Metrics(artifacts, ("accepted_sample_count", accepted.Count(v => v), "count"), ("reference_valid_pixels", validPixels, "px²"),
            ("four_corner_accepted_mesh_area", acceptedCells * p.StepXMillimeters * p.StepYMillimeters, "mm²"),
            ("sampled_span_x", (p.Columns - 1) * p.StepXMillimeters, "mm"), ("sampled_span_y", (p.Rows - 1) * p.StepYMillimeters, "mm"));
        artifacts.Add(new AlgorithmImageArtifact("eyebox-sample-grid", "visualization", new AlgorithmImageBuffer(p.Columns, p.Rows, p.Columns, AlgorithmImageFormat.Gray8, map),
            new Dictionary<string, string> { ["coordinates"] = "scan-grid, not image pixels", ["area"] = "mesh cells with four accepted sampled corners; unsampled interior is not verified" }));
    }

    private static (int ValidPixels, double Sum) PrepareLinearEyeboxCutoffs(float[] baseline,
        double floor, double minimumRatio, CancellationToken token)
    {
        int validPixels = 0;
        double sum = 0;
        for (int i = 0; i < baseline.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            float reference = baseline[i];
            if (reference < floor)
            {
                baseline[i] = float.PositiveInfinity;
                continue;
            }
            validPixels++;
            sum += reference;
            // Reuse the private baseline buffer. A decoded float meets the double
            // cutoff exactly when it meets its rounding toward positive infinity.
            double exact = reference * minimumRatio;
            float cutoff = (float)exact;
            baseline[i] = cutoff < exact ? MathF.BitIncrement(cutoff) : cutoff;
        }
        return (validPixels, sum);
    }

    private static (double Sum, int Covered) MeasureEyeboxLinearBgr48Frame(AlgorithmImageBuffer image, float[] cutoffs,
        int channel, CancellationToken token)
    {
        const int pixelBytes = 6, lanes = 8, loadBytes = 16;
        int channelOffset = channel * sizeof(ushort);
        var firstMask = SelectBgr48ChannelBytes(channelOffset, 0);
        var secondMask = SelectBgr48ChannelBytes(channelOffset, loadBytes);
        var thirdMask = SelectBgr48ChannelBytes(channelOffset, loadBytes * 2);
        var peak = Vector256.Create((float)ushort.MaxValue);
        var excluded = Vector256.Create(float.PositiveInfinity);
        ReadOnlySpan<byte> input = image.Data.Span;
        double sum = 0;
        int covered = 0;
        for (int y = 0; y < image.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            int rowIndex = y * image.Width;
            ReadOnlySpan<byte> row = input.Slice(y * image.Stride, image.Width * pixelBytes);
            ref byte source = ref MemoryMarshal.GetReference(row);
            ref float cutoff = ref cutoffs[rowIndex];
            int x = 0;
            for (; x <= image.Width - lanes; x += lanes)
            {
                if ((x & 4095) == 0) token.ThrowIfCancellationRequested();
                var threshold = Vector256.LoadUnsafe(ref cutoff, (nuint)x);
                var active = Vector256.LessThan(threshold, excluded);
                if (active.ExtractMostSignificantBits() == 0) continue;
                int offset = x * pixelBytes;
                var first = Ssse3.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)offset), firstMask);
                var second = Ssse3.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)(offset + loadBytes)), secondMask);
                var third = Ssse3.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)(offset + loadBytes * 2)), thirdMask);
                var codes = Avx2.ConvertToVector256Int32((first | second | third).AsUInt16());
                // UInt16 / 65535 rounds to the same float via either precision.
                var samples = Avx.ConvertToVector256Single(codes) / peak;
                covered += BitOperations.PopCount(Vector256.GreaterThanOrEqual(samples, threshold).ExtractMostSignificantBits());
                samples &= active;
                // Keep row-major double additions, including their rounding.
                var low = Avx.ConvertToVector256Double(samples.GetLower());
                var high = Avx.ConvertToVector256Double(samples.GetUpper());
                sum += low.GetElement(0);
                sum += low.GetElement(1);
                sum += low.GetElement(2);
                sum += low.GetElement(3);
                sum += high.GetElement(0);
                sum += high.GetElement(1);
                sum += high.GetElement(2);
                sum += high.GetElement(3);
            }
            for (; x < image.Width; x++)
            {
                float threshold = cutoffs[rowIndex + x];
                if (float.IsPositiveInfinity(threshold)) continue;
                ushort code = BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(x * pixelBytes + channelOffset, sizeof(ushort)));
                float value = (float)(code / (double)ushort.MaxValue);
                sum += value;
                if (value >= threshold) covered++;
            }
        }
        return (sum, covered);
    }

    private static class LinearEyeboxCodeTable
    {
        private static readonly float[] Decoded =
            CreateIntegerSignalDecoder(AlgorithmImageFormat.Bgr48, 1, ushort.MaxValue + 1)!;

        public static ReadOnlySpan<float> Values => Decoded;
    }

    private static (int ValidPixels, double Sum) PreparePackedEyeboxCutoffs(AlgorithmImageBuffer image,
        ushort[] cutoffs, EyeboxScanParameters p, CancellationToken token)
    {
        const int pixelBytes = 6;
        ReadOnlySpan<float> decoded = LinearEyeboxCodeTable.Values;
        // A safe floor excludes every code that could make an earlier sum round.
        int countExponent = BitOperations.Log2((uint)(cutoffs.Length - 1)) + 1;
        int minimumExactCode = 1 << Math.Max(0, countExponent - 14);
        bool useExactVectorSum = p.ReferenceSignalFloor > decoded[minimumExactCode - 1];
        // Gather reads a word pair, including immediately after UInt16.MaxValue.
        var cutoffByReferenceCode = new ushort[decoded.Length + (useExactVectorSum ? 1 : 0)];
        // Valid references and the minimum ratio are positive, so code zero can mark excluded pixels.
        int next = 1;
        for (int code = 1; code < decoded.Length; code++)
        {
            if ((code & 4095) == 0) token.ThrowIfCancellationRequested();
            float reference = decoded[code];
            if (reference < p.ReferenceSignalFloor) continue;
            double required = reference * p.MinimumPixelRatio;
            while (decoded[next] < required) next++;
            cutoffByReferenceCode[code] = (ushort)next;
        }

        if (useExactVectorSum)
            return PreparePackedEyeboxCutoffsVector(image, cutoffs, cutoffByReferenceCode, decoded, p.Channel, token);

        int validPixels = 0;
        double sum = 0;
        int channelOffset = p.Channel * sizeof(ushort);
        ReadOnlySpan<byte> data = image.Data.Span;
        for (int y = 0; y < image.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> row = data.Slice(y * image.Stride, image.Width * pixelBytes);
            Span<ushort> output = cutoffs.AsSpan(y * image.Width, image.Width);
            for (int x = 0, offset = channelOffset; x < output.Length; x++, offset += pixelBytes)
            {
                if ((x & 4095) == 0) token.ThrowIfCancellationRequested();
                ushort code = BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(offset, sizeof(ushort)));
                ushort cutoff = cutoffByReferenceCode[code];
                output[x] = cutoff;
                if (cutoff == 0) continue;
                validPixels++;
                sum += decoded[code];
            }
        }

        return (validPixels, sum);
    }

    private static unsafe (int ValidPixels, double Sum) PreparePackedEyeboxCutoffsVector(AlgorithmImageBuffer image,
        ushort[] cutoffs, ushort[] cutoffByReferenceCode, ReadOnlySpan<float> decoded, int channel, CancellationToken token)
    {
        const int pixelBytes = 6, lanes = 8, loadBytes = 16;
        var sumLow = Vector256<double>.Zero;
        var sumHigh = Vector256<double>.Zero;
        var codeMask = Vector256.Create((uint)ushort.MaxValue);
        var peak = Vector256.Create((float)ushort.MaxValue);
        var zero = Vector128<ushort>.Zero;
        int validPixels = 0;
        double sum = 0;
        int channelOffset = channel * sizeof(ushort);
        var firstMask = SelectBgr48ChannelBytes(channelOffset, 0);
        var secondMask = SelectBgr48ChannelBytes(channelOffset, loadBytes);
        var thirdMask = SelectBgr48ChannelBytes(channelOffset, loadBytes * 2);
        ReadOnlySpan<byte> data = image.Data.Span;
        fixed (ushort* lookup = cutoffByReferenceCode)
        {
            for (int y = 0; y < image.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                ReadOnlySpan<byte> row = data.Slice(y * image.Stride, image.Width * pixelBytes);
                Span<ushort> output = cutoffs.AsSpan(y * image.Width, image.Width);
                ref byte source = ref MemoryMarshal.GetReference(row);
                ref ushort destination = ref MemoryMarshal.GetReference(output);
                int x = 0;
                for (; x <= output.Length - lanes; x += lanes)
                {
                    if ((x & 4095) == 0) token.ThrowIfCancellationRequested();
                    int offset = x * pixelBytes;
                    var first = Ssse3.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)offset), firstMask);
                    var second = Ssse3.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)(offset + loadBytes)), secondMask);
                    var third = Ssse3.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)(offset + loadBytes * 2)), thirdMask);
                    var codes = (first | second | third).AsUInt16();
                    var indexed = Avx2.ConvertToVector256Int32(codes);
                    var gathered = Avx2.GatherVector256((int*)lookup, indexed, sizeof(ushort)).AsUInt32() & codeMask;
                    var thresholds = Vector128.Narrow(gathered.GetLower(), gathered.GetUpper());
                    thresholds.StoreUnsafe(ref destination, (nuint)x);
                    var active = ~Vector128.Equals(thresholds, zero);
                    uint activeBits = active.ExtractMostSignificantBits();
                    if (activeBits == 0) continue;
                    validPixels += BitOperations.PopCount(activeBits);
                    var normalized = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(codes & active)) / peak;
                    var low = Avx.ConvertToVector256Double(normalized.GetLower());
                    var high = Avx.ConvertToVector256Double(normalized.GetUpper());
                    sumLow += low;
                    sumHigh += high;
                }
                for (int offset = x * pixelBytes + channelOffset; x < output.Length; x++, offset += pixelBytes)
                {
                    ushort code = BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(offset, sizeof(ushort)));
                    ushort cutoff = cutoffByReferenceCode[code];
                    output[x] = cutoff;
                    if (cutoff == 0) continue;
                    validPixels++;
                    sum += decoded[code];
                }
            }
        }
        return (validPixels, sum + Vector256.Sum(sumLow + sumHigh));
    }

    private static (double Sum, int Covered) MeasureEyeboxPackedBgr48Frame(AlgorithmImageBuffer image, ushort[] cutoffs,
        int channel, int validPixels, CancellationToken token)
    {
        const int pixelBytes = 6, lanes = 8, loadBytes = 16;
        int channelOffset = channel * sizeof(ushort);
        var firstMask = SelectBgr48ChannelBytes(channelOffset, 0);
        var secondMask = SelectBgr48ChannelBytes(channelOffset, loadBytes);
        var thirdMask = SelectBgr48ChannelBytes(channelOffset, loadBytes * 2);
        var peak = Vector256.Create((float)ushort.MaxValue);
        var excluded = Vector128<ushort>.Zero;
        // Every nonzero sample at or above the minimum code lies on a common
        // binary lattice. Its Float32 precision and the total valid-pixel bound
        // ensure that any sum of those samples is exactly representable in double.
        // A code of 2^k gives a normalized float spacing of at least 2^(k - 39),
        // so a 53-bit double can hold the sum of 2^e such samples when k >= e - 14.
        int countExponent = BitOperations.Log2((uint)(validPixels - 1)) + 1;
        ushort minimumExactCode = (ushort)(1 << Math.Max(0, countExponent - 14));
        var minimumBeforeZero = Vector128.Create((ushort)(minimumExactCode - 1));
        var one = Vector128.Create((ushort)1);
        var exactLow = Vector256<double>.Zero;
        var exactHigh = Vector256<double>.Zero;
        bool exactPrefix = true;
        ReadOnlySpan<byte> input = image.Data.Span;
        double sum = 0;
        int covered = 0;
        for (int y = 0; y < image.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            int rowIndex = y * image.Width;
            ReadOnlySpan<byte> row = input.Slice(y * image.Stride, image.Width * pixelBytes);
            ref byte source = ref MemoryMarshal.GetReference(row);
            ref ushort cutoff = ref cutoffs[rowIndex];
            int x = 0;
            for (; x <= image.Width - lanes; x += lanes)
            {
                if ((x & 4095) == 0) token.ThrowIfCancellationRequested();
                var threshold = Vector128.LoadUnsafe(ref cutoff, (nuint)x);
                var active = ~Vector128.Equals(threshold, excluded);
                if (active.ExtractMostSignificantBits() == 0) continue;
                int offset = x * pixelBytes;
                var first = Ssse3.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)offset), firstMask);
                var second = Ssse3.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)(offset + loadBytes)), secondMask);
                var third = Ssse3.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)(offset + loadBytes * 2)), thirdMask);
                var codes = (first | second | third).AsUInt16();
                var passes = Vector128.Equals(Sse2.SubtractSaturate(threshold, codes), excluded) & active;
                covered += BitOperations.PopCount(passes.ExtractMostSignificantBits());
                var activeCodes = codes & active;
                var samples = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(activeCodes)) / peak;
                var low = Avx.ConvertToVector256Double(samples.GetLower());
                var high = Avx.ConvertToVector256Double(samples.GetUpper());
                if (exactPrefix)
                {
                    // Decrementing maps zero to the largest unsigned value.
                    var belowMinimum = Sse2.SubtractSaturate(minimumBeforeZero, activeCodes - one);
                    if (Vector128.EqualsAll(belowMinimum, excluded))
                    {
                        exactLow += low;
                        exactHigh += high;
                        continue;
                    }
                    sum += Vector256.Sum(exactLow + exactHigh);
                    exactPrefix = false;
                }
                // An active smaller sample can introduce rounding. Keep its block
                // and all remaining samples in the original raster order.
                sum += low.GetElement(0);
                sum += low.GetElement(1);
                sum += low.GetElement(2);
                sum += low.GetElement(3);
                sum += high.GetElement(0);
                sum += high.GetElement(1);
                sum += high.GetElement(2);
                sum += high.GetElement(3);
            }
            for (; x < image.Width; x++)
            {
                ushort threshold = cutoffs[rowIndex + x];
                if (threshold == 0) continue;
                ushort code = BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(x * pixelBytes + channelOffset, sizeof(ushort)));
                float value = (float)(code / (double)ushort.MaxValue);
                if (exactPrefix && code != 0 && code < minimumExactCode)
                {
                    sum += Vector256.Sum(exactLow + exactHigh);
                    exactPrefix = false;
                }
                sum += value;
                if (code >= threshold) covered++;
            }
        }
        if (exactPrefix) sum += Vector256.Sum(exactLow + exactHigh);
        return (sum, covered);
    }

    private static (double Sum, int Covered) MeasureEyeboxIntegerFrame(AlgorithmImageBuffer image, float[] baseline,
        float[] decoder, EyeboxScanParameters p, CancellationToken token)
    {
        int channels = image.Format.Channels();
        int sampleBytes = image.Format.BitsPerChannel() / 8;
        int pixelBytes = channels * sampleBytes;
        int channelOffset = channels == 1 ? 0 : p.Channel * sampleBytes;
        bool validateAlpha = channels == 4;
        int alphaOffset = (3 - p.Channel) * sampleBytes;
        double floor = p.ReferenceSignalFloor, minimumRatio = p.MinimumPixelRatio;
        ReadOnlySpan<byte> data = image.Data.Span;
        double sum = 0;
        int covered = 0;
        for (int y = 0; y < image.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> row = data.Slice(y * image.Stride, image.Width * pixelBytes);
            int rowStart = y * image.Width;
            for (int x = 0, offset = channelOffset; x < image.Width; x++, offset += pixelBytes)
            {
                int index = rowStart + x;
                if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
                if (validateAlpha)
                {
                    bool opaque = sampleBytes == 1
                        ? row[offset + alphaOffset] == byte.MaxValue
                        : BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(offset + alphaOffset, sizeof(ushort))) == ushort.MaxValue;
                    if (!opaque) throw TransparentInput();
                }
                float reference = baseline[index];
                if (reference < floor) continue;
                int code = sampleBytes == 1 ? row[offset] : BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(offset, sizeof(ushort)));
                float sample = decoder[code];
                sum += sample;
                if (sample >= reference * minimumRatio) covered++;
            }
        }
        return (sum, covered);
    }

    private static (double Sum, int Covered) MeasureEyeboxDecodedFrame(float[] signal, float[] baseline,
        EyeboxScanParameters p, CancellationToken token)
    {
        double sum = 0;
        int covered = 0;
        for (int i = 0; i < signal.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (baseline[i] < p.ReferenceSignalFloor) continue;
            sum += signal[i];
            if (signal[i] >= baseline[i] * p.MinimumPixelRatio) covered++;
        }
        return (sum, covered);
    }
}
