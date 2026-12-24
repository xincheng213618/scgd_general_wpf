// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Algorithms;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;
using System.Threading;

namespace ColorVision.ImageEditor.Algorithms;

public sealed partial class DisplayMetrologyProvider
{
    private static float[] Smooth(float[] signal, int width, int height, double sigma)
    {
        using Mat source = Mat.FromPixelData(height, width, MatType.CV_32FC1, signal);
        float[] values = GC.AllocateUninitializedArray<float>(signal.Length);
        using Mat result = Mat.FromPixelData(height, width, MatType.CV_32FC1, values);
        Cv2.GaussianBlur(source, result, new Size(0, 0), sigma, sigma, BorderTypes.Reflect101);
        return values;
    }

    private static Rect SourceBounds(Rect bounds, MeasurementRegion image)
        => new(bounds.X + image.X, bounds.Y + image.Y, bounds.Width, bounds.Height);

    private static void AddRegionMetadata(MeasurementRegion image, Dictionary<string, string> metadata)
    {
        if (image.IsFullImage) return;
        metadata["originX"] = image.X.ToString(CultureInfo.InvariantCulture);
        metadata["originY"] = image.Y.ToString(CultureInfo.InvariantCulture);
        metadata["sourceWidth"] = image.SourceWidth.ToString(CultureInfo.InvariantCulture);
        metadata["sourceHeight"] = image.SourceHeight.ToString(CultureInfo.InvariantCulture);
    }

    private static void MeasureDefects(MeasurementRegion image, DisplayDefectParameters p, List<AlgorithmArtifact> artifacts, CancellationToken token)
    {
        // Decode the selected raster before filtering. Reflect101 must never borrow the surrounding scene.
        float[] signal = ReadSignal(image, p.Channel, p.DecodeExponent, token);
        int width = image.Width, height = image.Height;
        int margin = p.BackgroundRadius;
        if (width <= margin * 2 + 8 || height <= margin * 2 + 8)
            throw new MeasurementException("background_region_too_small", "图像须大于背景排除边界两倍加 8 像素；请减小背景平滑尺度。");
        float[] background = Smooth(signal, width, height, p.BackgroundRadius);
        token.ThrowIfCancellationRequested();
        float[] smoothed = Smooth(signal, width, height, 2);
        var rows = new List<IReadOnlyDictionary<string, JsonElement>>();
        var shapes = new List<AlgorithmGeometry>();
        var candidateBounds = new List<(Rect Bounds, byte Shade)>();
        // Component extraction clears its own marker. Draw the result map after both scales finish.
        var classification = new byte[signal.Length];
        int[]? componentQueue = null;
        int brightPoints = 0, darkPoints = 0, lines = 0, mura = 0;
        double absoluteThreshold = p.AbsoluteThreshold;
        double relativeThreshold = p.RelativeThreshold;
        // Two scales: narrow residual for points/lines, smoothed residual for low-frequency mura.
        foreach (bool lowFrequency in new[] { false, true })
        {
            float[] upper = lowFrequency ? smoothed : signal;
            float[] lower = lowFrequency ? background : smoothed;
            // Both filters have consumed the decoded image. Keep candidate residuals in that private buffer.
            var (brightPixels, darkPixels) = ClassifyDisplayResiduals(signal, upper, lower, background, classification,
                width, height, margin, absoluteThreshold, relativeThreshold, token);
            int foregroundPixels = Math.Max(brightPixels, darkPixels);
            if (foregroundPixels == 0) continue;
            if (componentQueue == null || componentQueue.Length < foregroundPixels)
                componentQueue = new int[foregroundPixels];

            // Keep the original bright-before-dark order and separate adjacent opposing candidates.
            foreach (int sign in new[] { 1, -1 })
            {
                if ((sign > 0 ? brightPixels : darkPixels) == 0) continue;
                byte marker = sign > 0 ? BrightDefectMarker : DarkDefectMarker;
                foreach (var region in Components(classification, signal, width, height, token, componentQueue, marker))
                {
                    double aspect = (double)Math.Max(region.Bounds.Width, region.Bounds.Height) / Math.Min(region.Bounds.Width, region.Bounds.Height);
                    string kind;
                    if (lowFrequency)
                    {
                        if (region.Area < p.MinimumMuraArea || aspect >= p.MinimumLineAspect) continue;
                        kind = sign > 0 ? "bright_mura_candidate" : "dark_mura_candidate"; mura++;
                    }
                    else if (aspect >= p.MinimumLineAspect && Math.Max(region.Bounds.Width, region.Bounds.Height) >= p.MinimumLineLength)
                    { kind = sign > 0 ? "bright_line_candidate" : "dark_line_candidate"; lines++; }
                    else if (region.Area <= p.MaximumPointArea)
                    {
                        kind = sign > 0 ? "bright_point_candidate" : "dark_point_candidate";
                        if (sign > 0) brightPoints++; else darkPoints++;
                    }
                    else continue;
                    bool clipped = region.Bounds.X == margin || region.Bounds.Y == margin
                        || region.Bounds.Right == width - margin || region.Bounds.Bottom == height - margin;
                    var bounds = SourceBounds(region.Bounds, image);
                    rows.Add(Row(("kind", kind), ("x_px", bounds.X), ("y_px", bounds.Y), ("width_px", bounds.Width),
                        ("height_px", region.Bounds.Height), ("area_px2", region.Area), ("peakResidual", region.Peak),
                        ("meanResidual", region.Sum / region.Area), ("touchesAnalysisBoundary", clipped)));
                    shapes.Add(Box($"{kind}-{rows.Count}", bounds));
                    candidateBounds.Add((region.Bounds, lowFrequency ? (byte)127 : (byte)255));
                }
            }
        }
        foreach (var (bounds, shade) in candidateBounds)
        {
            token.ThrowIfCancellationRequested();
            for (int y = bounds.Y; y < bounds.Bottom; y++)
                classification.AsSpan(y * width + bounds.X, bounds.Width).Fill(shade);
        }
        Table(artifacts, "defect-candidates", ["kind", "x_px", "y_px", "width_px", "height_px", "area_px2", "peakResidual", "meanResidual", "touchesAnalysisBoundary"], rows);
        Metrics(artifacts, ("bright_point_candidates", brightPoints, "count"), ("dark_point_candidates", darkPoints, "count"),
            ("line_candidates", lines, "count"), ("mura_candidates", mura, "count"), ("excluded_border", margin, "px"),
            ("analyzed_pixels", (double)(width - 2 * margin) * (height - 2 * margin), "px²"));
        var metadata = new Dictionary<string, string> { ["semantics"] = "bounding-box-map; 255=point-or-line; 127=mura; not-pixel-segmentation" };
        AddRegionMetadata(image, metadata);
        artifacts.Add(new AlgorithmImageArtifact("candidate-bounds", "visualization",
            new AlgorithmImageBuffer(width, height, width, AlgorithmImageFormat.Gray8, classification), metadata));
        Overlay(artifacts, shapes);
    }

    private const byte BrightDefectMarker = 1;
    private const byte DarkDefectMarker = 2;
    private static readonly ulong[] DefectMarkerBytes = BuildDefectMarkerBytes();

    private static (int Bright, int Dark) ClassifyDisplayResiduals(
        float[] signal, float[] upper, float[] lower, float[] background, byte[] classification,
        int width, int height, int margin, double absolute, double relative, CancellationToken token)
    {
        const int lanes = 8;
        bool vectorized = Avx.IsSupported && (long)(width - 2 * margin) * (height - 2 * margin) >= 64 * 1024;
        int bright = 0, dark = 0;
        // A strict comparison against the Double cutoff uses its Float32 floor.
        float cutoff = (float)absolute;
        if (cutoff > absolute) cutoff = MathF.BitDecrement(cutoff);
        var floor = Vector256.Create(cutoff);
        var absoluteValues = Vector256.Create(absolute);
        var relativeValues = Vector256.Create(relative);
        ref float firstUpper = ref MemoryMarshal.GetArrayDataReference(upper);
        ref float firstLower = ref MemoryMarshal.GetArrayDataReference(lower);
        ref float firstBackground = ref MemoryMarshal.GetArrayDataReference(background);
        ref float firstSignal = ref MemoryMarshal.GetArrayDataReference(signal);
        ref byte firstMarker = ref MemoryMarshal.GetArrayDataReference(classification);
        for (int y = margin; y < height - margin; y++)
        {
            token.ThrowIfCancellationRequested();
            int i = y * width + margin;
            int end = (y + 1) * width - margin;
            int vectorEnd = vectorized ? end - lanes : i - 1;
            for (; i <= vectorEnd; i += lanes)
            {
                var residuals = Vector256.LoadUnsafe(ref firstUpper, (nuint)i) - Vector256.LoadUnsafe(ref firstLower, (nuint)i);
                var magnitudes = Vector256.Abs(residuals);
                if (Vector256.GreaterThan(magnitudes, floor).ExtractMostSignificantBits() == 0) continue;

                var localBackground = Vector256.LoadUnsafe(ref firstBackground, (nuint)i);
                uint included = FindDefectLanes(magnitudes.GetLower(), localBackground.GetLower(), absoluteValues, relativeValues)
                    | (FindDefectLanes(magnitudes.GetUpper(), localBackground.GetUpper(), absoluteValues, relativeValues) << 4);
                if (included == 0) continue;

                uint negatives = included & residuals.ExtractMostSignificantBits();
                uint positives = included ^ negatives;
                // Only marked residuals are read by the component scan. In the second
                // scale neither input aliases the residual scratch.
                residuals.StoreUnsafe(ref firstSignal, (nuint)i);
                ulong markers = DefectMarkerBytes[positives] | (DefectMarkerBytes[negatives] << 1);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref firstMarker, i), markers);
                bright += BitOperations.PopCount(positives);
                dark += BitOperations.PopCount(negatives);
            }
            for (; i < end; i++)
            {
                float residual = upper[i] - lower[i];
                if (Math.Abs(residual) <= absolute) continue;
                double threshold = Math.Max(absolute, relative * Math.Max(background[i], absolute));
                if (residual > threshold)
                {
                    classification[i] = BrightDefectMarker;
                    signal[i] = residual;
                    bright++;
                }
                else if (-residual > threshold)
                {
                    classification[i] = DarkDefectMarker;
                    signal[i] = residual;
                    dark++;
                }
            }
        }
        return (bright, dark);
    }

    private static uint FindDefectLanes(Vector128<float> magnitudes, Vector128<float> background,
        Vector256<double> absolute, Vector256<double> relative)
    {
        var thresholds = Vector256.Max(absolute, relative * Vector256.Max(Avx.ConvertToVector256Double(background), absolute));
        return Vector256.GreaterThan(Avx.ConvertToVector256Double(magnitudes), thresholds).ExtractMostSignificantBits();
    }

    private static ulong[] BuildDefectMarkerBytes()
    {
        var table = new ulong[256];
        for (int value = 1; value < table.Length; value++)
        {
            int lane = BitOperations.TrailingZeroCount(value);
            table[value] = table[value & (value - 1)] | ((ulong)BrightDefectMarker << (lane * 8));
        }
        return table;
    }

    private static void MeasureGhost(MeasurementRegion image, GhostMeasurementParameters p,
        List<AlgorithmArtifact> artifacts, CancellationToken token)
    {
        int width = image.Width, height = image.Height;
        int pixelCount = checked(width * height);
        bool usePacked = image.Format == AlgorithmImageFormat.Gray16 && p.DecodeExponent == 1 && p.Background > 0
            && pixelCount >= 1024 * 1024 && BitConverter.IsLittleEndian;
        float[]? signal = usePacked ? null : ReadSignal(image, p.Channel, p.DecodeExponent, token);
        // The primary fractions and the outside-region denominator refer to the same analysis window.
        var primary = new Rect((int)Math.Floor(p.PrimaryX * width), (int)Math.Floor(p.PrimaryY * height),
            (int)Math.Floor(p.PrimaryWidth * width), (int)Math.Floor(p.PrimaryHeight * height));
        if (primary.Width < 3 || primary.Height < 3) throw new MeasurementException("primary_too_small", "主像区域至少需要 3×3 像素。");
        if ((long)primary.Width * primary.Height >= pixelCount) throw new MeasurementException("outside_region_missing", "主像区域必须留出外部杂散光测量区。");

        PackedGhostSamples packed = signal == null ? new PackedGhostSamples(image, p.Background, token) : default;
        GhostScan scan = signal != null
            ? ScanDecodedGhost(signal, width, height, primary, p.Background, p.RelativeThreshold, token)
            : ScanPackedGhost(packed, width, height, primary, p.RelativeThreshold, token);
        var rows = new List<IReadOnlyDictionary<string, JsonElement>>();
        var shapes = new List<AlgorithmGeometry> { Box("primary", SourceBounds(primary, image)) };
        IEnumerable<Component> candidates = [];
        if (scan.Mask is { } mask)
        {
            var queue = new int[scan.Foreground];
            candidates = signal != null ? Components(mask, signal, width, height, token, queue)
                : Components(mask, packed, width, height, token, queue);
        }
        foreach (var candidate in candidates.Where(v => v.Area >= p.MinimumArea))
        {
            bool touchesPrimary = candidate.Bounds.IntersectsWith(new Rect(Math.Max(0, primary.X - 1), Math.Max(0, primary.Y - 1), primary.Width + 2, primary.Height + 2));
            double aspect = (double)Math.Max(candidate.Bounds.Width, candidate.Bounds.Height) / Math.Min(candidate.Bounds.Width, candidate.Bounds.Height);
            string kind = touchesPrimary ? "connected_flare_candidate" : aspect >= 5 ? "streak_candidate" : "ghost_or_stray_light_candidate";
            rows.Add(Row(("kind", kind), ("x_px", candidate.X + image.X), ("y_px", candidate.Y + image.Y), ("area_px2", candidate.Area),
                ("width_px", candidate.Bounds.Width), ("height_px", candidate.Bounds.Height),
                ("peakOverPrimaryPeak", candidate.Peak / scan.PrimaryPeak), ("energyOverPrimaryRegion", candidate.Sum / scan.PrimarySum)));
            shapes.Add(Box($"{kind}-{rows.Count}", SourceBounds(candidate.Bounds, image)));
        }
        Table(artifacts, "stray-light-candidates", ["kind", "x_px", "y_px", "area_px2", "width_px", "height_px", "peakOverPrimaryPeak", "energyOverPrimaryRegion"], rows);
        Metrics(artifacts, ("candidate_count", rows.Count, "count"), ("primary_peak_above_background", scan.PrimaryPeak, "relative-signal"),
            ("outside_integral_over_primary_region", scan.OutsideSum / scan.PrimarySum, "ratio"),
            ("outside_mean_over_primary_peak", scan.OutsideSum / (pixelCount - primary.Width * primary.Height) / scan.PrimaryPeak, "ratio"));
        Overlay(artifacts, shapes);
    }

    private readonly record struct GhostScan(double PrimarySum, double PrimaryPeak, double OutsideSum, byte[]? Mask, int Foreground);

    private static MeasurementException SaturatedGhostPrimary()
        => new("saturated_primary", "主像包含满量程像素，强度比不可可靠测量。");

    private static void CheckGhostPrimary(double peak)
    {
        if (peak <= 1e-6) throw new MeasurementException("primary_missing", "主像区域没有高于背景的有效信号。");
    }

    private static GhostScan ScanDecodedGhost(float[] signal, int width, int height, Rect primary,
        double background, double relativeThreshold, CancellationToken token)
    {
        double primarySum = 0, primaryPeak = 0;
        for (int y = primary.Y; y < primary.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            int row = y * width;
            for (int i = row + primary.X; i < row + primary.Right; i++)
            {
                if (signal[i] >= 1) throw SaturatedGhostPrimary();
                float value = (float)Math.Max(0, signal[i] - background);
                primarySum += value;
                primaryPeak = Math.Max(primaryPeak, value);
            }
        }
        CheckGhostPrimary(primaryPeak);

        double threshold = primaryPeak * relativeThreshold;
        double outsideSum = 0;
        byte[]? mask = null;
        int foregroundPixels = 0;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            int row = y * width;
            if (y >= primary.Y && y < primary.Bottom)
            {
                MeasureOutside(row, row + primary.X);
                MeasureOutside(row + primary.Right, row + width);
            }
            else MeasureOutside(row, row + width);
        }
        return new GhostScan(primarySum, primaryPeak, outsideSum, mask, foregroundPixels);

        void MeasureOutside(int start, int end)
        {
            // Decoded samples are finite and nonnegative, so zero background needs no subtraction.
            if (background == 0)
            {
                double sum = outsideSum;
                for (int i = start; i < end; i++)
                {
                    float value = signal[i];
                    sum += value;
                    if (value >= threshold)
                    {
                        (mask ??= new byte[signal.Length])[i] = byte.MaxValue;
                        foregroundPixels++;
                    }
                }
                outsideSum = sum;
                return;
            }
            for (int i = start; i < end; i++)
            {
                float sample = signal[i];
                if (sample <= background) continue;
                float value = (float)(sample - background);
                outsideSum += value;
                if (value >= threshold)
                {
                    // Components reads only the candidate pixels in this private decoded buffer.
                    signal[i] = value;
                    (mask ??= new byte[signal.Length])[i] = byte.MaxValue;
                    foregroundPixels++;
                }
            }
        }
    }

    private readonly ref struct PackedGhostSamples : IComponentSamples
    {
        private readonly ReadOnlySpan<byte> _data;
        private readonly int _stride;
        private readonly int _rowBytes;
        private readonly double _background;
        public readonly float[] Residuals;

        public PackedGhostSamples(MeasurementRegion image, double background, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _data = image.Data.Span;
            _stride = image.Stride;
            _rowBytes = image.Width * sizeof(ushort);
            _background = background;
            Residuals = GC.AllocateUninitializedArray<float>(ushort.MaxValue + 1);
            for (int code = 0; code < Residuals.Length; code++)
            {
                float sample = (float)(code / (double)ushort.MaxValue);
                Residuals[code] = (float)Math.Max(0, sample - background);
            }
        }

        public ReadOnlySpan<ushort> Row(int y) => MemoryMarshal.Cast<byte, ushort>(_data.Slice(y * _stride, _rowBytes));

        public float Read(int index, int x, int y)
        {
            // Component coordinates come from validated indices in the same image.
            int offset = y * _stride + x * sizeof(ushort);
            ushort code = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref MemoryMarshal.GetReference(_data), offset));
            // UInt16 / 65535 is separated from every Float32 rounding midpoint by
            // more than the error of multiplying by the double reciprocal.
            float sample = (float)(code * (1d / ushort.MaxValue));
            // Every queued pixel passed the positive residual threshold.
            return (float)(sample - _background);
        }
    }

    private static GhostScan ScanPackedGhost(PackedGhostSamples samples, int width, int height, Rect primary,
        double relativeThreshold, CancellationToken token)
    {
        float[] residuals = samples.Residuals;
        double primarySum = 0, primaryPeak = 0;
        for (int y = primary.Y; y < primary.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            ReadOnlySpan<ushort> primaryRow = samples.Row(y).Slice(primary.X, primary.Width);
            foreach (ushort code in primaryRow)
            {
                if (code == ushort.MaxValue) throw SaturatedGhostPrimary();
                float value = residuals[code];
                primarySum += value;
                primaryPeak = Math.Max(primaryPeak, value);
            }
        }
        CheckGhostPrimary(primaryPeak);

        double threshold = primaryPeak * relativeThreshold;
        double outsideSum = 0;
        byte[]? mask = null;
        int foregroundPixels = 0;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            ReadOnlySpan<ushort> row = samples.Row(y);
            int offset = y * width;
            if (y >= primary.Y && y < primary.Bottom)
            {
                MeasureOutside(row[..primary.X], offset);
                MeasureOutside(row[primary.Right..], offset + primary.Right);
            }
            else MeasureOutside(row, offset);
        }
        return new GhostScan(primarySum, primaryPeak, outsideSum, mask, foregroundPixels);

        void MeasureOutside(ReadOnlySpan<ushort> row, int offset)
        {
            // Lookup incorporates the same float decoding and residual rounding.
            double sum = outsideSum;
            for (int x = 0; x < row.Length; x++)
            {
                float value = residuals[row[x]];
                sum += value;
                if (value >= threshold)
                {
                    (mask ??= new byte[width * height])[offset + x] = byte.MaxValue;
                    foregroundPixels++;
                }
            }
            outsideSum = sum;
        }
    }
}
