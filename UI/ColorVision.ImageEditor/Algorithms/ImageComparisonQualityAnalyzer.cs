using ColorVision.Algorithms;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.ImageEditor.Algorithms
{
    internal sealed record ImageComparisonChannelSsim(int Channel, string ChannelName, double Value, long ValidWindowCount, long InvalidWindowCount);

    internal sealed record ImageComparisonAlignmentPrecheck(
        string Status,
        int EstimatedShiftX,
        int EstimatedShiftY,
        double ShiftMagnitudePixels,
        double BestCorrelation,
        double ZeroShiftCorrelation,
        double PeakMargin,
        double Confidence,
        double OverlapFraction,
        long SampleCount,
        int SampleStep);

    internal sealed record ImageComparisonQualityResult(
        double Ssim,
        long ValidSsimWindowCount,
        long InvalidSsimWindowCount,
        IReadOnlyList<ImageComparisonChannelSsim> Channels,
        ImageComparisonAlignmentPrecheck Alignment);

    /// <summary>Linear-memory SSIM and bounded-sample translation diagnostics; it never transforms either input.</summary>
    internal static class ImageComparisonQualityAnalyzer
    {
        private const int MinimumParallelSsimPixels = 1024 * 1024;
        private const int MaximumParallelSsimWidth = 16 * 1024;
        private const int MinimumParallelAlignmentPairs = 512 * 1024;
        private const int MaximumParallelAlignmentWorkers = 4;
        private const int MinimumCachedAlignmentPairs = 2 * 1024 * 1024;
        private const int MaximumCachedAlignmentPixels = 1024 * 1024;

        public static ImageComparisonQualityResult Analyze(
            AlgorithmImageBuffer reference,
            AlgorithmImageBuffer candidate,
            AlgorithmPixelRoi region,
            ImageComparisonParameters parameters,
            ReadOnlySpan<long> identicalIntegerSampleCounts,
            CancellationToken cancellationToken,
            IProgress<AlgorithmProgress>? progress)
        {
            List<ImageComparisonChannelSsim> channelResults = new();
            KahanSum aggregate = new();
            long validWindows = 0;
            long invalidWindows = 0;
            if (parameters.EnableSsim)
            {
                var bounds = region.GetSamplingBounds(reference);
                // A covered rectangle of integer pixels has a finite pair at every sample position.
                bool allSamplesValid = !reference.Format.IsFloatingPoint() && region.Geometry.Kind == AlgorithmGeometryKind.Rectangle
                    && region.Contains(bounds.MinimumX, bounds.MinimumY)
                    && region.Contains(bounds.MaximumXExclusive - 1, bounds.MaximumYExclusive - 1);
                int width = bounds.MaximumXExclusive - bounds.MinimumX;
                int height = bounds.MaximumYExclusive - bounds.MinimumY;
                int comparedChannels = identicalIntegerSampleCounts.Length;
                var results = new SsimAccumulator[comparedChannels];
                var pendingChannels = new int[comparedChannels];
                int pendingCount = 0;
                for (int channel = 0; channel < comparedChannels; channel++)
                {
                    long identicalSamples = identicalIntegerSampleCounts[channel];
                    if (identicalSamples == 0)
                        pendingChannels[pendingCount++] = channel;
                    else
                        // Equal integer samples give one valid unit-similarity window at each ROI pixel.
                        results[channel] = new SsimAccumulator(1, identicalSamples, 0);
                }

                int workers = Math.Min(pendingCount, Environment.ProcessorCount);
                if (workers > 1 && width <= MaximumParallelSsimWidth && (long)width * height >= MinimumParallelSsimPixels)
                {
                    progress?.Report(new AlgorithmProgress(0.80, "comparison.ssim"));
                    Parallel.For(0, pendingCount, new ParallelOptions
                    {
                        MaxDegreeOfParallelism = workers,
                        CancellationToken = cancellationToken,
                        TaskScheduler = TaskScheduler.Default,
                    }, index =>
                    {
                        int channel = pendingChannels[index];
                        results[channel] = MeasureChannel(channel, new SsimSums[width]);
                    });
                }
                else
                {
                    SsimSums[]? columns = null;
                    for (int channel = 0; channel < comparedChannels; channel++)
                    {
                        progress?.Report(new AlgorithmProgress(0.80 + 0.10 * channel / comparedChannels,
                            "comparison.ssim", ChannelName(reference.Format, channel)));
                        cancellationToken.ThrowIfCancellationRequested();
                        if (identicalIntegerSampleCounts[channel] != 0) continue;
                        if (columns == null) columns = new SsimSums[width];
                        else Array.Clear(columns);
                        results[channel] = MeasureChannel(channel, columns);
                    }
                }

                // Reduce in channel order so parallel execution preserves the aggregate's rounding.
                for (int channel = 0; channel < comparedChannels; channel++)
                {
                    SsimAccumulator result = results[channel];
                    channelResults.Add(new ImageComparisonChannelSsim(channel, ChannelName(reference.Format, channel), result.Mean, result.ValidCount, result.InvalidCount));
                    if (result.ValidCount > 0) aggregate.Add(result.Mean * result.ValidCount);
                    validWindows += result.ValidCount;
                    invalidWindows += result.InvalidCount;
                }

                SsimAccumulator MeasureChannel(int channel, SsimSums[] columns) => allSamplesValid
                    ? ComputeSsim<FullIntegerBounds>(reference, candidate, region, channel, parameters, bounds, columns, cancellationToken)
                    : ComputeSsim<FilteredSamples>(reference, candidate, region, channel, parameters, bounds, columns, cancellationToken);
            }

            progress?.Report(new AlgorithmProgress(0.91, "comparison.alignment-precheck"));
            ImageComparisonAlignmentPrecheck alignment = parameters.EnableAlignmentPrecheck
                ? ComputeAlignment(reference, candidate, region, parameters, cancellationToken)
                : DisabledAlignment();
            return new ImageComparisonQualityResult(
                validWindows == 0 ? double.NaN : aggregate.Value / validWindows,
                validWindows,
                invalidWindows,
                channelResults,
                alignment);
        }

        private static SsimAccumulator ComputeSsim<TSamples>(
            AlgorithmImageBuffer reference,
            AlgorithmImageBuffer candidate,
            AlgorithmPixelRoi region,
            int channel,
            ImageComparisonParameters parameters,
            (int MinimumX, int MinimumY, int MaximumXExclusive, int MaximumYExclusive) bounds,
            SsimSums[] columns,
            CancellationToken cancellationToken)
            where TSamples : struct, ISsimSamples
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (minimumX, minimumY, _, maximumYExclusive) = bounds;
            int radius = parameters.SsimWindowSize / 2;
            // Samples outside the ROI never enter a window. Skip their zero-valued
            // rows/columns while preserving the original order of nonzero additions.
            for (int row = minimumY; row <= Math.Min(minimumY + radius, maximumYExclusive - 1); row++)
                AddRow<TSamples>(reference, candidate, region, channel, row, 1, minimumX, columns);

            double peak = reference.Format.IsFloatingPoint() ? parameters.FloatPeakValue
                : reference.Format.BitsPerChannel() == 8 ? byte.MaxValue : ushort.MaxValue;
            double c1 = Math.Pow(parameters.SsimK1 * peak, 2);
            double c2 = Math.Pow(parameters.SsimK2 * peak, 2);
            KahanSum total = new();
            long valid = 0;
            long invalid = 0;
            for (int y = minimumY; y < maximumYExclusive; y++)
            {
                if ((y & 15) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (y > minimumY)
                {
                    int remove = y - radius - 1;
                    int add = y + radius;
                    if (!TSamples.RequiresChecks && BitConverter.IsLittleEndian && remove >= minimumY && add < maximumYExclusive)
                    {
                        ReplaceIntegerRow(reference, candidate, channel, remove, add, minimumX, columns);
                    }
                    else
                    {
                        if (remove >= minimumY) AddRow<TSamples>(reference, candidate, region, channel, remove, -1, minimumX, columns);
                        if (add < maximumYExclusive) AddRow<TSamples>(reference, candidate, region, channel, add, 1, minimumX, columns);
                    }
                }

                SsimSums window = default;
                for (int column = 0; column <= Math.Min(radius, columns.Length - 1); column++)
                    window.AddColumn(in columns[column], 1);

                for (int column = 0; column < columns.Length; column++)
                {
                    if (column > 0)
                    {
                        int remove = column - radius - 1;
                        int add = column + radius;
                        if (!TSamples.RequiresChecks && remove >= 0 && add < columns.Length)
                        {
                            window.ReplaceIntegerColumn(in columns[remove], in columns[add]);
                        }
                        else
                        {
                            if (remove >= 0) window.AddColumn(in columns[remove], -1);
                            if (add < columns.Length) window.AddColumn(in columns[add], 1);
                        }
                    }
                    if (TSamples.RequiresChecks)
                    {
                        if (!region.Contains(minimumX + column, y)) continue;
                        int required = Math.Max(1, (int)Math.Ceiling(window.PossibleCount * parameters.SsimMinimumValidFraction));
                        if (window.Count < required)
                        {
                            invalid++;
                            continue;
                        }
                    }

                    double meanX = window.X / window.Count;
                    double meanY = window.Y / window.Count;
                    double varianceX = Math.Max(0, window.X2 / window.Count - meanX * meanX);
                    double varianceY = Math.Max(0, window.Y2 / window.Count - meanY * meanY);
                    double covariance = window.XY / window.Count - meanX * meanY;
                    double denominator = (meanX * meanX + meanY * meanY + c1) * (varianceX + varianceY + c2);
                    double ssim = denominator <= 0 ? double.NaN
                        : ((2 * meanX * meanY + c1) * (2 * covariance + c2)) / denominator;
                    if (!double.IsFinite(ssim))
                    {
                        invalid++;
                        continue;
                    }
                    total.Add(Math.Clamp(ssim, -1, 1));
                    valid++;
                }
            }
            return new SsimAccumulator(valid == 0 ? double.NaN : total.Value / valid, valid, invalid);
        }

        private static void AddRow<TSamples>(
            AlgorithmImageBuffer reference,
            AlgorithmImageBuffer candidate,
            AlgorithmPixelRoi region,
            int channel,
            int row,
            int direction,
            int minimumX,
            SsimSums[] columns)
            where TSamples : struct, ISsimSamples
        {
            int bytesPerChannel = reference.Format.BitsPerChannel() / 8;
            int channelCount = reference.Format.Channels();
            int bytesPerPixel = channelCount * bytesPerChannel;
            int firstSample = checked(minimumX * bytesPerPixel + channel * bytesPerChannel);
            ReadOnlySpan<byte> referenceRow = reference.Data.Span[checked(row * reference.Stride + firstSample)..];
            ReadOnlySpan<byte> candidateRow = candidate.Data.Span[checked(row * candidate.Stride + firstSample)..];
            if (!TSamples.RequiresChecks && BitConverter.IsLittleEndian)
            {
                if (bytesPerChannel == sizeof(byte))
                    AddIntegerRow(referenceRow, candidateRow, channelCount, direction, columns);
                else
                    AddIntegerRow(MemoryMarshal.Cast<byte, ushort>(referenceRow), MemoryMarshal.Cast<byte, ushort>(candidateRow),
                        channelCount, direction, columns);
                return;
            }

            for (int column = 0, offset = 0; column < columns.Length; column++, offset += bytesPerPixel)
            {
                int x = minimumX + column;
                if (TSamples.RequiresChecks && !region.Contains(x, row)) continue;
                ref SsimSums sums = ref columns[column];
                sums.PossibleCount += direction;
                double left = ReadSample(referenceRow, offset, bytesPerChannel);
                double right = ReadSample(candidateRow, offset, bytesPerChannel);
                if (TSamples.RequiresChecks && (!double.IsFinite(left) || !double.IsFinite(right))) continue;
                sums.AddSample(left, right, direction);
            }
        }

        private static void AddIntegerRow<T>(ReadOnlySpan<T> reference, ReadOnlySpan<T> candidate, int channels,
            int direction, SsimSums[] columns) where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        {
            for (int column = 0, sample = 0; column < columns.Length; column++, sample += channels)
            {
                ref SsimSums sums = ref columns[column];
                sums.PossibleCount += direction;
                sums.AddSample(double.CreateChecked(reference[sample]), double.CreateChecked(candidate[sample]), direction);
            }
        }

        private static void ReplaceIntegerRow(
            AlgorithmImageBuffer reference, AlgorithmImageBuffer candidate, int channel,
            int remove, int add, int minimumX, SsimSums[] columns)
        {
            int channels = reference.Format.Channels();
            int bytesPerChannel = reference.Format.BitsPerChannel() / 8;
            int firstSample = checked((minimumX * channels + channel) * bytesPerChannel);
            ReadOnlySpan<byte> referenceData = reference.Data.Span;
            ReadOnlySpan<byte> candidateData = candidate.Data.Span;
            ReadOnlySpan<byte> previousReference = referenceData[checked(remove * reference.Stride + firstSample)..];
            ReadOnlySpan<byte> previousCandidate = candidateData[checked(remove * candidate.Stride + firstSample)..];
            ReadOnlySpan<byte> nextReference = referenceData[checked(add * reference.Stride + firstSample)..];
            ReadOnlySpan<byte> nextCandidate = candidateData[checked(add * candidate.Stride + firstSample)..];
            if (bytesPerChannel == sizeof(byte))
                ReplaceIntegerRow(previousReference, previousCandidate, nextReference, nextCandidate, channels, columns);
            else
                ReplaceIntegerRow(MemoryMarshal.Cast<byte, ushort>(previousReference), MemoryMarshal.Cast<byte, ushort>(previousCandidate),
                    MemoryMarshal.Cast<byte, ushort>(nextReference), MemoryMarshal.Cast<byte, ushort>(nextCandidate), channels, columns);
        }

        private static void ReplaceIntegerRow<T>(ReadOnlySpan<T> previousReference, ReadOnlySpan<T> previousCandidate,
            ReadOnlySpan<T> nextReference, ReadOnlySpan<T> nextCandidate, int channels, SsimSums[] columns)
            where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        {
            for (int column = 0, sample = 0; column < columns.Length; column++, sample += channels)
            {
                double oldLeft = double.CreateChecked(previousReference[sample]);
                double oldRight = double.CreateChecked(previousCandidate[sample]);
                double newLeft = double.CreateChecked(nextReference[sample]);
                double newRight = double.CreateChecked(nextCandidate[sample]);
                double deltaLeft = newLeft - oldLeft, deltaRight = newRight - oldRight;
                ref SsimSums sums = ref columns[column];
                // All moments fit exactly in double for a UInt16 window of up to 255 × 255.
                sums.X += deltaLeft;
                sums.Y += deltaRight;
                sums.X2 += deltaLeft * (newLeft + oldLeft);
                sums.Y2 += deltaRight * (newRight + oldRight);
                sums.XY += newLeft * newRight - oldLeft * oldRight;
            }
        }

        private interface ISsimSamples
        {
            static abstract bool RequiresChecks { get; }
        }

        private readonly struct FullIntegerBounds : ISsimSamples
        {
            public static bool RequiresChecks => false;
        }

        private readonly struct FilteredSamples : ISsimSamples
        {
            public static bool RequiresChecks => true;
        }

        private struct SsimSums
        {
            public double X;
            public double Y;
            public double X2;
            public double Y2;
            public double XY;
            public int Count;
            public int PossibleCount;

            public void AddSample(double left, double right, int direction)
            {
                X += direction * left;
                Y += direction * right;
                X2 += direction * left * left;
                Y2 += direction * right * right;
                XY += direction * left * right;
                Count += direction;
            }

            public void AddColumn(in SsimSums column, int direction)
            {
                X += direction * column.X;
                Y += direction * column.Y;
                X2 += direction * column.X2;
                Y2 += direction * column.Y2;
                XY += direction * column.XY;
                Count += direction * column.Count;
                PossibleCount += direction * column.PossibleCount;
            }

            public void ReplaceIntegerColumn(in SsimSums previous, in SsimSums next)
            {
                X += next.X - previous.X;
                Y += next.Y - previous.Y;
                X2 += next.X2 - previous.X2;
                Y2 += next.Y2 - previous.Y2;
                XY += next.XY - previous.XY;
            }
        }

        private static ImageComparisonAlignmentPrecheck ComputeAlignment(
            AlgorithmImageBuffer reference,
            AlgorithmImageBuffer candidate,
            AlgorithmPixelRoi region,
            ImageComparisonParameters parameters,
            CancellationToken cancellationToken)
        {
            int width = region.MaximumXExclusive - region.MinimumX;
            int height = region.MaximumYExclusive - region.MinimumY;
            long boundingArea = checked((long)width * height);
            int step = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(boundingArea / (double)parameters.AlignmentMaximumSamples)));
            int maximumStep = Math.Max(width, height);
            // Bound the rounded grid dimensions while retaining uniform spacing over the entire ROI.
            while (step < maximumStep)
            {
                int candidateStep = step + (maximumStep - step) / 2;
                long candidateSampleCount = ((width + (long)candidateStep - 1) / candidateStep) * ((height + (long)candidateStep - 1) / candidateStep);
                if (candidateSampleCount <= parameters.AlignmentMaximumSamples) maximumStep = candidateStep;
                else step = candidateStep + 1;
            }
            int gridWidth = 1 + (width - 1) / step;
            int gridHeight = 1 + (height - 1) / step;
            AlignmentSample[] samples = ArrayPool<AlignmentSample>.Shared.Rent(checked(gridWidth * gridHeight));
            try
            {
                // Every trial shift uses the same finite reference samples in scan order.
                int channels = reference.Format.Channels();
                int bytesPerChannel = reference.Format.BitsPerChannel() / 8;
                int bytesPerPixel = channels * bytesPerChannel;
                int count = 0;
                ReadOnlySpan<byte> data = reference.Data.Span;
                for (int y = region.MinimumY; y < region.MaximumYExclusive; y += step)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ReadOnlySpan<byte> row = data[(y * reference.Stride)..];
                    for (int x = region.MinimumX; x < region.MaximumXExclusive; x += step)
                    {
                        if (!region.Contains(x, y)) continue;
                        double luminance = Luminance(row, x * bytesPerPixel, channels, bytesPerChannel);
                        if (double.IsFinite(luminance)) samples[count++] = new(x, y, luminance);
                    }
                }
                return FindAlignment(candidate, samples, count, region, parameters, step, cancellationToken);
            }
            finally
            {
                ArrayPool<AlignmentSample>.Shared.Return(samples);
            }
        }

        private static ImageComparisonAlignmentPrecheck FindAlignment(
            AlgorithmImageBuffer candidate,
            AlignmentSample[] samples,
            int sampleCount,
            AlgorithmPixelRoi region,
            ImageComparisonParameters parameters,
            int step,
            CancellationToken cancellationToken)
        {
            int radius = parameters.AlignmentSearchRadius;
            int side = radius * 2 + 1;
            int channels = candidate.Format.Channels();
            int bytesPerChannel = candidate.Format.BitsPerChannel() / 8;
            var raw = new RawAlignmentLuminance(candidate.Stride, channels, bytesPerChannel);
            long pairs = (long)sampleCount * side * side;
            int left = Math.Max(0, region.MinimumX - radius);
            int top = Math.Max(0, region.MinimumY - radius);
            int right = (int)Math.Min(candidate.Width, (long)region.MaximumXExclusive + radius);
            int bottom = (int)Math.Min(candidate.Height, (long)region.MaximumYExclusive + radius);
            int width = right - left;
            long pixels = (long)width * (bottom - top);
            // Overlapping shift neighborhoods reuse candidate RGB luminance. Read samples
            // directly when the cache would be large or the shifts have little overlap.
            if (channels == 1 || step >= side || pairs < MinimumCachedAlignmentPairs
                || pixels > MaximumCachedAlignmentPixels || pairs < pixels * 3)
            {
                return ScoreAlignment(candidate, samples, sampleCount, parameters, step, raw, cancellationToken);
            }

            double[] values = ArrayPool<double>.Shared.Rent((int)pixels);
            try
            {
                ReadOnlySpan<byte> data = candidate.Data.Span;
                for (int y = top; y < bottom; y++)
                {
                    if (((y - top) & 15) == 0) cancellationToken.ThrowIfCancellationRequested();
                    int index = (y - top) * width;
                    for (int x = left; x < right; x++)
                        values[index++] = raw.Read(data, x, y);
                }
                var cached = new CachedAlignmentLuminance(values, left, top, width);
                return ScoreAlignment(candidate, samples, sampleCount, parameters, step, cached, cancellationToken);
            }
            finally
            {
                ArrayPool<double>.Shared.Return(values);
            }
        }

        private static ImageComparisonAlignmentPrecheck ScoreAlignment<TLuminance>(
            AlgorithmImageBuffer candidate,
            AlignmentSample[] samples,
            int sampleCount,
            ImageComparisonParameters parameters,
            int step,
            TLuminance luminance,
            CancellationToken cancellationToken)
            where TLuminance : struct, IAlignmentLuminance
        {
            int radius = parameters.AlignmentSearchRadius;
            double minimumOverlap = parameters.AlignmentMinimumOverlapFraction;
            int side = radius * 2 + 1;
            int scoresCount = side * side;
            int workers = Math.Min(MaximumParallelAlignmentWorkers, Math.Min(side, Environment.ProcessorCount));
            if (workers <= 1 || (long)sampleCount * scoresCount < MinimumParallelAlignmentPairs)
                return SelectAlignmentPeak(candidate, samples.AsSpan(0, sampleCount), radius, minimumOverlap, step, null, luminance, cancellationToken);

            CorrelationCandidate[] scores = ArrayPool<CorrelationCandidate>.Shared.Rent(scoresCount);
            try
            {
                Parallel.For(0, side, new ParallelOptions
                {
                    MaxDegreeOfParallelism = workers,
                    CancellationToken = cancellationToken,
                    TaskScheduler = TaskScheduler.Default,
                }, row =>
                {
                    ReadOnlySpan<AlignmentSample> sampled = samples.AsSpan(0, sampleCount);
                    int start = row * side;
                    int column = 0;
                    if (Vector256.IsHardwareAccelerated && !candidate.Format.IsFloatingPoint() && luminance.SupportsAdjacentRead)
                    {
                        for (; column <= side - Vector256<double>.Count; column += Vector256<double>.Count)
                        {
                            CorrelateAdjacentShifts(candidate, sampled, column - radius, row - radius, luminance,
                                scores.AsSpan(start + column, Vector256<double>.Count), cancellationToken);
                        }
                    }
                    for (; column < side; column++)
                        scores[start + column] = Correlate(candidate, sampled, column - radius, row - radius, luminance, cancellationToken);
                });

                return SelectAlignmentPeak(candidate, samples.AsSpan(0, sampleCount), radius, minimumOverlap, step, scores, luminance, cancellationToken);
            }
            finally
            {
                ArrayPool<CorrelationCandidate>.Shared.Return(scores);
            }
        }

        private static ImageComparisonAlignmentPrecheck SelectAlignmentPeak<TLuminance>(
            AlgorithmImageBuffer candidate,
            ReadOnlySpan<AlignmentSample> samples,
            int radius,
            double minimumOverlap,
            int step,
            CorrelationCandidate[]? scores,
            TLuminance luminance,
            CancellationToken cancellationToken)
            where TLuminance : struct, IAlignmentLuminance
        {
            if (samples.Length < 4)
                return new ImageComparisonAlignmentPrecheck("insufficient_samples", 0, 0, 0, double.NaN, double.NaN, double.NaN, 0, 0, 0, step);

            CorrelationCandidate? best = null;
            CorrelationCandidate? second = null;
            CorrelationCandidate? zero = null;
            int side = radius * 2 + 1;
            // Visit scores in scan order so equal correlations keep the same winner and runner-up.
            for (int dy = -radius; dy <= radius; dy++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int dx = -radius; dx <= radius; dx++)
                {
                    CorrelationCandidate value = scores != null
                        ? scores[(dy + radius) * side + dx + radius]
                        : Correlate(candidate, samples, dx, dy, luminance, cancellationToken);
                    if (dx == 0 && dy == 0) zero = value;
                    if (value.OverlapFraction < minimumOverlap || !double.IsFinite(value.Correlation)) continue;
                    if (best is not CorrelationCandidate bestValue || value.Correlation > bestValue.Correlation)
                    {
                        second = best;
                        best = value;
                    }
                    else if (second is not CorrelationCandidate secondValue || value.Correlation > secondValue.Correlation)
                    {
                        second = value;
                    }
                }
            }
            if (best is not CorrelationCandidate peak)
            {
                string status = (zero?.SampleCount ?? 0) < 4 ? "insufficient_overlap" : "low_texture";
                return new ImageComparisonAlignmentPrecheck(status, 0, 0, 0, double.NaN, zero?.Correlation ?? double.NaN, double.NaN, 0,
                    zero?.OverlapFraction ?? 0, zero?.SampleCount ?? 0, step);
            }

            double margin = second is CorrelationCandidate runnerUp ? peak.Correlation - runnerUp.Correlation : 0;
            double confidence = Math.Clamp((peak.Correlation + 1) / 2, 0, 1) * Math.Clamp(margin / 0.05, 0, 1);
            double magnitude = Math.Sqrt(peak.Dx * peak.Dx + peak.Dy * peak.Dy);
            return new ImageComparisonAlignmentPrecheck(
                "ok", peak.Dx, peak.Dy, magnitude, peak.Correlation, zero?.Correlation ?? double.NaN,
                margin, confidence, peak.OverlapFraction, peak.SampleCount, step);
        }

        private static CorrelationCandidate Correlate<TLuminance>(
            AlgorithmImageBuffer candidate,
            ReadOnlySpan<AlignmentSample> samples,
            int dx,
            int dy,
            TLuminance luminance,
            CancellationToken cancellationToken)
            where TLuminance : struct, IAlignmentLuminance
        {
            double sumX = 0;
            double sumY = 0;
            double sumX2 = 0;
            double sumY2 = 0;
            double sumXY = 0;
            long count = 0;
            ReadOnlySpan<byte> data = candidate.Data.Span;
            for (int i = 0; i < samples.Length; i++)
            {
                if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                ref readonly AlignmentSample sample = ref samples[i];
                int x = sample.X + dx;
                int y = sample.Y + dy;
                if ((uint)x >= (uint)candidate.Width || (uint)y >= (uint)candidate.Height) continue;
                double right = luminance.Read(data, x, y);
                if (!double.IsFinite(right)) continue;
                double left = sample.Luminance;
                sumX += left;
                sumY += right;
                sumX2 += left * left;
                sumY2 += right * right;
                sumXY += left * right;
                count++;
            }
            return FinishCorrelation(dx, dy, samples.Length, count, sumX, sumY, sumX2, sumY2, sumXY);
        }

        private static void CorrelateAdjacentShifts<TLuminance>(AlgorithmImageBuffer candidate, ReadOnlySpan<AlignmentSample> samples,
            int dx, int dy, TLuminance luminance, Span<CorrelationCandidate> scores, CancellationToken cancellationToken)
            where TLuminance : struct, IAlignmentLuminance
        {
            Vector256<double> sumX = default, sumY = default, sumX2 = default, sumY2 = default, sumXY = default;
            Vector256<double> edgeCount = default;
            int sharedCount = 0;
            ReadOnlySpan<byte> data = candidate.Data.Span;
            for (int i = 0; i < samples.Length; i++)
            {
                if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                ref readonly AlignmentSample sample = ref samples[i];
                int x = sample.X + dx;
                int y = sample.Y + dy;
                if ((uint)y >= (uint)candidate.Height) continue;
                Vector256<double> left, right;
                if (x >= 0 && x <= candidate.Width - Vector256<double>.Count)
                {
                    left = Vector256.Create(sample.Luminance);
                    right = luminance.ReadAdjacent(data, x, y);
                    sharedCount++;
                }
                else
                {
                    bool first = (uint)x < (uint)candidate.Width;
                    bool second = (uint)(x + 1) < (uint)candidate.Width;
                    bool third = (uint)(x + 2) < (uint)candidate.Width;
                    bool fourth = (uint)(x + 3) < (uint)candidate.Width;
                    double value = sample.Luminance;
                    left = Vector256.Create(first ? value : 0, second ? value : 0, third ? value : 0, fourth ? value : 0);
                    right = Vector256.Create(first ? luminance.Read(data, x, y) : 0,
                        second ? luminance.Read(data, x + 1, y) : 0,
                        third ? luminance.Read(data, x + 2, y) : 0,
                        fourth ? luminance.Read(data, x + 3, y) : 0);
                    edgeCount += Vector256.Create(first ? 1.0 : 0, second ? 1.0 : 0, third ? 1.0 : 0, fourth ? 1.0 : 0);
                }
                // One shift per lane keeps each score's scalar sample order. Zero contributions
                // represent out-of-frame pairs and are exact for nonnegative integer luminance.
                sumX += left;
                sumY += right;
                sumX2 += left * left;
                sumY2 += right * right;
                sumXY += left * right;
            }
            for (int lane = 0; lane < scores.Length; lane++)
                scores[lane] = FinishCorrelation(dx + lane, dy, samples.Length, sharedCount + (int)edgeCount.GetElement(lane),
                    sumX.GetElement(lane), sumY.GetElement(lane), sumX2.GetElement(lane), sumY2.GetElement(lane), sumXY.GetElement(lane));
        }

        private static CorrelationCandidate FinishCorrelation(int dx, int dy, int samples, long count,
            double sumX, double sumY, double sumX2, double sumY2, double sumXY)
        {
            double overlap = count / (double)samples;
            if (count < 4) return new CorrelationCandidate(dx, dy, double.NaN, count, overlap);
            double covariance = sumXY - sumX * sumY / count;
            double varianceX = sumX2 - sumX * sumX / count;
            double varianceY = sumY2 - sumY * sumY / count;
            double denominator = Math.Sqrt(Math.Max(0, varianceX) * Math.Max(0, varianceY));
            double correlation = denominator <= 1e-20 ? double.NaN : Math.Clamp(covariance / denominator, -1, 1);
            return new CorrelationCandidate(dx, dy, correlation, count, overlap);
        }

        private interface IAlignmentLuminance
        {
            bool SupportsAdjacentRead { get; }
            double Read(ReadOnlySpan<byte> data, int x, int y);
            Vector256<double> ReadAdjacent(ReadOnlySpan<byte> data, int x, int y);
        }

        private readonly record struct RawAlignmentLuminance(int Stride, int Channels, int BytesPerChannel) : IAlignmentLuminance
        {
            public bool SupportsAdjacentRead => Channels == 3 && BytesPerChannel == 2 && Ssse3.IsSupported && Avx.IsSupported;

            public double Read(ReadOnlySpan<byte> data, int x, int y)
                => Luminance(data, y * Stride + x * (Channels * BytesPerChannel), Channels, BytesPerChannel);

            public Vector256<double> ReadAdjacent(ReadOnlySpan<byte> data, int x, int y)
            {
                // Four packed BGR48 pixels occupy exactly 24 bytes. The two overlapping
                // loads stay inside those bytes, including at a tightly packed row end.
                ref byte start = ref MemoryMarshal.GetReference(data.Slice(y * Stride + x * 6, 24));
                var first = Vector128.LoadUnsafe(ref start);
                var last = Vector128.LoadUnsafe(ref start, 8);
                const byte zero = 0x80;
                // Expand each color into four nonnegative Int32 lanes.
                var blue = Ssse3.Shuffle(first, Vector128.Create(
                    (byte)0, 1, zero, zero, 6, 7, zero, zero, 12, 13, zero, zero, zero, zero, zero, zero))
                    | Ssse3.Shuffle(last, Vector128.Create(
                        zero, zero, zero, zero, zero, zero, zero, zero, zero, zero, zero, zero, (byte)10, 11, zero, zero));
                var green = Ssse3.Shuffle(first, Vector128.Create(
                    (byte)2, 3, zero, zero, 8, 9, zero, zero, 14, 15, zero, zero, zero, zero, zero, zero))
                    | Ssse3.Shuffle(last, Vector128.Create(
                        zero, zero, zero, zero, zero, zero, zero, zero, zero, zero, zero, zero, (byte)12, 13, zero, zero));
                var red = Ssse3.Shuffle(first, Vector128.Create(
                    (byte)4, 5, zero, zero, 10, 11, zero, zero, zero, zero, zero, zero, zero, zero, zero, zero))
                    | Ssse3.Shuffle(last, Vector128.Create(
                        zero, zero, zero, zero, zero, zero, zero, zero, (byte)8, 9, zero, zero, 14, 15, zero, zero));
                return Vector256.Create(0.114) * Avx.ConvertToVector256Double(blue.AsInt32())
                    + Vector256.Create(0.587) * Avx.ConvertToVector256Double(green.AsInt32())
                    + Vector256.Create(0.299) * Avx.ConvertToVector256Double(red.AsInt32());
            }
        }

        private readonly record struct CachedAlignmentLuminance(double[] Values, int Left, int Top, int Width) : IAlignmentLuminance
        {
            public bool SupportsAdjacentRead => true;

            public double Read(ReadOnlySpan<byte> data, int x, int y) => Values[(y - Top) * Width + (x - Left)];

            public Vector256<double> ReadAdjacent(ReadOnlySpan<byte> data, int x, int y)
                => Vector256.LoadUnsafe(ref Values[(y - Top) * Width + (x - Left)]);
        }

        private static double Luminance(ReadOnlySpan<byte> data, int offset, int channels, int bytesPerChannel)
        {
            double first = ReadSample(data, offset, bytesPerChannel);
            if (channels == 1) return first;
            return 0.114 * first + 0.587 * ReadSample(data, offset + bytesPerChannel, bytesPerChannel)
                + 0.299 * ReadSample(data, offset + 2 * bytesPerChannel, bytesPerChannel);
        }

        private static double ReadSample(ReadOnlySpan<byte> data, int offset, int bytesPerChannel) => bytesPerChannel switch
        {
            1 => data[offset],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2)),
            4 => BinaryPrimitives.ReadSingleLittleEndian(data.Slice(offset, 4)),
            _ => throw new ArgumentOutOfRangeException(nameof(bytesPerChannel)),
        };

        private static string ChannelName(AlgorithmImageFormat format, int channel) => format.Channels() switch
        {
            1 => "Gray",
            3 => channel switch { 0 => "B", 1 => "G", _ => "R" },
            4 => channel switch { 0 => "B", 1 => "G", 2 => "R", _ => "A" },
            _ => channel.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

        private static ImageComparisonAlignmentPrecheck DisabledAlignment()
            => new("disabled", 0, 0, 0, double.NaN, double.NaN, double.NaN, 0, 0, 0, 0);

        private readonly record struct SsimAccumulator(double Mean, long ValidCount, long InvalidCount);
        private readonly record struct AlignmentSample(int X, int Y, double Luminance);
        private readonly record struct CorrelationCandidate(int Dx, int Dy, double Correlation, long SampleCount, double OverlapFraction);

        private sealed class KahanSum
        {
            private double _compensation;
            public double Value { get; private set; }

            public void Add(double value)
            {
                double adjusted = value - _compensation;
                double total = Value + adjusted;
                _compensation = (total - Value) - adjusted;
                Value = total;
            }
        }
    }
}
