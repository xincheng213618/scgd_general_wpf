using ColorVision.Algorithms;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;

namespace ColorVision.ImageEditor.Algorithms
{
    public sealed partial class RoiStatisticsAlgorithmProvider
    {
        private static long ScanLargeFloatRows(AlgorithmImageBuffer image, AlgorithmPixelRoi roi, bool boundsCovered,
            int originX, int originY, ChannelAccumulator[] channels, bool countHistogram,
            CancellationToken cancellationToken, IProgress<AlgorithmProgress>? progress)
        {
            ReadOnlySpan<byte> data = image.Data.Span;
            int pixelBytes = channels.Length * sizeof(float);
            int height = roi.MaximumYExclusive - roi.MinimumY;
            long included = 0;
            var polygon = roi.PreparedPolygon;
            var circle = roi.CircleScanlines;
            for (int rowIndex = 0; rowIndex < height; rowIndex++)
            {
                if ((rowIndex & 31) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    double fraction = (double)rowIndex / height;
                    progress?.Report(countHistogram
                        ? new AlgorithmProgress(0.48 + 0.07 * fraction, "roi.percentiles")
                        : new AlgorithmProgress(0.05 + 0.42 * fraction, "roi.scan"));
                }

                int y = roi.MinimumY + rowIndex;
                int start = roi.MinimumX, end = roi.MaximumXExclusive;
                ReadOnlySpan<byte> row = data.Slice((y - originY) * image.Stride + (start - originX) * pixelBytes, (end - start) * pixelBytes);
                if (boundsCovered) ScanRun(row, start, end);
                else if (polygon != null)
                {
                    foreach (var (left, right) in polygon.GetRuns(y)) ScanRun(row, left, right);
                }
                else if (circle != null)
                {
                    var (left, right) = circle[rowIndex];
                    if (left < right) ScanRun(row, left, right);
                }
                else
                {
                    int x = start;
                    while (x < end)
                    {
                        while (x < end && !roi.Contains(x, y)) x++;
                        int left = x;
                        while (x < end && roi.Contains(x, y)) x++;
                        if (left < x) ScanRun(row, left, x);
                    }
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return included;

            void ScanRun(ReadOnlySpan<byte> row, int start, int end)
            {
                included += end - start;
                // The image editor runs on little-endian x64. Casting a row also handles padded strides.
                ReadOnlySpan<float> samples = MemoryMarshal.Cast<byte, float>(
                    row.Slice((start - roi.MinimumX) * pixelBytes, (end - start) * pixelBytes));
                foreach (ChannelAccumulator channel in channels)
                {
                    if (countHistogram) channel.CountLargeFloatHistogram(samples, channels.Length);
                    else channel.AddLargeFloatRow(samples, channels.Length);
                }
            }
        }

        private static int FloatHistogramIndex(double value, double minimum, double range, int bins)
            => (int)Math.Min(bins - 1, (value - minimum) / range * bins);

        private static bool IsUniformFloatRun(ReadOnlySpan<float> samples, int channelCount)
            => channelCount == 1 && samples.Length >= 32
                && MemoryMarshal.Cast<float, int>(samples).IndexOfAnyExcept(BitConverter.SingleToInt32Bits(samples[0])) < 0;

        private sealed partial class ChannelAccumulator
        {
            private readonly LargeFloatRanks? _largeFloat;
            private long _positiveZeroCount;

            public bool HasVariableFloatingValues => ValidCount != 0 && Minimum != Maximum;

            public void AddLargeFloatRow(ReadOnlySpan<float> samples, int channelCount)
            {
                FrequencyTable highCounts = _largeFloat!.HighCounts;
                // Welford's update is a no-op for a finite sample equal to the mean.
                // For the first run, one nonzero sample sets the mean before the no-op updates.
                if (channelCount == 1 && samples.Length >= 32 && float.IsFinite(samples[0])
                    && (ValidCount == 0 || Mean == samples[0]) && IsUniformFloatRun(samples, channelCount))
                {
                    float sample = samples[0];
                    uint key = LargeFloatRanks.Key(sample);
                    highCounts[(int)(key >> 16)] += samples.Length;
                    if (key == LargeFloatRanks.PositiveZeroKey) _positiveZeroCount += samples.Length;
                    Minimum = LargeFloatRanks.Value(Math.Min(LargeFloatRanks.Key((float)Minimum), key));
                    Maximum = LargeFloatRanks.Value(Math.Max(LargeFloatRanks.Key((float)Maximum), key));
                    if (ValidCount == 0 && sample != 0) Mean = sample;
                    ValidCount += samples.Length;
                    return;
                }

                long valid = ValidCount, positiveZeros = _positiveZeroCount;
                uint minimumKey = LargeFloatRanks.Key((float)Minimum), maximumKey = LargeFloatRanks.Key((float)Maximum);
                // Normalized images often use one contiguous counter segment for the whole row.
                Span<int> primaryCounts = highCounts.SharedSegment((int)(minimumKey >> 16), (int)(maximumKey >> 16), out int primaryStart);
                double mean = Mean, m2 = _m2;
                for (int index = Index; index < samples.Length; index += channelCount)
                {
                    float sample = samples[index];
                    if (!float.IsFinite(sample))
                    {
                        InvalidCount++;
                        if (float.IsNaN(sample)) NaNCount++;
                        else if (sample > 0) PositiveInfinityCount++;
                        else NegativeInfinityCount++;
                        continue;
                    }

                    uint key = LargeFloatRanks.Key(sample);
                    int prefix = (int)(key >> 16);
                    int primaryIndex = prefix - primaryStart;
                    if ((uint)primaryIndex < (uint)primaryCounts.Length) primaryCounts[primaryIndex]++;
                    else highCounts[prefix]++;
                    minimumKey = Math.Min(minimumKey, key);
                    maximumKey = Math.Max(maximumKey, key);
                    double value = sample;
                    valid++;
                    double delta = value - mean;
                    mean += delta / valid;
                    m2 += delta * (value - mean);
                    if (key == LargeFloatRanks.PositiveZeroKey) positiveZeros++;
                }
                ValidCount = valid;
                _positiveZeroCount = positiveZeros;
                Minimum = LargeFloatRanks.Value(minimumKey);
                Maximum = LargeFloatRanks.Value(maximumKey);
                Mean = mean;
                _m2 = m2;
            }

            public void CompleteLargeFloatSummary()
            {
                if (_largeFloat == null) return;
                // The top word distinguishes all negative values (including -0) and all
                // values >= 1. Only +0 shares a word with values across a saturation threshold.
                FrequencyTable counts = _largeFloat.HighCounts;
                long low = _positiveZeroCount, high = 0;
                for (int prefix = (int)(LargeFloatRanks.Key((float)Minimum) >> 16); prefix < (int)(LargeFloatRanks.PositiveZeroKey >> 16); prefix++)
                    low += counts[prefix];
                int maximumPrefix = (int)(LargeFloatRanks.Key((float)Maximum) >> 16);
                for (int prefix = (int)(LargeFloatRanks.OneKey >> 16); prefix <= maximumPrefix; prefix++)
                    high += counts[prefix];
                LowSaturatedCount = low;
                HighSaturatedCount = high;
            }

            public void CountLargeFloatHistogram(ReadOnlySpan<float> samples, int channelCount)
            {
                if (HasVariableFloatingValues)
                    _largeFloat!.CountHistogram(samples, Index, channelCount, Minimum, Maximum - Minimum);
            }

            public void CompleteLargeFloatPercentiles()
            {
                if (HasVariableFloatingValues) _largeFloat!.Complete();
            }
        }

        private sealed class LargeFloatRanks
        {
            public const uint PositiveZeroKey = 0x80000000;
            public const uint OneKey = 0xbf800000;
            private const uint SignBit = PositiveZeroKey;
            private const int Radix = 1 << 16;
            private (long Rank, int Slot)[] _targets = [];
            private RankBucket[] _buckets = [];
            private double[] _ranks = [];
            private sbyte[]? _prefixActions;
            private bool _sparsePrefixScan;

            // Each channel contains fewer than int.MaxValue samples in an AlgorithmImageBuffer.
            public FrequencyTable HighCounts { get; } = new(Radix);
            public long[]? HistogramCounts { get; private set; }
            public double[]? Percentiles { get; private set; }

            // Flip the sign bit for positive values and complement negative values so
            // unsigned key order follows float order, with -0 immediately before +0.
            public static uint Key(float value)
            {
                uint bits = BitConverter.SingleToUInt32Bits(value);
                return bits ^ ((uint)((int)bits >> 31) | SignBit);
            }

            public static float Value(uint key)
            {
                uint bits = key ^ ((key & SignBit) == 0 ? uint.MaxValue : SignBit);
                return BitConverter.UInt32BitsToSingle(bits);
            }

            public void Prepare(ReadOnlySpan<double> percentiles, long validCount, int bins, double minimum, double maximum)
            {
                _targets = new (long, int)[2 * percentiles.Length];
                _ranks = new double[percentiles.Length];
                HistogramCounts = new long[bins];
                for (int index = 0; index < percentiles.Length; index++)
                {
                    double rank = percentiles[index] / 100 * (validCount - 1);
                    _ranks[index] = rank;
                    _targets[2 * index] = ((long)Math.Floor(rank), 2 * index);
                    _targets[2 * index + 1] = ((long)Math.Ceiling(rank), 2 * index + 1);
                }
                Array.Sort(_targets);

                List<RankBucket> buckets = new();
                int prefix = 0;
                long before = 0, through = HighCounts[0];
                for (int index = 0; index < _targets.Length; index++)
                {
                    var (rank, slot) = _targets[index];
                    while (through <= rank)
                    {
                        before = through;
                        through += HighCounts[++prefix];
                    }
                    if (buckets.Count == 0 || buckets[^1].Prefix != prefix)
                        buckets.Add(new RankBucket(prefix, index, HighCounts[prefix]));
                    _targets[index] = (rank - before, slot);
                }

                // A prefix whose endpoint values land in one bin can contribute its whole
                // count now. Only prefixes crossing a bin boundary need per-sample binning.
                uint minKey = Key((float)minimum), maxKey = Key((float)maximum);
                double range = maximum - minimum;
                // There are at most 64 rank buckets. A signed byte per prefix keeps the
                // entire second-pass lookup contiguous and below the large-object threshold.
                // The SIMD lookup reads four bytes at each prefix and keeps the first.
                sbyte[] actions = new sbyte[Radix + sizeof(int) - 1];
                long activeSamples = 0;
                for (int high = (int)(minKey >> 16); high <= (int)(maxKey >> 16); high++)
                {
                    int count = HighCounts[high];
                    if (count == 0) continue;
                    uint first = (uint)high << 16;
                    int lowerBin = FloatHistogramIndex(Value(Math.Max(first, minKey)), minimum, range, bins);
                    int upperBin = FloatHistogramIndex(Value(Math.Min(first | ushort.MaxValue, maxKey)), minimum, range, bins);
                    if (lowerBin == upperBin) HistogramCounts[lowerBin] += count;
                    else
                    {
                        actions[high] = -1;
                        activeSamples += count;
                    }
                }

                // Zero skips a prefix, a positive entry selects a low-word table, and
                // negative entries require per-sample histogram binning.
                // Non-finite values have separate prefixes that were never counted.
                _buckets = buckets.ToArray();
                for (int index = 0; index < _buckets.Length; index++)
                {
                    int high = _buckets[index].Prefix;
                    if (actions[high] == 0) activeSamples += HighCounts[high];
                    actions[high] = checked((sbyte)(actions[high] < 0 ? -(index + 2) : index + 1));
                }
                _prefixActions = actions;
                _sparsePrefixScan = Avx2.IsSupported && validCount >= 1024 * 1024 && activeSamples <= validCount / 2;
            }

            public void CountHistogram(ReadOnlySpan<float> samples, int index, int channelCount, double minimum, double range)
            {
                long[] histogram = HistogramCounts!;
                sbyte[] actions = _prefixActions!;
                RankBucket[] buckets = _buckets;
                if (IsUniformFloatRun(samples, channelCount))
                {
                    CountSample(samples[0], samples.Length, actions, histogram, buckets, minimum, range);
                    return;
                }
                if (_sparsePrefixScan && channelCount == 1)
                    index = CountActivePrefixes(samples, actions, histogram, buckets, minimum, range);
                for (; index < samples.Length; index += channelCount)
                    CountSample(samples[index], 1, actions, histogram, buckets, minimum, range);
            }

            private static unsafe int CountActivePrefixes(ReadOnlySpan<float> samples, sbyte[] actions,
                long[] histogram, RankBucket[] buckets, double minimum, double range)
            {
                int start = 0;
                ref float first = ref MemoryMarshal.GetReference(samples);
                var signBit = Vector256.Create(SignBit);
                var lowByteMask = Vector256.Create(0xff);
                fixed (sbyte* table = actions)
                {
                    for (; start <= samples.Length - Vector256<float>.Count; start += Vector256<float>.Count)
                    {
                        var raw = Vector256.LoadUnsafe(ref first, (nuint)start).AsUInt32();
                        var signs = Avx2.ShiftRightArithmetic(raw.AsInt32(), 31).AsUInt32();
                        var prefixes = Avx2.ShiftRightLogical(raw ^ (signs | signBit), 16).AsInt32();
                        var actionBytes = Avx2.GatherVector256((int*)table, prefixes, 1) & lowByteMask;
                        uint active = (~Vector256.Equals(actionBytes, Vector256<int>.Zero).ExtractMostSignificantBits()) & 0xff;
                        while (active != 0)
                        {
                            int lane = BitOperations.TrailingZeroCount(active);
                            CountSample(samples[start + lane], 1, actions, histogram, buckets, minimum, range);
                            active &= active - 1;
                        }
                    }
                }
                return start;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static void CountSample(float value, int frequency, sbyte[] actions, long[] histogram,
                RankBucket[] buckets, double minimum, double range)
            {
                uint key = Key(value);
                int bucket = actions[key >> 16];
                if (bucket < 0)
                {
                    histogram[FloatHistogramIndex(value, minimum, range, histogram.Length)] += frequency;
                    bucket = -bucket - 1;
                }
                if (bucket != 0) buckets[bucket - 1].Add((ushort)key, frequency);
            }

            public void Complete()
            {
                Span<double> values = stackalloc double[_targets.Length];
                for (int index = 0; index < _buckets.Length; index++)
                {
                    RankBucket bucket = _buckets[index];
                    int end = index + 1 == _buckets.Length ? _targets.Length : _buckets[index + 1].FirstTarget;
                    bucket.Resolve(_targets.AsSpan(bucket.FirstTarget, end - bucket.FirstTarget), values);
                }

                Percentiles = new double[_ranks.Length];
                for (int index = 0; index < _ranks.Length; index++)
                {
                    double lower = values[2 * index], upper = values[2 * index + 1];
                    double rank = _ranks[index];
                    Percentiles[index] = lower + (upper - lower) * (rank - Math.Floor(rank));
                }
                _buckets = [];
                _prefixActions = null;
            }

            private sealed class RankBucket(int prefix, int firstTarget, int count)
            {
                private const int MaximumBufferedWords = 4096;
                private readonly ushort[]? _words = count <= MaximumBufferedWords ? new ushort[count] : null;
                private readonly FrequencyTable? _counts = count > MaximumBufferedWords ? new FrequencyTable(Radix) : null;
                private int _written;
                public int Prefix { get; } = prefix;
                public int FirstTarget { get; } = firstTarget;

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                public void Add(ushort word, int frequency)
                {
                    if (_words == null)
                    {
                        _counts![word] += frequency;
                        return;
                    }
                    if (frequency == 1) _words[_written++] = word;
                    else
                    {
                        _words.AsSpan(_written, frequency).Fill(word);
                        _written += frequency;
                    }
                }

                public void Resolve(ReadOnlySpan<(long Rank, int Slot)> targets, Span<double> values)
                {
                    uint high = (uint)Prefix << 16;
                    if (_words != null)
                    {
                        _words.AsSpan().Sort();
                        foreach (var (rank, slot) in targets) values[slot] = Value(high | _words[(int)rank]);
                        return;
                    }

                    FrequencyTable counts = _counts!;
                    int low = 0;
                    long cumulative = counts[0];
                    foreach (var (rank, slot) in targets)
                    {
                        while (cumulative <= rank) cumulative += counts[++low];
                        values[slot] = Value(high | (uint)low);
                    }
                }
            }
        }
    }
}
