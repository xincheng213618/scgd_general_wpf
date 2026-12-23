// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Algorithms;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace ColorVision.ImageEditor.Algorithms;

public sealed partial class DisplayMetrologyProvider
{
    private readonly record struct LineTarget(double X, double Y, int Length, double Peak, bool Vertical);
    private sealed record LineChart(LineTarget[] Lines, Rect[] Markers);

    private static void MeasureLineGhost(AlgorithmImageBuffer image, AlgorithmRoi? roi, LineGhostParameters p, bool calibrated,
        List<AlgorithmArtifact> artifacts, CancellationToken token)
    {
        if (roi != null && roi is not RectangleAlgorithmRoi)
            throw new MeasurementException("rectangle_roi_required", "五点重影仅支持矩形搜索区域。");
        var region = roi == null ? AlgorithmPixelRoi.WholeImage(image) : AlgorithmPixelRoi.Create(roi, image);
        if (region.WasClipped || region.IsEmpty)
            throw new MeasurementException("invalid_roi", "五点重影搜索区域须在原图内。");
        var search = new Rect(region.MinimumX, region.MinimumY, region.MaximumXExclusive - region.MinimumX, region.MaximumYExclusive - region.MinimumY);
        var signal = new ProfileSignal(image, calibrated, search, token);
        var chart = LocateLineChart(signal, search, p.MinimumContrast, token, out double contrast);
        var direction = chart.Lines[0].Vertical ? LineGhostDirection.Vertical : LineGhostDirection.Horizontal;
        var points = new LineGhostPoint[5];
        for (int i = 0; i < points.Length; i++)
            points[i] = MeasureLineTarget(signal, search, chart, i + 1, p, contrast, token);

        var measurement = new LineGhostMeasurement(image.Width, image.Height, direction, points);
        string axis = direction == LineGhostDirection.Vertical ? "X" : "Y";
        Metrics(artifacts, points.Select(b => ($"{axis}_P{b.Point}", b.DistancePx, "px")).ToArray());
        Table(artifacts, "line-ghost", ["point", "direction", "axis", "distance_px"],
            points.Select(b => (IReadOnlyDictionary<string, System.Text.Json.JsonElement>)Row(("point", $"P{b.Point}"),
                ("direction", direction.ToString()), ("axis", axis), ("distance_px", b.DistancePx))).ToList());
        artifacts.Add(new AlgorithmStructuredDataArtifact("line-ghost-measurement", LineGhostMeasurement.Schema, AlgorithmJson.ToElement(measurement)));
        artifacts.AddRange(LineGhostOverlayRenderer.CreateArtifacts(measurement));
    }

    private static LineChart LocateLineChart(ProfileSignal signal, Rect search, double minimumContrast, CancellationToken token, out double contrast)
    {
        // Max-pool for localization only. A sparse decimation can miss a one-pixel line entirely.
        int step = 1 + (Math.Max(search.Width, search.Height) - 1) / 2400;
        int w = 1 + (search.Width - 1) / step, h = 1 + (search.Height - 1) / step;
        var locator = signal.Pool(search, step, w, h, token);
        var background = new List<double>();
        for (int y = 0; y < h; y += 1 + h / 128)
            for (int x = 0; x < w; x += 1 + w / 128)
                background.Add(locator[y * w + x]);
        double floor = Median(background), peak = locator.Max();
        // CIE Y has no digital full scale. Scale only the contrast gate, keeping signed samples in cd/m².
        contrast = signal.IsLuminance ? minimumContrast * (peak - floor) : minimumContrast;
        if (peak <= floor)
            throw new MeasurementException("line_chart_not_found", "未找到高于背景的测量线，请检查曝光和选区。");
        var mask = new byte[locator.Length];
        LineChart? unmarked = null;
        // At low thresholds a defocused line can merge into its halo while a row
        // of stray light still looks thin. Prefer a marked chart, then the unmarked
        // chart with the brightest weakest line. Keep the original box on a tie.
        foreach (double fraction in new[] { 0.08, 0.025, 0.16, 0.0, 0.30 })
        {
            double threshold = floor + Math.Max(contrast, (peak - floor) * fraction);
            int count = 0;
            for (int i = 0; i < locator.Length; i++)
            {
                if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
                if (locator[i] >= threshold) { mask[i] = 255; count++; }
                else mask[i] = 0;
            }
            if (count < 5 || count > locator.Length / 2) continue;
            var candidates = new List<LineTarget>();
            var markers = new List<Rect>();
            foreach (var component in Components(mask, locator, w, h, token, new int[count]))
            {
                var r = component.Bounds;
                if (r.Left == 0 || r.Top == 0 || r.Right == w || r.Bottom == h) continue;
                int length = Math.Max(r.Width, r.Height), thickness = Math.Min(r.Width, r.Height);
                if (thickness >= 3 && length <= 1.5 * thickness && component.Area >= 0.5 * length * thickness)
                    markers.Add(new(search.Left + r.X * step, search.Top + r.Y * step, r.Width * step, r.Height * step));
                if (length < 5 || length * step < 9 || length < 3 * thickness || component.Area < 0.28 * length * thickness) continue;
                candidates.Add(new(search.Left + (r.X + r.Width * 0.5) * step - 0.5,
                    search.Top + (r.Y + r.Height * 0.5) * step - 0.5, length * step, component.Peak - floor, r.Height > r.Width));
            }
            var chart = MatchLineChart(candidates.OrderByDescending(t => t.Peak * t.Length).Take(48).ToArray(),
                markers.OrderByDescending(r => r.Width * r.Height).Take(48).ToArray());
            if (chart?.Markers.Length > 0) return chart;
            if (chart != null && (unmarked == null || chart.Lines.Min(t => t.Peak) > unmarked.Lines.Min(t => t.Peak)))
                unmarked = chart;
        }
        return unmarked ?? throw new MeasurementException("line_chart_not_found", "未找到同方向的四角及中心五条完整细线，请检查选区、原像对比度和图卡方向。");
    }

    private static LineChart? MatchLineChart(LineTarget[] candidates, Rect[] markers)
    {
        // Hypothesize the diagonal, then check the opposite corners and centre. No fixed image centre or aspect ratio.
        LineChart? best = null;
        double bestScore = 0;
        foreach (var a in candidates)
        foreach (var b in candidates)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y, length = (a.Length + b.Length) * 0.5;
            if (a.Vertical != b.Vertical || Math.Min(dx, dy) < length || Math.Abs(a.Length - b.Length) > 0.45 * length) continue;
            double tolerance = Math.Min(0.16 * Math.Min(dx, dy), length * 0.8);
            var points = new LineTarget[5];
            double score = 0;
            for (int i = 0; i < points.Length; i++)
            {
                double x = i == 2 ? a.X + dx / 2 : i is 0 or 3 ? a.X : b.X;
                double y = i == 2 ? a.Y + dy / 2 : i < 2 ? a.Y : b.Y;
                double merit = 0;
                foreach (var c in candidates)
                {
                    if (c.Vertical != a.Vertical || Math.Abs(c.Length - length) > 0.35 * length) continue;
                    double error = Math.Max(Math.Abs(c.X - x), Math.Abs(c.Y - y)) / tolerance;
                    if (error > 1) continue;
                    double quality = c.Peak * c.Length * (1 - 0.25 * error);
                    if (quality <= merit) continue;
                    merit = quality;
                    points[i] = c;
                }
                if (merit == 0) { score = 0; break; }
                score += merit;
            }
            if (score == 0) continue;
            // Square and disc lie on opposite edge midpoints, also after a quarter turn.
            double cx = a.X + dx / 2, cy = a.Y + dy / 2;
            Rect first = MarkerAt(cx, a.Y), second = MarkerAt(cx, b.Y);
            if (first.Width == 0 || second.Width == 0)
            {
                first = MarkerAt(a.X, cy);
                second = MarkerAt(b.X, cy);
            }
            bool marked = first.Width > 0 && second.Width > 0;
            bool bestMarked = best?.Markers.Length > 0;
            if (bestMarked && !marked) continue;
            if (bestMarked == marked && score <= bestScore) continue;
            bestScore = score;
            best = new(points, marked ? [first, second] : []);

            Rect MarkerAt(double x, double y) => Array.Find(markers, r =>
                Math.Abs(r.X + (r.Width - 1) / 2.0 - x) <= tolerance &&
                Math.Abs(r.Y + (r.Height - 1) / 2.0 - y) <= tolerance);
        }
        return best;
    }

    private static LineGhostPoint MeasureLineTarget(ProfileSignal signal, Rect search, LineChart chart, int point,
        LineGhostParameters p, double contrast, CancellationToken token)
    {
        var target = chart.Lines[point - 1];
        bool vertical = target.Vertical;
        int auto = Math.Max(15, target.Length);
        int width = p.BoxWidth == 0 ? auto : p.BoxWidth;
        int height = p.BoxHeight == 0 ? auto : p.BoxHeight;
        int left = (int)Math.Round(target.X - (width - 1) / 2.0);
        int top = (int)Math.Round(target.Y - (height - 1) / 2.0);
        if (left < search.Left || top < search.Top || width > search.Right - left || height > search.Bottom - top)
            throw new MeasurementException("line_box_clipped", $"P{point} 检测框超出搜索区域，请扩大选区或调整检测框宽高。");

        const int bands = 5;
        int across = vertical ? width : height, origin = vertical ? left : top;
        int along = Math.Min(vertical ? height : width, Math.Max(bands, (int)(target.Length * 0.65)));
        int bandSize = along / bands, length = bandSize * bands;
        int start = (int)Math.Round((vertical ? target.Y : target.X) - (length - 1) / 2.0);
        // A wide manual box can include the registration marks. Keep them out of the line profile.
        int stop = origin + across;
        bool markerBefore = false, markerAfter = false;
        foreach (var r in chart.Markers)
        {
            if ((vertical ? r.Bottom : r.Right) <= start || (vertical ? r.Top : r.Left) >= start + length) continue;
            double axis = vertical ? target.X : target.Y;
            if ((vertical ? r.Right : r.Bottom) < axis)
            {
                origin = Math.Max(origin, vertical ? r.Right : r.Bottom);
                markerBefore = across > auto;
            }
            if ((vertical ? r.Left : r.Top) > axis)
            {
                stop = Math.Min(stop, vertical ? r.Left : r.Top);
                markerAfter = across > auto;
            }
        }
        across = stop - origin;
        if (across < 9) throw new MeasurementException("line_clipped", $"P{point} 定位标记与测量线过近。");
        var primary = new LineCentroid[bands];
        var secondary = new List<LineCentroid>[bands];
        var profiles = new double[bands][];
        var background = CommonLineBackground(signal, chart, search, vertical, origin, across, target.Length, contrast);
        double center, step, ghost;
        int separated;
        double retryOffset = 0;
        PhaseRetry hint = default;
        bool unstable = false;
        for (int pass = 0; ; pass++)
        {
            ReadBands(start, bandSize);
            if (!FitPrimaryLine(primary, out center, out step))
                throw new MeasurementException("unstable_primary", $"P{point} 原像中心线不稳定，请检查检测框内是否混入其他图案。");
            (ghost, separated) = BrightestParallelLine(secondary, center, step);
            if (separated >= 4) break;
            unstable |= secondary.Count(lines => lines.Any(line => line.Prominence > 5 * line.Noise)) >= 2;

            bool canRetry = pass == 0 && bandSize >= 10;
            bool endGlare = canRetry && HasLineEndGlare(profiles, primary);
            if (!endGlare)
            {
                // For a merged pair both axes must come from the same enhanced signal.
                if (TryFitOverlappingLines(profiles, primary, signal, out var fit, out var retry, signal.IsLuminance && canRetry))
                {
                    (center, ghost, step, separated) = fit;
                    break;
                }
                if (canRetry) hint = retry;
                if (!canRetry || retry.Narrow == 0) break;
                retryOffset = retry.Narrow;
            }
            // At most one narrower aperture, split into five new, disjoint bands.
            // Don't combine votes from different windows. Keep the actual strip for replay.
            bandSize = (int)Math.Round(bandSize * (endGlare ? 0.7 : 0.85));
            int nextLength = bandSize * bands;
            start += (length - 1) / 2 - (nextLength - 1) / 2;
            length = nextLength;
        }
        if (retryOffset != 0 && Math.Abs(ghost - center - retryOffset) > 1)
        {
            ghost = center;
            separated = 0;
        }
        if (separated == 0 && unstable)
            throw new MeasurementException("unstable_ghost", $"P{point} 未找到稳定的同向重影，请检查图像和检测框。");
        // A coarse or noisy Y profile may contain a coherent high-frequency phase hint
        // without a resolved pair. Verify it in one longer centred aperture. Never
        // select the first non-zero sub-window or combine band votes across apertures.
        int extended = (int)Math.Round(target.Length * 0.9 / bands);
        if (separated == 0 && hint.Extended != 0 && extended > bandSize
            && extended * bands <= (vertical ? height : width))
        {
            int extendedStart = CenterLineStrip(extended * bands);
            try
            {
                ReadBands(extendedStart, extended);
                if (!HasLineEndGlare(profiles, primary) && StraightLineCore(profiles, primary)
                    && FitPrimaryLine(primary, out double axis, out _) && Math.Abs(axis - center) < 0.5
                    && TryFitOverlappingLines(profiles, primary, signal, out var fit, out _, false, hint)
                    && InsideProfile(fit.Primary, fit.Ghost, fit.Step, extended))
                {
                    (center, ghost, step, separated) = fit;
                    start = extendedStart;
                    bandSize = extended;
                    length = bandSize * bands;
                }
            }
            catch (MeasurementException ex) when (ex.Code is "no_primary" or "noisy_profile" or "line_clipped")
            {
                // Only the additional end pixels failed. Keep the measured primary from the valid central strip.
            }
        }
        if (!InsideProfile(center, ghost, step, bandSize))
            throw new MeasurementException("line_clipped", $"P{point} 线条超出检测框，请增大检测框。");
        return new(point, left, top, width, height, start, length, origin + center, origin + ghost, step / bandSize, separated);

        // A different search region changes the locator's pooling step. Centre the
        // longer strip on the bright line ends at source resolution, so a one-pixel
        // change of the coarse box need not move all five sampling boundaries.
        int CenterLineStrip(int size)
        {
            int box = vertical ? height : width;
            int span = Math.Min(box, target.Length);
            int first = (vertical ? top : left) + (box - span) / 2;
            int last = first + span - 1;
            double axis = start + (length - 1) * 0.5;
            double cut = 0.5 * profiles[bands / 2].Max();
            int margin = (span - size) / 2;
            int firstLimit = first + margin, lastLimit = last - margin;
            while (first < firstLimit && !InCore(first)) first++;
            while (last > lastLimit && !InCore(last)) last--;
            return first + (last + 1 - first - size) / 2;

            bool InCore(int i)
            {
                int j = (int)Math.Round(center + step * (i - axis) / bandSize);
                if (j < 1 || j >= across - 1) return false;
                double At(int pos) => vertical ? signal.At(origin + pos, i) : signal.At(i, origin + pos);
                return At(j - 1) + At(j) + At(j + 1) >= 3 * cut;
            }
        }

        bool InsideProfile(double a, double b, double bandStep, int size)
        {
            double drift = Math.Abs(bandStep / size) * (size * bands - 1) / 2;
            return Math.Min(a, b) > drift && Math.Max(a, b) + drift < across - 1;
        }

        void ReadBands(int first, int size)
        {
            for (int band = 0; band < bands; band++)
            {
                token.ThrowIfCancellationRequested();
                var profile = profiles[band] = ProjectLineBand(signal, vertical, origin, across, first + band * size, size);
                if (background != null)
                    for (int k = 0; k < across; k++) profile[k] -= background[k];
            }
            bool corrected = background == null && RemoveLocalLineDrift(signal, search, target, origin, size, profiles, contrast);
            for (int band = 0; band < bands; band++)
            {
                var lines = FindLineCentroids(profiles[band], signal, contrast, point, markerBefore, markerAfter, corrected);
                primary[band] = lines.MaxBy(line => line.Peak);
                lines.Remove(primary[band]);
                secondary[band] = lines;
            }
        }
    }

    // A local reflection can look like a parallel line across several bands, but it
    // also shifts the bright core abruptly. Check the core centroids independently
    // from the two-line fit and remove the chart's tilt before comparing them.
    private static bool StraightLineCore(double[][] profiles, LineCentroid[] primary)
    {
        Span<double> axes = stackalloc double[5];
        for (int i = 0; i < profiles.Length; i++)
        {
            double[] profile = profiles[i];
            int peak = Array.IndexOf(profile, profile.Max());
            if (peak < 10 || peak >= profile.Length - 10) return false;
            double floor = profile[peak] - primary[i].Peak * 0.96;
            double sum = 0, moment = 0;
            for (int q = -10; q <= 10; q++)
            {
                double v = Math.Max(0, profile[peak + q] - floor);
                moment += v * q;
                sum += v;
            }
            axes[i] = peak + moment / sum;
        }
        double step = (2 * (axes[4] - axes[0]) + axes[3] - axes[1]) / 10;
        double min = axes[0], max = axes[0];
        for (int i = 1; i < axes.Length; i++)
        {
            double axis = axes[i] - step * i;
            min = Math.Min(min, axis);
            max = Math.Max(max, axis);
        }
        return max - min < 0.25;
    }

    // A pair of short reflections near the line tips can dominate the pooled
    // phase. Compare aligned wings with the three inner sections before fitting.
    private static bool HasLineEndGlare(double[][] profiles, LineCentroid[] primary)
    {
        Span<double> floor = stackalloc double[5];
        double noise = 0;
        for (int b = 0; b < 5; b++)
        {
            floor[b] = profiles[b].Max() - primary[b].Peak;
            noise = Math.Max(noise, primary[b].Noise / primary[b].Peak);
        }
        int margin = Math.Min(32, profiles[0].Length / 2);
        Span<double> wing = stackalloc double[5];
        for (int d = -margin; d <= margin; d++)
        {
            if (Math.Abs(d) < 4) continue;
            int b = 0;
            for (; b < 5; b++)
            {
                double x = primary[b].Center + d;
                if (x < 1 || x >= profiles[b].Length - 2) break;
                wing[b] = (LineSample(profiles[b], x, out _) - floor[b]) / primary[b].Peak;
            }
            if (b < 5) continue;
            double middle = Math.Max(wing[1], Math.Max(wing[2], wing[3]));
            if (Math.Min(wing[0], wing[4]) > 1.5 * Math.Max(0, middle) + Math.Max(8 * noise, 0.01)) return true;
        }
        return false;
    }

    // A sensor row or column can carry the same ripple across the whole chart.
    // Use background strips beyond both ends of the pattern, within the search ROI.
    // Leave local contrast and clipping alone if either strip is missing or disagrees.
    private static double[]? CommonLineBackground(ProfileSignal signal, LineChart chart, Rect search, bool vertical,
        int origin, int across, int lineLength, double contrast)
    {
        int size = Math.Min(48, lineLength / 5);
        if (size < 8 || across < 25) return null;
        int first = (int)chart.Lines.Min(t => vertical ? t.Y : t.X) - 2 * lineLength - size / 2;
        int last = (int)chart.Lines.Max(t => vertical ? t.Y : t.X) + 2 * lineLength - size / 2;
        if (first < (vertical ? search.Top : search.Left) || last + size > (vertical ? search.Bottom : search.Right)) return null;
        var a = ProjectLineBand(signal, vertical, origin, across, first, size);
        var b = ProjectLineBand(signal, vertical, origin, across, last, size);
        if (a.Max() - a.Min() >= contrast || b.Max() - b.Min() >= contrast) return null;

        // Remove independent black levels and linear gradients before comparing.
        double mid = (across - 1) * 0.5;
        double slopeA = 0, slopeB = 0, scale = 0;
        for (int i = 0; i < across; i++)
        {
            double x = i - mid;
            slopeA += x * a[i];
            slopeB += x * b[i];
            scale += x * x;
        }
        double meanA = a.Average(), meanB = b.Average(), shared = 0, residual = 0;
        for (int i = 0; i < across; i++)
        {
            double x = (i - mid) / scale;
            double u = a[i] - meanA - x * slopeA;
            double v = b[i] - meanB - x * slopeB;
            shared += (u + v) * (u + v);
            residual += (u - v) * (u - v);
            a[i] = (u + v) * 0.5;
        }
        return shared > 16 * residual ? a : null;
    }

    // When the black level curves across a target, a single ramp can leave a broad
    // false peak or an apparently clipped edge. Check two blank strips just beyond
    // the ends. Only interpolate a drift confirmed by both strips and by the line.
    private static bool RemoveLocalLineDrift(ProfileSignal signal, Rect search, LineTarget target, int origin,
        int bandSize, double[][] profiles, double contrast)
    {
        int n = profiles[0].Length;
        if (bandSize < 8 || n < 64) return false;
        bool vertical = target.Vertical;
        double axis = (vertical ? target.Y : target.X) - (bandSize - 1) / 2.0;
        int first = (int)Math.Round(axis - target.Length * 0.63);
        int last = (int)Math.Round(axis + target.Length * 0.63);
        if (first < (vertical ? search.Top : search.Left) || last + bandSize > (vertical ? search.Bottom : search.Right)) return false;
        var a = ProjectLineBand(signal, vertical, origin, n, first, bandSize);
        var b = ProjectLineBand(signal, vertical, origin, n, last, bandSize);
        double rangeA = a.Max() - a.Min(), rangeB = b.Max() - b.Min();
        if (rangeA >= contrast || rangeB >= contrast) return false;
        // Exclude a neighbouring pattern edge or a central glow with little overall tilt.
        double left = EdgeDifference(a), right = EdgeDifference(b);
        if (left * right <= 0 || Math.Abs(left + right) < 0.15 * (rangeA + rangeB)) return false;
        if (!SmoothDrift(a, left, rangeA) || !SmoothDrift(b, right, rangeB)) return false;
        double expected = (left + right) / 2;
        if (profiles.Count(p => EdgeDifference(p) / expected is >= 0.25 and <= 4) < 4) return false;

        double blackA = a.Average(), blackB = b.Average();
        for (int k = 0; k < n; k++)
        {
            double u = Smooth(a, k) - blackA, v = Smooth(b, k) - blackB;
            for (int j = 0; j < profiles.Length; j++)
            {
                double fraction = 0.5 + (j - 2) * bandSize / (double)(last - first);
                profiles[j][k] -= u + (v - u) * fraction;
            }
        }
        return true;

        static bool SmoothDrift(double[] values, double tilt, double range)
        {
            double noise = ProfileNoise(values, 0);
            if (Math.Abs(tilt) <= 4 * noise) return false;
            double limit = Math.Max(8 * noise, range / 4);
            for (int i = 1; i < values.Length; i++)
                if (Math.Abs(values[i] - values[i - 1]) > limit) return false;
            return true;
        }

        static double EdgeDifference(double[] values)
        {
            int count = values.Length / 5;
            double sum = 0;
            for (int i = 0; i < count; i++) sum += values[i] - values[values.Length - 1 - i];
            return sum / count;
        }

        // Local linear regression keeps a ramp intact, including at the two ends.
        static double Smooth(double[] values, int index)
        {
            const int radius = 10;
            int center = Math.Clamp(index, radius, values.Length - radius - 1);
            double sum = 0, moment = 0;
            for (int j = -radius; j <= radius; j++)
            {
                double x = values[center + j];
                sum += x;
                moment += j * x;
            }
            return (sum + 3 * (index - center) * moment / (radius * (radius + 1))) / (2 * radius + 1);
        }
    }

    private static double[] ProjectLineBand(ProfileSignal signal, bool vertical, int origin, int across, int start, int length)
    {
        var profile = new double[across];
        for (int k = 0; k < across; k++)
        {
            double sum = 0, squares = 0, min = double.PositiveInfinity, max = double.NegativeInfinity;
            for (int j = 0; j < length; j++)
            {
                double value = vertical ? signal.At(origin + k, start + j) : signal.At(start + j, origin + k);
                sum += value;
                squares += value * value;
                min = Math.Min(min, value);
                max = Math.Max(max, value);
            }
            double mean = sum / length;
            // An isolated dead/hot pixel creates a false peak even after averaging.
            // Reject at most one sample, and only if exceptional relative to all the others.
            if (length >= 8 && min < max)
            {
                double extreme = max - mean > mean - min ? max : min;
                double rest = (sum - extreme) / (length - 1);
                double variance = (squares - extreme * extreme - rest * (sum - extreme)) / (length - 2);
                double delta = extreme - rest;
                if (delta * delta > 64 * variance && Math.Abs(delta) > 2 * signal.CodeInterval(rest)) mean = rest;
            }
            profile[k] = mean;
        }
        return profile;
    }

    private static bool FitPrimaryLine(LineCentroid[] primary, out double center, out double step)
    {
        // Least squares at the five band centers (-2..2), then a signal-weighted intercept.
        step = (2 * (primary[4].Center - primary[0].Center) + primary[3].Center - primary[1].Center) / 10;
        double midpoint = primary.Average(p => p.Center);
        center = midpoint;
        double moment = 0, mass = 0;
        for (int i = 0; i < primary.Length; i++)
        {
            double intercept = primary[i].Center - (i - 2) * step;
            if (Math.Abs(intercept - midpoint) > 1.5) return false;
            moment += (intercept - midpoint) * primary[i].Mass;
            mass += primary[i].Mass;
        }
        center += moment / mass;
        return true;
    }

    private readonly record struct LineCentroid(double Center, double Peak, double Mass, double Noise, double Prominence);

    private static (double Center, int Bands) BrightestParallelLine(List<LineCentroid>[] bands, double primary, double step)
    {
        // Compare complete parallel traces, not the brightest pixel in each band. Each band contributes at most once.
        double brightest = 0, center = 0;
        int matched = 0;
        Span<int> nearestIndex = stackalloc int[bands.Length];
        for (int b = 0; b < bands.Length; b++)
        {
            nearestIndex.Clear();
            foreach (var seed in bands[b])
            {
                double axis = seed.Center - (b - 2) * step;
                double moment = 0, mass = 0, brightness = 0, evidence = 0;
                int count = 0;
                for (int i = 0; i < bands.Length; i++)
                {
                    var lines = bands[i];
                    if (lines.Count == 0) continue;
                    double expected = axis + (i - 2) * step;
                    // The centroids are in scan order, so the nearest index can only advance.
                    ref int k = ref nearestIndex[i];
                    while (k + 1 < lines.Count && lines[k + 1].Center - expected < expected - lines[k].Center) k++;
                    var nearest = lines[k];
                    if (Math.Abs(nearest.Center - expected) > (nearest.Prominence > 5 * nearest.Noise ? 1.5 : 1)) continue;
                    count++;
                    moment += (nearest.Center - expected) * nearest.Mass;
                    mass += nearest.Mass;
                    brightness += nearest.Peak;
                    // A hot pixel cannot supply the significance of an entire trace.
                    // Bound only the local evidence, preserving actual brightness and position.
                    evidence += nearest.Noise > 0 ? Math.Min(4, nearest.Prominence / nearest.Noise) : 4;
                }
                // The halo can stand well above the box median without a second local peak.
                // Nearby sensor rows can carry correlated noise. Demand a combined
                // seven-sigma trace, with the contribution of any one band capped.
                if (count < 4 || brightness <= brightest || evidence <= 7 * Math.Sqrt(count)) continue;
                brightest = brightness;
                center = axis + moment / mass;
                matched = count;
            }
        }
        return (matched > 0 ? center : primary, matched);
    }

    private static bool IsClippedLine(double[] values, int edge, int step, bool facesMarker, double background, double distinct, bool corrected)
    {
        if (values[edge] <= background + distinct) return false;
        // After a verified background correction, a gently varying residual can
        // remain. A narrow or bright boundary feature still means a cut line.
        if (corrected && values[edge] <= background + 2 * distinct)
        {
            for (int i = 1; i <= 8; i++)
                if (Math.Abs(values[edge + i * step] - values[edge]) > Math.Sqrt(2) * distinct) return true;
            return false;
        }
        if (!facesMarker) return true;
        // A wide box can end in the glow of a registration mark. Only ignore a gradual
        // shoulder with a return to background before the core. Keep abrupt cuts invalid.
        // The difference of two samples carries noise from both.
        double jump = Math.Sqrt(2) * distinct;
        for (int i = 1; i <= values.Length / 3; i++)
        {
            int x = edge + step * i;
            if (Math.Abs(values[x] - values[x - step]) > jump) return true;
            if (values[x] <= background) return i < 3;
        }
        return true;
    }

    private static List<LineCentroid> FindLineCentroids(double[] values, ProfileSignal signal, double minimumContrast, int point,
        bool markerBefore, bool markerAfter, bool corrected)
    {
        // Estimate the background gradient from opposite margins. Otherwise a wide box on a sloping
        // black level can turn ordinary noise on the brighter side into a coherent secondary trace.
        var gradients = new List<double>();
        for (int i = 0; i < values.Length / 3; i++)
        {
            int opposite = values.Length - 1 - i;
            gradients.Add((values[opposite] - values[i]) / (opposite - i));
        }
        double gradient = Median(gradients);
        if (gradient != 0)
            for (int i = 0; i < values.Length; i++) values[i] -= gradient * i;
        double background = Median(values.ToList());
        double contrast = values.Max() - background;
        if (contrast < minimumContrast)
            throw new MeasurementException("no_primary", $"P{point} 原像对比度不足，请检查曝光和检测框。");
        var differences = new List<double>(values.Length - 1);
        for (int i = 1; i < values.Length; i++) differences.Add(Math.Abs(values[i] - values[i - 1]));
        // Compare with local noise only. Even a very weak separated line counts on a flat background.
        // Robust sigma estimates from adjacent differences and from the background median.
        double deviation = Math.Min(Median(differences) / 0.954, Median(values.Select(v => Math.Abs(v - background)).ToList()) / 0.6745);
        // Removing a slope from a quantized ramp leaves a sawtooth with up to one code of ripple.
        // Do not apply this floor to a flat field where a single code can be a real line.
        if (gradient != 0)
            deviation = Math.Max(deviation, 0.5 * signal.CodeInterval(background + gradient * (values.Length - 1) / 2));
        double distinct = 5 * deviation;
        if (distinct >= contrast)
            throw new MeasurementException("noisy_profile", $"P{point} 截面噪声过高或检测框过窄。");
        if (IsClippedLine(values, 0, 1, markerBefore, background, distinct, corrected) ||
            IsClippedLine(values, values.Length - 1, -1, markerAfter, background, distinct, corrected))
            throw new MeasurementException("line_clipped", $"P{point} 线条到达检测框边界，请增大检测框。");

        // Separate neighbouring lobes at the intervening valley. Integrate only positive signal above the local floor.
        // A weak peak must be corroborated by the other sections before it is accepted as a line.
        double noise = 1.5 * deviation;
        var lines = new List<LineCentroid>();
        int left = 0;
        for (int i = 1; i < values.Length; i++)
        {
            if (values[i] < values[left]) left = i;
            if (values[i] - values[left] <= noise) continue;
            int peak = i;
            // Shallow fluctuations across a bright flat top must not split the primary into several lines.
            while (++i < values.Length && values[peak] - values[i] <=
                (values[peak] > background + contrast * 0.5 ? distinct : noise))
                if (values[i] > values[peak]) peak = i;
            if (i == values.Length) break;

            int right = i;
            while (i + 1 < values.Length && values[i + 1] - values[right] <= noise)
            {
                i++;
                if (values[i] < values[right]) right = i;
            }
            double floor = Math.Max(background, Math.Max(values[left], values[right]));
            if (values[peak] - floor > noise)
            {
                int first = peak;
                while (first > left && values[first - 1] > floor) first--;
                double moment = 0, mass = 0;
                for (int j = first; j < right && values[j] > floor; j++)
                {
                    double weight = values[j] - floor;
                    moment += (j - peak) * weight;
                    mass += weight;
                }
                lines.Add(new(peak + moment / mass, values[peak] - background, mass, deviation, values[peak] - floor));
            }
            left = right;
        }
        if (lines.Count == 0)
            throw new MeasurementException("no_primary", $"P{point} 未找到完整原像，请检查曝光和检测框。");
        return lines;
    }
}
