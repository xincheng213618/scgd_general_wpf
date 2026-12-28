// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.ImageEditor.Algorithms;

public sealed partial class DisplayMetrologyProvider
{
    private static bool TryFitOverlappingLines(double[][] profiles, LineCentroid[] primary, ProfileSignal signal,
        out (double Primary, double Ghost, double Step, int Bands) fit, out PhaseRetry retry, bool allowExtension, PhaseRetry hint = default)
    {
        Span<double> noise = stackalloc double[profiles.Length];
        for (int i = 0; i < profiles.Length; i++)
        {
            double[] values = profiles[i];
            double background = values.Max() - primary[i].Peak;
            noise[i] = ProfileNoise(values, signal.CodeInterval(background));
        }
        if (hint.Extended != 0)
            return TryFitBlendedLines(profiles, primary, noise, out fit, out retry, 0, false, hint);
        bool found = TryFitGhostRidges(profiles, primary, noise, out fit);
        double ridgeOffset = found ? fit.Ghost - fit.Primary : 0;
        if (!TryFitBlendedLines(profiles, primary, noise, out var phase, out retry, ridgeOffset, allowExtension, hint)) return found;
        fit = phase;
        return true;
    }

    private static double ProfileNoise(double[] values, double quantum)
    {
        // A broad wing inflates first differences. Second differences remove a local slope
        // and multiply independent noise by sqrt(6).
        var differences = new List<double>(values.Length - 2);
        for (int i = 1; i < values.Length - 1; i++)
            differences.Add(Math.Abs(values[i - 1] + values[i + 1] - 2 * values[i]));
        double sigma = Median(differences) / (0.6745 * Math.Sqrt(6));
        if (sigma == 0)
        {
            // Flat, quantized tails can have zero MAD, even for 8-bit codes stored in
            // a 16-bit container. Don't mistake a single level change for a shoulder.
            double step = double.PositiveInfinity;
            for (int i = 1; i < values.Length; i++)
            {
                double delta = Math.Abs(values[i] - values[i - 1]);
                if (delta > 0) step = Math.Min(step, delta);
            }
            if (double.IsFinite(step)) quantum = Math.Max(quantum, step);
        }
        return Math.Max(1e-12, Math.Max(sigma, quantum / Math.Sqrt(12)));
    }

    // Across a line, a shoulder can have a local curvature maximum without a second intensity peak.
    // The along-line convolution is already the box average of each of the five bands.
    private static bool TryFitGhostRidges(double[][] profiles, LineCentroid[] original, ReadOnlySpan<double> profileNoise,
        out (double Primary, double Ghost, double Step, int Bands) fit)
    {
        fit = default;
        const int margin = 10;
        if (profiles[0].Length < 2 * margin + 5) return false;
        var primary = new LineCentroid[profiles.Length];
        var secondary = new List<LineCentroid>[profiles.Length];
        for (int b = 0; b < profiles.Length; b++)
        {
            double[] values = profiles[b];
            double[] response = GhostRidgeResponse(values, out var curvature);
            double noise = profileNoise[b];
            int main = Array.IndexOf(values, values.Max());
            double background = values[main] - original[b].Peak;
            if (main < margin || main >= values.Length - margin) return false;
            var ridges = new List<LineCentroid>();
            for (int i = margin; i < values.Length - margin; i++)
            {
                double strength = response[i];
                // Keep weak local support. BrightestParallelLine still checks four sections
                // and the joint prominence against the noise of all contributing sections.
                if (strength <= noise || strength <= response[i - 1] || strength < response[i + 1]) continue;
                if (values[i] - background <= 5 * original[b].Noise) continue;
                if (RefineRidgeCenter(curvature, i) is double center)
                    ridges.Add(new(center, strength, strength, noise, strength));
            }
            if (ridges.Count == 0) return false;
            var line = ridges.MaxBy(r => r.Peak);
            if (Math.Abs(line.Center - main) > 2) return false;
            primary[b] = line;
            // A flat-topped line produces two curvature ridges near its edges. Only search for
            // unresolved shoulders outside the continuous half-height core of this primary.
            double half = (values[main] + background) * 0.5;
            int lo = main, hi = main;
            while (lo > 0 && values[lo] >= half) lo--;
            while (hi + 1 < values.Length && values[hi] >= half) hi++;
            ridges.RemoveAll(r => Math.Abs(r.Center - line.Center) < 4 || (r.Center >= lo && r.Center <= hi));
            secondary[b] = ridges;
        }
        if (!FitPrimaryLine(primary, out double intercept, out double step)) return false;
        var (ghost, bands) = BrightestParallelLine(secondary, intercept, step);
        fit = (intercept, ghost, step, bands);
        return bands >= 4;
    }

    private static double? RefineRidgeCenter(double[] curvature, int peak)
    {
        // The stronger line pulls the minimum of the two filter responses away from it.
        // Subtract a local linear trend for position only, never to propose additional lines.
        double Contrast(int i) => 2 * curvature[i] - curvature[i - 2] - curvature[i + 2];
        int best = peak;
        for (int i = peak - 2; i <= peak + 2; i++)
            if (Contrast(i) > Contrast(best)) best = i;
        double left = Contrast(best - 1), middle = Contrast(best), right = Contrast(best + 1);
        if (middle <= 0 || middle < left || middle < right || (middle == left && middle == right)) return null;
        return best + 0.5 * (right - left) / (2 * middle - left - right);
    }

    private static readonly double[] GhostCurvatureWeights = CreateGhostCurvatureWeights();

    private static double[] CreateGhostCurvatureWeights()
    {
        // Gaussian second derivative (sigma 0.8) followed by Gaussian smoothing (sigma 1).
        // Symmetric differences below give the truncated, inverted filter exactly zero DC.
        const double variance = 0.8 * 0.8 + 1;
        double scale = 1 / (Math.Sqrt(2 * Math.PI * variance) * variance);
        var weights = new double[5];
        for (int i = 1; i <= weights.Length; i++)
        {
            double u = i * i / variance;
            weights[i - 1] = scale * (1 - u) * Math.Exp(-0.5 * u);
        }
        return weights;
    }

    private static double[] GhostRidgeResponse(double[] values, out double[] curvature)
    {
        int n = values.Length;
        curvature = new double[n];
        var eroded = new double[n];
        var hat = new double[n];
        for (int i = 0; i < n; i++)
        for (int k = 1; k <= GhostCurvatureWeights.Length; k++)
            curvature[i] += GhostCurvatureWeights[k - 1] *
                (values[Math.Max(0, i - k)] + values[Math.Min(n - 1, i + k)] - 2 * values[i]);

        // White top-hat on signed curvature. Clipping it first would discard a shoulder
        // on a steep edge whose curvature stays negative on both sides of its crest.
        const int radius = 4;
        for (int i = 0; i < n; i++)
        {
            double min = curvature[i];
            for (int j = Math.Max(0, i - radius); j <= Math.Min(n - 1, i + radius); j++)
                min = Math.Min(min, curvature[j]);
            eroded[i] = min;
        }
        for (int i = 0; i < n; i++)
        {
            double opened = eroded[i];
            for (int j = Math.Max(0, i - radius); j <= Math.Min(n - 1, i + radius); j++)
                opened = Math.Max(opened, eroded[j]);
            hat[i] = curvature[i] - opened;
        }

        // Paired directional filters. Keep only the weaker response to require contrast
        // on both sides. Three-pixel lobes resolve narrower lines than a five-pixel average.
        double Mean(int i) => (hat[i - 1] + hat[i] + hat[i + 1]) / 3;
        var result = new double[n];
        for (int i = radius + 1; i < n - radius - 1; i++)
        {
            double left = Mean(i - radius), right = Mean(i + radius);
            result[i] = Mean(i) - Math.Max(left, right) - Math.Min(left, right) / 31;
        }
        return result;
    }
}
