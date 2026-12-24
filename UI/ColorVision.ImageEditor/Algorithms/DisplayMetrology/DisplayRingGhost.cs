// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Algorithms;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.ImageEditor.Algorithms;

public sealed partial class DisplayMetrologyProvider
{
    public const string UnresolvedInnerRingArtifact = "ring-ghost-unresolved-inner-contour";
    internal const string UnresolvedInnerRingLabel = "内环内沿";
    public const string UnresolvedInnerRingWarning = "二阶已检出，测量环带待复核。";
    public const string InitialGmr2PercentProperty = "initialGmr2Percent";
    internal const string UnresolvedInnerRingStroke = "#FFFF7474";
    private const int RingAngles = 720;
    private const int MinimumParallelRingRadii = 640;
    private const int MaximumRingProfileWorkers = 4;
    private sealed record RingBand(int Peak, int Left, int Right, int LeftBase, int RightBase, double Prominence);
    private sealed record RingOuterClamp(RotatedRect Region, double MaxRadius);
    private sealed record RingReading(RingBand Band, double Mean, double Background, double Coverage,
        RotatedRect? Region = null, bool Estimated = false, double[]? AlignedProfile = null, int AlignedFirstRadius = 0,
        RingOuterClamp? OuterClamp = null);

    private static unsafe float[] ReadRingSignal(MeasurementRegion image, int channel, double exponent, CancellationToken token)
    {
        if (image.Format.IsFloatingPoint())
            return ReadFloatSignal(image, channel, exponent, token);

        const int minimumPixels = 8 * 1024 * 1024;
        int count = checked(image.Width * image.Height);
        if (image.Format != AlgorithmImageFormat.Gray16 || exponent != 1 || image.Stride != image.Width * sizeof(ushort)
            || count < minimumPixels || !Avx2.IsSupported || !BitConverter.IsLittleEndian)
            return ReadSignal(image, channel, exponent, token);

        token.ThrowIfCancellationRequested();
        var signal = GC.AllocateUninitializedArray<float>(count);
        var raw = MemoryMarshal.Cast<byte, ushort>(image.Data.Span[..(count * sizeof(ushort))]);
        const int lanes = 16;
        const int blockPixels = 8192;
        var peak = Vector256.Create((float)ushort.MaxValue);
        fixed (ushort* source = raw)
        fixed (float* destination = signal)
        {
            // Only the full aligned vectors use streaming stores.
            int index = 0;
            int prefix = ((32 - (int)((nuint)destination & 31)) & 31) / sizeof(float);
            for (; index < prefix; index++)
                destination[index] = (float)(source[index] / (double)ushort.MaxValue);
            int vectorEnd = prefix + (count - prefix) / lanes * lanes;
            try
            {
                while (index < vectorEnd)
                {
                    token.ThrowIfCancellationRequested();
                    int end = Math.Min(index + blockPixels, vectorEnd);
                    for (; index < end; index += lanes)
                    {
                        var (low, high) = Vector256.Widen(Vector256.Load(source + index));
                        Avx.StoreAlignedNonTemporal(destination + index, Vector256.ConvertToSingle(low.AsInt32()) / peak);
                        Avx.StoreAlignedNonTemporal(destination + index + Vector256<float>.Count, Vector256.ConvertToSingle(high.AsInt32()) / peak);
                    }
                }
            }
            finally
            {
                // Complete pending non-temporal stores before the next OpenCV reader or buffer release.
                Sse.StoreFence();
            }
            for (; index < count; index++)
                destination[index] = (float)(source[index] / (double)ushort.MaxValue);
        }
        return signal;
    }

    private static float[] ReadFloatSignal(MeasurementRegion image, int channel, double exponent, CancellationToken token)
    {
        int channels = image.Format.Channels();
        if (channels == 1) channel = 0;
        if ((uint)channel >= (uint)channels)
            throw new MeasurementException("invalid_parameters", "所选通道超出浮点图像通道范围。");

        int pixelFloats = channels;
        bool hasAlpha = channels == 4;
        bool identity = exponent == 1;
        var signal = new float[checked(image.Width * image.Height)];
        ReadOnlySpan<byte> data = image.Data.Span;
        int rowBytes = checked(image.Width * channels * sizeof(float));
        for (int y = 0; y < image.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            ReadOnlySpan<float> row = MemoryMarshal.Cast<byte, float>(data.Slice(y * image.Stride, rowBytes));
            Span<float> output = signal.AsSpan(y * image.Width, image.Width);
            for (int x = 0, offset = 0; x < output.Length; x++, offset += pixelFloats)
            {
                for (int c = 0; c < channels; c++)
                {
                    if (!float.IsFinite(row[offset + c]))
                        throw new MeasurementException("invalid_signal", $"像素 ({x + image.X},{y + image.Y}) 通道 {c} 包含非有限浮点值。");
                }
                if (hasAlpha && row[offset + 3] != 1f)
                    throw TransparentInput();
                float sample = row[offset + channel];
                // A calibrated linear plane can contain signed dark-noise residuals.
                // Clipping each pixel before averaging biases a weak ring upwards.
                output[x] = identity ? sample : (float)Math.Pow(Math.Max(0f, sample), exponent);
            }
        }
        return signal;
    }

    // Dedicated complete inner-annulus measurement, with independent ghost geometry refinement.
    private static void MeasureRingGhost(MeasurementRegion image, RingGhostMeasurementParameters p, bool calibratedLuminance,
        List<AlgorithmArtifact> artifacts, CancellationToken token)
    {
        float[] signal = ReadRingSignal(image, p.Channel, calibratedLuminance ? 1 : p.DecodeExponent, token);
        int width = image.Width, height = image.Height;
        RotatedRect ellipse = LocatePrimaryRing(signal, width, height, token);
        double radius = (ellipse.Size.Width + ellipse.Size.Height) / 4.0;
        double step = Math.Max(1, radius / 1600);
        int outerSample = (int)Math.Ceiling(radius * 1.3 / step);
        double safeOuterFactor = ComputeMaxInBoundsOuterFactor(ellipse, radius, width, height, (outerSample + 1) * step / radius);
        if (safeOuterFactor <= 1)
            throw new MeasurementException("ring_margin_missing", "主亮环外侧缺少可采样的背景。");
        int length = Math.Min(outerSample, (int)Math.Floor(radius * safeOuterFactor / step)) + 1;
        double[] polar = SampleRing(signal, width, height, ellipse, step, length, token);
        var median = new double[length];
        var mean = new double[length];
        int profileWorkers = RingProfileWorkerCount(length);
        if (profileWorkers == 1)
            FillRingProfiles(polar, median, mean, token, 0, length);
        else
            FillRingProfilesInParallel(polar, median, mean, token, profileWorkers);
        double profileSigma = Math.Max(1, radius * 0.0025 / step);
        double[] profile = SmoothRingProfile(median, profileSigma);
        double[] coarseProfile = SmoothRingProfile(median, Math.Max(2, radius * .01 / step));
        int mainSearchStart = (int)(radius * .85 / step);
        int mainSearchCount = Math.Max(1, Math.Min(length - 2, (int)(radius * 1.15 / step)) - mainSearchStart);
        int main = Enumerable.Range(mainSearchStart, mainSearchCount).MaxBy(i => profile[i]);
        int window = Math.Max(6, (int)(radius * .09 / step));
        int mainWindow = Math.Max(window, (int)(radius * .2 / step));
        double[] mainProfile = safeOuterFactor < 1.12
            ? ExtendPrimaryProfile(signal, width, height, ellipse, step, median, main + mainWindow + 2, profileSigma, token)
            : profile;
        RingBand mainBand = FindRingBand(mainProfile, main, mainWindow);
        if (safeOuterFactor < 1.12)
        {
            // Background from the visible directions may locate the flank. The complete measurement band
            // and at least one sample on its dark side must still fit in every direction.
            bool backgroundTruncated = mainProfile.Length < main + mainWindow + 2;
            if (mainBand.Right >= length - 2 || mainBand.RightBase <= mainBand.Right + 1 ||
                (backgroundTruncated && mainProfile[mainBand.RightBase] - mainProfile[mainBand.LeftBase] > .1 * (mainProfile[main] - mainProfile[mainBand.LeftBase])))
                throw new MeasurementException("ring_margin_missing", "主亮环外侧缺少完整的测量边界或可辨认的背景。");
            mainBand = mainBand with { RightBase = Math.Min(mainBand.RightBase, length - 1) };
        }
        var primary = ReadRingBand(polar, length, mainBand, 0);
        if (primary.Mean <= 1e-8 || mainBand.Prominence <= 1e-8 || primary.Coverage < .9)
            throw new MeasurementException("primary_ring_incomplete", "主亮环不完整或对比不足，不能建立可靠亮度参考。");
        // Check original pixels, including isolated saturated pixels missed by polar resampling.
        string? primarySaturationWarning = GetPrimaryRingSaturationWarning(image, p.Channel, ellipse, mainBand, step, token);

        var differences = Enumerable.Range(1, Math.Max(2, (int)(main * .75)))
            .Select(i => Math.Abs(profile[i] - profile[i - 1])).ToArray();
        double noise = RingMedian(differences) / .67448975 / Math.Sqrt(2);
        double requiredProminence = Math.Max(primary.Mean * .0001, 6 * noise);
        int start = Math.Max(3, (int)(main * .15));
        int end = Math.Min((int)(main * .9), mainBand.Left - Math.Max(window, mainBand.Right - mainBand.Left));
        var found = new List<RingReading>();
        // Displacement can spread a narrow ring across radii until the angular median loses its peak.
        // The angular mean may propose it, but such a proposal must pass independent full-ring fitting.
        var proposals = FindGhostSeeds(profile, coarseProfile, start, end, requiredProminence).Select(b => (Band: b, RequiresFit: false))
            .Concat(FindGhostSeeds(SmoothRingProfile(mean, Math.Max(1, radius * .0025 / step)),
                SmoothRingProfile(mean, Math.Max(2, radius * .01 / step)), start, end, requiredProminence)
                .Select(b => (Band: b, RequiresFit: true)));
        RingBand[][]? traceBands = null;
        foreach (var proposal in proposals)
        {
            token.ThrowIfCancellationRequested();
            traceBands ??= FindRingTraceBands(polar, length, radius, start, step, requiredProminence, mainBand.Left * step, profileWorkers, token);
            var reading = RefineGhostRing(signal, width, height, ellipse, polar, length,
                proposal.Band, traceBands, step, requiredProminence, mainBand.Left * step, token);
            if (proposal.RequiresFit && !reading.Region.HasValue) continue;
            if (reading.Coverage >= 2.0 / 3 && reading.Mean > reading.Background) found.Add(reading);
        }
        // Broad peaks may contain several local maxima. Keep one measurement for overlapping bands.
        var accepted = new List<RingReading>();
        foreach (var reading in found.OrderByDescending(v => v.Region.HasValue).ThenByDescending(v => v.Band.Prominence))
        {
            if (accepted.Any(v => v.Band.Left <= reading.Band.Right && reading.Band.Left <= v.Band.Right)) continue;
            accepted.Add(reading);
        }
        while (accepted.Count < 2)
        {
            var estimates = EstimateSectorGhostRings(signal, width, height, ellipse, polar, length,
                start, step, accepted, mainBand.Left * step, requiredProminence, token);
            if (estimates.Count == 0) break;
            if (accepted.Count == 0)
            {
                accepted.Add(estimates[0]);
            }
            else
            {
                foreach (var estimate in estimates)
                {
                    accepted.Add(estimate);
                    if (accepted.Count == 2) break;
                }
                break;
            }
        }
        if (accepted.Count > 8) throw new MeasurementException("ring_candidates_ambiguous", "径向峰过多，图案或背景不符合圆环鬼影测量条件。");
        accepted = accepted.OrderByDescending(v => v.Band.Peak).ToList();
        double overlapCoverage = 0;
        (double Mean, double Coverage)? initialInner = null;
        RotatedRect? unresolvedInnerRing = accepted.Count == 1
            ? FindOccludedGhostContour(polar, length, ellipse, step, accepted[0], requiredProminence, signal, width, height,
                calibratedLuminance, token, out overlapCoverage, out initialInner)
            : null;
        double? initialGmr2Percent = initialInner?.Mean / primary.Mean * 100;
        bool mapped = accepted.Count == 2 && p.OrderMapping != RingGhostOrderMapping.Unconfirmed;
        int firstOrderIndex = mapped ? RingGhostMeasurementParameters.FirstOrderIndex(p.OrderMapping, accepted[0].Mean, accepted[1].Mean) : -1;
        int channelBits = image.Format.BitsPerChannel();
        double signalScale = image.Format.IsFloatingPoint() ? 1.0 : channelBits <= 8 ? byte.MaxValue : ushort.MaxValue;
        string signalUnit = calibratedLuminance ? "luminance" : image.Format.IsFloatingPoint() ? "relative-signal"
            : channelBits <= 8 ? "code-8bit" : "code-16bit";
        var rows = new List<IReadOnlyDictionary<string, JsonElement>>();
        var alignedRows = new List<IReadOnlyDictionary<string, JsonElement>>();
        var shapes = new List<AlgorithmGeometry>();
        AddRingBoundary(shapes, image, "主像内边界", ellipse, mainBand.Left * step);
        AddRingBoundary(shapes, image, "主像外边界", ellipse, mainBand.Right * step);
        var warnings = new List<string>
        {
            calibratedLuminance
                ? "当前输入为浮点亮度信号，按主像与鬼影测量环带的区域平均亮度比计算 GMR。"
                : "当前输入未经亮度校准，候选环的百分比按鬼影环与主环的区域平均信号计算。",
            "局部背景扣除值用于观察弱环对比。产品合格判定与瑞淀数值等效需单独确认。",
            "从主像内侧约 0.15～0.90 倍半径搜索完整弱环，自动精修可跟踪的偏心椭圆；外侧、交叠或无法可靠跟踪的鬼影需要另行评价。"
        };
        if (primarySaturationWarning != null) warnings.Insert(0, primarySaturationWarning);
        if (unresolvedInnerRing.HasValue)
            warnings.Insert(0, initialGmr2Percent.HasValue ? "二阶已检出，初测值使用可分离区域的亮度。" : UnresolvedInnerRingWarning);
        bool outerRingEstimated = accepted.Count > 0 && accepted[0].Estimated;
        bool innerRingEstimated = accepted.Count > 1 && accepted[^1].Estimated;
        if (outerRingEstimated) warnings.Add("外侧弱环经扇区偏心跟踪与局部背景分离后估计，比例按原图环带均值计算。");
        if (innerRingEstimated) warnings.Add("内侧弱环经局部背景分离和扇区跟踪后估计，比例按原图环带均值计算。");
        if (!mapped && !unresolvedInnerRing.HasValue)
            warnings.Add("阶次映射未设置或未恰好分离出两个候选。候选编号按半径从外到内排列。");
        if (accepted.Count < 2 && !unresolvedInnerRing.HasValue)
            warnings.Add("未可靠分离出两个鬼影环，弱环可能与背景或光晕混合。未检出不等于 0，也不能判定通过。");
        for (int i = 0; i < accepted.Count; i++)
        {
            var v = accepted[i];
            int? order = mapped ? (i == firstOrderIndex ? 1 : 2) : null;
            double ratio = v.Mean / primary.Mean * 100;
            double contrast = (v.Mean - v.Background) / Math.Max(1e-12, primary.Mean - primary.Background) * 100;
            string label = order.HasValue ? $"{order}阶候选" : $"候选{(char)('A' + i)}";
            string chartKey = calibratedLuminance && order.HasValue ? $"GMR{order}" : ((char)('A' + i)).ToString();
            rows.Add(Row(("候选", label), ("阶次", order), ("平均信号比_%", ratio), ("扣局部背景对比_%", contrast),
                ("环半径_px", v.Band.Peak * step), ("内边界_px", v.Band.Left * step), ("外边界_px", v.Band.Right * step),
                ("环区平均信号", v.Mean), ("局部背景信号", v.Background), ("圆周支持率", v.Coverage),
                ("中心X_px", (v.Region ?? ellipse).Center.X + image.X), ("中心Y_px", (v.Region ?? ellipse).Center.Y + image.Y),
                ("轴宽_px", (v.Region ?? ellipse).Size.Width), ("轴高_px", (v.Region ?? ellipse).Size.Height),
                ("旋转_deg", (v.Region ?? ellipse).Angle), ("独立椭圆精修", v.Region.HasValue && !v.Estimated), ("弱环估计", v.Estimated)));
            if (v.AlignedProfile is { Length: > 1 } alignedProfile)
            {
                for (int r = 0; r < alignedProfile.Length; r++)
                    alignedRows.Add(Row(("候选", chartKey), ("半径_px", (v.AlignedFirstRadius + r) * step), ("对齐中位信号", alignedProfile[r])));
            }
            AddRingBoundary(shapes, image, label + "内边界", v.Region ?? ellipse, v.Band.Left * step);
            AddRingBoundary(shapes, image, label + "外边界", v.Region ?? ellipse, v.Band.Right * step, v.OuterClamp);
            if (calibratedLuminance && order.HasValue) Metrics(artifacts, ($"GMR{order}_percent", ratio, "%"));
            Metrics(artifacts, ($"ring_candidate_{(char)('A' + i)}_percent", ratio, "%"));
        }
        Table(artifacts, "ring-ghost-candidates", ["候选", "阶次", "平均信号比_%", "扣局部背景对比_%", "环半径_px", "内边界_px", "外边界_px", "环区平均信号", "局部背景信号", "圆周支持率", "中心X_px", "中心Y_px", "轴宽_px", "轴高_px", "旋转_deg", "独立椭圆精修", "弱环估计"], rows);
        if (alignedRows.Count > 0)
            Table(artifacts, "ring-aligned-profiles", ["候选", "半径_px", "对齐中位信号"], alignedRows);
        if (initialGmr2Percent is double initialPercent)
            Metrics(artifacts, ("InitialGMR2Percent", initialPercent, "%"));
        Table(artifacts, "ring-ghost-quality", ["说明"], warnings.Select(w => (IReadOnlyDictionary<string, JsonElement>)Row(("说明", w))).ToList());
        Metrics(artifacts, ("ring_candidate_count", accepted.Count, "count"), ("ring_primary_radius", main * step, "px"),
            ("ring_primary_mean", primary.Mean, calibratedLuminance ? "cd/m²" : "relative-signal"),
            ("ring_detection_prominence", requiredProminence / primary.Mean * 100, "%"));
        var profiles = Enumerable.Range(0, length).Select(i => (IReadOnlyDictionary<string, JsonElement>)Row(
            ("半径_px", i * step), ("圆周中位信号", profile[i]), ("圆周平均信号", mean[i]))).ToList();
        Table(artifacts, "ring-radial-profile", ["半径_px", "圆周中位信号", "圆周平均信号"], profiles);
        artifacts.Add(new AlgorithmStructuredDataArtifact("ring-ghost-measurement", "colorvision.ring-ghost/v1", AlgorithmJson.ToElement(new
        {
            status = accepted.Count == 2 ? "two_candidates_resolved"
                : unresolvedInnerRing.HasValue ? "second_order_detected" : "unresolved_ring_count",
            orderMappingApplied = mapped,
            physicalOrderConfirmed = mapped && p.OrderMapping is RingGhostOrderMapping.OuterIsFirst or RingGhostOrderMapping.InnerIsFirst,
            gmr1Percent = calibratedLuminance && mapped ? accepted[firstOrderIndex].Mean / primary.Mean * 100 : (double?)null,
            gmr2Percent = calibratedLuminance && mapped ? accepted[1 - firstOrderIndex].Mean / primary.Mean * 100 : (double?)null,
            initialGmr2Percent,
            initialInnerMean = initialInner?.Mean,
            initialInnerSamplingCoverage = initialInner?.Coverage,
            productPass = (bool?)null,
            primarySaturationWarning,
            unresolvedInnerRingCoverage = unresolvedInnerRing.HasValue ? overlapCoverage : (double?)null,
            innerRingEstimated,
            outerRingEstimated,
            signalScale,
            signalUnit,
            centerX = ellipse.Center.X + image.X, centerY = ellipse.Center.Y + image.Y,
            axisWidth = ellipse.Size.Width, axisHeight = ellipse.Size.Height, angleDegrees = ellipse.Angle,
            primaryMean = primary.Mean, primaryBackground = primary.Background,
            primaryInnerRadius = mainBand.Left * step, primaryOuterRadius = mainBand.Right * step,
            radialStep = step, angularSamples = RingAngles,
            measurementRegion = "full-width-at-half-local-prominence annulus; area-weighted polar mean of original decoded signal",
            formula = "100 * ghostRegionMean / primaryRegionMean",
            warnings,
        })));
        artifacts.Add(new AlgorithmGeometryArtifact("display-regions", AlgorithmCoordinateSpace.Pixel, shapes));
        var overlays = shapes.Select((shape, index) => new AlgorithmOverlayItem(shape.Id, new AlgorithmOverlayStyle(
            Stroke: index < 2 ? "#FF7BF15C" : (index - 2) / 2 % 2 == 0 ? "#FFFFBA38" : "#FF4DE3FF", Label: shape.Id))).ToList();
        if (unresolvedInnerRing is { } contour)
        {
            var boundary = new List<AlgorithmGeometry>(1);
            AddRingBoundary(boundary, image, UnresolvedInnerRingLabel, contour, (contour.Size.Width + contour.Size.Height) / 4.0);
            artifacts.Add(new AlgorithmGeometryArtifact(UnresolvedInnerRingArtifact, AlgorithmCoordinateSpace.Pixel, boundary));
            overlays.Add(new AlgorithmOverlayItem(UnresolvedInnerRingLabel, new AlgorithmOverlayStyle(
                Stroke: UnresolvedInnerRingStroke, Label: UnresolvedInnerRingLabel)));
        }
        artifacts.Add(new AlgorithmOverlayArtifact("display-measurements", AlgorithmOverlayLifetime.Transient, overlays));
    }

    private static RotatedRect LocatePrimaryRing(float[] signal, int width, int height, CancellationToken token)
    {
        double scale = Math.Min(1, 1600.0 / Math.Max(width, height));
        using var full = Mat.FromPixelData(height, width, MatType.CV_32FC1, signal);
        using var small = new Mat();
        Cv2.Resize(full, small, new Size(Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale))), 0, 0, InterpolationFlags.Area);
        token.ThrowIfCancellationRequested();
        Cv2.MinMaxLoc(small, out double min, out double max);
        if (max - min < 1e-7) throw new MeasurementException("primary_ring_missing", "图像没有足够的亮环对比。");
        using var gray = new Mat();
        small.ConvertTo(gray, MatType.CV_8UC1, 255 / (max - min), -min * 255 / (max - min));
        Cv2.Threshold(gray, gray, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        Cv2.FindContours(gray, out Point[][] contours, out HierarchyIndex[] hierarchy, RetrievalModes.Tree, ContourApproximationModes.ApproxNone);
        var candidates = new List<(double Area, RotatedRect Ellipse)>();
        for (int i = 0; i < contours.Length; i++)
        {
            int child = hierarchy[i].Child;
            if (hierarchy[i].Parent >= 0 || child < 0 || contours[i].Length < 20) continue;
            // Select the largest actual hole; isolated dust holes cannot become the inner ring boundary.
            int hole = child;
            for (int c = hierarchy[child].Next; c >= 0; c = hierarchy[c].Next)
                if (Cv2.ContourArea(contours[c]) > Cv2.ContourArea(contours[hole])) hole = c;
            double area = Cv2.ContourArea(contours[i]), holeArea = Cv2.ContourArea(contours[hole]);
            if (area < 100 || holeArea / area < .55 || holeArea / area > .98 || contours[hole].Length < 20) continue;
            Rect box = Cv2.BoundingRect(contours[i]);
            if (box.X <= 0 || box.Y <= 0 || box.Right >= small.Width - 1 || box.Bottom >= small.Height - 1) continue;
            RotatedRect outer = Cv2.FitEllipse(contours[i]);
            RotatedRect inner = Cv2.FitEllipse(contours[hole]);
            if (outer.Size.Width / outer.Size.Height < .6
                || Math.Abs(area / (Math.PI * outer.Size.Width * outer.Size.Height / 4) - 1) > .12
                || Math.Abs(holeArea / (Math.PI * inner.Size.Width * inner.Size.Height / 4) - 1) > .12
                || Math.Sqrt(Math.Pow(outer.Center.X - inner.Center.X, 2) + Math.Pow(outer.Center.Y - inner.Center.Y, 2))
                    > Math.Min(outer.Size.Width, outer.Size.Height) * .03) continue;
            // One fit to both boundaries avoids averaging ambiguous near-circular ellipse angles.
            RotatedRect fit = Cv2.FitEllipse(contours[i].Concat(contours[hole]).ToArray());
            candidates.Add((area, fit));
        }
        if (candidates.Count == 0) throw new MeasurementException("primary_ring_missing", "未找到完整的亮圆环。请保留完整主环及背景，检查图案是否为圆环。");
        candidates.Sort((a, b) => b.Area.CompareTo(a.Area));
        if (candidates.Count > 1 && candidates[1].Area > candidates[0].Area * .2)
            throw new MeasurementException("multiple_primary_rings", "存在多个独立亮环，无法自动确定主像。");
        var chosen = candidates[0].Ellipse;
        double sx = (double)width / small.Width, sy = (double)height / small.Height;
        return new RotatedRect(new Point2f((float)((chosen.Center.X + .5) * sx - .5), (float)((chosen.Center.Y + .5) * sy - .5)),
            new Size2f((float)(chosen.Size.Width * sx), (float)(chosen.Size.Height * sy)), chosen.Angle);
    }

    private static int RingProfileWorkerCount(int radialLength)
        => radialLength < MinimumParallelRingRadii ? 1 : Math.Min(MaximumRingProfileWorkers, Environment.ProcessorCount);

    private static void FillRingProfilesInParallel(double[] polar, double[] median, double[] mean, CancellationToken token, int workers)
        => ProcessRingRanges(median.Length, workers, token, (first, end) => FillRingProfiles(polar, median, mean, token, first, end));

    private static void FillRingProfiles(double[] polar, double[] median, double[] mean, CancellationToken token, int first, int end)
    {
        int length = median.Length;
        var scratch = new double[RingAngles];
        for (int r = first; r < end; r++)
        {
            if ((r & 31) == 0) token.ThrowIfCancellationRequested();
            for (int a = 0, offset = r; a < RingAngles; a++, offset += length)
                scratch[a] = polar[offset];
            mean[r] = scratch.Average();
            median[r] = RingMedian(scratch);
        }
    }

    private static void ProcessRingRanges(int count, int workers, CancellationToken token, Action<int, int> process)
    {
        // Each range owns its scratch buffers and its output indices.
        Parallel.For(0, workers, new ParallelOptions
        {
            CancellationToken = token,
            MaxDegreeOfParallelism = workers,
            TaskScheduler = TaskScheduler.Default,
        }, worker => process(count * worker / workers, count * (worker + 1) / workers));
    }

    private static double[] SampleRing(float[] signal, int width, int height, RotatedRect ellipse, double step, int length, CancellationToken token, int firstRadius = 0, int? endRadius = null)
    {
        int requestedEnd = endRadius ?? length;
        int sampleCount = Math.Max(0, requestedEnd - firstRadius);
        var samples = new double[RingAngles * sampleCount];
        double radius = (ellipse.Size.Width + ellipse.Size.Height) / 4;
        bool partial = firstRadius != 0 || requestedEnd != length;
        int workers = RingProfileWorkerCount(length);
        if (workers == 1) SampleAngles(0, RingAngles);
        else
        {
            try { ProcessRingRanges(RingAngles, workers, token, SampleAngles); }
            catch (AggregateException error) when (error.InnerExceptions.All(exception => exception is MeasurementException))
            {
                ExceptionDispatchInfo.Throw(error.InnerExceptions[0]);
            }
        }
        return samples;

        void SampleAngles(int rangeStart, int rangeEnd)
        {
            for (int a = rangeStart; a < rangeEnd; a++)
            {
                token.ThrowIfCancellationRequested();
                var direction = RingPoint(ellipse, radius, a * 2 * Math.PI / RingAngles);
                double dx = (direction.X - ellipse.Center.X) / radius, dy = (direction.Y - ellipse.Center.Y) / radius;
                int first = firstRadius, end = requestedEnd;
                if (partial && (!CanSampleRing(ellipse.Center.X, ellipse.Center.Y, width, height)
                    || !CanSampleRing(ellipse.Center.X + (length - 1) * step * dx, ellipse.Center.Y + (length - 1) * step * dy, width, height)))
                {
                    // Preserve the full-ray margin checks on unusual coordinates. For a ray whose
                    // endpoints are in bounds, every intermediate coordinate is monotonic and in bounds.
                    first = 0;
                    end = length;
                }
                for (int r = first; r < end; r++)
                {
                    double x = ellipse.Center.X + r * step * dx, y = ellipse.Center.Y + r * step * dy;
                    int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y);
                    if (ix < 0 || iy < 0 || ix + 1 >= width || iy + 1 >= height)
                        throw new MeasurementException("ring_margin_missing", "圆环采样范围超出原图，请保留完整环带及外侧背景。");
                    int sampleIndex = r - firstRadius;
                    if ((uint)sampleIndex >= (uint)sampleCount) continue;
                    samples[a * sampleCount + sampleIndex] = InterpolateRingPixel(signal, width, ix, iy, x - ix, y - iy);
                }
            }
        }
    }

    private static bool CanSampleRing(double x, double y, int width, int height)
        => x >= 0 && y >= 0 && x < width - 1 && y < height - 1;

    private static double InterpolateRingPixel(float[] signal, int width, int ix, int iy, double fx, double fy)
        => (1 - fy) * ((1 - fx) * signal[iy * width + ix] + fx * signal[iy * width + ix + 1])
            + fy * ((1 - fx) * signal[(iy + 1) * width + ix] + fx * signal[(iy + 1) * width + ix + 1]);

    private static double[] ExtendPrimaryProfile(float[] signal, int width, int height, RotatedRect ellipse,
        double step, double[] median, int end, double sigma, CancellationToken token)
    {
        var raw = new double[Math.Max(median.Length, end + RingSmoothingRadius(sigma))];
        median.CopyTo(raw, 0);
        var values = new double[RingAngles];
        var quadrantSamples = new int[4];
        int r = median.Length;
        for (; r < raw.Length; r++)
        {
            token.ThrowIfCancellationRequested();
            Array.Clear(quadrantSamples);
            int count = 0;
            for (int angle = 0; angle < RingAngles; angle++)
            {
                var point = RingPoint(ellipse, r * step, angle * (2 * Math.PI / RingAngles));
                if (!CanSampleRing(point.X, point.Y, width, height)) continue;
                int ix = (int)point.X, iy = (int)point.Y;
                values[count++] = InterpolateRingPixel(signal, width, ix, iy, point.X - ix, point.Y - iy);
                quadrantSamples[angle * 4 / RingAngles]++;
            }
            // A square frame can lose the four axes while retaining background in all four corners.
            if (count < RingAngles * 2 / 3 && quadrantSamples.Min() < RingAngles / 12) break;
            values.AsSpan(0, count).Sort();
            raw[r] = (values[(count - 1) / 2] + values[count / 2]) * .5;
        }
        Array.Resize(ref raw, r);
        return SmoothRingProfile(raw, sigma);
    }

    private static double ComputeMaxInBoundsOuterFactor(RotatedRect ellipse, double radius, int width, int height, double maxFactor = 1.3)
    {
        if (radius <= 0 || !CanSampleRing(ellipse.Center.X, ellipse.Center.Y, width, height)) return 0;
        for (int a = 0; a < RingAngles; a++)
        {
            var direction = RingPoint(ellipse, radius, a * 2 * Math.PI / RingAngles);
            double ux = direction.X - ellipse.Center.X, uy = direction.Y - ellipse.Center.Y;
            if (ux > 1e-9) maxFactor = Math.Min(maxFactor, (width - 1.001 - ellipse.Center.X) / ux);
            else if (ux < -1e-9) maxFactor = Math.Min(maxFactor, (0.001 - ellipse.Center.X) / ux);
            if (uy > 1e-9) maxFactor = Math.Min(maxFactor, (height - 1.001 - ellipse.Center.Y) / uy);
            else if (uy < -1e-9) maxFactor = Math.Min(maxFactor, (0.001 - ellipse.Center.Y) / uy);
        }
        return Math.Max(0, maxFactor);
    }

    private static RingBand FindRingBand(double[] profile, int peak, int window)
    {
        int leftBase = peak, rightBase = peak;
        for (int i = Math.Max(1, peak - window); i < peak; i++) if (profile[i] < profile[leftBase]) leftBase = i;
        for (int i = peak + 1; i <= Math.Min(profile.Length - 2, peak + window); i++) if (profile[i] < profile[rightBase]) rightBase = i;
        double baseline = Math.Max(profile[leftBase], profile[rightBase]);
        double prominence = profile[peak] - baseline, half = baseline + prominence / 2;
        int left = peak, right = peak;
        while (left > leftBase && profile[left - 1] >= half) left--;
        while (right < rightBase && profile[right + 1] >= half) right++;
        return new RingBand(peak, left, right, leftBase, rightBase, prominence);
    }

    private static IEnumerable<int> FindRingPeaks(double[] profile, int start, int end)
    {
        // Polar interpolation can differ by round-off on a constant ring. Treat only numerical
        // equality as a plateau, and require a descent on both sides rather than a shoulder.
        const double roundoff = 1e-12;
        for (int first = start; first < end;)
        {
            int last = first;
            while (last + 1 < end && Math.Abs(profile[last + 1] - profile[first]) <= roundoff) last++;
            if (profile[first] > profile[first - 1] + roundoff && profile[last] > profile[last + 1] + roundoff)
                yield return (first + last) / 2;
            first = last + 1;
        }
    }

    private static RingBand FindRingCandidateBand(double[] profile, int peak, int start, int end)
    {
        // Follow the complete peak to its surrounding minima, stopping at a higher peak.
        // A fixed local window can stop inside a broad plateau and incorrectly give it zero
        // prominence. The half-prominence crossings still bound the actual measurement ring.
        int leftBase = peak, rightBase = peak;
        const double roundoff = 1e-12;
        for (int i = peak - 1; i >= start; i--)
        {
            if (profile[i] > profile[peak] + roundoff) break;
            if (profile[i] < profile[leftBase]) leftBase = i;
        }
        for (int i = peak + 1; i <= end; i++)
        {
            if (profile[i] > profile[peak] + roundoff) break;
            if (profile[i] < profile[rightBase]) rightBase = i;
        }
        double baseline = Math.Max(profile[leftBase], profile[rightBase]);
        double prominence = profile[peak] - baseline, half = baseline + prominence / 2;
        int left = peak, right = peak;
        while (left > leftBase && profile[left - 1] >= half) left--;
        while (right < rightBase && profile[right + 1] >= half) right++;
        return new RingBand(peak, left, right, leftBase, rightBase, prominence);
    }

    private static RingReading ReadRingBand(double[] polar, int rayLength, RingBand band, double minimumContrast, bool localBackground = false, int firstRadius = 0)
    {
        double total = 0, totalBackground = 0, weights = 0;
        var sectors = new double[24];
        for (int a = 0; a < RingAngles; a++)
        {
            int ray = a * rayLength - firstRadius;
            int leftBase = band.LeftBase, rightBase = band.RightBase;
            if (localBackground)
            {
                // A displaced ring approaches the primary halo in only some directions.
                // Locate the background valley independently along each ray.
                for (int r = leftBase; r < band.Left; r++)
                    if (polar[ray + r] < polar[ray + leftBase]) leftBase = r;
                for (int r = band.Right + 1; r <= band.RightBase; r++)
                    if (polar[ray + r] < polar[ray + rightBase]) rightBase = r;
            }
            double sum = 0, background = 0, weight = 0;
            for (int r = band.Left; r <= band.Right; r++)
            {
                double t = (double)(r - leftBase) / Math.Max(1, rightBase - leftBase);
                // Integrate radius-weighted samples: equal-width annuli have different areas.
                double b = polar[ray + leftBase] * (1 - t) + polar[ray + rightBase] * t;
                sum += polar[ray + r] * r; background += b * r; weight += r;
            }
            total += sum; totalBackground += background; weights += weight;
            sectors[a * sectors.Length / RingAngles] += (sum - background) / Math.Max(1, weight) / (RingAngles / sectors.Length);
        }
        return new RingReading(band, total / Math.Max(1, weights), totalBackground / Math.Max(1, weights),
            (double)sectors.Count(v => v > minimumContrast) / sectors.Length);
    }

    private static int RingSmoothingRadius(double sigma) => (int)Math.Ceiling(sigma * 3);

    private static double[] SmoothRingProfile(double[] profile, double sigma, int start = 0, int? endExclusive = null,
        double[]? destination = null)
    {
        int half = RingSmoothingRadius(sigma);
        Span<double> kernel = stackalloc double[2 * half + 1];
        double weight = 0;
        for (int d = -half; d <= half; d++)
        {
            double w = Math.Exp(-d * d / (2 * sigma * sigma));
            kernel[d + half] = w;
            weight += w;
        }
        double[] result = destination ?? new double[profile.Length];
        int end = endExclusive ?? result.Length;
        for (int i = start; i < end; i++)
        {
            double sum = 0;
            for (int d = -half; d <= half; d++)
                sum += profile[Math.Clamp(i + d, 0, profile.Length - 1)] * kernel[d + half];
            result[i] = sum / weight;
        }
        return result;
    }

    internal static double RingMedian(double[] values)
    {
        if (values.Length != RingAngles) return SortedRingMedian(values);

        // Whole-circle profiles normally contain nonnegative, finite samples.
        // Keep sort semantics for other values, including the sign of zero.
        foreach (double value in values)
            if (BitConverter.DoubleToUInt64Bits(value) >= 0x7ff0000000000000UL)
                return SortedRingMedian(values);

        int middle = values.Length / 2;
        int left = 0, right = values.Length - 1;
        // Partition only the half that still contains the upper middle sample.
        // Bound the work on unusual profiles before falling back to a sort.
        for (int remaining = 16; left < right; remaining--)
        {
            if (remaining == 0)
            {
                values.AsSpan(left, right - left + 1).Sort();
                break;
            }

            double pivot = values[(left + right) / 2];
            int i = left, j = right;
            do
            {
                while (values[i] < pivot) i++;
                while (values[j] > pivot) j--;
                if (i > j) break;
                (values[i], values[j]) = (values[j], values[i]);
                i++;
                j--;
            } while (i <= j);
            if (middle <= j) right = j;
            else if (middle >= i) left = i;
            else break;
        }

        double lower = values[0];
        for (int i = 1; i < middle; i++) lower = Math.Max(lower, values[i]);
        return (lower + values[middle]) / 2;
    }

    private static double SortedRingMedian(double[] values)
    {
        Array.Sort(values);
        int middle = values.Length / 2;
        return values.Length % 2 == 0 ? (values[middle - 1] + values[middle]) / 2 : values[middle];
    }

    private static AlgorithmPoint RingPoint(RotatedRect ellipse, double radial, double angle)
    {
        double scale = radial * 4 / (ellipse.Size.Width + ellipse.Size.Height), rotation = ellipse.Angle * Math.PI / 180;
        double u = Math.Cos(angle) * ellipse.Size.Width / 2 * scale, v = Math.Sin(angle) * ellipse.Size.Height / 2 * scale;
        return new AlgorithmPoint(ellipse.Center.X + u * Math.Cos(rotation) - v * Math.Sin(rotation),
            ellipse.Center.Y + u * Math.Sin(rotation) + v * Math.Cos(rotation));
    }

    private static double ClampRadiusAlongRay(RotatedRect ellipse, double radius, double angle, RingOuterClamp? outerClamp)
    {
        if (outerClamp is not { } clamp || radius <= 0) return radius;
        var outerPoint = RingPoint(ellipse, radius, angle);
        if (RingRadiusAt(clamp.Region, outerPoint.X, outerPoint.Y) <= clamp.MaxRadius) return radius;
        double low = 0, high = radius;
        for (int i = 0; i < 16; i++)
        {
            double mid = (low + high) * .5;
            var pt = RingPoint(ellipse, mid, angle);
            if (RingRadiusAt(clamp.Region, pt.X, pt.Y) <= clamp.MaxRadius) low = mid;
            else high = mid;
        }
        return low;
    }

    private static void AddRingBoundary(List<AlgorithmGeometry> shapes, MeasurementRegion image, string id, RotatedRect ellipse, double radius,
        RingOuterClamp? outerClamp = null)
        => shapes.Add(new AlgorithmGeometry(id, AlgorithmGeometryKind.Polyline,
            Enumerable.Range(0, 181).Select(i =>
            {
                double angle = i * 2 * Math.PI / 180;
                // Clamp against the neighboring ellipse in the same local space before translating the outline.
                var point = RingPoint(ellipse, ClampRadiusAlongRay(ellipse, radius, angle, outerClamp), angle);
                return new AlgorithmPoint(point.X + image.X, point.Y + image.Y);
            }).ToArray()));
}
