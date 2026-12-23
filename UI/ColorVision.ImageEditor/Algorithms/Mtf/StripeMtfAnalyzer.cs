using ColorVision.Algorithms;
using ColorVision.Core;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.ImageEditor.Algorithms.Mtf;

internal readonly record struct StripePeriod(int Start, int End, int Peak, int Valley, double Contrast);
internal abstract record StripeMtfTrace(double Contrast);
internal sealed record StripeProfile(double Contrast, bool AlongY, double[] Levels, double Threshold, StripePeriod[] Periods) : StripeMtfTrace(Contrast);
internal sealed record StripeHistogram(double Contrast, double FirstLevel, double Step, int[] Counts, double Low, double High, int TakenPerTail) : StripeMtfTrace(Contrast);

/// <summary>ROI-only stripe contrast analysis. Borrows input pixels; never normalizes, resizes or modifies measurement pixels.</summary>
public static class StripeMtfAnalyzer
{
    public const string FormulaVersion = "StripeMtf.TrimmedHistogram/1";
    public static string GetFormulaVersion(StripeMtfMethod method) =>
        method == StripeMtfMethod.PeriodProfile ? "StripeMtf.PeriodProfile/1" : FormulaVersion;

    private static readonly SemaphoreSlim RegionParallelism = new(1, 1);

    public static JObject Calculate(HImage image, StripeMtfParameters options, IReadOnlyList<MtfRoi> regions) =>
        Calculate(image, options, regions, ColorConversionCodes.BGR2GRAY);

    internal static JObject Calculate(HImage image, StripeMtfParameters options, IReadOnlyList<MtfRoi> regions, ColorConversionCodes grayConversion)
    {
        using Mat source = BorrowSource(image);
        return Calculate(source, options, regions, grayConversion);
    }

    /// <summary>Only explicitly calibrated Y planes can enter the floating-point path.</summary>
    public static JObject CalculateLuminance(AlgorithmInput input, StripeMtfParameters options, IReadOnlyList<MtfRoi> regions)
    {
        using var source = BorrowLuminance(input);
        return Calculate(source.Mat, options, regions, ColorConversionCodes.BGR2GRAY);
    }

    private static AlgorithmImageMatLease BorrowLuminance(AlgorithmInput input)
    {
        if (input.ColorSpace != AlgorithmInput.CieLuminance || input.Image.Format != AlgorithmImageFormat.Gray32Float)
            throw new ArgumentException("MTF 校正亮度输入需要单平面 32 位浮点 CIE Y。");
        return AlgorithmImageInterop.BorrowReadOnly(input.Image);
    }

    private static JObject Calculate(Mat source, StripeMtfParameters options, IReadOnlyList<MtfRoi> regions, ColorConversionCodes grayConversion)
    {
        options = StripeMtfParameters.FromJson(options.ToJson().ToString());
        ValidateRegions(regions, source.Cols, source.Rows);
        int depth = source.ElemSize1() * 8;
        JArray rectangles = new(), groups = new();
        int workers = options.IsFourPart && depth == 16 && regions.Count >= 4
            && regions.All(region => (long)region.w * region.h <= 1_048_576)
            && regions.Sum(region => (long)region.w * region.h) >= 786_432
            ? Math.Min(2, Math.Min(Environment.ProcessorCount, Cv2.GetNumThreads()))
            : 1;
        if (workers > 1 && RegionParallelism.Wait(0))
        {
            try
            {
                MtfRoi[] work = regions.ToArray();
                RegionBatch[] batches = new RegionBatch[workers];
                Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, worker =>
                {
                    RegionBatch batch = new();
                    batches[worker] = batch;
                    int first = work.Length * worker / workers, end = work.Length * (worker + 1) / workers;
                    try
                    {
                        using RegionScratch scratch = new(depth, options);
                        for (int index = first; index < end; index++)
                            CalculateRegion(source, grayConversion, work[index], options, scratch, batch.Rectangles, batch.Groups);
                    }
                    catch (Exception error)
                    {
                        batch.Failure = ExceptionDispatchInfo.Capture(error);
                    }
                });
                // Each worker processes a contiguous range in order, including
                // failures. Append those ranges in the original requested order.
                foreach (RegionBatch batch in batches)
                {
                    batch.Failure?.Throw();
                    foreach (JToken rectangle in batch.Rectangles) rectangles.Add(rectangle);
                    foreach (JToken group in batch.Groups) groups.Add(group);
                }
            }
            finally { RegionParallelism.Release(); }
        }
        else
        {
            using RegionScratch scratch = new(depth, options);
            foreach (MtfRoi region in regions)
                CalculateRegion(source, grayConversion, region, options, scratch, rectangles, groups);
        }
        JObject result = new() { ["resultType"] = (int)options.Pattern, ["result"] = rectangles };
        if (options.IsFourPart) result["resultChild"] = groups;
        return result;
    }

    private sealed class RegionBatch
    {
        public List<JToken> Rectangles { get; } = new();
        public List<JToken> Groups { get; } = new();
        public ExceptionDispatchInfo? Failure { get; set; }
    }

    private static Mat BorrowSource(HImage image)
    {
        if (image.pData == IntPtr.Zero || image.depth is not (8 or 16) || image.channels is not (1 or 3)
            || image.stride < checked(image.cols * image.channels * (image.depth / 8)))
            throw new ArgumentException("MTF 需要 8/16 位、1/3 通道原始图像，不接受伪彩色或浮点显示图。");
        return Mat.FromPixelData(image.rows, image.cols, MatType.MakeType(image.depth == 8 ? 0 : 2, image.channels), image.pData, image.stride);
    }

    private static Mat GrayRegion(Mat source, MtfRoi region, ColorConversionCodes grayConversion)
    {
        Rect bounds = new(region.x, region.y, region.w, region.h);
        if (source.Channels() == 1) return new Mat(source, bounds);
        using Mat input = new(source, bounds);
        var gray = new Mat();
        try
        {
            Cv2.CvtColor(input, gray, grayConversion);
            return gray;
        }
        catch { gray.Dispose(); throw; }
    }

    // The result rectangle is already a measurement ROI, even for a four-part target.
    internal static StripeMtfTrace Inspect(HImage image, MtfRoi region, StripeMtfParameters options, ColorConversionCodes grayConversion)
    {
        options.Validate();
        ValidateRegions([region], image.cols, image.rows);
        using Mat source = BorrowSource(image);
        using Mat sample = GrayRegion(source, region, grayConversion);
        MeasureSample(sample, region.name, options, options.Method == StripeMtfMethod.PeriodProfile ? [] : new int[image.depth == 8 ? 256 : 65536],
            capture: true, out var trace);
        return trace!;
    }

    internal static StripeMtfTrace InspectLuminance(AlgorithmInput input, MtfRoi region, StripeMtfParameters options)
    {
        options.Validate();
        ValidateRegions([region], input.Image.Width, input.Image.Height);
        using var source = BorrowLuminance(input);
        using var sample = new Mat(source.Mat, new Rect(region.x, region.y, region.w, region.h));
        CheckLuminance(sample);
        MeasureSample(sample, region.name, options, [], capture: true, out var trace);
        return trace!;
    }

    private static void CheckLuminance(Mat sample)
    {
        if (!Cv2.CheckRange(sample, quiet: true)) throw new InvalidOperationException("MTF 测量范围内存在非有限的校正亮度 Y。");
    }

    private static void CalculateRegion(Mat source, ColorConversionCodes grayConversion, MtfRoi region, StripeMtfParameters options, RegionScratch scratch,
        ICollection<JToken> rectangles, ICollection<JToken> groups)
    {
        using Mat measurement = GrayRegion(source, region, grayConversion);
        if (measurement.Depth() == MatType.CV_32F) CheckLuminance(measurement);
        Rect[] localRects = options.IsFourPart ? Locate(measurement, options, scratch.Clahe!, scratch.Kernel!) : [new(0, 0, region.w, region.h)];
        JArray children = new();
        double[] values = new double[localRects.Length];
        for (int id = 0; id < localRects.Length; id++)
        {
            Rect rect = localRects[id];
            if (rect.X < 0 || rect.Y < 0 || (long)rect.X + rect.Width > region.w || (long)rect.Y + rect.Height > region.h)
                throw new InvalidOperationException($"MTF 小框超出搜索区域：{region.name}。请调整搜索框或四部参数。");
            using Mat sample = new(measurement, rect);
            string name = options.Method == StripeMtfMethod.PeriodProfile && options.IsFourPart ? $"{region.name} [{id}]" : region.name;
            double contrast = MeasureSample(sample, name, options, scratch.Histogram, capture: false, out _);
            values[id] = contrast * (options.PercentageDisplay ? 100 : 1);
            JObject item = new() { ["name"] = region.name, ["x"] = region.x + rect.X, ["y"] = region.y + rect.Y,
                ["w"] = rect.Width, ["h"] = rect.Height, ["mtfValue"] = values[id] };
            if (options.IsFourPart) item["id"] = id;
            rectangles.Add(item);
            JObject child = (JObject)item.DeepClone(); child.Remove("name"); children.Add(child);
        }
        if (!options.IsFourPart) return;

        int horizontal = options.FirstIsHorizontal ? 0 : 1, vertical = 1 - horizontal;
        groups.Add(new JObject { ["name"] = region.name, ["childRects"] = children,
            ["horizontalAverage"] = (values[horizontal] + values[horizontal + 2]) / 2,
            ["verticalAverage"] = (values[vertical] + values[vertical + 2]) / 2, ["Average"] = values.Average() });
    }

    private sealed class RegionScratch : IDisposable
    {
        public int[] Histogram { get; }
        public CLAHE? Clahe { get; }
        public Mat? Kernel { get; }

        public RegionScratch(int depth, StripeMtfParameters options)
        {
            Histogram = options.Method == StripeMtfMethod.PeriodProfile || depth == 32 ? [] : ArrayPool<int>.Shared.Rent(depth == 8 ? 256 : 65536);
            try
            {
                if (options.IsFourPart)
                {
                    Clahe = Cv2.CreateCLAHE(2, new Size(8, 8));
                    Kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(15, 15));
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Kernel?.Dispose();
            Clahe?.Dispose();
            if (Histogram.Length > 0) ArrayPool<int>.Shared.Return(Histogram);
        }
    }

    public static void ValidateRegions(IReadOnlyList<MtfRoi> regions, int width, int height)
    {
        if (width <= 0 || height <= 0 || regions.Count < 1) throw new ArgumentException("MTF 需要至少一个测量区域及有效图像尺寸。");
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (MtfRoi r in regions)
            if (r == null || string.IsNullOrWhiteSpace(r.name) || !names.Add(r.name) || r.x < 0 || r.y < 0 || r.w <= 0 || r.h <= 0
                || (long)r.x + r.w > width || (long)r.y + r.h > height || (long)r.w * r.h > int.MaxValue)
                throw new ArgumentException("MTF 区域名称须非空且唯一，矩形须完全在图内，像素数不得超过 Int32 范围。");
    }

    private static Rect[] Locate(Mat gray, StripeMtfParameters options, CLAHE clahe, Mat kernel)
    {
        // Smooth only the locator. Contrast always uses the original gray pixels.
        using Mat locator = new(), enhanced = new(), mask = new(), binary = new(), closed = new();
        if (gray.Depth() == MatType.CV_32F)
        {
            // CLAHE and Otsu need integer codes. Scale only the locator, never the measured Y.
            Cv2.MinMaxLoc(gray, out _, out double peak);
            if (peak <= 0) throw new InvalidOperationException("MTF 搜索范围没有正亮度。");
            using Mat codes = new();
            gray.ConvertTo(codes, MatType.CV_16U, ushort.MaxValue / peak);
            Cv2.GaussianBlur(codes, locator, new Size(5, 5), 0, 0, BorderTypes.Reflect101 | BorderTypes.Isolated);
        }
        else Cv2.GaussianBlur(gray, locator, new Size(5, 5), 0, 0, BorderTypes.Reflect101 | BorderTypes.Isolated);
        Size imageSize = gray.Size();
        Point[]? FindTarget()
        {
            mask.ConvertTo(binary, MatType.CV_8U);
            Cv2.MorphologyEx(binary, closed, MorphTypes.Close, kernel);
            Cv2.FindContours(closed, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            return contours.Where(c => Cv2.ContourArea(c) >= options.MinimumArea && CanSampleCompletePattern(c, imageSize, options))
                .OrderByDescending(c => Cv2.ContourArea(c)).FirstOrDefault();
        }

        Point[]? target = null;
        if (gray.Depth() != MatType.CV_8U || options.Threshold <= 255)
        {
            clahe.Apply(locator, enhanced);
            Cv2.Threshold(enhanced, mask, options.Threshold, 255, ThresholdTypes.Binary);
            target = FindTarget();
        }
        if (target == null)
        {
            // A fixed threshold may miss dim signals, while CLAHE can amplify background into a border-connected halo.
            // Estimate a threshold on unenhanced pixels; this also handles an 8-bit input with the 16-bit default settings.
            Cv2.Threshold(locator, mask, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
            target = FindTarget();
        }
        if (target == null) throw new InvalidOperationException("未定位到完整四部条纹图案。请框住一整组图案，并在四周留出少量边距。");
        Moments moments = Cv2.Moments(target);
        if (moments.M00 <= 0) throw new InvalidOperationException("四部条纹定位区域退化。");
        double cx = moments.M10 / moments.M00 + options.OffsetX, cy = moments.M01 / moments.M00 + options.OffsetY;
        double distance = options.DistanceToRect / Math.Sqrt(2);
        return new[] { (-1, -1), (1, -1), (1, 1), (-1, 1) }.Select(sign =>
            new Rect(checked((int)(cx + sign.Item1 * distance - options.RectWidth / 2.0)),
                checked((int)(cy + sign.Item2 * distance - options.RectHeight / 2.0)), options.RectWidth, options.RectHeight)).ToArray();
    }

    private static bool CanSampleCompletePattern(Point[] contour, Size imageSize, StripeMtfParameters options)
    {
        Rect bounds = Cv2.BoundingRect(contour);
        if (bounds.X == 0 || bounds.Y == 0 || bounds.Right >= imageSize.Width || bounds.Bottom >= imageSize.Height) return false;
        Moments moments = Cv2.Moments(contour);
        if (moments.M00 <= 0) return false;
        double cx = moments.M10 / moments.M00 + options.OffsetX, cy = moments.M01 / moments.M00 + options.OffsetY;
        double distance = options.DistanceToRect / Math.Sqrt(2);
        // A single detached quadrant or a small bright fragment must not become a four-part target.
        return cx - distance - options.RectWidth / 2.0 >= bounds.Left && cx + distance + options.RectWidth / 2.0 <= bounds.Right
            && cy - distance - options.RectHeight / 2.0 >= bounds.Top && cy + distance + options.RectHeight / 2.0 <= bounds.Bottom;
    }

    private static double MeasureSample(Mat image, string name, StripeMtfParameters options, int[] histogram, bool capture, out StripeMtfTrace? trace)
    {
        bool luminance = image.Depth() == MatType.CV_32F;
        if (options.Method != StripeMtfMethod.PeriodProfile)
            return luminance ? LuminanceTails(image, options, capture, out trace) : HistogramContrast(image, options, histogram, capture, out trace);

        // H/V labels determine grouping. Project along the bars in each individual ROI.
        using Mat columns = new(), rows = new();
        Cv2.Reduce(image, columns, ReduceDimension.Row, ReduceTypes.Avg, MatType.CV_64F);
        Cv2.Reduce(image, rows, ReduceDimension.Column, ReduceTypes.Avg, MatType.CV_64F);
        Cv2.MeanStdDev(columns, out _, out Scalar columnDeviation);
        Cv2.MeanStdDev(rows, out _, out Scalar rowDeviation);
        Mat profile = columnDeviation.Val0 >= rowDeviation.Val0 ? columns : rows;

        // Only quantize for Otsu segmentation. Use unrounded gray levels for the peaks and valleys.
        using Mat binary = new();
        double origin = 0, scale = 1;
        if (luminance)
        {
            Cv2.MinMaxLoc(profile, out origin, out double peak);
            if (peak > origin) scale = ushort.MaxValue / (peak - origin);
        }
        profile.ConvertTo(binary, luminance ? MatType.CV_16U : image.Type(), scale, -origin * scale);
        double threshold = origin + Cv2.Threshold(binary, binary, 0, 1, ThresholdTypes.Binary | ThresholdTypes.Otsu) / scale;
        if (binary.Depth() != MatType.CV_8U) binary.ConvertTo(binary, MatType.CV_8U);
        ReadOnlySpan<byte> levels = binary.AsSpan<byte>();
        ReadOnlySpan<double> signal = profile.AsSpan<double>();
        List<int> edges = [];
        for (int i = 1; i < levels.Length; i++)
            if (levels[i - 1] == 0 && levels[i] != 0) edges.Add(i);
        if (edges.Count < 3)
            throw new InvalidOperationException($"测量框 {name} 未找到两个完整条纹周期。请框住至少三对清晰的明暗条纹。");

        int count = edges.Count - 1;
        int[] periods = new int[count];
        StripePeriod[]? cycles = capture ? new StripePeriod[count] : null;
        double total = 0;
        for (int i = 0; i < count; i++)
        {
            periods[i] = edges[i + 1] - edges[i];
            ReadOnlySpan<double> cycle = signal.Slice(edges[i], periods[i]);
            double low = cycle[0], high = low;
            foreach (double level in cycle)
            {
                low = Math.Min(low, level);
                high = Math.Max(high, level);
            }
            double contrast = Contrast(low, high);
            total += contrast;
            if (cycles != null)
                cycles[i] = new(edges[i], edges[i + 1], edges[i] + cycle.IndexOf(high), edges[i] + cycle.IndexOf(low), contrast);
        }
        Array.Sort(periods);
        double median = (periods[(count - 1) / 2] + (double)periods[count / 2]) / 2;
        const double spacingTolerance = 0.20;
        if (median - periods[0] > median * spacingTolerance || periods[^1] - median > median * spacingTolerance)
            throw new InvalidOperationException($"测量框 {name} 的条纹间距不均匀。请检查条纹方向和测量框范围。");
        trace = cycles == null ? null : new StripeProfile(total / count, ReferenceEquals(profile, rows), signal.ToArray(), threshold, cycles);
        return total / count;
    }

    private static double Contrast(double low, double high)
    {
        if (high + low <= 0) throw new InvalidOperationException("MTF 区域没有有效亮度信号。");
        return (high - low) / (high + low);
    }

    private static (int Take, int SkipLow, int SkipHigh) TailSizes(int count, StripeMtfParameters options)
    {
        int take = options.Method == StripeMtfMethod.TailMean ? Math.Max(1, (int)(count * options.TailRatio)) : 1;
        int skipLow = (int)(count * options.BlackNoiseRatio), skipHigh = (int)(count * options.WhiteNoiseRatio);
        if (2L * take + skipLow + skipHigh > count) throw new InvalidOperationException("MTF 区域太小，无法取得互不重叠的明暗样本。");
        return (take, skipLow, skipHigh);
    }

    private static double LuminanceTails(Mat image, StripeMtfParameters options, bool capture, out StripeMtfTrace? trace)
    {
        int count = checked(image.Rows * image.Cols);
        var (take, skipLow, skipHigh) = TailSizes(count, options);
        // Sort an owned copy to preserve fractional luminance, including signed dark residuals.
        using var copy = image.Clone();
        var levels = copy.AsSpan<float>();
        levels.Sort();
        double low = 0, high = 0;
        for (int i = 0; i < take; i++)
        {
            low += levels[skipLow + i];
            high += levels[count - 1 - skipHigh - i];
        }
        low /= take;
        high /= take;
        double contrast = Contrast(low, high);
        trace = null;
        if (capture)
        {
            // The binned histogram is purely for display. Neither tail is taken from it.
            double first = levels[0], last = levels[^1];
            int[] counts = new int[first == last ? 1 : 512];
            double step = counts.Length == 1 ? 1 : (last - first) / (counts.Length - 1);
            foreach (float value in levels) counts[(int)Math.Round((value - first) / step)]++;
            trace = new StripeHistogram(contrast, first, step, counts, low, high, take);
        }
        return contrast;
    }

    private static unsafe double HistogramContrast(Mat image, StripeMtfParameters options, int[] histogram, bool capture, out StripeMtfTrace? trace)
    {
        int bins = image.Depth() == MatType.CV_8U ? 256 : 65536;
        Array.Clear(histogram, 0, bins);
        int rows = image.Rows, cols = image.Cols;
        int count = checked(rows * cols);
        // A small 16-bit ROI is cheaper to track directly than to scan all 65,536 bins.
        bool deriveBoundsFromHistogram = bins == 256 || count >= bins;
        int min = bins - 1, max = 0;
        byte* data = (byte*)image.Data;
        long stride = image.Step();
        for (int y = 0; y < rows; y++)
        {
            byte* row = data + y * stride;
            if (bins == 256)
            {
                for (int x = 0; x < cols; x++) histogram[row[x]]++;
            }
            else
            {
                ushort* wideRow = (ushort*)row;
                if (deriveBoundsFromHistogram)
                {
                    for (int x = 0; x < cols; x++) histogram[wideRow[x]]++;
                }
                else
                {
                    for (int x = 0; x < cols; x++)
                    {
                        int value = wideRow[x];
                        histogram[value]++;
                        min = Math.Min(min, value);
                        max = Math.Max(max, value);
                    }
                }
            }
        }
        if (deriveBoundsFromHistogram)
        {
            Span<int> counts = histogram.AsSpan(0, bins);
            min = counts.IndexOfAnyExcept(0);
            max = counts.LastIndexOfAnyExcept(0);
        }
        var (take, skipLow, skipHigh) = TailSizes(count, options);
        double low = TailMean(histogram, min, max, 1, skipLow, take), high = TailMean(histogram, max, min, -1, skipHigh, take);
        double contrast = Contrast(low, high);
        trace = capture ? new StripeHistogram(contrast, min, 1, histogram[min..(max + 1)], low, high, take) : null;
        return contrast;
    }

    private static double TailMean(int[] histogram, int start, int end, int step, int skip, int take)
    {
        long sum = 0; int remaining = take;
        for (int value = start; step > 0 ? value <= end : value >= end; value += step)
        {
            int available = histogram[value];
            int discarded = Math.Min(skip, available); skip -= discarded; available -= discarded;
            int used = Math.Min(remaining, available); sum += (long)value * used; remaining -= used;
            if (remaining == 0) return (double)sum / take;
        }
        throw new InvalidOperationException("MTF 明暗取样不足。");
    }
}
