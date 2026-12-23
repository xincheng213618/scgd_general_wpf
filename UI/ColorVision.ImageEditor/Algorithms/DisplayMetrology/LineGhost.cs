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

    private static void MeasureLineGhost(AlgorithmImageBuffer image, AlgorithmRoi? roi, LineGhostParameters p,
        List<AlgorithmArtifact> artifacts, CancellationToken token)
    {
        if (roi != null && roi is not RectangleAlgorithmRoi)
            throw new MeasurementException("rectangle_roi_required", "五点重影仅支持矩形搜索区域。");
        var region = roi == null ? AlgorithmPixelRoi.WholeImage(image) : AlgorithmPixelRoi.Create(roi, image);
        if (region.WasClipped || region.IsEmpty)
            throw new MeasurementException("invalid_roi", "五点重影搜索区域须在原图内。");
        var search = new Rect(region.MinimumX, region.MinimumY, region.MaximumXExclusive - region.MinimumX, region.MaximumYExclusive - region.MinimumY);
        var signal = ReadSignal(image, p.Channel, p.DecodeExponent, token);
        var chart = LocateLineChart(signal, image.Width, search, p.MinimumContrast, token);
        var direction = chart.Lines[0].Vertical ? LineGhostDirection.Vertical : LineGhostDirection.Horizontal;
        var points = new LineGhostPoint[5];
        for (int i = 0; i < points.Length; i++)
            points[i] = MeasureLineTarget(signal, image.Width, search, chart, i + 1, p, token);

        var measurement = new LineGhostMeasurement(image.Width, image.Height, direction, points);
        string axis = direction == LineGhostDirection.Vertical ? "X" : "Y";
        Metrics(artifacts, points.Select(b => ($"{axis}_P{b.Point}", b.DistancePx, "px")).ToArray());
        Table(artifacts, "line-ghost", ["point", "direction", "axis", "distance_px"],
            points.Select(b => (IReadOnlyDictionary<string, System.Text.Json.JsonElement>)Row(("point", $"P{b.Point}"),
                ("direction", direction.ToString()), ("axis", axis), ("distance_px", b.DistancePx))).ToList());
        artifacts.Add(new AlgorithmStructuredDataArtifact("line-ghost-measurement", LineGhostMeasurement.Schema, AlgorithmJson.ToElement(measurement)));
        artifacts.AddRange(LineGhostOverlayRenderer.CreateArtifacts(measurement));
    }

    private static LineChart LocateLineChart(float[] signal, int stride, Rect search, double contrast, CancellationToken token)
    {
        // Max-pool for localization only. A sparse decimation can miss a one-pixel line entirely.
        int step = 1 + (Math.Max(search.Width, search.Height) - 1) / 2400;
        int w = 1 + (search.Width - 1) / step, h = 1 + (search.Height - 1) / step;
        var locator = new float[w * h];
        for (int y = 0; y < search.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            int src = (y + search.Top) * stride + search.Left, dst = y / step * w;
            for (int x = 0; x < search.Width; x++)
            {
                ref float cell = ref locator[dst + x / step];
                cell = Math.Max(cell, signal[src + x]);
            }
        }
        var background = new List<double>();
        for (int y = 0; y < h; y += 1 + h / 128)
            for (int x = 0; x < w; x += 1 + w / 128)
                background.Add(locator[y * w + x]);
        double floor = Median(background), peak = locator.Max();
        var mask = new byte[locator.Length];
        LineChart? unmarked = null;
        foreach (double fraction in new[] { 0.08, 0.025, 0.16, 0.0 })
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
            unmarked ??= chart;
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

    private static LineGhostPoint MeasureLineTarget(float[] signal, int stride, Rect search, LineChart chart, int point,
        LineGhostParameters p, CancellationToken token)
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
        foreach (var r in chart.Markers)
        {
            if ((vertical ? r.Bottom : r.Right) <= start || (vertical ? r.Top : r.Left) >= start + length) continue;
            double axis = vertical ? target.X : target.Y;
            if ((vertical ? r.Right : r.Bottom) < axis) origin = Math.Max(origin, vertical ? r.Right : r.Bottom);
            if ((vertical ? r.Left : r.Top) > axis) stop = Math.Min(stop, vertical ? r.Left : r.Top);
        }
        across = stop - origin;
        if (across < 9) throw new MeasurementException("line_clipped", $"P{point} 定位标记与测量线过近。");
        var primary = new LineCentroid[bands];
        var secondary = new List<LineCentroid>[bands];
        var profile = new double[across];
        for (int band = 0; band < bands; band++)
        {
            Array.Clear(profile);
            for (int j = 0; j < bandSize; j++)
            {
                token.ThrowIfCancellationRequested();
                int v = start + band * bandSize + j;
                int offset = vertical ? v * stride + origin : origin * stride + v;
                int increment = vertical ? 1 : stride;
                for (int k = 0; k < across; k++) profile[k] += signal[offset + k * increment];
            }
            for (int k = 0; k < across; k++) profile[k] /= bandSize;
            var lines = FindLineCentroids(profile, p.MinimumContrast, point);
            primary[band] = lines.MaxBy(line => line.Peak);
            lines.Remove(primary[band]);
            secondary[band] = lines;
        }

        // Fit the primary axis first. Project every band back to the middle of the line before weighting by signal.
        double slope = (2 * (primary[4].Center - primary[0].Center) + primary[3].Center - primary[1].Center) / (10 * bandSize);
        double midpoint = primary.Average(p => p.Center);
        double moment = 0, mass = 0;
        for (int i = 0; i < bands; i++)
        {
            double intercept = primary[i].Center - (i - 2) * bandSize * slope;
            if (Math.Abs(intercept - midpoint) > 1.5)
                throw new MeasurementException("unstable_primary", $"P{point} 原像中心线不稳定，请检查检测框内是否混入其他图案。");
            moment += (intercept - midpoint) * primary[i].Mass;
            mass += primary[i].Mass;
        }
        double center = midpoint + moment / mass;
        var (ghost, separated) = BrightestParallelLine(secondary, center, slope * bandSize, point);
        double drift = Math.Abs(slope) * (length - 1) / 2;
        if (Math.Min(center, ghost) - drift <= 0 || Math.Max(center, ghost) + drift >= across - 1)
            throw new MeasurementException("line_clipped", $"P{point} 线条超出检测框，请增大检测框。");
        return new(point, left, top, width, height, start, length, origin + center, origin + ghost, slope, separated);
    }

    private readonly record struct LineCentroid(double Center, double Peak, double Mass, double Noise);

    private static (double Center, int Bands) BrightestParallelLine(List<LineCentroid>[] bands, double primary, double step, int point)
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
                double tolerance = Math.Max(1, Math.Abs(axis - primary) * 0.1);
                double moment = 0, mass = 0, brightness = 0, variance = 0;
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
                    if (Math.Abs(nearest.Center - expected) > (nearest.Peak > 5 * nearest.Noise ? tolerance : 1)) continue;
                    count++;
                    moment += (nearest.Center - expected) * nearest.Mass;
                    mass += nearest.Mass;
                    brightness += nearest.Peak;
                    variance += nearest.Noise * nearest.Noise;
                }
                if (count < 4 || brightness <= brightest || brightness <= 5 * Math.Sqrt(variance)) continue;
                brightest = brightness;
                center = axis + moment / mass;
                matched = count;
            }
        }
        if (matched > 0) return (center, matched);
        // Distinct but incomplete traces are not an overlap. One isolated spot is not a line.
        int occupied = bands.Count(lines => lines.Any(line => line.Peak > 5 * line.Noise));
        if (occupied >= 2)
            throw new MeasurementException("unstable_ghost", $"P{point} 未找到稳定的同向重影，请检查图像和检测框。");
        return (primary, occupied);
    }

    private static List<LineCentroid> FindLineCentroids(double[] values, double minimumContrast, int point)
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
        double distinct = 5 * deviation;
        if (distinct >= contrast)
            throw new MeasurementException("noisy_profile", $"P{point} 截面噪声过高或检测框过窄。");
        if (values[0] - background > distinct || values[^1] - background > distinct)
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
            while (++i < values.Length && values[peak] - values[i] <= noise)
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
                    double signal = values[j] - floor;
                    moment += (j - peak) * signal;
                    mass += signal;
                }
                lines.Add(new(peak + moment / mass, values[peak] - background, mass, deviation));
            }
            left = right;
        }
        if (lines.Count == 0)
            throw new MeasurementException("no_primary", $"P{point} 未找到完整原像，请检查曝光和检测框。");
        return lines;
    }
}
