using ColorVision.Core;
using cvColorVision;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ColorVision.Engine.Services.Devices.Camera.Diagnostics;

internal sealed record FocusScan(int Start, int End, int Step, int Rounds, float Exposure, float Gain, RoiRect Roi)
{
    internal int Points => checked((int)(((long)End - Start) / Step + 1));
    internal int Frames => checked(Points * Rounds);
    internal int LastTarget => checked((int)(Start + (Points - 1L) * Step));

    internal void Validate(int minimum, int maximum)
    {
        if (Start < minimum || End > maximum)
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get("FocusAnalysis_ScanOutside"), Start, End, minimum, maximum));
        if (Start >= End || Step < 1 || (long)End - Start < 4L * Step
            || Rounds is < 2 or > 20 || (((long)End - Start) / Step + 1) * Rounds > 10000)
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get("FocusAnalysis_InvalidRange"), minimum, maximum));
        if (!float.IsFinite(Exposure) || Exposure <= 0 || !float.IsFinite(Gain) || Gain < 0)
            throw new ArgumentException(EngineLocalization.Get("FocusAnalysis_InvalidExposure"));
        if (!Roi.Equals(default(RoiRect)) && (Roi.X < 0 || Roi.Y < 0 || Roi.Width < 3 || Roi.Height < 3))
            throw new ArgumentException(EngineLocalization.Get("FocusAnalysis_InvalidRoi"));
    }
}

internal readonly record struct FocusSample(int Round, int Position, int Readback,
    double Variance, double Tenengrad, double Laplace, double CalResol)
{
    internal double Get(EvaFunc method) => method switch
    {
        EvaFunc.Variance => Variance,
        EvaFunc.Tenengrad => Tenengrad,
        EvaFunc.Laplace => Laplace,
        EvaFunc.CalResol => CalResol,
        _ => throw new ArgumentOutOfRangeException(nameof(method))
    };
}

internal sealed record FocusComparison(EvaFunc Method, double[] Normalized, int Peak, double PeakScore,
    double Readback, int Spread, double Drop, double Noise, double RelativeDrop, string? Warning)
{
    internal double Contrast => Drop <= 0 ? 0 : Noise > 0 ? Drop / Noise : double.PositiveInfinity;
    internal string ContrastText => Warning is "Flat" or "Boundary" ? "—"
        : double.IsInfinity(Contrast) ? EngineLocalization.Get("FocusAnalysis_NoScatter")
        : Contrast.ToString("0.##", CultureInfo.CurrentCulture);
    internal string RelativeDropText => Warning is "Flat" or "Boundary" ? "—"
        : RelativeDrop.ToString(RelativeDrop is > 0 and < 0.0001 ? "0.##E+0%" : "P2", CultureInfo.CurrentCulture);
}

internal sealed record FocusAnalysis(FocusScan Scan, IReadOnlyList<FocusSample> Samples,
    FocusComparison[] Curves, FocusComparison[] Recommendations)
{
    internal string RecommendedMethods => string.Join(" / ", Recommendations.Select(c => c.Method));

    internal string GetVerdict(FocusComparison curve)
    {
        string key = curve.Warning ?? (!Recommendations.Contains(curve) ? "Eligible" : Recommendations.Length > 1 ? "Tied" : "Best");
        return EngineLocalization.Get("FocusAnalysis_" + key);
    }

    internal string RecommendationText
    {
        get
        {
            if (Recommendations.FirstOrDefault() is not { } best) return EngineLocalization.Get("FocusAnalysis_None");
            string summary = string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get("FocusAnalysis_Recommendation"),
                GetVerdict(best), RecommendedMethods, best.Spread, best.ContrastText, best.RelativeDropText);
            // A shared peak is independent of a tie in the ranking. Exclude rejected curves from both claims.
            var eligible = Curves.Where(c => c.Warning == null).ToArray();
            if (eligible.Length < 2) return summary;
            string peaks = eligible.All(c => c.Peak == best.Peak)
                ? string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get("FocusAnalysis_SamePeak"), eligible.Length, best.Peak)
                : EngineLocalization.Get("FocusAnalysis_DifferentPeaks");
            return $"{summary} {peaks}";
        }
    }

    // Screening criteria, not an optical accuracy specification. Never compare raw units across metrics.
    internal static FocusAnalysis Calculate(FocusScan scan, IReadOnlyList<FocusSample> samples)
    {
        if (samples.Count != scan.Frames) throw new ArgumentException(EngineLocalization.Get("FocusAnalysis_Incomplete"));
        var curves = Enum.GetValues<EvaFunc>().Select(Compare).ToArray();
        var ranked = curves.Where(c => c.Warning == null)
            .OrderBy(c => c.Spread).ThenByDescending(c => c.Contrast).ThenByDescending(c => c.RelativeDrop).ToArray();
        // Proportional scores with the same evidence must not win by enum order.
        var best = ranked.FirstOrDefault();
        var winners = best == null ? [] : ranked.Where(c => c.Spread == best.Spread
            && Equivalent(c.Contrast, best.Contrast) && Equivalent(c.RelativeDrop, best.RelativeDrop)).ToArray();
        return new(scan, samples, curves, winners);

        static bool Equivalent(double a, double b) => a == b
            || (double.IsFinite(a) && double.IsFinite(b) && Math.Abs(a - b) <= Math.Max(a, b) * 1e-10);

        FocusComparison Compare(EvaFunc method)
        {
            int count = scan.Points;
            double[] means = new double[count], residuals = new double[count];
            int minPeak = int.MaxValue, maxPeak = int.MinValue;
            bool boundary = false;
            for (int pass = 0; pass < scan.Rounds; pass++)
            {
                int winner = 0;
                double best = double.NegativeInfinity;
                for (int i = 0; i < count; i++)
                {
                    var sample = samples[pass * count + i];
                    double score = sample.Get(method);
                    if (sample.Round != pass + 1 || sample.Position != scan.Start + i * scan.Step || !double.IsFinite(score) || score < 0)
                        throw new ArgumentException(EngineLocalization.Get("FocusAnalysis_Incomplete"));
                    if (score > best) { best = score; winner = i; }
                    double delta = score - means[i];
                    means[i] += delta / (pass + 1);
                    residuals[i] += delta * (score - means[i]);
                }
                boundary |= winner == 0 || winner == count - 1;
                minPeak = Math.Min(minPeak, winner);
                maxPeak = Math.Max(maxPeak, winner);
            }

            double top = means.Max(), floor = means.Min(), span = top - floor;
            int peak = Array.IndexOf(means, top);
            int spread = (maxPeak - minPeak) * scan.Step;
            double readback = Enumerable.Range(0, scan.Rounds).Average(r => samples[r * count + peak].Readback);
            var normalized = means.Select(v => span > 0 ? (v - floor) / span : 0).ToArray();
            double noise = 0, drop = 0;
            string? warning = null;
            if (span <= 0) warning = "Flat";
            else if (boundary || peak == 0 || peak == count - 1) warning = "Boundary";
            else
            {
                // Use the less distinguishable neighbor and pool same-position, between-pass variance.
                drop = top - Math.Max(means[peak - 1], means[peak + 1]);
                noise = Math.Sqrt((residuals[peak - 1] + residuals[peak] + residuals[peak + 1]) / (3 * (scan.Rounds - 1)));
                if (HasCompetingPeak(normalized, peak)) warning = "Multiple";
                else if (spread > scan.Step) warning = "Unstable";
                else if (drop <= 0 || drop < 2 * noise) warning = "Weak";
                else if (!HasOrderedReadbacks(peak)) warning = "Travel";
            }
            return new(method, normalized, samples[peak].Position, top, readback, spread, drop, noise,
                span > 0 ? drop / span : 0, warning);
        }

        bool HasOrderedReadbacks(int peak)
        {
            for (int i = peak; i < samples.Count; i += scan.Points)
                if (samples[i - 1].Readback >= samples[i].Readback || samples[i].Readback >= samples[i + 1].Readback)
                    return false;
            return true;
        }
    }

    private static bool HasCompetingPeak(double[] values, int peak)
    {
        // A second high region must be separated by a valley. Adjacent samples on a plateau don't count.
        foreach (int direction in new[] { -1, 1 })
        {
            double valley = 1;
            for (int i = peak + direction; i >= 0 && i < values.Length; i += direction)
            {
                valley = Math.Min(valley, values[i]);
                if (values[i] >= .8 && values[i] - valley >= .1) return true;
            }
        }
        return false;
    }
}
