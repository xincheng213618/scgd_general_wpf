using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

internal static class VidRangeFocusSearch
{
    internal static LocalAutoFocusResult Run(VidRangeFocusPlan plan, Func<int, int, double> sample,
        Action<int, int> move, CancellationToken token = default, Func<long>? elapsedMilliseconds = null)
    {
        var watch = Stopwatch.StartNew();
        var options = plan.Parameters;
        long Elapsed() => elapsedMilliseconds?.Invoke() ?? watch.ElapsedMilliseconds;
        int Remaining() => plan.Remaining(Elapsed(), token);
        var measured = new Dictionary<int, double>();
        int? current = null;
        int samples = 0;

        double Measure(int position, bool fresh = false)
        {
            int remaining = Remaining();
            if (!fresh && measured.TryGetValue(position, out double previous)) return previous;
            double score = sample(position, remaining);
            Remaining();
            if (!double.IsFinite(score)) throw new InvalidOperationException("VID 区间自动聚焦返回了无效清晰度评价值。");
            samples++;
            current = position;
            if (!fresh) measured.Add(position, score);
            return score;
        }

        foreach (int p in plan.Coarse) Measure(p);
        int coarsePeak = plan.Coarse.MaxBy(p => measured[p]);
        int[] fine = plan.FineWindow(coarsePeak);
        int PeakIndex() => Enumerable.Range(0, fine.Length).Where(i => measured.ContainsKey(fine[i])).MaxBy(i => measured[fine[i]]);
        void Fill(int center)
        {
            for (int i = Math.Max(0, center - 2); i <= Math.Min(fine.Length - 1, center + 2); i++) Measure(fine[i]);
        }

        bool fallback = false;
        if (options.Fast)
        {
            for (int i = 0; i < fine.Length; i += 2) Measure(fine[i]);
            Fill(PeakIndex());
            int peak = PeakIndex();
            Fill(peak);
            // A moving peak, an edge or a distant competing peak needs the complete fine window.
            fallback = peak != PeakIndex() || peak < 2 || peak + 2 >= fine.Length ||
                fine.Where((p, i) => Math.Abs(i - peak) > 2 && measured.ContainsKey(p))
                    .Any(p => measured[p] >= measured[fine[peak]] * 0.98);
        }
        if (!options.Fast || fallback)
            foreach (int p in fine) Measure(p);

        (int Position, double Score)? Fit(int peak)
        {
            if (peak < 2 || peak + 2 >= fine.Length) return null;
            var points = fine[(peak - 2)..(peak + 3)].Select(p => (Position: p, Score: measured[p])).ToArray();
            var fit = FocusPeakFit.Quadratic(points, points[0].Position, points[^1].Position, fine[peak - 1], fine[peak + 1]);
            if (fit is not { } vertex) return null;
            var c = VidMappingCoefficients.At(plan.Mapping, vertex.Position);
            return c.B * vertex.Position + c.C == 0 ? null : fit;
        }

        int best = PeakIndex();
        var candidate = Fit(best);
        if (options.Fast && !fallback && (candidate == null || measured[fine[best]] <= options.MinimumScore))
        {
            fallback = true;
            foreach (int p in fine) Measure(p);
            best = PeakIndex();
            candidate = Fit(best);
        }

        int target = fine[best];
        double score = measured[target];
        LocalFocusVerification? verification = null;
        if (candidate is { } fit)
        {
            double confirmed = Measure(fit.Position, fresh: true);
            verification = new(fit.Position, fit.Score, confirmed, target, score);
            if (confirmed > score || (options.FitTolerancePercent > 0 && confirmed > options.MinimumScore &&
                confirmed >= score * (1 - options.FitTolerancePercent / 100)))
                (target, score) = (fit.Position, confirmed);
        }
        else if (target == plan.Minimum || target == plan.Maximum)
        {
            // Never extrapolate beyond a travel endpoint. Recheck it before reporting a boundary peak.
            measured[target] = Measure(target, fresh: true);
            target = fine[PeakIndex()];
            score = measured[target];
        }
        if (score <= options.MinimumScore)
            throw new InvalidOperationException($"VID 区间自动聚焦未达到最低评价值 {options.MinimumScore}，最高评价值为 {score}。");
        if (current != target) move(target, Remaining());
        Remaining();
        MQTTServiceBase.log.Info($"[VidRangeFocus] Fast={options.Fast} Coarse={plan.Coarse.Length} FineWindow={fine.Length} Fallback={fallback} Samples={samples} Selected={target}");
        return new(target, score, samples, Elapsed())
        {
            Verification = verification,
            Boundary = target == plan.Minimum ? FocusBoundary.Lower : target == plan.Maximum ? FocusBoundary.Upper : FocusBoundary.None
        };
    }
}
