// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Algorithms;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Intrinsics;
using System.Text.Json;
using System.Threading;

namespace ColorVision.ImageEditor.Algorithms;

public sealed partial class DisplayMetrologyProvider
{
    private static void MeasureDust(MeasurementRegion image, AlgorithmExecutionContext context, DustDetectionParameters p,
        List<AlgorithmArtifact> artifacts, CancellationToken token)
    {
        using AlgorithmImageMatLease frame = AlgorithmImageInterop.BorrowReadOnly(context.Inputs[0].Image);
        using Mat? crop = image.IsFullImage ? null : new Mat(frame.Mat, new Rect(image.X, image.Y, image.Width, image.Height));
        Mat source = crop ?? frame.Mat;
        bool floating = image.Format.IsFloatingPoint();
        // OpenCV orders signed zeros separately and rounds its exclusive upper limit to the source depth.
        if (floating && !Cv2.CheckRange(source, true, out _, double.NegativeZero, MathF.BitIncrement(1f)))
            throw new MeasurementException("invalid_signal", "浮点输入必须为有限的 [0,1] 相对信号。");
        double reduction = Math.Min(1, (double)p.MaximumAnalysisDimension / Math.Max(image.Width, image.Height));
        int width = Math.Max(1, (int)Math.Round(image.Width * reduction));
        int height = Math.Max(1, (int)Math.Round(image.Height * reduction));
        if (Math.Min(width, height) <= p.BorderMargin * 2 + 8)
            throw new MeasurementException("analysis_region_too_small", "内缩后的分析区域太小，请减小边界内缩或增加分析分辨率。");
        using Mat smoothed = new();
        using Mat mask = PrepareDustAnalysisMask(source, new Size(width, height), smoothed, p, token, out double foregroundThreshold, out byte[] analysisMaskData);
        int analyzedPixels = Cv2.CountNonZero(mask);
        if (analyzedPixels < 64)
            throw new MeasurementException("no_analysis_region", "没有足够的有效成像区域，请检查成像阈值与边界内缩。");
        context.Progress?.Report(new AlgorithmProgress(0.2, "dust.background", "分析成像区域内的暗斑"));
        Rect scoreBounds = Cv2.BoundingRect(mask);
        using Mat score = new(scoreBounds.Height, scoreBounds.Width, MatType.CV_32FC1, Scalar.All(0));
        // Only the masked scores can become candidates. The non-isolated ROI
        // lets GaussianBlur read the same parent pixels across the score bounds.
        using Mat smoothedRegion = new(smoothed, scoreBounds);
        // Floating sources keep the native path's signed-zero handling.
        using (Mat background = new())
        using (Mat? delta = floating || !Vector256.IsHardwareAccelerated ? new Mat() : null)
        {
            foreach (int kernel in new[] { 31, 121, p.BackgroundKernel }.Distinct())
            {
                token.ThrowIfCancellationRequested();
                Cv2.GaussianBlur(smoothedRegion, background, new Size(kernel, kernel), 0, borderType: BorderTypes.Reflect101);
                if (delta == null)
                    AccumulateDustScore(smoothedRegion, background, score, token);
                else
                {
                    Cv2.Subtract(background, smoothedRegion, delta);
                    Cv2.Max(background, 1e-6, background);
                    Cv2.Divide(delta, background, delta);
                    Cv2.Max(score, delta, score);
                }
            }
        }
        byte[] candidateMaskData = new byte[checked(width * height)];
        using Mat candidateMask = Mat.FromPixelData(height, width, MatType.CV_8UC1, candidateMaskData, width);
        using (Mat candidateRegion = new(candidateMask, scoreBounds))
        using (Mat maskRegion = new(mask, scoreBounds))
        {
            Cv2.Compare(score, (float)(p.ContrastPercent / 100), candidateRegion, CmpTypes.GT);
            // Mask before components so the optical rim cannot merge with interior dust.
            Cv2.BitwiseAnd(candidateRegion, maskRegion, candidateRegion);
        }
        using Mat opening = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
        Cv2.MorphologyEx(candidateMask, candidateMask, MorphTypes.Open, opening);
        using Mat labels = new();
        using Mat stats = new();
        using Mat centers = new();
        int count = Cv2.ConnectedComponentsWithStats(candidateMask, labels, stats, centers);
        token.ThrowIfCancellationRequested();
        double scaleX = (double)image.Width / width, scaleY = (double)image.Height / height;
        var rows = new List<IReadOnlyDictionary<string, JsonElement>>();
        var geometry = new List<AlgorithmGeometry>();
        var overlays = new List<AlgorithmOverlayItem>();
        // Labeling has finished reading the candidate mask. Reuse its storage for the accepted labels.
        candidateMask.SetTo(Scalar.All(0));
        using Mat neighborhood = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        using Mat interior = new();
        int rejectedBoundary = 0;
        for (int label = 1; label < count; label++)
        {
            token.ThrowIfCancellationRequested();
            int area = stats.At<int>(label, 4);
            if (area < p.MinimumArea || area > p.MaximumArea) continue;
            var box = new Rect(stats.At<int>(label, 0), stats.At<int>(label, 1), stats.At<int>(label, 2), stats.At<int>(label, 3));
            using Mat localLabels = new(labels, box);
            using Mat component = new();
            Cv2.Compare(localLabels, label, component, CmpTypes.EQ);
            // The non-isolated ROI includes neighbors outside the box. Only pixels of this label
            // need a valid 3x3 neighborhood, even when an empty corner crosses the aperture.
            using Mat localMask = new(mask, box);
            Cv2.Erode(localMask, interior, neighborhood);
            Cv2.MinMaxLoc(interior, out double minimum, out _, out _, out _, component);
            if (minimum == 0) { rejectedBoundary++; continue; }
            // Opening only removes pixels from the masked candidate set. The component still lies in scoreBounds.
            var scoreBox = new Rect(box.X - scoreBounds.X, box.Y - scoreBounds.Y, box.Width, box.Height);
            using Mat localScore = new(score, scoreBox);
            Cv2.MinMaxLoc(localScore, out _, out double peak, out _, out _, component);
            using Mat acceptedRoi = new(candidateMask, box);
            Cv2.BitwiseOr(acceptedRoi, component, acceptedRoi);
            string id = $"dust-{rows.Count + 1}";
            double x = image.X + box.X * scaleX, y = image.Y + box.Y * scaleY, w = box.Width * scaleX, h = box.Height * scaleY;
            rows.Add(Row(("编号", rows.Count + 1), ("原图X_px", x), ("原图Y_px", y), ("原图宽_px", w), ("原图高_px", h),
                ("分析面积_px2", area), ("原图等效面积_px2", area * scaleX * scaleY), ("最大暗差_%", peak * 100)));
            geometry.Add(new AlgorithmGeometry(id, AlgorithmGeometryKind.Rectangle, [new(x, y), new(x + w, y + h)]));
            overlays.Add(new AlgorithmOverlayItem(id, new AlgorithmOverlayStyle("#FFFF4545", Label: $"{rows.Count}")));
        }
        Cv2.FindContours(mask, out Point[][] borders, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (Point[] border in borders)
        {
            string id = $"dust-boundary-{geometry.Count}";
            Point[] simplified = Cv2.ApproxPolyDP(border, 1.5, true);
            geometry.Add(new AlgorithmGeometry(id, AlgorithmGeometryKind.Polygon,
                simplified.Select(v => new AlgorithmPoint(image.X + v.X * scaleX, image.Y + v.Y * scaleY)).ToArray()));
            overlays.Add(new AlgorithmOverlayItem(id, new AlgorithmOverlayStyle("#FF20C8E6")));
        }
        Table(artifacts, "灰尘候选", ["编号", "原图X_px", "原图Y_px", "原图宽_px", "原图高_px", "分析面积_px2", "原图等效面积_px2", "最大暗差_%"], rows);
        Metrics(artifacts, ("灰尘候选数量", rows.Count, "count"), ("有效检测范围", 100.0 * analyzedPixels / (width * height), "%"),
            ("边界截断候选数", rejectedBoundary, "count"), ("分析图宽", width, "px"), ("分析图高", height, "px"));
        var metadata = new Dictionary<string, string> { ["sourcePixelsPerAnalysisPixelX"] = scaleX.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            ["sourcePixelsPerAnalysisPixelY"] = scaleY.ToString("R", System.Globalization.CultureInfo.InvariantCulture) };
        AddRegionMetadata(image, metadata);
        token.ThrowIfCancellationRequested();
        artifacts.Add(new AlgorithmImageArtifact("有效成像区域", "visualization",
            new AlgorithmImageBuffer(width, height, width, AlgorithmImageFormat.Gray8, analysisMaskData), metadata));
        artifacts.Add(new AlgorithmImageArtifact("灰尘候选掩膜", "visualization",
            new AlgorithmImageBuffer(width, height, width, AlgorithmImageFormat.Gray8, candidateMaskData), metadata));
        artifacts.Add(new AlgorithmGeometryArtifact("dust-regions", AlgorithmCoordinateSpace.Pixel, geometry));
        artifacts.Add(new AlgorithmOverlayArtifact("dust-candidates", AlgorithmOverlayLifetime.Transient, overlays));
        var summary = new Dictionary<string, object>
        {
            ["sourceWidth"] = image.SourceWidth, ["sourceHeight"] = image.SourceHeight,
            ["analysisWidth"] = width, ["analysisHeight"] = height,
            ["sourcePixelsPerAnalysisPixelX"] = scaleX, ["sourcePixelsPerAnalysisPixelY"] = scaleY,
            ["foregroundThreshold"] = foregroundThreshold, ["parameters"] = p, ["candidateCount"] = rows.Count,
            ["rejectedBoundary"] = rejectedBoundary,
            ["note"] = "仅检测有效成像区内的暗斑候选；小于分析分辨率、过宽或过浅的污斑及排除边缘可能漏检；不判定灰尘成因或产品合格。",
        };
        if (!image.IsFullImage)
        {
            summary["originX"] = image.X;
            summary["originY"] = image.Y;
        }
        artifacts.Add(new AlgorithmStructuredDataArtifact("dust-analysis", "colorvision.dust-detection/v1", AlgorithmJson.ToElement(summary)));
    }

    private static unsafe void AccumulateDustScore(Mat image, Mat background, Mat score, CancellationToken token)
    {
        const float minimumBackground = 1e-6f;
        int width = score.Cols, height = score.Rows;
        byte* imageData = (byte*)image.Data, backgroundData = (byte*)background.Data, scoreData = (byte*)score.Data;
        long imageStride = image.Step(), backgroundStride = background.Step(), scoreStride = score.Step();
        var minimum = Vector256.Create(minimumBackground);
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            float* samples = (float*)(imageData + y * imageStride);
            float* smooth = (float*)(backgroundData + y * backgroundStride);
            float* destination = (float*)(scoreData + y * scoreStride);
            int x = 0;
            if (Vector256.IsHardwareAccelerated)
            {
                for (; x <= width - Vector256<float>.Count; x += Vector256<float>.Count)
                {
                    var localBackground = Vector256.Load(smooth + x);
                    var localContrast = (localBackground - Vector256.Load(samples + x)) / Vector256.Max(localBackground, minimum);
                    Vector256.Max(Vector256.Load(destination + x), localContrast).Store(destination + x);
                }
            }
            for (; x < width; x++)
            {
                float localBackground = smooth[x];
                float localContrast = (localBackground - samples[x]) / MathF.Max(localBackground, minimumBackground);
                destination[x] = MathF.Max(destination[x], localContrast);
            }
        }
        GC.KeepAlive(image);
        GC.KeepAlive(background);
        GC.KeepAlive(score);
    }

    private static Mat PrepareDustAnalysisMask(Mat source, Size analysisSize, Mat smoothed, DustDetectionParameters p,
        CancellationToken token, out double foregroundThreshold, out byte[] maskData)
    {
        using Mat signal = new();
        using (Mat? resized = source.Cols == analysisSize.Width && source.Rows == analysisSize.Height ? null : new Mat())
        {
            if (resized != null)
                Cv2.Resize(source, resized, analysisSize, interpolation: InterpolationFlags.Area);
            token.ThrowIfCancellationRequested();
            Mat analysisSource = resized ?? source;
            using Mat? channel = source.Channels() == 1 ? null : new Mat();
            if (channel != null) Cv2.ExtractChannel(analysisSource, channel, p.Channel);
            long channelBytes = source.ElemSize1();
            // Own the selected raster before any filtering. A submatrix must not supply pixels outside the ROI.
            (channel ?? analysisSource).ConvertTo(signal, MatType.CV_32FC1, channelBytes == 1 ? 1.0 / 255 : channelBytes == 2 ? 1.0 / 65535 : 1);
        }

        if (p.DecodeExponent != 1) Cv2.Pow(signal, p.DecodeExponent, signal);
        Cv2.GaussianBlur(signal, smoothed, new Size(0, 0), 0.8, borderType: BorderTypes.Reflect101);
        return BuildDustAnalysisMask(signal, p, token, out foregroundThreshold, out maskData);
    }

    private static unsafe Mat BuildDustAnalysisMask(Mat signal, DustDetectionParameters p, CancellationToken token, out double threshold, out byte[] maskData)
    {
        int height = signal.Rows, width = signal.Cols;
        Point[][] contours;
        using (Mat foreground = new())
        {
            using (Mat blurred = new())
            {
                Cv2.GaussianBlur(signal, blurred, new Size(0, 0), 3, borderType: BorderTypes.Reflect101);
                const int sampleStep = 8;
                var samples = new float[((height + sampleStep - 1) / sampleStep) * ((width + sampleStep - 1) / sampleStep)];
                int sampleIndex = 0;
                for (int y = 0; y < height; y += sampleStep)
                {
                    token.ThrowIfCancellationRequested();
                    var row = new ReadOnlySpan<float>((void*)blurred.Ptr(y), width);
                    for (int x = 0; x < width; x += sampleStep) samples[sampleIndex++] = row[x];
                }
                Array.Sort(samples);
                double reference = samples[(int)((samples.Length - 1) * 0.95)];
                if (reference < 1e-6) throw new MeasurementException("no_illuminated_region", "图像没有足够的成像信号。");
                threshold = reference * p.ForegroundPercent / 100;
                // Threshold on a float Mat rounds its threshold to float and uses a strict comparison.
                Cv2.Compare(blurred, (float)threshold, foreground, CmpTypes.GT);
            }
            Cv2.FindContours(foreground, out contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        }
        if (contours.Length == 0) throw new MeasurementException("no_illuminated_region", "未找到成像区域。");
        Point[] largest = contours.MaxBy(c => Cv2.ContourArea(c))!;
        Rect bounds = Cv2.BoundingRect(largest);
        // The distance transform uses a 5x5 neighborhood. Keep those zero pixels
        // around the cropped contour, including at the physical image edges.
        const int padding = 2;
        using Mat filled = new(bounds.Height + 2 * padding, bounds.Width + 2 * padding, MatType.CV_8UC1, Scalar.All(0));
        Cv2.DrawContours(filled, new[] { largest }, -1, Scalar.All(255), -1,
            offset: new Point(padding - bounds.X, padding - bounds.Y));
        using Mat distance = new();
        Cv2.DistanceTransform(filled, distance, DistanceTypes.L2, DistanceTransformMasks.Mask5);
        using Mat interior = new(distance, new Rect(padding, padding, bounds.Width, bounds.Height));
        maskData = new byte[checked(width * height)];
        Mat mask = Mat.FromPixelData(height, width, MatType.CV_8UC1, maskData, width);
        try
        {
            using Mat target = new(mask, bounds);
            Cv2.Compare(interior, p.BorderMargin, target, CmpTypes.GT);
            return mask;
        }
        catch { mask.Dispose(); throw; }
    }
}
