// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.ImageEditor.Algorithms;

public sealed partial class DisplayMetrologyProvider
{
    // A translation adds a linear phase. A second copy with displacement d and unknown
    // strength a adds arg(1 + a exp(i w d)). Symmetric blur affects the magnitude only.
    // The first 30 frequencies sample the line shape below 0.235 cycles/px.
    // Eight higher frequencies measure the local noise floor.
    private const int PhaseBins = 30;
    private const int SpectrumBins = PhaseBins + 8;
    private const double PhaseStep = 2 * Math.PI / 128;
    private const double FinePhaseMinWidth = 4.5; // FWHM in source pixels
    private readonly record struct PhaseSample(double Real, double Imaginary, double Skew);

    // Errors are fractions of the energy left by a single translated symmetric line.
    // Evidence is the reduction in that energy relative to the spectral noise floor.
    private readonly record struct PhaseFit(double Offset, double Center, double Error, double Power,
        double HaloError, double SkewError, double CopyRatio)
    {
        public double Evidence => Power * (1 - Error);

        // Resolve close fits on high-SNR data when even the small difference in residuals
        // is significant compared with both the fit error and the noise floor.
        public bool FavorsHalo(double width) => Power >= 2 &&
            (HaloError < 0.2 * Error ||
             HaloError < 0.3 && HaloError < 0.8 * Error && Math.Abs(Offset) > width ||
             HaloError < 0.005 + 1 / Power && HaloError < Error + Math.Min(0.002, 0.5 * Error + 0.2 / Power));
    }

    private const double FinePhaseMaxError = 0.42;
    private readonly record struct PhaseRetry(double Narrow, double Extended, double Tolerance, bool BalanceNoise = false);

    private static bool TryFitBlendedLines(double[][] profiles, LineCentroid[] primary, ReadOnlySpan<double> noise,
        out (double Primary, double Ghost, double Step, int Bands) fit, out PhaseRetry retry,
        double ridgeOffset, bool allowExtension, PhaseRetry hint = default)
    {
        fit = default;
        retry = default;
        bool verifying = hint.Extended != 0;
        Span<PhaseSample> data = stackalloc PhaseSample[SpectrumBins * 5];
        Span<PhaseSample> pooledSpectrum = stackalloc PhaseSample[SpectrumBins];
        pooledSpectrum.Clear();
        Span<double> peaks = stackalloc double[5];
        Span<double> levels = stackalloc double[5];
        double width = 0, variance = 0;
        int usable = 0;
        for (int i = 0; i < profiles.Length; i++)
        {
            var spectrum = data.Slice(i * SpectrumBins, SpectrumBins);
            if (!LineSpectrum(profiles[i], primary[i].Peak, noise[i], spectrum, out peaks[i], out levels[i], out double size))
            {
                levels[i] = 0;
                continue;
            }
            width += size;
            usable++;
        }
        if (usable < 4) return false;
        width /= usable;
        Span<double> sorted = stackalloc double[5];
        levels.CopyTo(sorted);
        sorted.Sort();
        double typical = sorted[2];
        for (int i = 0; i < profiles.Length; i++)
        {
            if (levels[i] == 0) continue;
            if (levels[i] > 4 * typical)
            {
                levels[i] = 0;
                continue;
            }
            // Equalize noise amplitudes during verification only. An end band with
            // glare must not outweigh cleaner sections or change the primary pass.
            double weight = verifying || hint.BalanceNoise ? Math.Clamp(typical / levels[i], 0.25, 4) : 1;
            variance += weight * weight * levels[i] * levels[i];
            var spectrum = data.Slice(i * SpectrumBins, SpectrumBins);
            for (int k = 0; k < SpectrumBins; k++)
            {
                var x = pooledSpectrum[k];
                var y = spectrum[k];
                pooledSpectrum[k] = new(x.Real + weight * y.Real, x.Imaginary + weight * y.Imaginary, x.Skew + weight * y.Skew);
            }
        }
        variance = Math.Max(variance, TailPower(pooledSpectrum));
        double level = Math.Sqrt(variance);
        double maxShift = Math.Min(2 * width, profiles[0].Length * 0.3);
        PhaseFit low = FitLinePhase(pooledSpectrum, level, maxShift, width, PhaseWeight.Full);
        bool StrongCore(PhaseFit core) => core.Evidence >= 16 && core.Error < 0.03 && core.Offset * low.Offset > 0;
        bool halo = low.FavorsHalo(width);
        bool skew = low.CopyRatio > 0.4 && low.SkewError <= low.Error + 0.5 / low.Power;
        // When the halo model wins, only reconsider a credible doublet
        // whose centroid shift is appreciable and whose halo residual is
        // above the noise floor. Check this on the central strip as well.
        bool PlausiblePair(PhaseFit core) => low.HaloError * low.Power > 1
            && Math.Abs(low.Offset) * low.CopyRatio / (1 + low.CopyRatio) >= 0.1 * width
            && (low.Error <= 0.28 || StrongCore(core) && Math.Abs(core.Offset - low.Offset) < 0.5);
        // A shoulder can extend beyond the half-height radius. Require the same
        // side at both frequency scales and reject nearly pure single-line skew.
        bool DistinctCore(PhaseFit core) => core.Offset * low.Offset > 0
            && Math.Max(Math.Abs(core.Offset), Math.Abs(low.Offset)) < 0.8 * width
            && core.Evidence >= 1.5 && core.Error < 0.15 && core.SkewError > 0.08 && low.SkewError > 0.08
            && (halo ? PlausiblePair(core) : low.Error > 0.05 && core.Error < low.Error);
        PhaseFit? fine = null;
        if (allowExtension && ridgeOffset == 0 && width >= FinePhaseMinWidth)
        {
            var inner = FitLinePhase(pooledSpectrum, level, maxShift, width, PhaseWeight.Fine);
            fine = inner;
            bool unresolved = Math.Abs(inner.Offset) < width / 2 && (low.Error > 0.28 || Math.Abs(low.Offset - inner.Offset) > 0.5);
            if ((unresolved || DistinctCore(inner)) && Math.Abs(inner.Offset) >= 1.5
                && inner.Evidence >= 0.5 && inner.Error < 0.3 && (inner.SkewError > 0.75 * inner.Error || StrongCore(inner)))
            {
                // A broad unresolved core gives a less precise initial offset. A
                // hint below the noise floor must still repeat within 0.75 px.
                double tolerance = inner.Evidence < 1 ? 0.75 : Math.Clamp(0.2 * width, 0.75, 1.5);
                retry = new(0, inner.Offset, tolerance);
            }
            // A broad wing can fit as a distant, very dim copy. When a halo
            // explains it just as well and the core supports a stronger close
            // pair, require a fresh measurement before reporting either line.
            if (retry.Extended != 0 && Math.Abs(low.Offset) > width && low.HaloError <= low.Error
                && inner.Evidence >= 4 && inner.CopyRatio > low.CopyRatio && inner.Error < low.Error)
                return false;
        }
        if (ridgeOffset != 0)
        {
            // Nearby curvature extrema repel each other. Only refine the same
            // pair if it explains almost all of the phase variation.
            bool samePair = low.Offset * ridgeOffset > 0 && Math.Abs(low.Offset - ridgeOffset) <= 0.5 * width;
            if (samePair && low.Error > 0.05) return false;
            if (!samePair && !StrongerInnerLine(low, ridgeOffset, width, profiles, primary)) return false;
        }
        // Weak copies can lie between two failure modes: a broad wing biases
        // the full spectrum and the fine fit amplifies noise. Only reconsider
        // a common displacement at both scales, never a strong or distant copy.
        var coreFit = fine.GetValueOrDefault();
        bool weakPair = fine.HasValue && retry == default
            && low.CopyRatio < 0.25 && coreFit.CopyRatio < 0.25
            && low.Evidence >= 4 && low.Error < 0.28 && low.SkewError > 2 * low.Error
            && coreFit.Error < Math.Min(0.15, low.Error) && coreFit.SkewError > 4 * coreFit.Error
            && Math.Abs(low.Offset) >= 1.5 && Math.Abs(coreFit.Offset) <= width
            && Math.Abs(coreFit.Offset - low.Offset) <= 1;
        bool conflict = (halo || skew) && !verifying;
        if (conflict && !weakPair) return false;

        // When the pooled phase clearly favors a displaced copy over a skewed
        // line, a noisy strip can look symmetric by chance. In that case require
        // the single-line fit to remove nearly all of its original asymmetry.
        bool clearWeakCopy = low.CopyRatio < 0.4 && low.Evidence >= 16 && low.SkewError > 4 * low.Error && low.SkewError > 0.03;
        Span<int> matches = stackalloc int[6];
        matches.Clear();
        // Photon noise in the bright core may exceed the blank-field noise.
        // Estimate it from the high-frequency tail over the central three widths.
        for (int i = 0; i < profiles.Length; i++)
        {
            if (levels[i] <= 0) continue;
            double localNoise = Math.Max(noise[i], levels[i] / Math.Sqrt(3 * width));
            double blankNoise = clearWeakCopy ? 0 : noise[i];
            CountSkewedLines(profiles[i], peaks[i], width, blankNoise, localNoise, matches);
        }
        for (int i = 1; i < matches.Length - 1; i++)
            if (matches[i] >= 3) return false;

        for (int pass = verifying ? 1 : 0; !conflict && pass < 2; pass++)
        {
            bool high = pass == 1;
            if (high && (width < FinePhaseMinWidth || ridgeOffset != 0)) break;
            var bandWeight = high ? PhaseWeight.Fine : PhaseWeight.Full;
            var pooled = high ? fine ?? FitLinePhase(pooledSpectrum, level, maxShift, width, bandWeight) : low;
            if (Math.Abs(pooled.Offset) < 1.5) continue;
            if (pooled.SkewError < 0.3 * pooled.Error && !(verifying && StrongCore(pooled))) continue;
            if (!high && Math.Abs(pooled.Offset) < width * 0.8 && pooled.Error > 0.015) continue;
            // Smooth skew over the whole core can also approximate a real close
            // pair. Veto it only when the phase fails to distinguish the models.
            if (matches[^1] >= 3 && pooled.SkewError <= 4 * pooled.Error) continue;
            double evidence = pooled.Evidence;
            // Balance unequal band noise in the shorter strip only if the
            // original pooled fit failed the residual check.
            if (high && retry.Narrow == 0 && evidence >= 1.5 && pooled.Error <= 0.5)
                retry = retry with { Narrow = pooled.Offset, BalanceNoise = pooled.Error > FinePhaseMaxError };
            // As equal copies approach one another the phase becomes nearly linear.
            // Require stronger evidence in this ill-conditioned case, both globally and per strip.
            bool nearEqual = Math.Max(low.CopyRatio, pooled.CopyRatio) > 0.9;
            if (verifying && (Math.Abs(pooled.Offset - hint.Extended) > hint.Tolerance
                || pooled.Error > (evidence >= 6 ? 0.28 : 0.2))) continue;
            bool confirmed = verifying && Math.Abs(pooled.Offset - low.Offset) < 0.5 && pooled.CopyRatio < 0.8
                && evidence >= 8 && pooled.Error < 0.15 && pooled.SkewError > 2 * pooled.Error;
            if (high && !confirmed && low.CopyRatio > 0.8 && (low.Evidence < 4 || low.Error > 0.28)) continue;
            double minimumEvidence = nearEqual ? 12 : verifying ? 3 : 4;
            bool marginal = evidence < minimumEvidence;
            bool requireAll = halo || skew || marginal;
            if (requireAll)
            {
                // Only the longer strip may resolve a conflict. Require a
                // repeatable core and all five bands from that strip alone.
                if (!verifying || nearEqual || !DistinctCore(pooled) || Math.Abs(pooled.Offset - hint.Extended) > 0.5) continue;
                if ((halo || skew) && evidence < 16) continue;
                if (marginal && (evidence < 2 || pooled.Error >= 0.1 || pooled.SkewError <= 2 * pooled.Error)) continue;
            }
            if (pooled.Error > (high ? FinePhaseMaxError : 0.28)) continue;
            var axes = (LineCentroid[])primary.Clone();
            double offsetSum = 0;
            int support = 0;
            for (int i = 0; i < profiles.Length; i++)
            {
                if (levels[i] == 0) continue;
                var part = FitLinePhase(data.Slice(i * SpectrumBins, SpectrumBins), levels[i], maxShift, width, bandWeight, pooled.Offset);
                if (part.Evidence < (nearEqual ? 1.5 : 0.4) || part.Error > 0.8 || Math.Abs(part.Offset - pooled.Offset) > 1.0) continue;
                // A near-equal doublet in an individual strip cannot confirm a weak pooled copy.
                if (high && pooled.CopyRatio < 0.25 && part.CopyRatio > 0.8) continue;
                axes[i] = primary[i] with { Center = peaks[i] + part.Center };
                offsetSum += part.Offset;
                support++;
            }
            // Three agreeing sections can justify a fresh sample, never a reported distance.
            if (support == 3) retry = retry with { Narrow = pooled.Offset };
            if (support < (requireAll ? profiles.Length : 4) || !FitPrimaryLine(axes, out double start, out double step)) continue;
            if (ridgeOffset == 0 && width >= FinePhaseMinWidth && IsBroadHalo(profiles, peaks, primary, levels, width, pooled.Offset))
                return false;
            if (verifying && Math.Abs(offsetSum / support - hint.Extended) > hint.Tolerance) continue;
            fit = (start, start + offsetSum / support, step, support);
            return true;
        }
        // Do not replace an existing narrow/extended resampling decision.
        if (!weakPair || retry != default || !StraightLineCore(profiles, primary)) return false;
        // Downweighting the wings must improve both fits. A decentered
        // halo alone can line up across bands even when the fine-scale fits get worse.
        var balanced = FitLinePhase(pooledSpectrum, level, maxShift, width, PhaseWeight.Balanced);
        if (balanced.Evidence < 1.5 || balanced.Error >= 0.15 || balanced.SkewError <= 4 * balanced.Error
            || Math.Abs(balanced.Offset - coreFit.Offset) > 0.5 || Math.Abs(balanced.Offset - low.Offset) > 0.75
            || balanced.CopyRatio >= 0.25 || balanced.Error >= low.Error) return false;

        // Use the original estimator for a precise full-spectrum fit. Otherwise
        // weight by w^3, between w and w^5. Each band must independently recover
        // the same signed separation without the pooled offset as a search prior.
        var weighting = low.Error <= 0.015 ? PhaseWeight.Full : PhaseWeight.Balanced;
        var reference = weighting == PhaseWeight.Full ? low : balanced;
        if (weighting == PhaseWeight.Balanced && balanced.HaloError <= 1.5 * balanced.Error) return false;
        var centers = (LineCentroid[])primary.Clone();
        double separation = 0;
        for (int i = 0; i < profiles.Length; i++)
        {
            if (levels[i] == 0) return false;
            var part = FitLinePhase(data.Slice(i * SpectrumBins, SpectrumBins), levels[i], maxShift, width, weighting);
            if (part.Evidence < 0.5 || part.Error > FinePhaseMaxError || Math.Abs(part.Offset - reference.Offset) > 0.5
                || part.CopyRatio < 0.5 * reference.CopyRatio || part.CopyRatio > 2 * reference.CopyRatio) return false;
            centers[i] = primary[i] with { Center = peaks[i] + part.Center };
            separation += part.Offset;
        }
        if (!FitPrimaryLine(centers, out double position, out double slope)
            || IsBroadHalo(profiles, peaks, primary, levels, width, reference.Offset)) return false;
        fit = (position, position + separation / profiles.Length, slope, profiles.Length);
        return true;
    }

    // Blur can erase a shoulder while leaving small curvature ripples far out
    // on the tail. Only prefer the inner phase solution if its predicted signal
    // exceeds even the total observed light (including the halo) at that ripple.
    private static bool StrongerInnerLine(PhaseFit inner, double ridgeOffset, double width,
        double[][] profiles, LineCentroid[] primary)
    {
        if (Math.Abs(ridgeOffset) <= 2 * width || inner.Error > 0.1 || inner.Power < 10) return false;
        int stronger = 0;
        for (int i = 0; i < profiles.Length; i++)
        {
            var values = profiles[i];
            int peak = Array.IndexOf(values, values.Max());
            int far = peak + (int)Math.Round(ridgeOffset);
            if ((uint)far >= (uint)values.Length) continue;
            double light = values[far] - values[peak] + primary[i].Peak;
            if (inner.CopyRatio * primary[i].Peak / (1 + inner.CopyRatio) > light) stronger++;
        }
        return stronger >= 4;
    }

    private static bool LineSpectrum(double[] values, double height, double noise, Span<PhaseSample> spectrum,
        out double center, out double level, out double width)
    {
        center = level = width = 0;
        int peak = Array.IndexOf(values, values.Max());
        int margin = Math.Min(peak, values.Length - 1 - peak);
        if (margin < 16) return false;
        double max = values[peak], half = max - height / 2;
        int left = peak, right = peak;
        while (left > 0 && values[left - 1] >= half) left--;
        while (right + 1 < values.Length && values[right + 1] >= half) right++;
        if (left == 0 || right == values.Length - 1) return false;
        width = right - left + (values[left] - half) / (values[left] - values[left - 1])
            + (values[right] - half) / (values[right] - values[right + 1]);
        if (width < 3.55 || max - Math.Min(values[peak - 1], values[peak + 1]) <= 5 * noise) return false;
        center = peak + 0.5 * (values[peak + 1] - values[peak - 1]) / (2 * max - values[peak + 1] - values[peak - 1]);

        // Center the tapered window on the subpixel peak. Only a small set of low
        // frequencies is needed; avoid padding or transforming the entire frame.
        int radius = Math.Min(Math.Clamp((int)(3.5 * width), 18, 64), margin - 1);
        spectrum.Clear();
        double energy = 0;
        for (int x = peak - radius; x <= peak + radius; x++)
        {
            double r = x - center;
            double window = 0.5 - 0.5 * Math.Cos(Math.PI * Math.Clamp(2 - 2 * Math.Abs(r) / radius, 0, 1));
            double value = window * (values[x] - max + height);
            double stretch = 0.5 * window * Math.Abs(r) * (values[x + 1] - values[x - 1]);
            energy += window * window;
            var (s, c) = Math.SinCos(PhaseStep * r);
            double sin = s, cos = c;
            for (int k = 0; k < PhaseBins; k++)
            {
                var y = spectrum[k];
                spectrum[k] = new(y.Real + cos * value, y.Imaginary + sin * value, y.Skew + sin * stretch);
                (sin, cos) = (sin * c + cos * s, cos * c - sin * s);
            }
            (sin, cos) = Math.SinCos(43 * PhaseStep * r);
            (s, c) = Math.SinCos(2.5 * PhaseStep * r);
            for (int k = PhaseBins; k < SpectrumBins; k++)
            {
                var y = spectrum[k];
                spectrum[k] = new(y.Real + cos * value, y.Imaginary + sin * value, 0);
                (sin, cos) = (sin * c + cos * s, cos * c - sin * s);
            }
        }
        // The tail of the spectrum also captures quantization and abrupt corners
        // that do not occur in the blank background.
        level = Math.Sqrt(Math.Max(0.5 * energy * noise * noise, TailPower(spectrum)));
        return true;
    }

    private static double TailPower(ReadOnlySpan<PhaseSample> spectrum)
    {
        double sum = 0;
        foreach (var s in spectrum[PhaseBins..]) sum += s.Real * s.Real + s.Imaginary * s.Imaginary;
        return sum / (2 * (SpectrumBins - PhaseBins));
    }

    private enum PhaseWeight { Full, Balanced, Fine }

    // Fit all reliable frequencies first. For close copies a broad halo can dominate
    // the low frequencies, so the second pass gives more weight to fine structure.
    private static PhaseFit FitLinePhase(ReadOnlySpan<PhaseSample> spectrum, double level, double limit,
        double width, PhaseWeight weighting, double expected = 0)
    {
        Span<double> weight = stackalloc double[PhaseBins];
        Span<double> y = stackalloc double[PhaseBins];
        Span<double> magnitude = stackalloc double[PhaseBins];
        int n = 0;
        double norm = 0, slope = 0, variance = 0;
        for (; n < PhaseBins; n++)
        {
            var sample = spectrum[n];
            double power = sample.Real * sample.Real + sample.Imaginary * sample.Imaginary;
            if (power < (expected == 0 ? 12 : 1.5) * level * level) break;
            double angle = Math.Atan2(sample.Imaginary, sample.Real);
            if (n > 0 && Math.Abs(angle - y[n - 1]) > 1.2) break;
            double w = (n + 1) * PhaseStep;
            double scale = weighting switch
            {
                PhaseWeight.Fine => w * w * w * w * w,
                PhaseWeight.Balanced => w * w * w,
                _ => w
            };
            y[n] = angle;
            magnitude[n] = Math.Sqrt(power);
            weight[n] = power * scale;
            slope += w * weight[n] * angle;
            norm += w * w * weight[n];
            variance += scale;
        }
        if (n < 6) return default;
        slope /= norm;
        double single = 0;
        for (int i = 0; i < n; i++)
        {
            y[i] -= slope * (i + 1) * PhaseStep;
            single += y[i] * y[i] * weight[i];
            y[i] *= weight[i];
        }
        double snr = single / (variance * level * level);
        if (snr < 0.5) return default;

        // A local section must support the pooled direction and separation. The
        // coarse search allows 0.75 px of drift, refined to at most one pixel.
        double minGap = expected == 0 ? 0 : Math.Abs(expected) - 0.75;
        double maxGap = expected == 0 ? limit : Math.Min(limit, Math.Abs(expected) + 0.75);
        double error = single, center = 0, offset = 0, ratio = 0;
        foreach (var model in LinePhaseModels.Copies)
        {
            if (model.Gap > maxGap) break;
            if (model.Gap < minGap) continue;
            var f = model.Phase;
            double cross = 0, linear = 0, size = 0;
            for (int i = 0; i < n; i++)
            {
                cross += y[i] * f[i];
                linear += (i + 1) * weight[i] * f[i];
                size += weight[i] * f[i] * f[i];
            }
            linear *= PhaseStep;
            size -= linear * linear / norm;
            if (size <= 0) continue;
            double coeff = model.Ratio == 0 ? Math.Clamp(cross / size, -0.1, 0.1) : Math.Sign(cross);
            double loss = single + coeff * (coeff * size - 2 * cross);
            double axis = slope - coeff * linear / norm;
            if (loss >= error || Math.Abs(axis) > 1.8 || cross * expected < 0) continue;
            error = loss;
            center = axis;
            offset = Math.Sign(cross) * model.Gap;
            ratio = model.Ratio == 0 ? Math.Abs(coeff) : model.Ratio;
        }

        if (offset == 0) return default;
        RefinePhase(y[..n], weight[..n], slope, norm, ref ratio, limit, expected, ref offset, ref center, ref error);
        if (expected != 0) return new(offset, center, error / single, snr, 0, 0, ratio);
        double sk = single, halo = single;
        foreach (var shape in LinePhaseModels.Artifacts)
        {
            if (shape.Sigma > 0 && (weighting == PhaseWeight.Fine || shape.Sigma < width * 0.5)) continue;
            double cross = 0, linear = 0, size = 0;
            for (int i = 0; i < n; i++)
            {
                double f = (shape.Sigma == 0 ? spectrum[i].Skew : shape.Response[i]) / magnitude[i];
                cross += y[i] * f;
                linear += (i + 1) * weight[i] * f;
                size += weight[i] * f * f;
            }
            linear *= PhaseStep;
            size -= linear * linear / norm;
            if (size <= 0) continue;
            double loss = single - cross * cross / size;
            if (shape.Sigma == 0) sk = loss;
            else halo = Math.Min(loss, halo);
        }
        return new(offset, center, error / single, snr, halo / single, sk / single, ratio);
    }

    // The table seeds a continuous fit. Eliminate the linear translation from the
    // normal equations before refining the displacement and relative intensity.
    private static void RefinePhase(ReadOnlySpan<double> y, ReadOnlySpan<double> weights, double slope, double norm,
        ref double bestRatio, double limit, double expected, ref double offset, ref double center, ref double loss)
    {
        double d = offset, c = center, ratio = bestRatio;
        for (int pass = 0; pass < 4; pass++)
        {
            double aa = 0, ab = 0, bb = 0, aw = 0, bw = 0, ar = 0, br = 0, wr = 0, error = 0;
            for (int k = 0; k < y.Length; k++)
            {
                double omega = (k + 1) * PhaseStep, weight = weights[k];
                var (sin, cos) = Math.SinCos(omega * d);
                double phase = Math.Atan2(ratio * sin, 1 + ratio * cos);
                double residual = y[k] / weight - ((c - slope) * omega + phase);
                double den = 1 + ratio * (ratio + 2 * cos);
                double a = sin / den, b = omega * ratio * (cos + ratio) / den;
                aa += weight * a * a;
                ab += weight * a * b;
                bb += weight * b * b;
                aw += weight * a * omega;
                bw += weight * b * omega;
                ar += weight * a * residual;
                br += weight * b * residual;
                wr += weight * omega * residual;
                error += weight * residual * residual;
            }
            if (pass > 0 && error >= loss) break;
            offset = d;
            bestRatio = ratio;
            center = c;
            loss = error;
            aa -= aw * aw / norm;
            ab -= aw * bw / norm;
            bb -= bw * bw / norm;
            ar -= aw * wr / norm;
            br -= bw * wr / norm;
            double det = aa * bb - ab * ab;
            if (det <= 1e-7 * aa * bb) break;
            double da = (ar * bb - ab * br) / det, dd = (br * aa - ab * ar) / det;
            double step = 1 / Math.Max(1, Math.Max(5 * Math.Abs(da), 2 * Math.Abs(dd)));
            ratio += step * da;
            d += step * dd;
            c += step * (wr - aw * da - bw * dd) / norm;
            if (ratio <= 0 || ratio >= 1 || Math.Abs(c) > 1.8 || Math.Abs(d) > limit ||
                (expected != 0 && Math.Abs(d - expected) > 1) || Math.Abs(dd) + Math.Abs(da) < 1e-5) break;
        }
    }

    // A single broadened line may be stretched on one side. Fit a common center and
    // relative stretch on paired samples, both with a sharp and a gradual transition.
    private static void CountSkewedLines(double[] values, double peak, double width, double blankNoise, double shotNoise, Span<int> matches)
    {
        // Leave room for the fitted shift, up to 30% stretch, and cubic interpolation.
        int available = (int)((Math.Min(peak, values.Length - 1 - peak) - 5) / 1.3);
        int radius = (int)(width * (width < FinePhaseMinWidth ? 3 : 4));
        int n = Math.Min(Math.Min(radius, 64), available);
        if (n < 5) return;
        Span<double> basis = stackalloc double[n];
        double single = 0;
        // Last shape spans about two standard deviations of a Gaussian line.
        ReadOnlySpan<double> transitions = [0.4, 0.65, 0.22, 0.85];
        for (int shape = 0; shape < matches.Length; shape++)
        {
            for (int j = 0; j < n; j++)
            {
                double x = j + 1;
                basis[j] = shape switch
                {
                    0 => 0,
                    1 => x,
                    _ => x * Math.Tanh(x / (width * transitions[shape - 2]))
                };
            }
            double center = peak, stretch = 0;
            for (int pass = 0; pass <= 4; pass++)
            {
                double aa = 0, ab = 0, bb = 0, ay = 0, by = 0, loss = 0;
                for (int j = 0; j < n; j++)
                {
                    double mid = center + basis[j] * stretch;
                    double right = LineSample(values, mid + j + 1, out double dr);
                    double left = LineSample(values, mid - j - 1, out double dl);
                    double y = right - left, a = dr - dl, b = a * basis[j];
                    aa += a * a;
                    ab += a * b;
                    bb += b * b;
                    ay += a * y;
                    by += b * y;
                    loss += y * y;
                }
                if (pass == 4)
                {
                    if (shape == 0) single = loss;
                    else if (loss <= Math.Max(single * 0.003, 2 * n * blankNoise * blankNoise) ||
                        loss < single * 0.03 && loss <= 2 * n * shotNoise * shotNoise) matches[shape]++;
                    break;
                }
                if (aa == 0) return;
                double det = aa * bb - ab * ab;
                double scale = det > 0 ? (ab * ay - by * aa) / det : 0;
                center = Math.Clamp(center - (ay + ab * scale) / aa, peak - 1.5, peak + 1.5);
                stretch = Math.Clamp(stretch + scale, -0.3, 0.3);
            }
        }
    }

    // Cubic interpolation through the surrounding four samples, including its derivative.
    private static double LineSample(double[] profile, double x, out double slope)
    {
        int i = (int)x;
        double t = x - i, a = profile[i], b = profile[i + 1] - a;
        double c = (profile[i - 1] - a + b) * 0.5;
        double d = (profile[i + 2] - profile[i - 1] - 3 * b) / 6;
        slope = b + (2 * t - 1) * c + (3 * t * t - 1) * d;
        return a + t * (b + (t - 1) * (c + (t + 1) * d));
    }

    // A slightly decentered broad halo can mimic a weak, more distant copy in
    // phase alone. Check the intensity profile as well. Only veto a result if a
    // Gaussian core with a much wider halo fits down to the measured noise.
    private static bool IsBroadHalo(double[][] profiles, ReadOnlySpan<double> peaks, LineCentroid[] primary,
        ReadOnlySpan<double> levels, double width, double gap)
    {
        int radius = Math.Min(48, (int)(2.5 * width));
        double noisePower = 0, height = 0;
        for (int i = 0; i < profiles.Length; i++)
        {
            if (levels[i] == 0) continue;
            radius = Math.Min(radius, (int)Math.Min(peaks[i] - 2, profiles[i].Length - 3 - peaks[i]));
            height += primary[i].Peak;
            noisePower += levels[i] * levels[i];
        }
        if (radius < 1.5 * width) return false;
        Span<double> values = stackalloc double[2 * radius + 1];
        values.Clear();
        for (int i = 0; i < profiles.Length; i++)
        {
            if (levels[i] == 0) continue;
            double background = profiles[i].Max() - primary[i].Peak;
            for (int j = 0; j < values.Length; j++)
                values[j] += (LineSample(profiles[i], peaks[i] + j - radius, out _) - background) / height;
        }

        // Fit amplitudes, centers and widths in units of the estimated sigma.
        double unit = width / 2.355;
        Span<double> p = [0.85, 0, 0.95, 0.15, 0.3 * Math.Sign(gap), 1.65];
        Span<double> row = stackalloc double[7], m = stackalloc double[6 * 7];
        double damping = 0.0003;
        for (int iter = 0; iter < 8; iter++)
        {
            m.Clear();
            double error = 0;
            for (int j = 0; j < values.Length; j++)
            {
                double x = (j - radius) / unit;
                row[6] = values[j];
                for (int k = 0; k < 6; k += 3)
                {
                    double q = (x - p[k + 1]) / p[k + 2];
                    row[k] = Math.Exp(-0.5 * q * q);
                    row[k + 1] = p[k] * row[k] * q / p[k + 2];
                    row[k + 2] = q * row[k + 1];
                    row[6] -= p[k] * row[k];
                }
                error += row[6] * row[6];
                for (int k = 0; k < 6; k++)
                    for (int l = k; l <= 6; l++)
                        m[k * 7 + l] += row[k] * row[l];
            }
            if (iter == 7)
            {
                // Require an appreciably wider halo centered within half its own
                // sigma of the core. Allow for noise in both spectral quadratures
                // and the extra samples outside the tapered window.
                double offset = (p[4] - p[1]) * Math.Sign(gap);
                return error <= 4 * noisePower / (height * height) && p[5] > 1.3 * p[2] && p[3] > 0.05 &&
                    offset > 0.1 * p[2] && offset < 0.5 * p[5];
            }
            StepHaloFit(m, row, p, damping);
            if (p[0] < 0.35 || p[3] <= 0 || p[3] > 0.6 || p[2] < 0.5 || p[5] < p[2]) break;
            damping *= 0.5;
        }
        return false;
    }

    private static void StepHaloFit(Span<double> m, Span<double> delta, Span<double> parameters, double damping)
    {
        // Solve the damped symmetric normal equations in their upper triangle.
        for (int k = 0; k < 6; k++)
        {
            double scale = m[k * 8] + damping;
            for (int i = k + 1; i < 6; i++)
            {
                double f = m[k * 7 + i] / scale;
                for (int j = i; j <= 6; j++) m[i * 7 + j] -= f * m[k * 7 + j];
            }
            for (int i = k + 1; i <= 6; i++) m[k * 7 + i] /= scale;
        }
        for (int k = 5; k >= 0; k--)
        {
            delta[k] = m[k * 7 + 6];
            for (int i = k + 1; i < 6; i++) delta[k] -= m[k * 7 + i] * delta[i];
            parameters[k] += delta[k];
        }
    }

    private static class LinePhaseModels
    {
        public static readonly List<(double Gap, double Ratio, double[] Phase)> Copies = [];
        public static readonly List<(double Sigma, double[] Response)> Artifacts = [];

        static LinePhaseModels()
        {
            // At low copy ratios the phase approaches a scaled sine. Solve its
            // amplitude continuously so the grid imposes no brightness cutoff.
            for (int i = 3; i <= 80; i++)
            for (int j = 1; j < 20; j++)
            {
                var phase = new double[PhaseBins];
                double ratio = j * 0.05, gap = i * 0.25;
                for (int k = 0; k < phase.Length; k++)
                {
                    var (s, c) = Math.SinCos(gap * (k + 1) * PhaseStep);
                    phase[k] = j == 1 ? s : Math.Atan2(ratio * s, 1 + ratio * c);
                }
                Copies.Add((gap, j == 1 ? 0 : ratio, phase));
            }
            Artifacts.Add((0, []));
            for (double sigma = 1; sigma < 32; sigma *= 1.05)
            {
                var blur = new double[PhaseBins];
                var wing = new double[PhaseBins];
                for (int k = 0; k < PhaseBins; k++)
                {
                    double w = (k + 1) * PhaseStep;
                    blur[k] = w * Math.Exp(-0.5 * w * w * sigma * sigma);
                    wing[k] = w * Math.Exp(-w * sigma);
                }
                Artifacts.Add((sigma, blur));
                Artifacts.Add((sigma, wing));
            }
        }
    }
}
