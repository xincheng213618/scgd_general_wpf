using ColorVision.Engine.Services.Devices.Camera.Templates.AutoFocus;
using ColorVision.Engine.Services.PhyCameras.Configs;
using cvColorVision;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

internal abstract record LocalFocusSettings(EvaFunc Evaluation, int Minimum, int Maximum, int Timeout)
{
    internal bool UseHardwareFocusRoiTest { get; init; }
    internal abstract void Validate();

    internal int Remaining(long elapsedMilliseconds, CancellationToken token, string operation = "搜索")
    {
        token.ThrowIfCancellationRequested();
        long remaining = Timeout - elapsedMilliseconds;
        if (remaining <= 0)
        {
            if (this is VidRangeFocusPlan)
                throw new TimeoutException($"VID 区间自动聚焦已达到总超时 {Timeout} ms（{operation}），请增加总超时或缩小 VID 区间。");
            throw new TimeoutException($"本地自动对焦已达到模板总超时 {Timeout} ms（{operation}），已停止后续移动和取图。请增加自动对焦模板的超时或缩小搜索范围。");
        }
        return (int)Math.Min(remaining, int.MaxValue);
    }
}

internal sealed record LocalAutoFocusSettings(EvaFunc Evaluation, FindFuncModel Method, int Minimum, int Maximum,
    int InitialStep, double FineStep, double Reduction, int StopStep, double MinimumScore, int Timeout)
    : LocalFocusSettings(Evaluation, Minimum, Maximum, Timeout)
{
    internal bool FineOnly { get; init; }
    internal bool UseMotorReadbackForVid { get; init; } = true;
    internal bool UseUniqueAutoFocusPosition { get; init; }
    internal FocusFitMode FitMode { get; init; } = FocusFitMode.FullRangeQuadratic;
    internal const double DefaultFitScoreTolerancePercent = 1;
    internal double FitScoreTolerancePercent { get; init; } = DefaultFitScoreTolerancePercent;
    internal int? MaxDiffStepOverride { get; init; }
    internal double MaxDiffStep => MaxDiffStepOverride ?? FineStep * Reduction;
    internal int MicroInitialStep => (int)Math.Clamp(Math.Floor(FineStep * Reduction), StopStep, InitialStep - 1d);

    // In FindMaxSearch, 0 disables early stopping. Otherwise the coarse scan ends once the peak is bracketed:
    // an earlier sample and EarlyStopCount consecutive later samples score below EarlyStopRatio × peak.
    internal double EarlyStopRatio { get; init; }
    internal int EarlyStopCount { get; init; } = 2;

    internal static LocalAutoFocusSettings FromTemplate(AutoFocusParam template, MotorConfig motor) =>
        LocalAutoFocusParameters.FromTemplate(template).Build(motor);

    internal LocalAutoFocusSettings WithCameraPreferences(DisplayCameraConfig display) => this with
    {
        UseMotorReadbackForVid = display.UseMotorReadbackForVid,
        UseUniqueAutoFocusPosition = display.UseUniqueAutoFocusPosition,
        FitMode = display.FocusFitMode,
        FitScoreTolerancePercent = display.FitScoreTolerancePercent
    };

    internal static bool IsValidFitTolerance(double percent) => percent is >= 0 and <= 100;

    internal override void Validate()
    {
        if (!Enum.IsDefined(Evaluation) || !Enum.IsDefined(Method)) throw new ArgumentException("自动对焦评价算法或搜索方式无效。");
        if (Minimum >= Maximum)
            throw new ArgumentException("自动对焦范围下限必须小于上限。");
        if (StopStep < 1 || InitialStep <= StopStep || InitialStep > (long)Maximum - Minimum)
            throw new ArgumentException("自动对焦初始步长必须大于停止步长且不超过搜索范围，停止步长至少为 1。");
        if (!double.IsFinite(FineStep) || FineStep < 1 || FineStep > (long)Maximum - Minimum
            || !double.IsFinite(Reduction) || Reduction <= 0 || Reduction >= 1)
            throw new ArgumentException("自动对焦摆动步长须在搜索范围内，缩减系数必须大于 0 且小于 1。");
        if (!double.IsFinite(MinimumScore) || MinimumScore < 0 || Timeout <= 0)
            throw new ArgumentException("自动对焦最低评价值必须为非负有限值，超时必须大于 0。");
        if (Method == FindFuncModel.FindMaxDiff && MaxDiffStepOverride is int step && (step < 1 || step > (long)Maximum - Minimum))
            throw new ArgumentException(EngineLocalization.Get("Focus_Edit_InvalidFine"));
        if (Method == FindFuncModel.FindMaxDiff && !FineOnly)
        {
            if (!Enum.IsDefined(FitMode)) throw new ArgumentException(EngineLocalization.Get("Focus_Edit_InvalidFitMode"));
            if (!IsValidFitTolerance(FitScoreTolerancePercent))
                throw new ArgumentException(EngineLocalization.Get("Focus_Edit_InvalidFitTolerance"));
        }
        if (!double.IsFinite(EarlyStopRatio) || EarlyStopRatio < 0 || EarlyStopRatio >= 1 || EarlyStopCount < 1)
            throw new ArgumentException("粗扫提前停止比例须在 0（关闭）到 1 之间，连续低点数至少为 1。");
    }
}

internal sealed record LocalFocusVerification(int Position, double PredictedScore, double MeasuredScore,
    int ScanBestPosition, double ScanBestScore);

internal enum FocusBoundary { None, Lower, Upper }

internal sealed record LocalAutoFocusResult(int Position, double Score, int Samples, long TotalTime)
{
    internal FocusBoundary Boundary { get; init; }
    internal LocalFocusVerification? Verification { get; init; }
    internal int? ActualPosition { get; init; }
    internal int MotorPosition => ActualPosition ?? Position;
    // Keep the measured curve, selected target and drive readback independent of the VID output.
    internal int? VidPointOverride { get; init; }
    internal int ResultPosition => VidPointOverride ?? MotorPosition;
    internal double? VidPosition { get; init; }
}

// Each delegate returns only after its native call finishes. Cancellation/deadline checks
// never abandon an in-flight device call or release its camera/motor handles early.
internal static class LocalAutoFocusSearch
{
    internal static LocalAutoFocusResult Run(LocalAutoFocusSettings settings, Func<int, int, double> sample,
        Action<int, int> move, CancellationToken token = default, Func<long>? elapsedMilliseconds = null, int? initialPosition = null)
    {
        settings.Validate();
        var watch = Stopwatch.StartNew();
        Func<long> elapsed = elapsedMilliseconds ?? (() => watch.ElapsedMilliseconds);
        int Remaining() => settings.Remaining(elapsed(), token);

        int bestPosition = settings.Minimum, samples = 0;
        int? motorPosition = initialPosition;
        double bestScore = double.NegativeInfinity;
        LocalFocusVerification? verification = null;
        double AcquireSample(int position, int remaining)
        {
            double score = sample(position, remaining);
            motorPosition = position;
            Remaining();
            if (!double.IsFinite(score)) throw new InvalidOperationException("自动对焦返回了无效清晰度评价值。");
            samples++;
            return score;
        }

        var measured = new SortedDictionary<int, double>();
        double Sample(int position)
        {
            position = Math.Clamp(position, settings.Minimum, settings.Maximum);
            int remaining = Remaining();
            if (measured.TryGetValue(position, out double previous)) return previous;
            double score = AcquireSample(position, remaining);
            measured[position] = score;
            if (score > bestScore) { bestScore = score; bestPosition = position; }
            return score;
        }
        int? InterpolatedPeak()
        {
            var points = measured.ToArray();
            int peak = Array.FindIndex(points, point => point.Key == bestPosition);
            if (peak <= 0 || peak + 1 >= points.Length) return null;
            double left = (long)points[peak - 1].Key - bestPosition, right = (long)points[peak + 1].Key - bestPosition;
            double slopeLeft = (points[peak - 1].Value - bestScore) / left;
            double slopeRight = (points[peak + 1].Value - bestScore) / right;
            double a = (slopeRight - slopeLeft) / (right - left), b = slopeLeft - a * left;
            double offset = -b / (2 * a);
            return a < 0 && double.IsFinite(offset) && offset >= left && offset <= right
                ? (int)Math.Clamp(Math.Round(bestPosition + offset), settings.Minimum, settings.Maximum) : null;
        }
        bool ConfirmInterpolatedPeak(int minimum, int maximum)
        {
            int? candidate = InterpolatedPeak();
            if (!candidate.HasValue) return false;
            double previousBest = bestScore;
            double score = Sample(candidate.Value);
            if (score < previousBest || bestPosition != candidate.Value) return false;
            int left = (int)Math.Max(minimum, (long)candidate.Value - settings.StopStep);
            int right = (int)Math.Min(maximum, (long)candidate.Value + settings.StopStep);
            double leftScore = Sample(left), rightScore = Sample(right);
            return score > leftScore && score > rightScore;
        }
        // The grid is fixed by minimum and step; only the visiting order starts from the end nearer the motor.
        void Scan(int minimum, int maximum, int step, bool coarse)
        {
            long span = (long)maximum - minimum;
            long lastIndex = (span + step - 1) / step;
            bool reverse = motorPosition is int current && Math.Abs((long)maximum - current) < Math.Abs((long)current - minimum);
            bool earlyStop = coarse && settings.EarlyStopRatio > 0;
            double peak = double.NegativeInfinity, lowest = double.PositiveInfinity, lowestBeforePeak = double.PositiveInfinity;
            int falling = 0;
            for (long offset = 0; offset <= lastIndex; offset++)
            {
                long index = reverse ? lastIndex - offset : offset;
                int position = index == lastIndex ? maximum : (int)(minimum + index * step);
                double score = Sample(position);
                if (!earlyStop) continue;
                if (score > peak)
                {
                    lowestBeforePeak = lowest;
                    peak = score;
                    falling = 0;
                }
                else falling = score < settings.EarlyStopRatio * peak ? falling + 1 : 0;
                lowest = Math.Min(lowest, score);
                if (falling >= settings.EarlyStopCount && peak > settings.MinimumScore && lowestBeforePeak < settings.EarlyStopRatio * peak) break;
            }
        }

        List<(int Position, double Score)> ScanLegacy(int minimum, int maximum, double step, int? includePosition = null)
        {
            var points = new List<(int Position, double Score)>();
            for (long position = minimum; position <= maximum;)
            {
                points.Add(((int)position, AcquireSample((int)position, Remaining())));
                long next = Math.Max(position + 1, (long)(position + step));
                // Insert an off-grid coarse peak in forward order without shifting later fine samples.
                if (includePosition is int extra && position < extra && extra < next)
                    points.Add((extra, AcquireSample(extra, Remaining())));
                position = next;
            }
            return points;
        }

        // Only the full search range (or the micro-focus neighborhood) limits the final target.
        int searchMinimum = settings.Minimum, searchMaximum = settings.Maximum;
        void ClimbNearby(int start)
        {
            searchMinimum = (int)Math.Max(settings.Minimum, (long)start - settings.InitialStep);
            searchMaximum = (int)Math.Min(settings.Maximum, (long)start + settings.InitialStep);
            int step = settings.MicroInitialStep;
            int direction = 1;
            Sample(start);
            while (true)
            {
                int center = bestPosition;
                Sample((int)Math.Clamp((long)center + direction * (long)step, searchMinimum, searchMaximum));
                if (bestPosition != center) continue;

                Sample((int)Math.Clamp((long)center - direction * (long)step, searchMinimum, searchMaximum));
                if (bestPosition != center)
                {
                    direction = -direction;
                    continue;
                }

                if (ConfirmInterpolatedPeak(searchMinimum, searchMaximum) || step == settings.StopStep) break;
                step = Math.Max(settings.StopStep, Math.Min(step - 1, (int)Math.Floor(step * settings.Reduction)));
            }
        }

        if (settings.FineOnly)
        {
            if (initialPosition is not int current || current < settings.Minimum || current > settings.Maximum)
                throw new InvalidOperationException(EngineLocalization.Get("CameraPanel_FineFocusOutsideRange"));
            ClimbNearby(current);
        }
        else if (settings.Method == FindFuncModel.FindMaxDiff)
        {
            // Coarse scores only locate the fine scan. Start a fresh comparison in the second stage.
            var coarse = ScanLegacy(settings.Minimum, settings.Maximum, settings.InitialStep);
            int center = coarse.MaxBy(point => point.Score).Position;
            int minimum = (int)Math.Max(settings.Minimum, (long)center - settings.InitialStep);
            int maximum = (int)Math.Min(settings.Maximum, (long)center + settings.InitialStep);
            var fine = ScanLegacy(minimum, maximum, settings.MaxDiffStep, center);
            var scanBest = fine.MaxBy(point => point.Score);
            (bestPosition, bestScore) = scanBest;

            if (FitFinePeak(fine, scanBest, minimum, maximum, settings) is { } fitted)
            {
                // Always capture a new frame, even when a scan already visited the fitted position.
                double score = AcquireSample(fitted.Position, Remaining());
                verification = new(fitted.Position, fitted.Score, score, bestPosition, bestScore);
                // Zero keeps the original strict comparison, including ties.
                double tolerance = settings.FitScoreTolerancePercent;
                if (score > bestScore || (tolerance > 0 && score > settings.MinimumScore && score >= bestScore * (1 - tolerance / 100)))
                    (bestPosition, bestScore) = (fitted.Position, score);
            }
        }
        else if (settings.Method == FindFuncModel.FindDichotomy)
        {
            int current = Math.Clamp(initialPosition ?? settings.Minimum, settings.Minimum, settings.Maximum);
            int direction = current == settings.Maximum ? -1 : 1, step = settings.InitialStep;
            double currentScore = Sample(current);
            while (step > settings.StopStep)
            {
                int next = (int)Math.Clamp((long)current + direction * (long)step, settings.Minimum, settings.Maximum);
                if (next == current) { direction = -direction; step = Math.Max(settings.StopStep, step / 2); continue; }
                double score = Sample(next);
                if (score > currentScore) { current = next; currentScore = score; }
                else { direction = -direction; step = Math.Max(settings.StopStep, step / 2); }
            }
        }
        else
        {
            int minimum = settings.Minimum, maximum = settings.Maximum, step = settings.InitialStep;
            double fineStep = settings.FineStep;
            for (bool coarse = true; ; coarse = false)
            {
                Scan(minimum, maximum, step, coarse);
                if (step <= settings.StopStep) break;
                minimum = (int)Math.Max(settings.Minimum, (long)bestPosition - step);
                maximum = (int)Math.Min(settings.Maximum, (long)bestPosition + step);
                step = Math.Max(settings.StopStep, Math.Min(step - 1, (int)Math.Max(1, Math.Floor(fineStep * settings.Reduction))));
                fineStep *= settings.Reduction;
            }
        }
        if (bestScore <= settings.MinimumScore) throw new InvalidOperationException($"自动对焦未达到最低评价值 {settings.MinimumScore}，最高评价值为 {bestScore}。");
        // A winning verification or the last fine sample has already positioned the motor.
        if (settings.FineOnly || settings.Method != FindFuncModel.FindMaxDiff || motorPosition != bestPosition)
            move(bestPosition, Remaining());
        Remaining();
        return new(bestPosition, bestScore, samples, elapsed())
        {
            Verification = verification,
            Boundary = bestPosition == searchMinimum ? FocusBoundary.Lower
                : bestPosition == searchMaximum ? FocusBoundary.Upper : FocusBoundary.None
        };
    }

    private static (int Position, double Score)? FitFinePeak(List<(int Position, double Score)> points,
        (int Position, double Score) scanBest, int fineMinimum, int fineMaximum, LocalAutoFocusSettings settings)
    {
        if (points.Count < 3) return null;

        // The original fit may extrapolate within the full search range. A local fit must
        // have two samples on either side and keep the vertex between the nearest neighbors.
        int lower = settings.Minimum, upper = settings.Maximum;
        if (settings.FitMode == FocusFitMode.LocalFivePointQuadratic)
        {
            int peakIndex = points.IndexOf(scanBest);
            if (peakIndex < 2 || peakIndex + 2 >= points.Count) return null;
            points = points.GetRange(peakIndex - 2, 5);
            fineMinimum = points[0].Position;
            fineMaximum = points[4].Position;
            lower = points[1].Position;
            upper = points[3].Position;
        }

        return FocusPeakFit.Quadratic(points, fineMinimum, fineMaximum, lower, upper);
    }
}

internal static class FocusPeakFit
{
    internal static (int Position, double Score)? Quadratic(IReadOnlyList<(int Position, double Score)> points,
        int fineMinimum, int fineMaximum, int lower, int upper)
    {
        // Center and scale the coordinate before solving the same quadratic least-squares fit as the native code.
        double scale = ((long)fineMaximum - fineMinimum) / 2d;
        double center = fineMinimum + scale;
        double scoreOrigin = points[0].Score;
        var matrix = new double[points.Count, 3];
        var values = new double[points.Count, 1];
        for (int index = 0; index < points.Count; index++)
        {
            var (position, score) = points[index];
            double x = (position - center) / scale;
            matrix[index, 0] = 1;
            matrix[index, 1] = x;
            matrix[index, 2] = x * x;
            values[index, 0] = score - scoreOrigin;
        }

        using var design = Mat.FromArray(matrix);
        using var input = Mat.FromArray(values);
        using var coefficients = new Mat();
        if (!Cv2.Solve(design, input, coefficients, DecompTypes.QR)) return null;
        double linear = coefficients.At<double>(1, 0);
        double quadratic = coefficients.At<double>(2, 0);
        if (!(quadratic < 0)) return null;

        double peak = center - linear / (2 * quadratic) * scale;
        if (!(peak >= lower && peak <= upper)) return null;

        int target = (int)peak;
        double offset = (target - center) / scale;
        double fittedScore = scoreOrigin + coefficients.At<double>(0, 0) + offset * (linear + offset * quadratic);
        return double.IsFinite(fittedScore) ? (target, fittedScore) : null;
    }
}
