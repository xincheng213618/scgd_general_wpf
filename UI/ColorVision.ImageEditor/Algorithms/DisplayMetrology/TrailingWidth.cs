// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Algorithms;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace ColorVision.ImageEditor.Algorithms;

public sealed partial class DisplayMetrologyProvider
{
    private readonly record struct TrailingEdge(int Low, int High);
    private readonly record struct TrailingProfile(double? Peak, TrailingEdge? Near, TrailingEdge? Far);

    // Only the mask's bounds and occupied area are used for localization, never intensity-weighted moments.
    private readonly struct TrailingSamples : IComponentSamples
    {
        public float Read(int index, int x, int y) => 1;
    }

    private static void MeasureTrailingWidth(AlgorithmImageBuffer image, AlgorithmRoi? roi, TrailingWidthParameters p,
        bool calibrated, List<AlgorithmArtifact> artifacts, CancellationToken token)
    {
        if (roi != null && roi is not RectangleAlgorithmRoi)
            throw new MeasurementException("rectangle_roi_required", "方块拖尾测量仅支持矩形选区。");
        var region = roi == null ? AlgorithmPixelRoi.WholeImage(image) : AlgorithmPixelRoi.Create(roi, image);
        if (region.WasClipped || region.IsEmpty)
            throw new MeasurementException("invalid_roi", "拖尾测量选区须在原图内。");
        var search = new Rect(region.MinimumX, region.MinimumY, region.MaximumXExclusive - region.MinimumX, region.MaximumYExclusive - region.MinimumY);
        var signal = new ProfileSignal(image, calibrated, search, token);
        double minimumPeak;
        Rect[] targets = p.PoiPoints is { } points
            ? LocatePoiBlocks(signal, search, points, p.MinimumContrast, token, out minimumPeak)
            : LocateTrailingBlocks(image, signal, search, p, token, out minimumPeak);
        bool grid = p.PoiPoints == null;
        var (low, high) = p.LowRatio == 0.3 && p.HighRatio == 0.8 ? ("30", "80") : ("_low", "_high");
        var rows = new List<IReadOnlyDictionary<string, JsonElement>>();
        var blocks = new List<TrailingWidthBlock>(targets.Length);
        int valid = 0, maximumLeft = 0, maximumRight = 0, maximumTop = 0, maximumBottom = 0;
        for (int i = 0; i < targets.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Rect block = targets[i];
            Rect bounds = p.PoiPoints == null ? GridProfileBounds(targets, search, i, p.Columns) : PoiProfileBounds(targets, search, i);
            int height = Math.Max(1, (int)Math.Round(block.Height * p.SampleHeightRatio));
            int width = Math.Max(1, (int)Math.Round(block.Width * p.SampleHeightRatio));
            int top = block.Y + (block.Height - height) / 2;
            int left = block.X + (block.Width - width) / 2;
            string reason = "";
            TrailingProfile horizontal = default, vertical = default;
            if (block.Left <= bounds.Left || block.Right >= bounds.Right || block.Top <= bounds.Top || block.Bottom >= bounds.Bottom)
                reason = "target_clipped";
            else
            {
                var strips = TrailingStrips(block, bounds, left, top, width, height);
                horizontal = MeasureTrailingProfile(signal, block, strips.Horizontal, false, p, minimumPeak, token);
                vertical = MeasureTrailingProfile(signal, block, strips.Vertical, true, p, minimumPeak, token);
                if (horizontal.Peak <= 0 || vertical.Peak <= 0 || horizontal.Peak < minimumPeak || vertical.Peak < minimumPeak)
                    reason = "no_bright_core";
                else if (horizontal.Near == null || horizontal.Far == null || vertical.Near == null || vertical.Far == null)
                    reason = "incomplete_transition";
            }
            var b = new TrailingWidthBlock(i + 1, block.X, block.Y, block.Width, block.Height, top, height, horizontal.Peak,
                horizontal.Near?.Low, horizontal.Near?.High, horizontal.Far?.High, horizontal.Far?.Low, reason)
            {
                PoiName = p.PoiPoints?[i].Name,
                SampleLeft = left, SampleWidth = width, VerticalPeak = vertical.Peak,
                Top30Y = vertical.Near?.Low, Top80Y = vertical.Near?.High,
                Bottom80Y = vertical.Far?.High, Bottom30Y = vertical.Far?.Low
            };
            blocks.Add(b);
            if (b.MaxPx.HasValue)
            {
                valid++;
                maximumLeft = Math.Max(maximumLeft, b.LeftPx!.Value);
                maximumRight = Math.Max(maximumRight, b.RightPx!.Value);
                maximumTop = Math.Max(maximumTop, b.TopPx!.Value);
                maximumBottom = Math.Max(maximumBottom, b.BottomPx!.Value);
            }
            rows.Add(Row(("point", $"P{b.Point}"), ("valid", b.MaxPx.HasValue), ("left_px", b.LeftPx), ("right_px", b.RightPx),
                ("top_px", b.TopPx), ("bottom_px", b.BottomPx), ("max_px", b.MaxPx),
                ($"left{low}_x", b.Left30X), ($"left{high}_x", b.Left80X), ($"right{high}_x", b.Right80X), ($"right{low}_x", b.Right30X),
                ($"top{low}_y", b.Top30Y), ($"top{high}_y", b.Top80Y), ($"bottom{high}_y", b.Bottom80Y), ($"bottom{low}_y", b.Bottom30Y),
                ("sampleTop_y", top), ("sampleHeight_px", height), ("sampleLeft_x", left), ("sampleWidth_px", width),
                ("peak", b.Peak), ("verticalPeak", b.VerticalPeak), ("reason", reason), ("poi_name", b.PoiName),
                ("low_ratio", p.LowRatio), ("high_ratio", p.HighRatio)));
        }
        if (valid == 0)
            throw new MeasurementException("no_valid_blocks", $"没有四边过渡完整的方块。请检查方块是否截断，以及四周背景是否降至对应峰值的 {p.LowRatio * 100:G12}%。");
        Table(artifacts, "trailing-width", rows[0].Keys.ToArray(), rows);
        Metrics(artifacts, ("valid_blocks", valid, "count"), ("invalid_blocks", targets.Length - valid, "count"),
            ("maximum_left_width", maximumLeft, "px"), ("maximum_right_width", maximumRight, "px"),
            ("maximum_top_width", maximumTop, "px"), ("maximum_bottom_width", maximumBottom, "px"));
        if (valid == targets.Length) Metrics(artifacts, ("maximum_trailing_width", blocks.Max(b => b.MaxPx!.Value), "px"));
        var measurement = new TrailingWidthMeasurement(image.Width, image.Height, grid ? p.Rows : targets.Length, grid ? p.Columns : 1, blocks.ToArray())
        {
            UsePoi = p.PoiPoints != null, LowRatio = p.LowRatio, HighRatio = p.HighRatio
        };
        artifacts.Add(new AlgorithmStructuredDataArtifact("trailing-measurement", TrailingWidthMeasurement.Schema, AlgorithmJson.ToElement(measurement)));
        artifacts.AddRange(TrailingWidthOverlayRenderer.CreateArtifacts(measurement));
    }

    // The interactive review re-reads only these two strips. No samples are part of the measurement record.
    internal static (Rect Horizontal, Rect Vertical) TrailingReviewStrips(TrailingWidthMeasurement measurement, int index, AlgorithmPixelRoi? region)
    {
        var search = region == null ? new Rect(0, 0, measurement.ImageWidth, measurement.ImageHeight)
            : new Rect(region.MinimumX, region.MinimumY, region.MaximumXExclusive - region.MinimumX, region.MaximumYExclusive - region.MinimumY);
        var targets = measurement.Blocks.Select(b => new Rect(b.X, b.Y, b.Width, b.Height)).ToArray();
        var bounds = measurement.UsePoi ? PoiProfileBounds(targets, search, index) : GridProfileBounds(targets, search, index, measurement.Columns);
        var block = measurement.Blocks[index];
        return TrailingStrips(targets[index], bounds, block.SampleLeft!.Value, block.SampleTop, block.SampleWidth!.Value, block.SampleHeight);
    }

    private static (Rect Horizontal, Rect Vertical) TrailingStrips(Rect block, Rect bounds, int left, int top, int width, int height)
    {
        // Limit each profile to one block length of background, stopping before the neighbouring block.
        int x0 = Math.Max(bounds.Left, block.Left - block.Width);
        int x1 = block.Right + Math.Min(bounds.Right - block.Right, block.Width);
        int y0 = Math.Max(bounds.Top, block.Top - block.Height);
        int y1 = block.Bottom + Math.Min(bounds.Bottom - block.Bottom, block.Height);
        return (new(x0, top, x1 - x0, height), new(left, y0, width, y1 - y0));
    }

    internal static double[] ReadTrailingStrip(AlgorithmImageBuffer strip, bool vertical, bool calibrated, CancellationToken token)
    {
        var bounds = new Rect(0, 0, strip.Width, strip.Height);
        return AverageTrailingStrip(new ProfileSignal(strip, calibrated, bounds, token), bounds, vertical, token);
    }

    private static double[] AverageTrailingStrip(ProfileSignal signal, Rect strip, bool vertical, CancellationToken token)
    {
        // Both axes use original pixel means without background subtraction and their own local peak.
        int count = vertical ? strip.Width : strip.Height;
        var profile = new double[vertical ? strip.Height : strip.Width];
        for (int y = 0; y < strip.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < strip.Width; x++) profile[vertical ? y : x] += signal.At(strip.X + x, strip.Y + y);
        }
        for (int i = 0; i < profile.Length; i++) profile[i] /= count;
        return profile;
    }

    private static TrailingProfile MeasureTrailingProfile(ProfileSignal signal, Rect block, Rect strip,
        bool vertical, TrailingWidthParameters p, double minimumPeak, CancellationToken token)
    {
        int first = vertical ? strip.Top : strip.Left;
        var profile = AverageTrailingStrip(signal, strip, vertical, token);
        // A long one-sided tail can pull the bounding-box centre out of the bright core.
        int brightest = (vertical ? block.Top : block.Left) - first;
        int end = (vertical ? block.Bottom : block.Right) - first;
        for (int i = brightest + 1; i < end; i++)
            if (profile[i] > profile[brightest]) brightest = i;
        double peak = profile[brightest];
        if (peak <= 0 || peak < minimumPeak) return new(peak, null, null);
        double low = peak * p.LowRatio, high = peak * p.HighRatio;
        return new(peak, FindTrailingEdge(profile, first, brightest, -1, low, high), FindTrailingEdge(profile, first, brightest, 1, low, high));
    }

    private static TrailingEdge? FindTrailingEdge(double[] profile, int first, int center, int step, double low, double high)
    {
        // Follow just this edge from bright to dark. Use the outer end of a plateau for the high threshold.
        int inner = center;
        for (int i = center + step; (uint)i < (uint)profile.Length; i += step)
        {
            if (profile[i] >= high) inner = i;
            if (profile[i] > low) continue;
            int lowIndex = i, highIndex = inner;
            for (int j = inner; j != i + step; j += step)
            {
                if (Math.Abs(profile[j] - low) < Math.Abs(profile[lowIndex] - low)) lowIndex = j;
                if (Math.Abs(profile[j] - high) < Math.Abs(profile[highIndex] - high)) highIndex = j;
            }
            return new(first + lowIndex, first + highIndex);
        }
        return null;
    }

    private static Rect GridProfileBounds(Rect[] targets, Rect search, int i, int columns)
    {
        int column = i % columns;
        int left = column == 0 ? search.Left : targets[i - 1].Right;
        int right = column == columns - 1 ? search.Right : targets[i + 1].Left;
        int top = i < columns ? search.Top : targets[i - columns].Bottom;
        int bottom = i + columns >= targets.Length ? search.Bottom : targets[i + columns].Top;
        return new(left, top, right - left, bottom - top);
    }

    private static Rect PoiProfileBounds(Rect[] targets, Rect search, int i)
    {
        // POI order need not be spatial. Stop profiles at the next bright block on the same axis.
        Rect block = targets[i];
        int left = search.Left, right = search.Right, top = search.Top, bottom = search.Bottom;
        for (int j = 0; j < targets.Length; j++)
        {
            if (j == i) continue;
            Rect other = targets[j];
            if (other.Top < block.Bottom && other.Bottom > block.Top)
            {
                if (other.Right <= block.Left) left = Math.Max(left, other.Right);
                else if (other.Left >= block.Right) right = Math.Min(right, other.Left);
                else throw new MeasurementException("overlapping_poi", $"P{i + 1} 与 P{j + 1} 定位到的亮块重叠，请每个方块只选一个中心点。");
            }
            if (other.Left < block.Right && other.Right > block.Left)
            {
                if (other.Bottom <= block.Top) top = Math.Max(top, other.Bottom);
                else if (other.Top >= block.Bottom) bottom = Math.Min(bottom, other.Top);
            }
        }
        return new(left, top, right - left, bottom - top);
    }

    private static Rect[] LocatePoiBlocks(ProfileSignal signal, Rect search, TrailingWidthPoi[] points,
        double minimumContrast, CancellationToken token, out double minimumPeak)
    {
        var centers = new double[points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var point = points[i];
            if (point == null || !(point.X >= search.Left + 1 && point.X < search.Right - 1
                && point.Y >= search.Top + 1 && point.Y < search.Bottom - 1))
                throw new MeasurementException("invalid_poi", $"P{i + 1} 必须位于图像或选区内部，并留出周围背景。");
            int cx = (int)point.X, cy = (int)point.Y;
            for (int y = cy - 1; y <= cy + 1; y++)
                for (int x = cx - 1; x <= cx + 1; x++)
                    centers[i] += signal.At(x, y);
            centers[i] /= 9;
        }
        // Only the marked bright cores set the reference level. Unrelated stray light can be much brighter.
        double background = signal.IsLuminance ? TrailingBackground(signal, search, borderOnly: true).Background : 0;
        minimumPeak = signal.IsLuminance ? background + (centers.Max() - background) * minimumContrast : minimumContrast;
        var blocks = new Rect[points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            int cx = (int)points[i].X, cy = (int)points[i].Y;
            double center = centers[i];
            if (center <= 0 || center <= background || center < minimumPeak)
                throw new MeasurementException("no_bright_core", $"P{i + 1} 亮度不足，请将 POI 放在亮方块中心，或检查最小信号跨度。");

            // Use a local half-height contour only to locate the core. Low/high apply to the averaged profiles below.
            double threshold = Math.Max(minimumPeak, center * 0.5);
            int left = cx, right = cx, top = cy, bottom = cy;
            while (left > search.Left && Bright(left - 1, cy, 0, 1)) left--;
            while (right + 1 < search.Right && Bright(right + 1, cy, 0, 1)) right++;
            while (top > search.Top && Bright(cx, top - 1, 1, 0)) top--;
            while (bottom + 1 < search.Bottom && Bright(cx, bottom + 1, 1, 0)) bottom++;
            if (right - left < 2 || bottom - top < 2)
                throw new MeasurementException("no_bright_core", $"P{i + 1} 未找到完整亮块，请将 POI 放在亮方块中心。");
            blocks[i] = new(left, top, right - left + 1, bottom - top + 1);

            bool Bright(int x, int y, int dx, int dy) =>
                (double)signal.At(x - dx, y - dy) + signal.At(x, y) + signal.At(x + dx, y + dy) >= threshold * 3;
        }
        return blocks;
    }

    private static (double Background, double Noise) TrailingBackground(ProfileSignal signal, Rect search, bool borderOnly)
    {
        // The chart has a dark surround. Estimate the noise floor separately from each block's measurement peak.
        var samples = new List<double>();
        if (borderOnly)
        {
            // A tightly selected block or group of marked blocks can occupy most of the search rectangle.
            for (int x = search.Left; x < search.Right; x++)
            {
                samples.Add(signal.At(x, search.Top));
                samples.Add(signal.At(x, search.Bottom - 1));
            }
            for (int y = search.Top + 1; y < search.Bottom - 1; y++)
            {
                samples.Add(signal.At(search.Left, y));
                samples.Add(signal.At(search.Right - 1, y));
            }
        }
        else
        {
            for (int y = search.Top; y < search.Bottom; y += 1 + search.Height / 256)
                for (int x = search.Left; x < search.Right; x += 1 + search.Width / 256)
                    samples.Add(signal.At(x, y));
        }
        double background = Median(samples);
        for (int i = 0; i < samples.Count; i++) samples[i] = Math.Abs(samples[i] - background);
        return (background, 6 * Median(samples));
    }

    private static Rect[] LocateTrailingBlocks(AlgorithmImageBuffer image, ProfileSignal signal, Rect search, TrailingWidthParameters p,
        CancellationToken token, out double minimumPeak)
    {
        var (background, noise) = TrailingBackground(signal, search, p.Rows == 1 && p.Columns == 1);
        // Borrow the calibrated plane for native reductions. Byte-padded rows that cannot be bound to a
        // float Mat and ordinary G/gray images still use the original per-sample reader.
        using var source = signal.IsLuminance && image.Stride % sizeof(float) == 0 ? AlgorithmImageInterop.BorrowReadOnly(image) : null;
        using var luminance = source == null ? null : new Mat(source.Mat, search);
        double span = 1;
        if (signal.IsLuminance)
        {
            // Calibrated Y has no digital full scale. Only localization uses the selected signal span.
            double peak;
            if (luminance != null) Cv2.MinMaxLoc(luminance, out _, out peak);
            else peak = signal.Pool(search, Math.Max(search.Width, search.Height), 1, 1, token)[0];
            if (peak <= background || peak <= 0)
                throw new MeasurementException("no_bright_core", "选区内未找到高于背景的亮方块。");
            span = peak - background;
        }
        double contrast = p.MinimumContrast * span;
        minimumPeak = signal.IsLuminance ? background + contrast : contrast;
        double threshold = background + Math.Max(contrast, noise);
        var mask = new byte[search.Width * search.Height];
        var candidates = TrailingComponents(signal, luminance, search, threshold, mask, token);
        int expected = p.Rows * p.Columns;
        bool recovered = false;
        if (candidates.Length != expected && signal.IsLuminance && p.Rows > 1 && p.Columns > 1)
        {
            // Diffuse light can bridge separate squares at the minimum contrast. Localize the brighter
            // cores once, without tuning the level until a requested component count appears.
            double coreThreshold = background + span / 8;
            var cores = coreThreshold > threshold ? TrailingComponents(signal, luminance, search, coreThreshold, mask, token) : candidates;
            if (RecoverTrailingCores(cores, candidates, expected) is { } peers)
            {
                candidates = peers;
                recovered = true;
            }
        }
        if (candidates.Length != expected)
            throw new MeasurementException("block_count_mismatch", $"需要 {p.Rows}×{p.Columns} 个方块，定位到 {candidates.Length} 个。请检查选区、行列数及最小信号跨度。");
        Rect[] blocks = candidates.Select(c => new Rect(c.Bounds.X + search.Left, c.Bounds.Y + search.Top, c.Bounds.Width, c.Bounds.Height)).ToArray();
        var rows = GroupGridBounds(blocks, false);
        var columns = GroupGridBounds(blocks, true);
        var ordered = rows.SelectMany(row => row.OrderBy(b => b.X)).ToArray();
        if (rows.Count != p.Rows || columns.Count != p.Columns || rows.Any(row => row.Count != p.Columns)
            || ordered.Where((block, i) => !columns[i % p.Columns].Contains(block)).Any()
            || recovered && !RegularTrailingGrid(ordered, p.Rows, p.Columns))
            throw new MeasurementException("ambiguous_block_grid", "无法确定方块行列，请检查图案方向和亮块间隔。");
        return ordered;
    }

    private static Component[] TrailingComponents(ProfileSignal signal, Mat? luminance, Rect search, double threshold, byte[] mask,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int count = 0;
        if (luminance != null)
        {
            // Preserve value > 0 && value >= threshold when converting the double cutoff to float.
            float cutoff = (float)threshold;
            if (cutoff >= threshold) cutoff = MathF.BitDecrement(cutoff);
            using var binary = Mat.FromPixelData(search.Height, search.Width, MatType.CV_8UC1, mask);
            Cv2.Compare(luminance, Math.Max(0, cutoff), binary, CmpTypes.GT);
            count = Cv2.CountNonZero(binary);
        }
        else
        {
            for (int y = search.Top; y < search.Bottom; y++)
            {
                token.ThrowIfCancellationRequested();
                int offset = (y - search.Top) * search.Width;
                for (int x = 0; x < search.Width; x++)
                {
                    float value = signal.At(search.Left + x, y);
                    if (value <= 0 || value < threshold) continue;
                    mask[offset + x] = 255;
                    count++;
                }
            }
        }
        return Components(mask, new TrailingSamples(), search.Width, search.Height, token, new int[count])
            .Where(c => c.Bounds.Width >= 3 && c.Bounds.Height >= 3 && c.Area >= 0.5 * c.Bounds.Width * c.Bounds.Height).ToArray();
    }

    private static Component[]? RecoverTrailingCores(Component[] cores, Component[] original, int expected)
    {
        // Ignore streaks and isolated specks, but never discard a competing square of comparable size.
        static int Side(Component c) => Math.Min(c.Bounds.Width, c.Bounds.Height);
        var compact = cores.Where(c => Math.Max(c.Bounds.Width, c.Bounds.Height) <= 2.0 * Side(c)).ToArray();
        if (compact.Length < expected) return null;
        double minSide = compact.Max(Side) * 0.5;
        var peers = compact.Where(c => Side(c) >= minSide).ToArray();
        if (peers.Length != expected) return null;
        int width = peers.Min(c => c.Bounds.Width), height = peers.Min(c => c.Bounds.Height);
        if (peers.Any(c => c.Bounds.Width > 1.5 * width || c.Bounds.Height > 1.5 * height)) return null;

        // A dim but filled extra square may have disappeared at the stronger level. It still conflicts.
        foreach (var c in original)
        {
            var b = c.Bounds;
            if (b.Width < width * 0.5 || b.Height < height * 0.5 || b.Width > 2.0 * width || b.Height > 2.0 * height
                || c.Area < 0.8 * b.Width * b.Height) continue;
            if (!peers.Any(peer => b.Contains(peer.Bounds.X + peer.Bounds.Width / 2, peer.Bounds.Y + peer.Bounds.Height / 2)))
                return null;
        }
        return peers;
    }

    private static bool RegularTrailingGrid(Rect[] blocks, int rows, int columns)
    {
        // All recovered centres must agree with a single evenly spaced grid to within half a block.
        static double X(Rect b) => b.X + b.Width * 0.5;
        static double Y(Rect b) => b.Y + b.Height * 0.5;
        double x = X(blocks[0]), y = Y(blocks[0]);
        double dx = (X(blocks[columns - 1]) - x) / (columns - 1), dy = (Y(blocks[^columns]) - y) / (rows - 1);
        for (int i = 0; i < blocks.Length; i++)
        {
            var b = blocks[i];
            if (Math.Abs(X(b) - x - i % columns * dx) > b.Width * 0.5
                || Math.Abs(Y(b) - y - i / columns * dy) > b.Height * 0.5) return false;
        }
        return true;
    }
}
