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
        var targets = LocateLineChart(signal, image.Width, search, p.MinimumContrast, token);
        var direction = targets[0].Vertical ? LineGhostDirection.Vertical : LineGhostDirection.Horizontal;
        var points = new LineGhostPoint[5];
        for (int i = 0; i < points.Length; i++)
            points[i] = MeasureLineTarget(signal, image.Width, search, targets[i], i + 1, p, token);

        var measurement = new LineGhostMeasurement(image.Width, image.Height, direction, points);
        string axis = targets[0].Vertical ? "X" : "Y";
        Metrics(artifacts, points.Select(b => ($"{axis}_P{b.Point}", b.DistancePx, "px")).ToArray());
        Table(artifacts, "line-ghost", ["point", "direction", "axis", "distance_px", "primary_px", "ghost_px", "separated_bands"],
            points.Select(b => (IReadOnlyDictionary<string, System.Text.Json.JsonElement>)Row(("point", $"P{b.Point}"),
                ("direction", direction.ToString()), ("axis", axis), ("distance_px", b.DistancePx), ("primary_px", b.Primary),
                ("ghost_px", b.Ghost), ("separated_bands", b.SeparatedBands))).ToList());
        artifacts.Add(new AlgorithmStructuredDataArtifact("line-ghost-measurement", LineGhostMeasurement.Schema, AlgorithmJson.ToElement(measurement)));
        artifacts.AddRange(LineGhostOverlayRenderer.CreateArtifacts(measurement));
    }

    private static LineTarget[] LocateLineChart(float[] signal, int stride, Rect search, double contrast, CancellationToken token)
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
        foreach (double fraction in new[] { 0.08, 0.025, 0.16 })
        {
            double threshold = floor + Math.Max(contrast, (peak - floor) * fraction);
            int count = 0;
            for (int i = 0; i < locator.Length; i++)
            {
                if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
                if (locator[i] >= threshold) { mask[i] = 255; count++; }
            }
            if (count < 5 || count > locator.Length / 2) continue;
            var candidates = new List<LineTarget>();
            foreach (var component in Components(mask, locator, w, h, token, new int[count]))
            {
                var r = component.Bounds;
                int length = Math.Max(r.Width, r.Height), thickness = Math.Min(r.Width, r.Height);
                // Excludes the square and disc, even when the markers are much brighter than the lines.
                if (length < 5 || length * step < 9 || length < 3 * thickness || component.Area < 0.28 * length * thickness
                    || r.Left == 0 || r.Top == 0 || r.Right == w || r.Bottom == h) continue;
                candidates.Add(new(search.Left + (r.X + r.Width * 0.5) * step - 0.5,
                    search.Top + (r.Y + r.Height * 0.5) * step - 0.5, length * step, component.Peak - floor, r.Height > r.Width));
            }
            var chart = MatchLineChart(candidates.OrderByDescending(t => t.Peak * t.Length).Take(48).ToArray());
            if (chart != null) return chart;
        }
        throw new MeasurementException("line_chart_not_found", "未找到同方向的四角及中心五条完整细线，请检查选区、原像对比度和图卡方向。");
    }

    private static LineTarget[]? MatchLineChart(LineTarget[] candidates)
    {
        // Hypothesize the diagonal, then check the opposite corners and centre. No fixed image centre or aspect ratio.
        LineTarget[]? best = null;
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
            if (score > bestScore) { bestScore = score; best = points; }
        }
        return best;
    }

    private static LineGhostPoint MeasureLineTarget(float[] signal, int stride, Rect search, LineTarget target, int point,
        LineGhostParameters p, CancellationToken token)
    {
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
        var primary = new double[bands];
        var shifts = new List<double>();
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
            var (main, secondary) = FindLinePeaks(profile, p, point);
            primary[band] = main;
            if (secondary.HasValue) shifts.Add(secondary.Value - main);
        }

        // Intercept at the middle of the line. Compare signed separations before taking their magnitude.
        double slope = (2 * (primary[4] - primary[0]) + primary[3] - primary[1]) / (10 * bandSize);
        double center = primary.Average();
        for (int i = 0; i < bands; i++)
            if (Math.Abs(primary[i] - center - (i - 2) * bandSize * slope) > 1.5)
                throw new MeasurementException("unstable_primary", $"P{point} 原像中心线不稳定，请检查检测框内是否混入其他图案。");
        double shift = 0;
        if (shifts.Count >= 2)
        {
            shift = Median(shifts);
            double tolerance = Math.Max(1, Math.Abs(shift) * 0.1);
            if (shifts.Count(s => Math.Abs(s - shift) <= tolerance) < 4)
                throw new MeasurementException("unstable_ghost", $"P{point} 副峰未形成稳定的平行线，请检查图像或调整副峰最小突出度。");
        }
        // A single isolated peak in just one band is not a line. An intact single trace is overlap (0 px).
        double drift = Math.Abs(slope) * (length - 1) / 2;
        if (Math.Min(center, center + shift) - drift <= 0 || Math.Max(center, center + shift) + drift >= across - 1)
            throw new MeasurementException("line_clipped", $"P{point} 线条超出检测框，请增大检测框。");
        return new(point, left, top, width, height, start, length, origin + center, origin + center + shift, slope, shifts.Count);
    }

    private static (double Main, double? Secondary) FindLinePeaks(double[] values, LineGhostParameters p, int point)
    {
        double background = Median(values.ToList());
        int peak = Array.IndexOf(values, values.Max());
        double contrast = values[peak] - background;
        if (contrast < p.MinimumContrast)
            throw new MeasurementException("no_primary", $"P{point} 原像对比度不足，请检查曝光和检测框。");
        var differences = new List<double>(values.Length - 1);
        for (int i = 1; i < values.Length; i++) differences.Add(Math.Abs(values[i] - values[i - 1]));
        double threshold = Math.Max(p.MinimumProminence * contrast, 5 * Median(differences));
        if (threshold >= contrast)
            throw new MeasurementException("noisy_profile", $"P{point} 截面噪声过高或检测框过窄。");

        int end = peak;
        while (end + 1 < values.Length && values[end + 1] == values[peak]) end++;
        if (peak == 0 || end == values.Length - 1)
            throw new MeasurementException("line_clipped", $"P{point} 原像到达检测框边界。");
        double main = Center(peak, end);
        double? secondary = null;
        double strongest = 0;
        Scan(peak, -1);
        Scan(end, 1);
        return (main, secondary);

        // For a flat-topped line use the plateau midpoint; otherwise interpolate the vertex using adjacent samples.
        double Center(int a, int b)
        {
            if (a != b) return (a + b) * 0.5;
            double l = values[a - 1], r = values[a + 1];
            return a + 0.5 * (l - r) / (l - 2 * values[a] + r);
        }

        void Scan(int from, int direction)
        {
            double valley = values[from];
            int candidate = -1, last = -1;
            for (int i = from + direction; (uint)i < (uint)values.Length; i += direction)
            {
                double value = values[i];
                if (candidate < 0)
                {
                    valley = Math.Min(valley, value);
                    if (value - valley >= threshold && value - background >= threshold) candidate = last = i;
                }
                else if (value > values[candidate]) candidate = last = i;
                else if (value == values[candidate] && last + direction == i) last = i;
                else if (values[candidate] - value >= threshold)
                {
                    if (values[candidate] > strongest)
                    {
                        strongest = values[candidate];
                        secondary = Center(candidate, last);
                    }
                    candidate = -1;
                    valley = value;
                }
            }
            if (candidate >= 0)
                throw new MeasurementException("line_clipped", $"P{point} 副峰在检测框边缘未回落，请调整检测框。");
        }
    }
}
