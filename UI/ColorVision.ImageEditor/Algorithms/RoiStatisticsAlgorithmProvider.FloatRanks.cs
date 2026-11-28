using ColorVision.Algorithms;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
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

        private sealed partial class ChannelAccumulator
        {
            private readonly LargeFloatRanks? _largeFloat;

            public bool HasVariableFloatingValues => ValidCount != 0 && Minimum != Maximum;

            public void AddLargeFloatRow(ReadOnlySpan<float> samples, int channelCount)
            {
                FrequencyTable highCounts = _largeFloat!.HighCounts;
                long valid = ValidCount, low = LowSaturatedCount, high = HighSaturatedCount;
                uint minimumKey = LargeFloatRanks.Key((float)Minimum), maximumKey = LargeFloatRanks.Key((float)Maximum);
                long zeroKey = LargeFloatRanks.Key(0f), oneKey = LargeFloatRanks.Key(1f);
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
                    highCounts[(int)(key >> 16)]++;
                    minimumKey = Math.Min(minimumKey, key);
                    maximumKey = Math.Max(maximumKey, key);
                    double value = sample;
                    valid++;
                    double delta = value - mean;
                    mean += delta / valid;
                    m2 += delta * (value - mean);
                    // The sign bit of the widened differences counts the ordered comparisons
                    // key <= zeroKey and key >= oneKey, including both signed zeros in low.
                    low += ((long)key - zeroKey - 1) >>> 63;
                    high += (oneKey - 1 - key) >>> 63;
                }
                ValidCount = valid;
                LowSaturatedCount = low;
                HighSaturatedCount = high;
                Minimum = LargeFloatRanks.Value(minimumKey);
                Maximum = LargeFloatRanks.Value(maximumKey);
                Mean = mean;
                _m2 = m2;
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
            private const uint SignBit = 0x80000000;
            private const int Radix = 1 << 16;
            private (long Rank, int Slot)[] _targets = [];
            private RankBucket[] _buckets = [];
            private double[] _ranks = [];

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
                        buckets.Add(new RankBucket(prefix, index));
                    _targets[index] = (rank - before, slot);
                }

                // A prefix whose endpoint values land in one bin can contribute its whole
                // count now. Only prefixes crossing a bin boundary need per-sample binning.
                uint minKey = Key((float)minimum), maxKey = Key((float)maximum);
                double range = maximum - minimum;
                for (int high = 0; high < HighCounts.Length; high++)
                {
                    int count = HighCounts[high];
                    if (count == 0) continue;
                    uint first = (uint)high << 16;
                    int lowerBin = FloatHistogramIndex(Value(Math.Max(first, minKey)), minimum, range, bins);
                    int upperBin = FloatHistogramIndex(Value(Math.Min(first | ushort.MaxValue, maxKey)), minimum, range, bins);
                    if (lowerBin == upperBin) HistogramCounts[lowerBin] += count;
                    HighCounts[high] = lowerBin == upperBin ? 0 : -1;
                }

                // Reuse the prefix table: zero skips a prefix, a positive entry selects a
                // low-word table, and negative entries require per-sample histogram binning.
                // Non-finite values have separate prefixes that were never counted.
                _buckets = buckets.ToArray();
                for (int index = 0; index < _buckets.Length; index++)
                {
                    int high = _buckets[index].Prefix;
                    HighCounts[high] = HighCounts[high] < 0 ? -(index + 2) : index + 1;
                }
            }

            public void CountHistogram(ReadOnlySpan<float> samples, int index, int channelCount, double minimum, double range)
            {
                long[] histogram = HistogramCounts!;
                FrequencyTable lookup = HighCounts;
                RankBucket[] buckets = _buckets;
                for (; index < samples.Length; index += channelCount)
                {
                    float value = samples[index];
                    uint key = Key(value);
                    int bucket = lookup[(int)(key >> 16)];
                    if (bucket < 0)
                    {
                        histogram[FloatHistogramIndex(value, minimum, range, histogram.Length)]++;
                        bucket = -bucket - 1;
                    }
                    if (bucket != 0) buckets[bucket - 1].Counts[(ushort)key]++;
                }
            }

            public void Complete()
            {
                Span<double> values = stackalloc double[_targets.Length];
                for (int index = 0; index < _buckets.Length; index++)
                {
                    RankBucket bucket = _buckets[index];
                    int end = index + 1 == _buckets.Length ? _targets.Length : _buckets[index + 1].FirstTarget;
                    int low = 0;
                    long cumulative = bucket.Counts[0];
                    for (int target = bucket.FirstTarget; target < end; target++)
                    {
                        var (rank, slot) = _targets[target];
                        while (cumulative <= rank) cumulative += bucket.Counts[++low];
                        uint key = (uint)(bucket.Prefix << 16) | (uint)low;
                        values[slot] = Value(key);
                    }
                }

                Percentiles = new double[_ranks.Length];
                for (int index = 0; index < _ranks.Length; index++)
                {
                    double lower = values[2 * index], upper = values[2 * index + 1];
                    double rank = _ranks[index];
                    Percentiles[index] = lower + (upper - lower) * (rank - Math.Floor(rank));
                }
                _buckets = [];
            }

            private sealed class RankBucket(int prefix, int firstTarget)
            {
                public int Prefix { get; } = prefix;
                public int FirstTarget { get; } = firstTarget;
                public FrequencyTable Counts { get; } = new(Radix);
            }
        }
    }
}
