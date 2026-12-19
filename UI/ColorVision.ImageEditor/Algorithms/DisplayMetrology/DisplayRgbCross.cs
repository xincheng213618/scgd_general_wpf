// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Algorithms;
using OpenCvSharp;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.ImageEditor.Algorithms;

public sealed partial class DisplayMetrologyProvider
{
    // Part of the per-target validity rules shared with the native RGB cross detector.
    private const int MaximumCrossTargetPixels = 8_388_608;

    private sealed record CrossTarget(
        bool Valid,
        string Reason,
        Rect Bounds = default,
        double VerticalAxisX = 0,
        double HorizontalAxisY = 0,
        double VerticalLeft = 0,
        double VerticalRight = 0,
        double HorizontalTop = 0,
        double HorizontalBottom = 0,
        double HorizontalCoverage = 0,
        double VerticalCoverage = 0,
        int RejectedProfiles = 0,
        int SaturatedSamples = 0,
        string Warning = "");

    private sealed record CrossSlot(Rect Bounds, Rect Evidence, string Reason = "", CrossSlot? Expanded = null);

    // Pool every source pixel, preserving thin colored arms. This union is for location only;
    // all edge measurements below read independent channels at source resolution.
    private static (float[][] Channels, int Width, int Height, int Step) CrossLocatorImage(
        AlgorithmImageBuffer input, Rect search, double exponent, CancellationToken token)
    {
        int step = Math.Max(1, (Math.Max(search.Width, search.Height) + 1599) / 1600);
        int width = (search.Width + step - 1) / step, height = (search.Height + step - 1) / step;
        float[][] channels = [new float[width * height], new float[width * height], new float[width * height]];
        int count = input.Format.Channels(), bytes = input.Format.BitsPerChannel() / 8;
        if (input.Format == AlgorithmImageFormat.Bgr48 && BitConverter.IsLittleEndian)
        {
            const int pixelsPerWorker = 1024 * 1024;
            float[]? decoder = exponent != 1
                ? GetCrossGammaDecoder(input, exponent, (long)search.Width * search.Height)
                : null;
            // A positive exponent preserves code order, so decoding can follow max pooling.
            double poolExponent = decoder == null ? exponent : 1;
            int workers = Math.Min(8, Math.Min(Environment.ProcessorCount,
                Math.Min(height, (int)((long)search.Width * search.Height / pixelsPerWorker))));
            if (workers <= 1)
                PoolBgr48LocatorRows(input, search, poolExponent, channels, width, step, 0, height, token);
            else
                Parallel.For(0, workers, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = workers },
                    worker => PoolBgr48LocatorRows(input, search, poolExponent, channels, width, step,
                        height * worker / workers, height * (worker + 1) / workers, token));
            if (decoder != null) DecodeBgr48CrossLocator(channels, decoder, token);
            return (channels, width, height, step);
        }
        if (input.Format is AlgorithmImageFormat.Bgr24 or AlgorithmImageFormat.Bgra32)
        {
            PoolByteLocatorRows(input, search, exponent, channels, width, height, step, token);
            return (channels, width, height, step);
        }
        ReadOnlySpan<byte> data = input.Data.Span;
        if (step > 1 && (bytes is 1 or 2))
        {
            int maximum = bytes == 1 ? byte.MaxValue : ushort.MaxValue;
            // Integer codes are exact in float storage. Pool them in source row order,
            // preserving alpha validation, then decode only the preview cell maxima.
            for (int y = 0; y < search.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < search.Width; x++)
                {
                    int offset = (search.Y + y) * input.Stride + (search.X + x) * count * bytes;
                    int index = y / step * width + x / step;
                    for (int c = 0; c < count; c++)
                    {
                        int sample = bytes == 1 ? data[offset + c] : System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset + c * bytes, 2));
                        if (c == 3 && sample != maximum) throw new MeasurementException("transparent_input", "显示计量要求不透明图像。");
                        if (c < 3) channels[2 - c][index] = Math.Max(channels[2 - c][index], (float)sample);
                    }
                }
            }
            for (int c = 0; c < channels.Length; c++)
                for (int y = 0; y < height; y++)
                {
                    token.ThrowIfCancellationRequested();
                    for (int x = 0; x < width; x++)
                    {
                        int index = y * width + x;
                        double value = bytes == 1 ? channels[c][index] / 255d : channels[c][index] / 65535d;
                        channels[c][index] = (float)(exponent == 1 ? value : Math.Pow(value, exponent));
                    }
                }
            return (channels, width, height, step);
        }
        for (int y = 0; y < search.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < search.Width; x++)
            {
                int offset = (search.Y + y) * input.Stride + (search.X + x) * count * bytes;
                for (int c = 0; c < count; c++)
                {
                    double value = CrossSample(data, offset + c * bytes, bytes);
                    if (!double.IsFinite(value) || value < 0 || value > 1)
                        throw new MeasurementException("invalid_signal", $"像素 ({search.X + x},{search.Y + y}) 通道 {c} 不在有限 [0,1] 范围内。");
                    if (c == 3 && value != 1) throw new MeasurementException("transparent_input", "显示计量要求不透明图像。");
                    if (c < 3)
                    {
                        int i = y / step * width + x / step;
                        channels[2 - c][i] = Math.Max(channels[2 - c][i], (float)(exponent == 1 ? value : Math.Pow(value, exponent)));
                    }
                }
            }
        }
        return (channels, width, height, step);
    }

    private static void PoolByteLocatorRows(AlgorithmImageBuffer input, Rect search, double exponent, float[][] channels,
        int width, int height, int step, CancellationToken token)
    {
        Span<float> decoded = stackalloc float[byte.MaxValue + 1];
        for (int code = 0; code < decoded.Length; code++)
        {
            double normalized = code / 255d;
            decoded[code] = (float)(exponent == 1 ? normalized : Math.Pow(normalized, exponent));
        }

        int pixelBytes = input.Format.Channels();
        bool hasAlpha = pixelBytes == 4;
        int cellBytes = step * pixelBytes;
        int rowBytes = search.Width * pixelBytes;
        ReadOnlySpan<byte> data = input.Data.Span;
        float[] red = channels[0], green = channels[1], blue = channels[2];
        for (int py = 0; py < height; py++)
        {
            int firstRow = py * step;
            int endRow = Math.Min(firstRow + step, search.Height);
            int firstCell = py * width;
            int endCell = firstCell + width;
            for (int y = firstRow; y < endRow; y++)
            {
                token.ThrowIfCancellationRequested();
                ReadOnlySpan<byte> row = data.Slice((search.Y + y) * input.Stride + search.X * pixelBytes, rowBytes);
                for (int cell = firstCell, offset = 0; cell < endCell; cell++)
                {
                    int end = Math.Min(offset + cellBytes, rowBytes);
                    byte b = 0, g = 0, r = 0;
                    for (; offset < end; offset += pixelBytes)
                    {
                        if (hasAlpha && row[offset + 3] != byte.MaxValue)
                            throw new MeasurementException("transparent_input", "显示计量要求不透明图像。");
                        b = Math.Max(b, row[offset]);
                        g = Math.Max(g, row[offset + 1]);
                        r = Math.Max(r, row[offset + 2]);
                    }
                    blue[cell] = Math.Max(blue[cell], b);
                    green[cell] = Math.Max(green[cell], g);
                    red[cell] = Math.Max(red[cell], r);
                }
            }

            // Positive decoding is monotonic, so maxima can be decoded once the cells are complete.
            for (int cell = firstCell; cell < endCell; cell++)
            {
                red[cell] = decoded[(int)red[cell]];
                green[cell] = decoded[(int)green[cell]];
                blue[cell] = decoded[(int)blue[cell]];
            }
        }
    }

    private static void PoolBgr48LocatorRows(AlgorithmImageBuffer input, Rect search, double exponent, float[][] channels,
        int width, int step, int firstRow, int endRow, CancellationToken token)
    {
        // Positive decoding is monotonic, so the original integers can be pooled first.
        // Each worker pools a disjoint range of complete cells, with its own scratch row.
        // Combine source rows with SIMD before reducing each horizontal cell.
        ReadOnlySpan<byte> data = input.Data.Span;
        int rowSamples = search.Width * 3;
        ushort[]? pooledRow = step > 1 && Vector.IsHardwareAccelerated ? ArrayPool<ushort>.Shared.Rent(rowSamples) : null;
        try
        {
            for (int py = firstRow; py < endRow; py++)
            {
                int y0 = py * step, y1 = Math.Min(y0 + step, search.Height);
                if (pooledRow != null)
                {
                    token.ThrowIfCancellationRequested();
                    Span<ushort> maxima = pooledRow.AsSpan(0, rowSamples);
                    MemoryMarshal.Cast<byte, ushort>(data.Slice((search.Y + y0) * input.Stride + search.X * 6, search.Width * 6)).CopyTo(maxima);
                    int lanes = Vector<ushort>.Count;
                    for (int y = y0 + 1; y < y1; y++)
                    {
                        token.ThrowIfCancellationRequested();
                        var row = MemoryMarshal.Cast<byte, ushort>(data.Slice((search.Y + y) * input.Stride + search.X * 6, search.Width * 6));
                        int x = 0;
                        for (; x <= row.Length - lanes; x += lanes)
                            Vector.Max(new Vector<ushort>(row.Slice(x, lanes)), new Vector<ushort>(maxima.Slice(x, lanes))).CopyTo(maxima.Slice(x, lanes));
                        for (; x < row.Length; x++) maxima[x] = Math.Max(maxima[x], row[x]);
                    }
                }
                for (int px = 0; px < width; px++)
                {
                    token.ThrowIfCancellationRequested();
                    int x0 = px * step, x1 = Math.Min(x0 + step, search.Width);
                    int blue = 0, green = 0, red = 0;
                    if (pooledRow != null)
                    {
                        for (int x = x0 * 3; x < x1 * 3; x += 3)
                        {
                            blue = Math.Max(blue, pooledRow[x]);
                            green = Math.Max(green, pooledRow[x + 1]);
                            red = Math.Max(red, pooledRow[x + 2]);
                        }
                    }
                    else
                    {
                        for (int y = y0; y < y1; y++)
                        {
                            var row = MemoryMarshal.Cast<byte, ushort>(data.Slice((search.Y + y) * input.Stride + (search.X + x0) * 6, (x1 - x0) * 6));
                            for (int x = 0; x < row.Length; x += 3)
                            {
                                blue = Math.Max(blue, row[x]);
                                green = Math.Max(green, row[x + 1]);
                                red = Math.Max(red, row[x + 2]);
                            }
                        }
                    }
                    int index = py * width + px;
                    channels[0][index] = (float)(exponent == 1 ? red / 65535d : Math.Pow(red / 65535d, exponent));
                    channels[1][index] = (float)(exponent == 1 ? green / 65535d : Math.Pow(green / 65535d, exponent));
                    channels[2][index] = (float)(exponent == 1 ? blue / 65535d : Math.Pow(blue / 65535d, exponent));
                }
            }
        }
        finally
        {
            if (pooledRow != null) ArrayPool<ushort>.Shared.Return(pooledRow);
        }
    }

    private static void DecodeBgr48CrossLocator(float[][] channels, float[] decoder, CancellationToken token)
    {
        foreach (float[] channel in channels)
        {
            for (int index = 0; index < channel.Length; index++)
            {
                if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
                // The Float32 round trip of a normalized UInt16 code differs by
                // less than 0.004 codes, including the Float32 multiplication.
                int code = (int)(channel[index] * ushort.MaxValue + 0.5f);
                channel[index] = decoder[code];
            }
        }
    }

    private static float[]? GetCrossGammaDecoder(AlgorithmImageBuffer input, double exponent, long pixels)
        => input.Format == AlgorithmImageFormat.Bgr48 && exponent != 1 && pixels >= ushort.MaxValue + 1
            ? CreateIntegerSignalDecoder(input.Format, exponent, ushort.MaxValue + 1)
            : null;

    private static double CrossSample(ReadOnlySpan<byte> data, int offset, int bytes) => bytes == 1 ? data[offset] / 255.0
        : bytes == 2 ? System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2)) / 65535.0
        : BitConverter.Int32BitsToSingle(System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4)));

    private static CrossSlot[] LocateCrossArray(AlgorithmImageBuffer input, float[][] channels, int width, int height, int step,
        Rect search, RgbCrossRegistrationParameters p, CancellationToken token, out int candidateCount)
    {
        int sourceWidth = search.Width, sourceHeight = search.Height;
        var signal = new float[width * height];
        for (int i = 0; i < signal.Length; i++) signal[i] = Math.Max(channels[0][i], Math.Max(channels[1][i], channels[2][i]));
        const int minimumRadixCells = 512 * 1024;
        // Median/MAD tolerate sparse highlights and hot pixels without a manual noise setting.
        double minimum;
        float deviationMedian;
        if (signal.Length >= minimumRadixCells && input.Format.BitsPerChannel() is 8 or 16)
        {
            var histogram = new int[1 << 16];
            minimum = SelectCrossLocatorMedian(signal, histogram, null, token);
            deviationMedian = SelectCrossLocatorMedian(signal, histogram, minimum, token);
        }
        else
        {
            var deviations = (float[])signal.Clone();
            minimum = SelectCrossUpperMedian(deviations, token);
            for (int i = 0; i < deviations.Length; i++) deviations[i] = (float)Math.Abs(signal[i] - minimum);
            deviationMedian = SelectCrossUpperMedian(deviations, token);
        }
        double contrast = signal.Max() - minimum;
        double locatorFloor = minimum + Math.Max(p.MinimumContrast, 6 * deviationMedian);
        candidateCount = 0;
        CrossSlot[] Reject(string reason) => Enumerable.Range(0, p.Rows * p.Columns).Select(_ => new CrossSlot(default, default, reason)).ToArray();
        if (contrast < p.MinimumContrast) return Reject("low_contrast");
        // Separate location from edge measurement: discover each luminous footprint at
        // the configured signal floor, then use that footprint's own peak. A bright
        // row must not remove dimmer rows or split their arms into separate targets.
        var mask = new byte[signal.Length];
        int foregroundPixels = 0;
        for (int i = 0; i < signal.Length; i++)
        {
            if (signal[i] >= locatorFloor)
            {
                mask[i] = 255;
                foregroundPixels++;
            }
        }
        var located = new List<Rect>();
        var footprints = new List<Rect>();
        foreach (var component in Components(mask, signal, width, height, token, new int[foregroundPixels])
            .Where(c => c.Area >= 5 && c.Bounds.Width >= 3 && c.Bounds.Height >= 3))
        {
            Rect footprint = component.Bounds;
            var rowScores = new double[footprint.Height]; var columnScores = new double[footprint.Width];
            double peak = minimum;
            for (int y = footprint.Y; y < footprint.Bottom; y++)
                for (int x = footprint.X; x < footprint.Right; x++)
                {
                    double value = signal[y * width + x]; peak = Math.Max(peak, value);
                    rowScores[y - footprint.Y] += value - minimum; columnScores[x - footprint.X] += value - minimum;
                }
            // Compact filled noise spots have no narrow horizontal or vertical arm.
            // Retain ambiguous cross-shaped candidates for the detailed validity check.
            double rowLevel = rowScores.Max() * p.AxisBandThreshold, columnLevel = columnScores.Max() * p.AxisBandThreshold;
            int broadRows = rowScores.Count(v => v >= rowLevel);
            int broadColumns = columnScores.Count(v => v >= columnLevel);
            if (broadRows >= footprint.Height / 2.0 && broadColumns >= footprint.Width / 2.0) continue;
            double level = minimum + (peak - minimum) * p.TargetThreshold;
            int left = footprint.Right, top = footprint.Bottom, right = footprint.X, bottom = footprint.Y;
            for (int y = footprint.Y; y < footprint.Bottom; y++)
                for (int x = footprint.X; x < footprint.Right; x++)
                    if (signal[y * width + x] >= level)
                    { left = Math.Min(left, x); top = Math.Min(top, y); right = Math.Max(right, x + 1); bottom = Math.Max(bottom, y + 1); }
            if (right - left < 3 || bottom - top < 3) continue;
            bool spansSearch = (footprint.X == 0 && footprint.Right == width)
                || (footprint.Y == 0 && footprint.Bottom == height);
            bool peakIsInterior = left > 0 && top > 0 && right < width && bottom < height;
            // A curved rim can cross the whole search area at the noise floor while
            // only its interior highlights enter the peak envelope. Keep candidates
            // with straight-arm support and leave clipped peak envelopes diagnosable.
            if (spansSearch && peakIsInterior && !HasCrossArmSupport(signal, width, footprint, locatorFloor, token))
                continue;
            Rect sourceFootprint = new(footprint.X * step, footprint.Y * step,
                Math.Min(footprint.Width * step, sourceWidth - footprint.X * step),
                Math.Min(footprint.Height * step, sourceHeight - footprint.Y * step));
            // Max pooling can join disconnected hot pixels into a false target. Check
            // the same minimum connected support at source resolution; a dim or
            // single-color real target still participates in array ambiguity checks.
            if (step > 1 && !HasSourceCrossComponent(input,
                new Rect(sourceFootprint.X + search.X, sourceFootprint.Y + search.Y, sourceFootprint.Width, sourceFootprint.Height),
                locatorFloor, p.DecodeExponent, token)) continue;
            located.Add(new Rect(left * step, top * step,
                Math.Min((right - left) * step, sourceWidth - left * step),
                Math.Min((bottom - top) * step, sourceHeight - top * step)));
            footprints.Add(sourceFootprint);
        }
        Rect[] candidates = located.ToArray();
        candidateCount = candidates.Length;
        if (candidates.Length == 0) return Reject("cross_missing");
        // An axis-aligned array must have the configured number of disjoint row
        // and column envelopes. Overlapping/diagonal layouts do not get arbitrary sorted labels.
        List<List<Rect>> Group(bool horizontal)
        {
            var groups = new List<List<Rect>>();
            double end = -1;
            foreach (Rect r in candidates.OrderBy(r => horizontal ? r.X : r.Y))
            {
                int start = horizontal ? r.X : r.Y;
                if (start >= end) groups.Add(new List<Rect>());
                groups[^1].Add(r);
                end = Math.Max(end, horizontal ? r.Right : r.Bottom);
            }
            return groups;
        }
        var rows = Group(false); var columns = Group(true);
        if (rows.Count != p.Rows || columns.Count != p.Columns)
            return Reject(candidates.Length > p.Rows * p.Columns ? "duplicate_or_extra_candidates" : candidates.Length < p.Rows * p.Columns ? "missing_array_structure" : "array_order_ambiguous");
        var slots = new CrossSlot[p.Rows * p.Columns];
        for (int r = 0; r < p.Rows; r++)
            for (int c = 0; c < p.Columns; c++)
            {
                Rect[] matches = rows[r].Intersect(columns[c]).ToArray();
                if (matches.Length != 1)
                {
                    slots[r * p.Columns + c] = new(default, default, matches.Length == 0 ? "cross_missing" : "duplicate_crosses");
                    continue;
                }
                Rect evidence = matches[0];
                int candidateIndex = Array.IndexOf(candidates, evidence);
                CrossSlot slot = CreateCrossSlot(evidence, candidates, candidateIndex, search, step);
                if (slot.Reason.Length == 0 && footprints[candidateIndex] != evidence)
                {
                    // Keep the low-noise footprint only as a recovery candidate. Normal
                    // measurements retain their existing geometry and sampling positions.
                    CrossSlot expanded = CreateCrossSlot(footprints[candidateIndex], footprints, candidateIndex, search, step);
                    if (expanded.Reason.Length == 0) slot = slot with { Expanded = expanded };
                }
                slots[r * p.Columns + c] = slot;
            }
        return slots;
    }

    private static bool HasCrossArmSupport(float[] signal, int width, Rect footprint, double floor, CancellationToken token)
    {
        // Require at least one scanline to cover a quarter of its span at the locator floor.
        // A true arm can be dim or interrupted, so count support without requiring continuity.
        int minimumRowSupport = (footprint.Width + 3) / 4;
        int minimumColumnSupport = (footprint.Height + 3) / 4;
        var columnSupport = new int[footprint.Width];
        for (int y = footprint.Y; y < footprint.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            int rowSupport = 0;
            int offset = y * width + footprint.X;
            for (int x = 0; x < footprint.Width; x++)
            {
                if (signal[offset + x] < floor) continue;
                if (++rowSupport >= minimumRowSupport || ++columnSupport[x] >= minimumColumnSupport)
                    return true;
            }
        }
        return false;
    }

    private static bool HasSourceCrossComponent(AlgorithmImageBuffer input, Rect footprint, double floor, double exponent, CancellationToken token)
    {
        // Resource limits cannot turn an unverified candidate into absent noise.
        // Preserve oversized candidates; existing slot validation still applies.
        if ((long)footprint.Width * footprint.Height > MaximumCrossTargetPixels) return true;
        var signal = new float[footprint.Width * footprint.Height];
        var mask = new byte[signal.Length];
        int channels = input.Format.Channels(), bytes = input.Format.BitsPerChannel() / 8;
        ReadOnlySpan<byte> data = input.Data.Span;
        for (int y = 0; y < footprint.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < footprint.Width; x++)
            {
                int offset = (footprint.Y + y) * input.Stride + (footprint.X + x) * channels * bytes;
                float maximum = 0;
                for (int channel = 0; channel < 3; channel++)
                {
                    double value = CrossSample(data, offset + channel * bytes, bytes);
                    maximum = Math.Max(maximum, (float)(exponent == 1 ? value : Math.Pow(value, exponent)));
                }
                int index = y * footprint.Width + x;
                signal[index] = maximum;
                if (maximum >= floor) mask[index] = 255;
            }
        }
        return Components(mask, signal, footprint.Width, footprint.Height, token)
            .Any(component => component.Area >= 5 && component.Bounds.Width >= 3 && component.Bounds.Height >= 3);
    }

    private static CrossSlot CreateCrossSlot(Rect evidence, IReadOnlyList<Rect> candidates, int candidateIndex, Rect search, int step)
    {
        int padX = Math.Max(4 * step, evidence.Width / 2), padY = Math.Max(4 * step, evidence.Height / 2);
        int left = Math.Max(0, evidence.X - padX), top = Math.Max(0, evidence.Y - padY);
        int right = Math.Min(search.Width, evidence.Right + padX), bottom = Math.Min(search.Height, evidence.Bottom + padY);
        Rect roi = new(left, top, right - left, bottom - top);
        string reason = "";
        for (int i = 0; i < candidates.Count; i++)
            if (i != candidateIndex && roi.IntersectsWith(candidates[i])) reason = "target_roi_overlap";
        if ((long)roi.Width * roi.Height > MaximumCrossTargetPixels) reason = "target_roi_budget_exceeded";
        if (evidence.X == 0 || evidence.Y == 0 || evidence.Right >= search.Width || evidence.Bottom >= search.Height) reason = "cross_clipped";
        roi.X += search.X; roi.Y += search.Y;
        evidence.X += search.X; evidence.Y += search.Y;
        return new(roi, evidence, reason);
    }

    private static float SelectCrossLocatorMedian(ReadOnlySpan<float> signal, int[] histogram, double? center,
        CancellationToken token)
    {
        // Unsigned IEEE-754 words have the same order as nonnegative finite floats.
        // Source intensity division and float-rounded deviations stay unchanged.
        const int WordBits = 16;
        const uint WordMask = (1u << WordBits) - 1;
        const int BlockSize = 4096;
        bool deviations = center.HasValue;
        double middleValue = center.GetValueOrDefault();
        int rank = signal.Length / 2;
        uint prefix = 0;
        for (int shift = WordBits; shift >= 0; shift -= WordBits)
        {
            Array.Clear(histogram);
            for (int start = 0; start < signal.Length; start += BlockSize)
            {
                token.ThrowIfCancellationRequested();
                ReadOnlySpan<float> block = signal.Slice(start, Math.Min(BlockSize, signal.Length - start));
                foreach (float sample in block)
                {
                    float value = deviations ? (float)Math.Abs(sample - middleValue) : sample;
                    uint bits = BitConverter.SingleToUInt32Bits(value);
                    if (shift != 0 || (bits >> WordBits) == prefix)
                        histogram[(int)((bits >> shift) & WordMask)]++;
                }
            }
            int bucket = 0;
            while (rank >= histogram[bucket]) rank -= histogram[bucket++];
            prefix = (prefix << WordBits) | (uint)bucket;
        }
        return BitConverter.UInt32BitsToSingle(prefix);
    }

    private static float SelectCrossUpperMedian(float[] values, CancellationToken token)
        => SelectCrossRank(values, values.Length / 2, token);

    private static T SelectCrossRank<T>(T[] values, int rank, CancellationToken token) where T : IFloatingPointIeee754<T>
    {
        // Both the locator and integer profiles supply nonempty, finite signals. Three-way
        // partitioning handles repeated dark values in one pass. Bound the number
        // of partitions and fall back to sorting for adversarial arrangements.
        int left = 0, right = values.Length - 1;
        int remaining = 2 * BitOperations.Log2((uint)values.Length) + 1;
        while (left < right)
        {
            token.ThrowIfCancellationRequested();
            if (remaining-- == 0)
            {
                Array.Sort(values, left, right - left + 1);
                return values[rank];
            }
            T a = values[left], b = values[left + (right - left) / 2], c = values[right];
            T pivot = T.Max(T.Min(a, b), T.Min(T.Max(a, b), c));
            int lower = left, scan = left, upper = right;
            while (scan <= upper)
            {
                T value = values[scan];
                if (value < pivot)
                {
                    (values[lower], values[scan]) = (values[scan], values[lower]);
                    lower++; scan++;
                }
                else if (value > pivot)
                {
                    (values[scan], values[upper]) = (values[upper], values[scan]);
                    upper--;
                }
                else scan++;
            }
            if (rank < lower) right = lower - 1;
            else if (rank > upper) left = upper + 1;
            else return pivot;
        }
        return values[rank];
    }

    private static CrossTarget LocateCross(AlgorithmImageBuffer input, int channel, CrossSlot slot,
        RgbCrossRegistrationParameters p, CancellationToken token, int pointIndex, string channelName, List<IReadOnlyDictionary<string, JsonElement>> profiles)
    {
        if (slot.Reason.Length != 0) return new(false, slot.Reason);
        Rect roi = slot.Bounds, evidence = slot.Evidence;
        if (evidence.X == 0 || evidence.Y == 0 || evidence.Right >= input.Width || evidence.Bottom >= input.Height)
            return new(false, "cross_clipped");
        int channels = input.Format.Channels(), bytes = input.Format.BitsPerChannel() / 8;
        bool integerSignal = bytes is 1 or 2;
        var values = new float[roi.Width * roi.Height];
        int histogramBins = bytes == 1 ? byte.MaxValue + 1 : ushort.MaxValue + 1;
        // Integer ROIs can select the exact upper median by counting samples.
        // Positive decoding preserves their ordering, including float rounding ties.
        // For smaller integer ROIs, selection uses less scratch space than the bins.
        int[]? histogram = (bytes is 1 or 2) && values.Length >= histogramBins ? new int[histogramBins] : null;
        if (p.DecodeExponent == 1 || histogram == null
            || GetCrossGammaDecoder(input, p.DecodeExponent, values.Length) is not { } decoder)
        {
            ReadOnlySpan<byte> data = input.Data.Span;
            for (int y = 0; y < roi.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                if (histogram != null && bytes == 1)
                {
                    for (int x = 0; x < roi.Width; x++)
                    {
                        int offset = (roi.Y + y) * input.Stride + (roi.X + x) * channels + channel;
                        byte sample = data[offset];
                        histogram[sample]++;
                        double value = sample / 255d;
                        values[y * roi.Width + x] = (float)(p.DecodeExponent == 1 ? value : Math.Pow(value, p.DecodeExponent));
                    }
                    continue;
                }
                for (int x = 0; x < roi.Width; x++)
                {
                    int offset = (roi.Y + y) * input.Stride + (roi.X + x) * channels * bytes + channel * bytes;
                    double value;
                    if (histogram != null)
                    {
                        ushort sample = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
                        histogram[sample]++;
                        value = sample / 65535d;
                    }
                    else value = CrossSample(data, offset, bytes);
                    values[y * roi.Width + x] = (float)(p.DecodeExponent == 1 ? value : Math.Pow(value, p.DecodeExponent));
                }
            }
        }
        else
        {
            DecodeBgr48CrossRoi(input, roi, channel, decoder, values, histogram, token);
        }
        int saturatedSamples = values.Count(value => value >= 1);
        // Sparse dark noise must not become the background level of an entire ROI.
        double minimum;
        if (histogram != null)
        {
            int remaining = values.Length / 2, median = 0;
            while (remaining >= histogram[median]) remaining -= histogram[median++];
            double normalizedMedian = bytes == 1 ? median / 255d : median / 65535d;
            minimum = (float)(p.DecodeExponent == 1 ? normalizedMedian : Math.Pow(normalizedMedian, p.DecodeExponent));
        }
        else
        {
            var background = (float[])values.Clone();
            if (integerSignal) minimum = SelectCrossUpperMedian(background, token);
            else
            {
                Array.Sort(background);
                minimum = background[background.Length / 2];
            }
        }
        if (values.Max() - minimum < p.MinimumContrast) return new(false, "low_contrast");
        var rows = new double[roi.Height]; var columns = new double[roi.Width];
        for (int y = 0; y < roi.Height; y++)
            for (int x = 0; x < roi.Width; x++)
            {
                double value = values[y * roi.Width + x] - minimum;
                rows[y] += value; columns[x] += value;
            }
        var horizontal = FindAxisBand(rows, p.AxisBandThreshold);
        var vertical = FindAxisBand(columns, p.AxisBandThreshold);
        if (horizontal.RunCount == 0 || vertical.RunCount == 0) return new(false, "axis_not_found");
        if (horizontal.Last - horizontal.First >= evidence.Height / 2 || vertical.Last - vertical.First >= evidence.Width / 2)
            return new(false, "not_a_cross");
        if (evidence.Width < roi.Width * p.MinimumArmSpanFraction || evidence.Height < roi.Height * p.MinimumArmSpanFraction)
            return new(false, "cross_arm_too_short");

        // Identical sampling positions across channels; discard the middle half where the
        // perpendicular arm crosses. Per-profile thresholds retain dim arms alongside bright ones.
        (bool Valid, string Reason, double First, double Last, double Coverage, int Rejected, int MultipleBands, bool IncompleteCoverage) Edges(bool alongHorizontal)
        {
            var firstEdges = new List<double>(); var lastEdges = new List<double>();
            int rejected = 0, multipleBands = 0;
            bool incompleteCoverage = false;
            double coverage = 1;
            int start = alongHorizontal ? evidence.X - roi.X : evidence.Y - roi.Y;
            int length = alongHorizontal ? evidence.Width : evidence.Height;
            int transverseLength = alongHorizontal ? roi.Height : roi.Width;
            // Reuse scratch storage across the arm's profiles; diagnostics retain
            // only serialized scalars, never references to these mutable buffers.
            var profile = new double[transverseLength];
            var scratch = new double[transverseLength];
            string pointId = $"P{pointIndex + 1}", arm = alongHorizontal ? "horizontal" : "vertical";
            for (int side = 0; side < 2; side++)
            {
                int count = 0, attempted = 0;
                // Inner part of each outer quarter avoids endpoint falloff and the junction.
                int from = start + (int)(length * (side == 0 ? 0.10 : 0.75));
                int to = start + (int)(length * (side == 0 ? 0.25 : 0.90));
                for (int position = from; position < to; position++)
                {
                    token.ThrowIfCancellationRequested();
                    attempted++;
                    for (int t = 0; t < transverseLength; t++) profile[t] = alongHorizontal ? values[t * roi.Width + position] : values[position * roi.Width + t];
                    void Diagnostic(string status, int runs, double? first = null, double? last = null)
                    {
                        // One owned JSON document per row instead of one per cell.
                        JsonElement row = AlgorithmJson.ToElement(new
                        {
                            point = pointId, channel = channelName, arm,
                            side = side == 0 ? "negative" : "positive", samplePosition_px = position + (alongHorizontal ? roi.X : roi.Y),
                            status, thresholdRunCount = runs, firstEdge_px = first, lastEdge_px = last,
                        });
                        profiles.Add(row.EnumerateObject().ToDictionary(property => property.Name, property => property.Value));
                    }
                    profile.CopyTo(scratch, 0);
                    double low = CrossProfileMedian(scratch, integerSignal, token);
                    double high = integerSignal ? profile.Max() : scratch[^1];
                    // The target already passed MinimumContrast. Dim outer arms are judged
                    // against their local noise, not the brighter crossing at the centre.
                    for (int t = 0; t < transverseLength; t++) scratch[t] = Math.Abs(profile[t] - low);
                    double noise = CrossProfileMedian(scratch, integerSignal, token);
                    double quantum = bytes == 1 ? 1.0 / 255 : bytes == 2 ? 1.0 / 65535 : 1e-6;
                    if (high - low < Math.Max(6 * noise, 2 * quantum)) { Diagnostic("low_contrast", 0); continue; }
                    for (int t = 0; t < transverseLength; t++) scratch[t] = profile[t] - low;
                    var band = FindArmBand(scratch, p.TargetThreshold);
                    if (!band.Valid) { Diagnostic("arm_edges_not_found", band.RunCount); continue; }
                    if (band.First == 0 || band.Last == transverseLength - 1) { Diagnostic("cross_clipped", band.RunCount); continue; }
                    if (band.Last - band.First >= transverseLength / 2) { Diagnostic("not_a_cross", band.RunCount); continue; }
                    double level = low + (high - low) * p.TargetThreshold;
                    double first = band.First - 1 + (level - profile[band.First - 1]) / (profile[band.First] - profile[band.First - 1]);
                    double last = band.Last + (profile[band.Last] - level) / (profile[band.Last] - profile[band.Last + 1]);
                    if (band.RunCount > 1) multipleBands++;
                    Diagnostic(band.RunCount > 1 ? "valid_multi_peak_envelope" : "valid", band.RunCount, first + (alongHorizontal ? roi.Y : roi.X), last + (alongHorizontal ? roi.Y : roi.X));
                    firstEdges.Add(first); lastEdges.Add(last); count++;
                }
                rejected += attempted - count;
                coverage = Math.Min(coverage, attempted == 0 ? 0 : (double)count / attempted);
                if (attempted == 0 || count < Math.Max(1, attempted * p.MinimumArmCoverage))
                    incompleteCoverage = true;
            }
            if (firstEdges.Count == 0) return (false, "arm_edges_not_found", 0, 0, coverage, rejected, multipleBands, incompleteCoverage);
            return (true, "", Median(firstEdges), Median(lastEdges), coverage, rejected, multipleBands, incompleteCoverage);
        }
        var h = Edges(true); var v = Edges(false);
        if (!h.Valid || !v.Valid) return new(false, string.Join(";", new[] { h.Valid ? null : $"horizontal:{h.Reason}", v.Valid ? null : $"vertical:{v.Reason}" }.Where(reason => reason != null)),
            HorizontalCoverage: h.Coverage, VerticalCoverage: v.Coverage, RejectedProfiles: h.Rejected + v.Rejected, SaturatedSamples: saturatedSamples);
        return new(true, "", evidence, roi.X + (v.First + v.Last) / 2, roi.Y + (h.First + h.Last) / 2,
            roi.X + v.First, roi.X + v.Last, roi.Y + h.First, roi.Y + h.Last, h.Coverage, v.Coverage, h.Rejected + v.Rejected, saturatedSamples,
            string.Join(";", new[] {
                horizontal.RunCount > 1 || vertical.RunCount > 1 ? "multiple_axis_bands" : null,
                h.MultipleBands + v.MultipleBands > 0 ? "multiple_arm_bands" : null,
                h.IncompleteCoverage || v.IncompleteCoverage ? "partial_arm_coverage" : null }.Where(w => w != null)));
    }

    private static void DecodeBgr48CrossRoi(AlgorithmImageBuffer input, Rect roi, int channel, float[] decoder,
        float[] values, int[] histogram, CancellationToken token)
    {
        ReadOnlySpan<byte> data = input.Data.Span;
        int rowBytes = roi.Width * 6;
        for (int y = 0; y < roi.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> row = data.Slice((roi.Y + y) * input.Stride + roi.X * 6, rowBytes);
            Span<float> output = values.AsSpan(y * roi.Width, roi.Width);
            int offset = channel * 2;
            for (int x = 0; x < output.Length; x++, offset += 6)
            {
                ushort code = BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(offset, 2));
                histogram[code]++;
                output[x] = decoder[code];
            }
        }
    }

    private static double CrossProfileMedian(double[] values, bool integerSignal, CancellationToken token)
    {
        int middle = values.Length / 2;
        if (!integerSignal)
        {
            // Keep the floating-point path's sorting behavior for signed zeros.
            Array.Sort(values);
            return values.Length % 2 == 0 ? (values[middle - 1] + values[middle]) / 2 : values[middle];
        }

        double upper = SelectCrossRank(values, middle, token);
        if (values.Length % 2 != 0) return upper;
        // Selection keeps all lower ranks in the prefix.
        double lower = values[0];
        for (int i = 1; i < middle; i++) lower = Math.Max(lower, values[i]);
        return (lower + upper) / 2;
    }

    private static double Median(List<double> values)
    {
        values.Sort(); int middle = values.Count / 2;
        return values.Count % 2 == 0 ? (values[middle - 1] + values[middle]) / 2 : values[middle];
    }

    private static (bool Valid, int First, int Last, int RunCount) FindAxisBand(double[] scores, double thresholdFraction)
    {
        double maximum = scores.Max(), threshold = maximum * thresholdFraction;
        int peak = Array.IndexOf(scores, maximum), first = peak, last = peak;
        while (first > 0 && scores[first - 1] >= threshold) first--;
        while (last + 1 < scores.Length && scores[last + 1] >= threshold) last++;
        int runs = 0;
        for (int i = 0; i < scores.Length; i++)
            if (scores[i] >= threshold && (i == 0 || scores[i - 1] < threshold)) runs++;
        return (maximum > 0 && runs == 1, first, last, runs);
    }

    // A found arm can contain several bright bands. Measure their outer threshold
    // envelope rather than choosing one peak or treating multiplicity as missing data.
    // The original signal and configured edge threshold remain unchanged.
    private static (bool Valid, int First, int Last, int RunCount) FindArmBand(double[] scores, double thresholdFraction)
    {
        var band = FindAxisBand(scores, thresholdFraction);
        if (band.RunCount <= 1) return band;
        double threshold = scores.Max() * thresholdFraction;
        int first = Array.FindIndex(scores, value => value >= threshold);
        int last = Array.FindLastIndex(scores, value => value >= threshold);
        return (true, first, last, band.RunCount);
    }

    internal static Rect ResolveCrossSearchRegion(AlgorithmRoi? roi, AlgorithmImageBuffer input)
    {
        if (roi == null) return new Rect(0, 0, input.Width, input.Height);
        if (roi is not RectangleAlgorithmRoi rectangle || !rectangle.Validate().IsValid)
            throw new MeasurementException("rectangle_roi_required", "十字仅支持有效的矩形搜索区域。");
        AlgorithmPoint start = AlgorithmCoordinates.ToPixel(new(rectangle.X, rectangle.Y), rectangle.CoordinateSpace, input.DpiX, input.DpiY);
        AlgorithmPoint end = AlgorithmCoordinates.ToPixel(new(rectangle.X + rectangle.Width, rectangle.Y + rectangle.Height), rectangle.CoordinateSpace, input.DpiX, input.DpiY);
        if (start.X < 0 || start.Y < 0 || end.X > input.Width || end.Y > input.Height || !double.IsFinite(end.X) || !double.IsFinite(end.Y))
            throw new MeasurementException("roi_out_of_bounds", "搜索区域必须完全位于原图内，不自动裁切。");
        int left = (int)Math.Floor(start.X), top = (int)Math.Floor(start.Y);
        int right = (int)Math.Ceiling(end.X), bottom = (int)Math.Ceiling(end.Y);
        if (right - left < 32 || bottom - top < 32)
            throw new MeasurementException("roi_too_small", "十字搜索区域至少为 32×32 像素。");
        return new Rect(left, top, right - left, bottom - top);
    }

    private static void MeasureRgbCross(
        AlgorithmExecutionContext context,
        RgbCrossRegistrationParameters parameters,
        List<AlgorithmArtifact> artifacts,
        CancellationToken token)
    {
        AlgorithmImageBuffer input = context.Inputs[0].Image;
        string[] channelNames = ["R", "G", "B"];
        int[] channelIndexes = [2, 1, 0];
        string[] channelColors = ["#FFFF4040", "#FF40D060", "#FF4090FF"];
        Rect search = ResolveCrossSearchRegion(context.Invocation.Roi, input);
        var locator = CrossLocatorImage(input, search, parameters.DecodeExponent, token);
        float[][] signals = locator.Channels;
        CrossSlot[] slots = LocateCrossArray(input, signals, locator.Width, locator.Height, locator.Step, search, parameters, token, out int candidateCount);
        for (int channel = 0; channel < signals.Length; channel++)
        {
            artifacts.Add(new AlgorithmImageArtifact(
                $"RGB-channel-{channelNames[channel]}",
                "channel-preview",
                CreateChannelPreview(signals[channel], locator.Width, locator.Height),
                new Dictionary<string, string>
                {
                    ["channel"] = channelNames[channel],
                    ["source"] = "decoded-relative-device-signal",
                    ["decodeExponent"] = parameters.DecodeExponent.ToString("R", CultureInfo.InvariantCulture),
                    ["quantization"] = "8-bit max-pool locator preview; measurements use source-resolution decoded signal",
                    ["sourceOriginX"] = search.X.ToString(CultureInfo.InvariantCulture),
                    ["sourceOriginY"] = search.Y.ToString(CultureInfo.InvariantCulture),
                    ["sourcePixelsPerPreviewPixel"] = locator.Step.ToString(CultureInfo.InvariantCulture),
                }));
        }

        var rows = new List<IReadOnlyDictionary<string, JsonElement>>();
        var profiles = new List<IReadOnlyDictionary<string, JsonElement>>();
        var shapes = new List<AlgorithmGeometry>();
        var overlayItems = new List<AlgorithmOverlayItem>();
        var validEdgeSeparations = new List<double>();
        var validAxisSeparations = new List<double>();
        var redGreenSeparations = new List<double>();
        var blueGreenSeparations = new List<double>();
        int passedCount = 0;
        int invalidCount = 0;

        CrossSlotReading[]? parallelReadings = null;
        List<IReadOnlyDictionary<string, JsonElement>>[]? parallelProfiles = null;
        const int minimumWork = 512 * 1024;
        const int maximumRegionPixels = 1024 * 1024;
        int workerCount = Math.Min(4, Environment.ProcessorCount);
        if (workerCount > 1 && input.Format == AlgorithmImageFormat.Bgr48 && slots.Count(slot => slot.Reason.Length == 0) >= 6
            && slots.All(slot => (long)slot.Bounds.Width * slot.Bounds.Height <= maximumRegionPixels
                && (slot.Expanded == null || (long)slot.Expanded.Bounds.Width * slot.Expanded.Bounds.Height <= maximumRegionPixels))
            && slots.Sum(slot => slot.Reason.Length == 0 ? (long)slot.Bounds.Width * slot.Bounds.Height : 0) >= minimumWork
            && CrossMeasurementParallelism.Wait(0))
        {
            try
            {
                var readings = new CrossSlotReading[slots.Length];
                var slotProfiles = new List<IReadOnlyDictionary<string, JsonElement>>[slots.Length];
                var failures = new ExceptionDispatchInfo?[workerCount];
                Parallel.For(0, workerCount, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = workerCount }, worker =>
                {
                    int first = worker * slots.Length / workerCount, end = (worker + 1) * slots.Length / workerCount;
                    try
                    {
                        for (int index = first; index < end; index++)
                        {
                            token.ThrowIfCancellationRequested();
                            var measuredProfiles = new List<IReadOnlyDictionary<string, JsonElement>>();
                            readings[index] = MeasureCrossSlot(input, slots[index], parameters, token, index, channelNames, channelIndexes, measuredProfiles);
                            slotProfiles[index] = measuredProfiles;
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception error)
                    {
                        failures[worker] = ExceptionDispatchInfo.Capture(error);
                    }
                });
                foreach (ExceptionDispatchInfo? failure in failures) failure?.Throw();
                parallelReadings = readings;
                parallelProfiles = slotProfiles;
            }
            finally { CrossMeasurementParallelism.Release(); }
        }

        for (int index = 0; index < slots.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            CrossSlotReading reading = parallelReadings == null
                ? MeasureCrossSlot(input, slots[index], parameters, token, index, channelNames, channelIndexes, profiles)
                : parallelReadings[index];
            if (parallelProfiles != null) profiles.AddRange(parallelProfiles[index]);
            Rect bounds = reading.Bounds;
            CrossTarget[] targets = reading.Targets;
            bool valid = targets.All(target => target.Valid);
            string reason = string.Join(";", targets.Select((target, channel) => target.Valid ? null : $"{channelNames[channel]}:{target.Reason}")
                .Where(value => value != null));

            double? verticalAxisXSpread = valid ? Spread(targets.Select(target => target.VerticalAxisX)) : null;
            double? horizontalAxisYSpread = valid ? Spread(targets.Select(target => target.HorizontalAxisY)) : null;
            double? leftEdgeSpread = valid ? Spread(targets.Select(target => target.VerticalLeft)) : null;
            double? rightEdgeSpread = valid ? Spread(targets.Select(target => target.VerticalRight)) : null;
            double? topEdgeSpread = valid ? Spread(targets.Select(target => target.HorizontalTop)) : null;
            double? bottomEdgeSpread = valid ? Spread(targets.Select(target => target.HorizontalBottom)) : null;
            double? maximumAxisSeparation = valid ? Math.Max(verticalAxisXSpread!.Value, horizontalAxisYSpread!.Value) : null;
            double? maximumEdgeSeparation = valid ? new[] { leftEdgeSpread!.Value, rightEdgeSpread!.Value, topEdgeSpread!.Value, bottomEdgeSpread!.Value }.Max() : null;
            double? PairMaximum(CrossTarget target) => target.Valid && targets[1].Valid
                ? new[] { Math.Abs(target.VerticalLeft - targets[1].VerticalLeft), Math.Abs(target.VerticalRight - targets[1].VerticalRight),
                    Math.Abs(target.HorizontalTop - targets[1].HorizontalTop), Math.Abs(target.HorizontalBottom - targets[1].HorizontalBottom) }.Max() : null;
            double? redGreen = PairMaximum(targets[0]), blueGreen = PairMaximum(targets[2]);
            if (redGreen.HasValue) redGreenSeparations.Add(redGreen.Value);
            if (blueGreen.HasValue) blueGreenSeparations.Add(blueGreen.Value);
            bool passed = valid && parameters.MaximumEdgeSeparationPixels.HasValue
                && redGreen!.Value <= parameters.MaximumEdgeSeparationPixels.Value && blueGreen!.Value <= parameters.MaximumEdgeSeparationPixels.Value;

            for (int channel = 0; channel < targets.Length; channel++)
                if (targets[channel].Valid) AddCrossOverlay(index, channelNames[channel], channelColors[channel], targets[channel], shapes, overlayItems);
            if (valid)
            {
                validAxisSeparations.Add(maximumAxisSeparation!.Value);
                validEdgeSeparations.Add(maximumEdgeSeparation!.Value);
                if (passed)
                    passedCount++;
            }
            else
            {
                invalidCount++;
            }

            string result = !valid ? "INVALID" : !parameters.MaximumEdgeSeparationPixels.HasValue ? "MEASURED" : passed ? "OK" : "NG";
            string cellId = $"P{index + 1}-{result}";
            if (bounds.Width > 0 && bounds.Height > 0)
            {
                shapes.Add(Box(cellId, bounds));
                string color = !valid ? "#FFFFA500" : !parameters.MaximumEdgeSeparationPixels.HasValue ? "#FF00BFFF" : passed ? "#FF36E36E" : "#FFFF3030";
                overlayItems.Add(new AlgorithmOverlayItem(cellId, new AlgorithmOverlayStyle(color, null, 1.5, $"P{index + 1} R-G {redGreen?.ToString("F3", CultureInfo.InvariantCulture) ?? "—"} px\nB-G {blueGreen?.ToString("F3", CultureInfo.InvariantCulture) ?? "—"} px")));
            }

            CrossTarget red = targets[0];
            CrossTarget green = targets[1];
            CrossTarget blue = targets[2];
            rows.Add(Row(
                ("point", $"P{index + 1}"), ("row", index / parameters.Columns + 1), ("column", index % parameters.Columns + 1),
                ("valid", valid), ("reason", reason), ("result", result),
                ("rToGMaximumEdge_px", redGreen), ("bToGMaximumEdge_px", blueGreen),
                ("warning", string.Join(";", targets.SelectMany((t, c) => t.Warning.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(w => $"{channelNames[c]}:{w}"))
                    .Append(targets.Any(t => t.SaturatedSamples > 0) ? "saturated_samples_threshold_edges_may_be_biased" : null).Where(w => w != null))),
                ("rHorizontalCoverage", red.HorizontalCoverage), ("rVerticalCoverage", red.VerticalCoverage),
                ("gHorizontalCoverage", green.HorizontalCoverage), ("gVerticalCoverage", green.VerticalCoverage),
                ("bHorizontalCoverage", blue.HorizontalCoverage), ("bVerticalCoverage", blue.VerticalCoverage),
                ("rRejectedProfiles", red.RejectedProfiles), ("gRejectedProfiles", green.RejectedProfiles), ("bRejectedProfiles", blue.RejectedProfiles),
                ("rSaturatedSamples", red.SaturatedSamples), ("gSaturatedSamples", green.SaturatedSamples), ("bSaturatedSamples", blue.SaturatedSamples),
                ("roiX_px", bounds.X), ("roiY_px", bounds.Y), ("roiWidth_px", bounds.Width), ("roiHeight_px", bounds.Height),
                ("rLeft_px", red.Valid ? red.VerticalLeft : null), ("rRight_px", red.Valid ? red.VerticalRight : null),
                ("rTop_px", red.Valid ? red.HorizontalTop : null), ("rBottom_px", red.Valid ? red.HorizontalBottom : null),
                ("gLeft_px", green.Valid ? green.VerticalLeft : null), ("gRight_px", green.Valid ? green.VerticalRight : null),
                ("gTop_px", green.Valid ? green.HorizontalTop : null), ("gBottom_px", green.Valid ? green.HorizontalBottom : null),
                ("bLeft_px", blue.Valid ? blue.VerticalLeft : null), ("bRight_px", blue.Valid ? blue.VerticalRight : null),
                ("bTop_px", blue.Valid ? blue.HorizontalTop : null), ("bBottom_px", blue.Valid ? blue.HorizontalBottom : null),
                ("rVerticalAxisX_px", red.Valid ? red.VerticalAxisX : null), ("rHorizontalAxisY_px", red.Valid ? red.HorizontalAxisY : null),
                ("gVerticalAxisX_px", green.Valid ? green.VerticalAxisX : null), ("gHorizontalAxisY_px", green.Valid ? green.HorizontalAxisY : null),
                ("bVerticalAxisX_px", blue.Valid ? blue.VerticalAxisX : null), ("bHorizontalAxisY_px", blue.Valid ? blue.HorizontalAxisY : null),
                ("rMinusG_dx_px", valid ? red.VerticalAxisX - green.VerticalAxisX : null),
                ("rMinusG_dy_px", valid ? red.HorizontalAxisY - green.HorizontalAxisY : null),
                ("bMinusG_dx_px", valid ? blue.VerticalAxisX - green.VerticalAxisX : null),
                ("bMinusG_dy_px", valid ? blue.HorizontalAxisY - green.HorizontalAxisY : null),
                ("verticalAxisXSpread_px", verticalAxisXSpread), ("horizontalAxisYSpread_px", horizontalAxisYSpread),
                ("leftEdgeSpread_px", leftEdgeSpread), ("rightEdgeSpread_px", rightEdgeSpread),
                ("topEdgeSpread_px", topEdgeSpread), ("bottomEdgeSpread_px", bottomEdgeSpread),
                ("maximumAxisSeparation_px", maximumAxisSeparation), ("maximumEdgeSeparation_px", maximumEdgeSeparation),
                ("limit_px", parameters.MaximumEdgeSeparationPixels)));
        }

        Table(artifacts, "RGB-cross-profile-quality", ["point", "channel", "arm", "side", "samplePosition_px", "status", "thresholdRunCount", "firstEdge_px", "lastEdge_px"], profiles);
        int failedCount = parameters.MaximumEdgeSeparationPixels.HasValue ? validEdgeSeparations.Count - passedCount : 0;
        bool overallPass = invalidCount == 0 && failedCount == 0 && validEdgeSeparations.Count == parameters.Columns * parameters.Rows;
        Table(artifacts, "RGB-cross-separation",
        [
            "point", "row", "column", "valid", "reason", "result", "warning", "rToGMaximumEdge_px", "bToGMaximumEdge_px",
            "rHorizontalCoverage", "rVerticalCoverage", "gHorizontalCoverage", "gVerticalCoverage", "bHorizontalCoverage", "bVerticalCoverage",
            "rRejectedProfiles", "gRejectedProfiles", "bRejectedProfiles", "rSaturatedSamples", "gSaturatedSamples", "bSaturatedSamples",
            "roiX_px", "roiY_px", "roiWidth_px", "roiHeight_px",
            "rLeft_px", "rRight_px", "rTop_px", "rBottom_px", "gLeft_px", "gRight_px", "gTop_px", "gBottom_px", "bLeft_px", "bRight_px", "bTop_px", "bBottom_px",
            "rVerticalAxisX_px", "rHorizontalAxisY_px", "gVerticalAxisX_px", "gHorizontalAxisY_px", "bVerticalAxisX_px", "bHorizontalAxisY_px",
            "rMinusG_dx_px", "rMinusG_dy_px", "bMinusG_dx_px", "bMinusG_dy_px",
            "verticalAxisXSpread_px", "horizontalAxisYSpread_px", "leftEdgeSpread_px", "rightEdgeSpread_px", "topEdgeSpread_px", "bottomEdgeSpread_px",
            "maximumAxisSeparation_px", "maximumEdgeSeparation_px", "limit_px",
        ], rows);
        Metrics(artifacts,
            ("valid_crosses", validEdgeSeparations.Count, "count"),
            ("invalid_crosses", invalidCount, "count"),
            ("passed_crosses", passedCount, "count"),
            ("failed_crosses", failedCount, "count"),
            ("candidate_count", candidateCount, "count"),
            ("searched_pixels", (long)search.Width * search.Height, "pixels"),
            ("threshold_configured", parameters.MaximumEdgeSeparationPixels.HasValue ? 1 : 0, "boolean"));
        if (validEdgeSeparations.Count > 0)
            Metrics(artifacts,
                ("maximum_cross_axis_separation", validAxisSeparations.Max(), "px"),
                ("maximum_cross_edge_separation", validEdgeSeparations.Max(), "px"),
                ("rms_cross_edge_separation", Math.Sqrt(validEdgeSeparations.Average(value => value * value)), "px"));
        if (redGreenSeparations.Count > 0) Metrics(artifacts, ("maximum_r_to_g_edge_offset", redGreenSeparations.Max(), "px"));
        if (blueGreenSeparations.Count > 0) Metrics(artifacts, ("maximum_b_to_g_edge_offset", blueGreenSeparations.Max(), "px"));
        if (parameters.MaximumEdgeSeparationPixels is double limit)
            Metrics(artifacts, ("configured_edge_separation_limit", limit, "px"), ("overall_threshold_result", overallPass ? 1 : 0, "1=OK;0=NG"));
        artifacts.Add(new AlgorithmGeometryArtifact("rgb-cross-regions", AlgorithmCoordinateSpace.Pixel, shapes));
        artifacts.Add(new AlgorithmOverlayArtifact("rgb-cross-measurements", AlgorithmOverlayLifetime.Persistent, overlayItems));
        artifacts.Add(new AlgorithmStructuredDataArtifact("rgb-cross-measurement", RgbCrossMeasurementExporter.SchemaId,
            RgbCrossMeasurementExporter.Create(context.Invocation.InvocationId, context.Descriptor.Version.ToString(),
                context.Inputs[0].SourceRevision ?? context.Invocation.InvocationId.ToString(), input.Width, input.Height,
                search, parameters.Rows, parameters.Columns, artifacts)));
    }

    private readonly record struct CrossSlotReading(Rect Bounds, CrossTarget[] Targets);
    private static readonly SemaphoreSlim CrossMeasurementParallelism = new(1, 1);

    private static CrossSlotReading MeasureCrossSlot(AlgorithmImageBuffer input, CrossSlot slot,
        RgbCrossRegistrationParameters parameters, CancellationToken token, int index, string[] channelNames,
        int[] channelIndexes, List<IReadOnlyDictionary<string, JsonElement>> profiles)
    {
        Rect bounds = slot.Bounds;
        int profileStart = profiles.Count;
        CrossTarget[] targets = channelIndexes.Select((channel, color) => LocateCross(input, channel, slot, parameters, token, index, channelNames[color], profiles)).ToArray();
        if (slot.Expanded is CrossSlot expanded && targets.All(target => target.Valid)
            && (targets.Any(target => target.HorizontalCoverage < parameters.MinimumArmCoverage || target.VerticalCoverage < parameters.MinimumArmCoverage)
                || CrossSamplingBandClipped(slot.Evidence, expanded.Evidence)))
        {
            // A bright junction can shrink the peak envelope into the arm and move
            // sampling onto the junction. Retry all colors on one common footprint,
            // without changing edge thresholds or accepting worse channel coverage.
            var expandedProfiles = new List<IReadOnlyDictionary<string, JsonElement>>();
            CrossTarget[] recovered = channelIndexes.Select((channel, color) => LocateCross(input, channel, expanded, parameters, token, index, channelNames[color], expandedProfiles)).ToArray();
            if (recovered.Where((target, channel) => !target.Valid
                || target.HorizontalCoverage < Math.Max(parameters.MinimumArmCoverage, targets[channel].HorizontalCoverage)
                || target.VerticalCoverage < Math.Max(parameters.MinimumArmCoverage, targets[channel].VerticalCoverage)
                || target.Warning.Split(';', StringSplitOptions.RemoveEmptyEntries)
                    .Except(targets[channel].Warning.Split(';', StringSplitOptions.RemoveEmptyEntries)).Any()).Any() == false)
            {
                targets = recovered;
                bounds = expanded.Bounds;
                profiles.RemoveRange(profileStart, profiles.Count - profileStart);
                profiles.AddRange(expandedProfiles);
            }
        }
        return new(bounds, targets);
    }

    private static bool CrossSamplingBandClipped(Rect evidence, Rect footprint)
    {
        // Use the same integer, half-open sampling intervals as Edges. End-point
        // falloff outside these intervals is normal and keeps the original result.
        return evidence.X > footprint.X + (int)(footprint.Width * 0.10)
            || evidence.Right < footprint.X + (int)(footprint.Width * 0.90)
            || evidence.Y > footprint.Y + (int)(footprint.Height * 0.10)
            || evidence.Bottom < footprint.Y + (int)(footprint.Height * 0.90);
    }

    private static void AddCrossOverlay(
        int index,
        string channel,
        string color,
        CrossTarget target,
        List<AlgorithmGeometry> shapes,
        List<AlgorithmOverlayItem> overlayItems)
    {
        string horizontalId = $"P{index + 1}-{channel}-horizontal";
        string verticalId = $"P{index + 1}-{channel}-vertical";
        shapes.Add(new AlgorithmGeometry(horizontalId, AlgorithmGeometryKind.Rectangle,
        [
            new(target.Bounds.X, target.HorizontalTop),
            new(target.Bounds.Right, target.HorizontalBottom),
        ]));
        shapes.Add(new AlgorithmGeometry(verticalId, AlgorithmGeometryKind.Rectangle,
        [
            new(target.VerticalLeft, target.Bounds.Y),
            new(target.VerticalRight, target.Bounds.Bottom),
        ]));
        overlayItems.Add(new AlgorithmOverlayItem(horizontalId, new AlgorithmOverlayStyle(color, null, 1.25)));
        overlayItems.Add(new AlgorithmOverlayItem(verticalId, new AlgorithmOverlayStyle(color, null, 1.25)));
    }

    private static double Spread(IEnumerable<double> values)
    {
        double[] array = values.ToArray();
        return array.Max() - array.Min();
    }

    private static AlgorithmImageBuffer CreateChannelPreview(float[] signal, int width, int height)
    {
        var pixels = new byte[checked(width * height)];
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)Math.Round(Math.Clamp(signal[i], 0, 1) * 255);
        return new AlgorithmImageBuffer(width, height, width, AlgorithmImageFormat.Gray8, pixels);
    }
}
