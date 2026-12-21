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
    private readonly record struct TrailingEdge(int LowX, int HighX)
    {
        public int Width => Math.Abs(HighX - LowX);
    }

    private static void MeasureTrailingWidth(AlgorithmImageBuffer image, AlgorithmRoi? roi, TrailingWidthParameters p,
        List<AlgorithmArtifact> artifacts, CancellationToken token)
    {
        if (roi != null && roi is not RectangleAlgorithmRoi)
            throw new MeasurementException("rectangle_roi_required", "方块拖尾测量仅支持矩形选区。");
        var region = roi == null ? AlgorithmPixelRoi.WholeImage(image) : AlgorithmPixelRoi.Create(roi, image);
        if (region.WasClipped || region.IsEmpty)
            throw new MeasurementException("invalid_roi", "拖尾测量选区须在原图内。");
        var search = new Rect(region.MinimumX, region.MinimumY, region.MaximumXExclusive - region.MinimumX, region.MaximumYExclusive - region.MinimumY);
        float[] signal = ReadSignal(image, p.Channel, p.DecodeExponent, token);
        Rect[] targets = LocateTrailingBlocks(signal, image.Width, search, p, token);
        var rows = new List<IReadOnlyDictionary<string, JsonElement>>();
        var blocks = new List<TrailingWidthBlock>(targets.Length);
        int valid = 0, maximumLeft = 0, maximumRight = 0;
        for (int i = 0; i < targets.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Rect block = targets[i];
            int column = i % p.Columns;
            int start = column == 0 ? search.Left : targets[i - 1].Right;
            int end = column == p.Columns - 1 ? search.Right : targets[i + 1].Left;
            int height = Math.Max(1, (int)Math.Round(block.Height * p.SampleHeightRatio));
            int top = block.Y + (block.Height - height) / 2;
            string reason = "";
            double? peak = null;
            TrailingEdge? left = null, right = null;
            if (block.Left <= start || block.Right >= end || block.Top <= search.Top || block.Bottom >= search.Bottom)
                reason = "target_clipped";
            else
            {
                // Localize on the foreground mask, but measure the original column means without background subtraction.
                int first = Math.Max(start, block.Left - block.Width);
                int last = block.Right + Math.Min(end - block.Right, block.Width);
                double[] profile = new double[last - first];
                for (int y = top; y < top + height; y++)
                {
                    token.ThrowIfCancellationRequested();
                    int offset = y * image.Width + first;
                    for (int x = 0; x < profile.Length; x++) profile[x] += signal[offset + x];
                }
                for (int x = 0; x < profile.Length; x++) profile[x] /= height;
                // A long one-sided tail can pull the bounding-box centre out of the bright core.
                int brightest = block.Left - first;
                for (int x = brightest + 1; x < block.Right - first; x++)
                    if (profile[x] > profile[brightest]) brightest = x;
                double maximum = profile[brightest];
                peak = maximum;
                if (maximum < p.MinimumContrast)
                    reason = "no_bright_core";
                else
                {
                    left = FindTrailingEdge(profile, first, brightest, -1, maximum);
                    right = FindTrailingEdge(profile, first, brightest, 1, maximum);
                    if (left == null || right == null) reason = "incomplete_transition";
                }
            }
            int? width = null;
            if (left.HasValue && right.HasValue)
            {
                valid++;
                maximumLeft = Math.Max(maximumLeft, left.Value.Width);
                maximumRight = Math.Max(maximumRight, right.Value.Width);
                width = Math.Max(left.Value.Width, right.Value.Width);
            }
            string id = $"P{i + 1}";
            rows.Add(Row(("point", id), ("valid", width.HasValue), ("left_px", left?.Width), ("right_px", right?.Width),
                ("max_px", width), ("left30_x", left?.LowX), ("left80_x", left?.HighX), ("right80_x", right?.HighX),
                ("right30_x", right?.LowX), ("sampleTop_y", top), ("sampleHeight_px", height), ("peak", peak), ("reason", reason)));
            blocks.Add(new(i + 1, block.X, block.Y, block.Width, block.Height, top, height, peak,
                left?.LowX, left?.HighX, right?.HighX, right?.LowX, reason));
        }
        if (valid == 0)
            throw new MeasurementException("no_valid_blocks", "没有完整的左右边缘。请检查方块是否截断，以及两侧背景是否降至各自峰值的 30%。");
        Table(artifacts, "trailing-width", ["point", "valid", "left_px", "right_px", "max_px", "left30_x", "left80_x",
            "right80_x", "right30_x", "sampleTop_y", "sampleHeight_px", "peak", "reason"], rows);
        Metrics(artifacts, ("valid_blocks", valid, "count"), ("invalid_blocks", targets.Length - valid, "count"),
            ("maximum_left_width", maximumLeft, "px"), ("maximum_right_width", maximumRight, "px"));
        if (valid == targets.Length) Metrics(artifacts, ("maximum_trailing_width", Math.Max(maximumLeft, maximumRight), "px"));
        var measurement = new TrailingWidthMeasurement(image.Width, image.Height, p.Rows, p.Columns, blocks.ToArray());
        artifacts.Add(new AlgorithmStructuredDataArtifact("trailing-measurement", TrailingWidthMeasurement.Schema, AlgorithmJson.ToElement(measurement)));
        artifacts.AddRange(TrailingWidthOverlayRenderer.CreateArtifacts(measurement));
    }

    private static TrailingEdge? FindTrailingEdge(double[] profile, int first, int center, int step, double peak)
    {
        // Follow just this edge from bright to dark. A flat plateau must not pull the 80% column to the block centre.
        double low = peak * 0.3, high = peak * 0.8;
        int inner = center;
        for (int x = center + step; (uint)x < (uint)profile.Length; x += step)
        {
            if (profile[x] >= high) inner = x;
            if (profile[x] > low) continue;
            int lowX = x, highX = inner;
            for (int j = inner; j != x + step; j += step)
            {
                if (Math.Abs(profile[j] - low) < Math.Abs(profile[lowX] - low)) lowX = j;
                if (Math.Abs(profile[j] - high) < Math.Abs(profile[highX] - high)) highX = j;
            }
            return new(first + lowX, first + highX);
        }
        return null;
    }

    private static Rect[] LocateTrailingBlocks(float[] signal, int stride, Rect search, TrailingWidthParameters p, CancellationToken token)
    {
        // The chart has a dark surround. Estimate the noise floor separately from each block's measurement peak.
        var samples = new List<double>();
        if (p.Rows == 1 && p.Columns == 1)
        {
            // A tightly selected single block can occupy more than half the search rectangle.
            for (int x = search.Left; x < search.Right; x++)
            {
                samples.Add(signal[search.Top * stride + x]);
                samples.Add(signal[(search.Bottom - 1) * stride + x]);
            }
            for (int y = search.Top + 1; y < search.Bottom - 1; y++)
            {
                samples.Add(signal[y * stride + search.Left]);
                samples.Add(signal[y * stride + search.Right - 1]);
            }
        }
        else
        {
            for (int y = search.Top; y < search.Bottom; y += 1 + search.Height / 256)
                for (int x = search.Left; x < search.Right; x += 1 + search.Width / 256)
                    samples.Add(signal[y * stride + x]);
        }
        double background = Median(samples);
        for (int i = 0; i < samples.Count; i++) samples[i] = Math.Abs(samples[i] - background);
        double threshold = background + Math.Max(p.MinimumContrast, 6 * Median(samples));
        var mask = new byte[signal.Length];
        int count = 0;
        for (int y = search.Top; y < search.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            int end = y * stride + search.Right;
            for (int k = y * stride + search.Left; k < end; k++)
            {
                if (signal[k] < threshold) continue;
                mask[k] = 255;
                count++;
            }
        }
        Rect[] blocks = Components(mask, signal, stride, signal.Length / stride, token, new int[count])
            .Where(c => c.Bounds.Width >= 3 && c.Bounds.Height >= 3 && c.Area >= 0.5 * c.Bounds.Width * c.Bounds.Height)
            .Select(c => c.Bounds).ToArray();
        if (blocks.Length != p.Columns * p.Rows)
            throw new MeasurementException("block_count_mismatch", $"需要 {p.Rows}×{p.Columns} 个方块，定位到 {blocks.Length} 个。请检查选区、行列数及最小信号跨度。");
        var rows = GroupGridBounds(blocks, false);
        var columns = GroupGridBounds(blocks, true);
        var ordered = rows.SelectMany(row => row.OrderBy(b => b.X)).ToArray();
        if (rows.Count != p.Rows || columns.Count != p.Columns || rows.Any(row => row.Count != p.Columns)
            || ordered.Where((block, i) => !columns[i % p.Columns].Contains(block)).Any())
            throw new MeasurementException("ambiguous_block_grid", "无法确定方块行列，请检查图案方向和亮块间隔。");
        return ordered;
    }
}
