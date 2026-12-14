// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Algorithms;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace ColorVision.ImageEditor.Algorithms;

public sealed partial class DisplayMetrologyProvider
{
    private const int RingTraceSectors = 72;

    private readonly record struct RingTrack(double Radius, double OffsetX, double OffsetY, bool Circular = false)
    {
        public double RadiusAt((double X, double Y) direction)
        {
            double along = OffsetX * direction.X + OffsetY * direction.Y;
            if (!Circular) return Radius + along;
            double across = OffsetX * direction.Y - OffsetY * direction.X;
            return along + Math.Sqrt(Math.Max(0, Radius * Radius - across * across));
        }
    }
    private static readonly (double X, double Y)[] RingSectorDirections = Enumerable.Range(0, RingTraceSectors)
        .Select(i => 2 * Math.PI * (i + .45) / RingTraceSectors)
        .Select(angle => (Math.Cos(angle), Math.Sin(angle))).ToArray();

    private static IReadOnlyList<RingReading> EstimateSectorGhostRings(float[] signal, int width, int height,
        RotatedRect primary, double[] polar, int length, int start, double step, IReadOnlyList<RingReading> existing,
        double mainInnerRadius, double requiredProminence, CancellationToken token)
    {
        int needed = 2 - existing.Count;
        if (needed <= 0) return [];

        double sampleRadius = (primary.Size.Width + primary.Size.Height) / (4 * step);
        int gap = Math.Max(3, (int)Math.Round(sampleRadius * .015));
        double minRadius = start * step;
        var intervals = new List<(RotatedRect? InnerRegion, double InnerRadius, RotatedRect? OuterRegion, double OuterRadius)>();
        if (existing.Count == 0)
        {
            intervals.Add((null, minRadius, null, mainInnerRadius));
        }
        else
        {
            intervals.Add((null, minRadius, existing[0].Region, existing[0].Band.Left * step));
            intervals.Add((existing[0].Region, existing[0].Band.Right * step, null, mainInnerRadius));
        }

        // Precompute 72 sector median profiles once, then evaluate concave secant contrast across narrow, medium, and wide scales.
        int maxSupportSigma = Math.Max(2, (int)Math.Ceiling(sampleRadius * .016));
        var sectorRaw = new double[RingTraceSectors][];
        var angularSamples = new double[RingAngles / RingTraceSectors];
        for (int sector = 0; sector < RingTraceSectors; sector++)
        {
            token.ThrowIfCancellationRequested();
            var raw = new double[length];
            FillRingMedianWindow(polar, raw, angularSamples, sector * angularSamples.Length, 0, length, maxSupportSigma);
            sectorRaw[sector] = raw;
        }

        int narrowSpan = Math.Max(3, (int)Math.Round(sampleRadius * .019));
        int mediumSpan = Math.Max(narrowSpan + 2, (int)Math.Round(sampleRadius * .034));
        int broadSpan = Math.Max(mediumSpan + 2, (int)Math.Round(sampleRadius * .052));
        int windowSpan = Math.Max(broadSpan + 2, (int)Math.Round(sampleRadius * .06));
        double[][] narrowResponses = BuildConcaveSectorResponses(sectorRaw, Math.Max(1, sampleRadius * .0045),
            [(narrowSpan, narrowSpan)]);
        double[][] mediumResponses = BuildConcaveSectorResponses(sectorRaw, Math.Max(1.5, sampleRadius * .009),
            [(mediumSpan, mediumSpan), (broadSpan, mediumSpan), (broadSpan, narrowSpan), (mediumSpan, narrowSpan), (narrowSpan, mediumSpan)]);

        int wideSpan = Math.Max(broadSpan + 3, (int)Math.Round(sampleRadius * .095));
        int extraWideSpan = Math.Max(wideSpan + 3, (int)Math.Round(sampleRadius * .145));
        int wideWindowSpan = Math.Max(extraWideSpan + 4, (int)Math.Round(sampleRadius * .22));
        double[][] wideResponses = BuildConcaveSectorResponses(sectorRaw, Math.Max(2, sampleRadius * .015),
            [(wideSpan, wideSpan), (extraWideSpan, wideSpan), (wideSpan, broadSpan), (extraWideSpan, broadSpan), (broadSpan, wideSpan)]);

        var candidates = new List<RingReading>();
        foreach (var (innerRegion, innerRadius, outerRegion, outerRadius) in intervals)
        {
            // Search over the directional union [minLower, maxUpper], then verify per-direction ordering on fitted ellipses.
            double minLower = RingBandBoundary(primary, innerRegion, innerRadius, inner: true);
            double maxUpper = RingBandBoundary(primary, outerRegion, outerRadius, inner: false);
            int first = Math.Max(start, (int)Math.Ceiling(minLower / step) + gap);
            int standardLast = Math.Min(length - windowSpan - 2, (int)Math.Floor(maxUpper / step) - gap);
            int extendedLast = Math.Min(length - narrowSpan - 2, (int)Math.Floor(maxUpper / step) - gap);
            if (extendedLast - first < narrowSpan * 2) continue;

            IReadOnlyList<RingReading> narrowMedium = [];
            if (standardLast - first >= narrowSpan * 2)
            {
                var mediumCandidates = EstimateInInterval(signal, width, height, primary, step, sampleRadius,
                    mediumResponses, first, standardLast, mediumSpan, windowSpan, requiredProminence * .5,
                    innerRegion, innerRadius, outerRegion, outerRadius, token);
                var narrowCandidates = EstimateInInterval(signal, width, height, primary, step, sampleRadius,
                    narrowResponses, first, standardLast, narrowSpan, windowSpan, requiredProminence * .5,
                    innerRegion, innerRadius, outerRegion, outerRadius, token);
                narrowMedium = MergeIntervalCandidates(primary, mediumCandidates, narrowCandidates, step);
            }

            var wideCandidates = EstimateExtendedInInterval(signal, width, height, primary, step, sampleRadius,
                sectorRaw, wideResponses, start, gap, wideSpan, wideWindowSpan, Math.Max(broadSpan, wideSpan * 3 / 4), isWideScale: true, requiredProminence * .5,
                innerRegion, innerRadius, outerRegion, outerRadius, token);
            var intervalCandidates = MergeIntervalCandidates(primary, wideCandidates, narrowMedium, step);

            if (intervalCandidates.Count == 0)
            {
                var mediumExtended = EstimateExtendedInInterval(signal, width, height, primary, step, sampleRadius,
                    sectorRaw, mediumResponses, start, gap, mediumSpan, Math.Max(windowSpan, (int)Math.Round(sampleRadius * .09)), 2, isWideScale: false, requiredProminence * .5,
                    innerRegion, innerRadius, outerRegion, outerRadius, token);
                var narrowExtended = EstimateExtendedInInterval(signal, width, height, primary, step, sampleRadius,
                    sectorRaw, narrowResponses, start, gap, narrowSpan, Math.Max(windowSpan, (int)Math.Round(sampleRadius * .07)), 2, isWideScale: false, requiredProminence * .5,
                    innerRegion, innerRadius, outerRegion, outerRadius, token);
                intervalCandidates = MergeIntervalCandidates(primary, mediumExtended, narrowExtended, step);
                if (intervalCandidates.Count == 0)
                {
                    // At large displacements the radial peak no longer follows a sinusoid.
                    intervalCandidates = EstimateExtendedInInterval(signal, width, height, primary, step, sampleRadius,
                        sectorRaw, mediumResponses, start, gap, mediumSpan, Math.Max(windowSpan, (int)Math.Round(sampleRadius * .09)), 2,
                        isWideScale: false, requiredProminence * .5, innerRegion, innerRadius, outerRegion, outerRadius, token, circularTrack: true);
                }
            }

            candidates.AddRange(intervalCandidates);
        }

        var result = new List<RingReading>();
        foreach (var candidate in candidates.OrderByDescending(c => c.Band.Prominence * c.Coverage))
        {
            if (result.Any(v => BandsOverlapOnPrimary(primary, v, candidate, step))) continue;
            result.Add(candidate);
            if (result.Count == needed) break;
        }
        return result;
    }

    private static IReadOnlyList<RingReading> MergeIntervalCandidates(RotatedRect primary,
        IReadOnlyList<RingReading> first, IReadOnlyList<RingReading> second, double step)
    {
        var merged = new List<RingReading>();
        foreach (var candidate in first.Concat(second).OrderByDescending(c => c.Band.Prominence * c.Coverage))
        {
            if (merged.Any(v => BandsOverlapOnPrimary(primary, v, candidate, step))) continue;
            merged.Add(candidate);
        }
        return merged;
    }

    private static bool BandsOverlapOnPrimary(RotatedRect primary, RingReading a, RingReading b, double step)
    {
        double[] aInner = RingDirectionalRadii(primary, a.Region, a.Band.Left * step);
        double[] aOuter = RingDirectionalRadii(primary, a.Region, a.Band.Right * step, a.OuterClamp);
        double[] bInner = RingDirectionalRadii(primary, b.Region, b.Band.Left * step);
        double[] bOuter = RingDirectionalRadii(primary, b.Region, b.Band.Right * step, b.OuterClamp);
        for (int s = 0; s < RingTraceSectors; s++)
        {
            if (aInner[s] <= bOuter[s] && bInner[s] <= aOuter[s]) return true;
        }
        return false;
    }

    private static bool RingFitsBetween(RotatedRect primary, RotatedRect region, double bandInner, double bandOuter,
        RotatedRect? innerRegion, double innerLimit, RotatedRect? outerRegion, double outerLimit)
    {
        double[] lower = RingDirectionalRadii(primary, innerRegion, innerLimit);
        double[] upper = RingDirectionalRadii(primary, outerRegion, outerLimit);
        double[] candidateInner = RingDirectionalRadii(primary, region, bandInner);
        double[] candidateOuter = RingDirectionalRadii(primary, region, bandOuter);
        for (int s = 0; s < RingTraceSectors; s++)
        {
            if (candidateInner[s] <= lower[s] || candidateOuter[s] >= upper[s]) return false;
        }
        return true;
    }

    private static bool RingFitsBetweenExtended(RotatedRect primary, RotatedRect region, double bandInner, double bandPeak,
        double bandOuter, double step, RotatedRect? innerRegion, double innerLimit, RotatedRect? outerRegion, double outerLimit)
    {
        double[] lower = RingDirectionalRadii(primary, innerRegion, innerLimit);
        double[] upper = RingDirectionalRadii(primary, outerRegion, outerLimit);
        double[] candidateInner = RingDirectionalRadii(primary, region, bandInner);
        double[] candidatePeak = RingDirectionalRadii(primary, region, bandPeak);
        double[] candidateOuter = RingDirectionalRadii(primary, region, bandOuter);
        int freeOuterSectors = 0;
        for (int s = 0; s < RingTraceSectors; s++)
        {
            if (candidateInner[s] <= lower[s] || candidatePeak[s] >= upper[s]) return false;
            double minClearBand = Math.Max(2 * step, (candidateOuter[s] - candidateInner[s]) * .5);
            if (upper[s] - candidateInner[s] < minClearBand) return false;
            if (candidateOuter[s] < upper[s]) freeOuterSectors++;
        }
        return freeOuterSectors >= RingTraceSectors * 2 / 3;
    }

    private static double[] RingDirectionalRadii(RotatedRect primary, RotatedRect? region, double radius,
        RingOuterClamp? outerClamp = null)
    {
        var radii = new double[RingTraceSectors];
        if (region is not { } fitted)
        {
            Array.Fill(radii, radius);
            return radii;
        }
        // Sample densely around the fitted ellipse and bin by angle around primary so opposite sides never cross-contaminate.
        Array.Fill(radii, double.NaN);
        double primaryScale = (primary.Size.Width + primary.Size.Height) / 4;
        double primaryAngle = primary.Angle * Math.PI / 180;
        double cos = Math.Cos(primaryAngle), sin = Math.Sin(primaryAngle);
        const int samples = RingTraceSectors * 4;
        for (int k = 0; k < samples; k++)
        {
            double angle = 2 * Math.PI * k / samples;
            double clampedRadius = ClampRadiusAlongRay(fitted, radius, angle, outerClamp);
            var pt = RingPoint(fitted, clampedRadius, angle);
            double dx = pt.X - primary.Center.X, dy = pt.Y - primary.Center.Y;
            double u = (dx * cos + dy * sin) / (primary.Size.Width / 2);
            double v = (-dx * sin + dy * cos) / (primary.Size.Height / 2);
            double r = Math.Sqrt(u * u + v * v) * primaryScale;
            double theta = Math.Atan2(v, u);
            if (theta < 0) theta += 2 * Math.PI;
            int sector = (int)(theta / (2 * Math.PI) * RingTraceSectors) % RingTraceSectors;
            radii[sector] = double.IsNaN(radii[sector]) ? r : (radii[sector] + r) * .5;
        }
        for (int s = 0; s < RingTraceSectors; s++)
        {
            if (!double.IsNaN(radii[s])) continue;
            int prev = (s + RingTraceSectors - 1) % RingTraceSectors, next = (s + 1) % RingTraceSectors;
            radii[s] = !double.IsNaN(radii[prev]) ? radii[prev] : !double.IsNaN(radii[next]) ? radii[next] : radius;
        }
        return radii;
    }

    private static double[][] BuildConcaveSectorResponses(double[][] sectorRaw, double sigma, (int Left, int Right)[] spans)
    {
        int length = sectorRaw[0].Length;
        int maxLeft = spans.Max(s => s.Left), maxRight = spans.Max(s => s.Right);
        var responses = new double[RingTraceSectors][];
        for (int s = 0; s < RingTraceSectors; s++)
        {
            var smooth = SmoothRingProfile(sectorRaw[s], sigma);
            var contrast = new double[length];
            // By Jensen's inequality, any weighted chord excess y(r) - (sR*y(r-sL) + sL*y(r+sR))/(sL+sR) is <= 0
            // on linear or convex quadratic halos, while asymmetric spans avoid stepping onto an adjacent bright ring wall.
            for (int r = maxLeft; r < length - maxRight; r++)
            {
                double best = double.NegativeInfinity;
                foreach (var (sL, sR) in spans)
                {
                    double chord = (sR * smooth[r - sL] + sL * smooth[r + sR]) / (sL + sR);
                    double excess = smooth[r] - chord;
                    if (excess > best) best = excess;
                }
                contrast[r] = best;
            }
            responses[s] = contrast;
        }
        return responses;
    }

    private static IReadOnlyList<RingReading> EstimateInInterval(float[] signal, int width, int height, RotatedRect primary,
        double step, double sampleRadius, double[][] sectorResponses, int first, int last, int scaleSpan,
        int windowSpan, double minimumResponse, RotatedRect? innerRegion, double innerLimit,
        RotatedRect? outerRegion, double outerLimit, CancellationToken token)
    {
        double maxOffset = Math.Max(windowSpan, sampleRadius * .08);
        List<RingTrack> proposals = ProposeSinusoidalTracks(sectorResponses, first, last, scaleSpan, maxOffset, minimumResponse);
        if (proposals.Count == 0) return [];

        var accepted = new List<RingReading>();
        double radiusAgreement = Math.Max(2.5, scaleSpan * .55);
        double centerAgreement = Math.Max(3.0, scaleSpan * .7);
        double supportThreshold = minimumResponse * .45;
        foreach (var seed in proposals)
        {
            token.ThrowIfCancellationRequested();
            int searchLeft = Math.Max(first, (int)Math.Floor(seed.Radius - maxOffset - scaleSpan));
            int searchRight = Math.Min(last, (int)Math.Ceiling(seed.Radius + maxOffset + scaleSpan));
            // Fit independently on even and odd sectors and cross-validate each track on the opposite parity.
            var evenFit = RefineRingTrack(sectorResponses, seed, searchLeft, searchRight, maxOffset, minimumResponse, 0);
            var oddFit = RefineRingTrack(sectorResponses, seed, searchLeft, searchRight, maxOffset, minimumResponse, 1);
            double dx = evenFit.OffsetX - oddFit.OffsetX, dy = evenFit.OffsetY - oddFit.OffsetY;
            if (Math.Abs(evenFit.Radius - oddFit.Radius) > radiusAgreement
                || Math.Sqrt(dx * dx + dy * dy) > centerAgreement) continue;

            var quadrantSupport = new int[4];
            for (int i = 0; i < RingTraceSectors; i++)
            {
                var track = i % 2 == 0 ? oddFit : evenFit;
                if (RingTrackResponse(sectorResponses[i], RingSectorDirections[i], track) > supportThreshold)
                    quadrantSupport[i * 4 / RingTraceSectors]++;
            }
            int supported = quadrantSupport.Sum();
            if (supported < RingTraceSectors * 2 / 3 || quadrantSupport.Min() < RingTraceSectors / 10) continue;

            double measuredRadius = (evenFit.Radius + oddFit.Radius) * .5;
            double offsetX = (evenFit.OffsetX + oddFit.OffsetX) * .5, offsetY = (evenFit.OffsetY + oddFit.OffsetY) * .5;
            var center = RingPoint(primary, Math.Sqrt(offsetX * offsetX + offsetY * offsetY) * step, Math.Atan2(offsetY, offsetX));
            var region = new RotatedRect(new Point2f((float)center.X, (float)center.Y),
                new Size2f((float)(primary.Size.Width * measuredRadius / sampleRadius),
                    (float)(primary.Size.Height * measuredRadius / sampleRadius)), primary.Angle);

            int expected = (int)Math.Round(measuredRadius);
            int firstRadius = expected - windowSpan, lastRadius = expected + windowSpan;
            if (firstRadius < 2) continue;
            double regionSafeOuter = ComputeMaxInBoundsOuterFactor(region, measuredRadius * step, width, height);
            if ((int)Math.Floor(regionSafeOuter * measuredRadius) <= lastRadius) continue;

            int count = lastRadius - firstRadius + 1;
            double[] aligned = SampleRing(signal, width, height, region, step, lastRadius + 1, token, firstRadius);
            var rawMedian = new double[count];
            var rawMean = new double[count];
            FillRingProfiles(aligned, rawMedian, rawMean, token, 0, count);
            double[] rawProfile = SmoothRingProfile(rawMedian, Math.Max(1, sampleRadius * .0025));
            // Gaussian scale-space is variation-diminishing in 1D: it suppresses 12-bit quantization ripples without creating false extrema on monotonic knees.
            double[] bandProfile = SmoothRingProfile(rawMedian, Math.Max(2, sampleRadius * .006));

            int peakSearch = Math.Max(3, windowSpan * 2 / 3);
            RingBand? band = FindAlignedCandidateBand(bandProfile, windowSpan, peakSearch, minimumResponse);
            if (band == null) continue;

            var imageBand = new RingBand(band.Peak + firstRadius, band.Left + firstRadius, band.Right + firstRadius,
                band.LeftBase + firstRadius, band.RightBase + firstRadius, band.Prominence);
            if (!RingFitsBetween(primary, region, imageBand.Left * step, imageBand.Right * step,
                innerRegion, innerLimit, outerRegion, outerLimit)) continue;
            if (!HasOppositeRayPeak(aligned, count, firstRadius, imageBand, sampleRadius, minimumResponse)) continue;

            RingReading reading = ReadRingBand(aligned, count, imageBand, minimumResponse * .15, localBackground: true, firstRadius: firstRadius);
            if (reading.Mean <= reading.Background || reading.Coverage < 2.0 / 3) continue;

            double combinedCoverage = Math.Min((double)supported / RingTraceSectors, reading.Coverage);
            var verified = reading with
            {
                Region = region,
                Coverage = combinedCoverage,
                Estimated = true,
                AlignedProfile = rawProfile,
                AlignedFirstRadius = firstRadius,
            };
            int existingIndex = accepted.FindIndex(v => BandsOverlapOnPrimary(primary, v, verified, step));
            if (existingIndex < 0)
                accepted.Add(verified);
            else if (verified.Band.Prominence > accepted[existingIndex].Band.Prominence)
                accepted[existingIndex] = verified;
        }
        return accepted;
    }

    private static List<RingTrack> ProposeSinusoidalTracks(double[][] sectorResponses, int first, int last,
        int scaleSpan, double maxOffset, double minimumResponse)
    {
        double peakFloor = minimumResponse * .35;
        var sectorPeaks = new int[RingTraceSectors][];
        var evenActive = new List<int>();
        for (int s = 0; s < RingTraceSectors; s++)
        {
            int[] peaks = FindRingPeaks(sectorResponses[s], first, last)
                .Where(p => sectorResponses[s][p] >= peakFloor)
                .OrderByDescending(p => sectorResponses[s][p])
                .Take(3).ToArray();
            sectorPeaks[s] = peaks;
            if (s % 2 == 0 && peaks.Length > 0) evenActive.Add(s);
        }

        var scored = new List<(RingTrack Track, int Inliers, double Score)>();
        double tolerance = Math.Max(3.0, scaleSpan * .65);

        void Consider(RingTrack candidate)
        {
            double offset = Math.Sqrt(candidate.OffsetX * candidate.OffsetX + candidate.OffsetY * candidate.OffsetY);
            if (!double.IsFinite(offset) || offset > maxOffset || candidate.Radius < first || candidate.Radius > last)
                return;
            int inliers = 0;
            double responseSum = 0;
            double cap = minimumResponse * 4;
            for (int s = 0; s < RingTraceSectors; s += 2)
            {
                double predicted = candidate.Radius
                    + candidate.OffsetX * RingSectorDirections[s].X
                    + candidate.OffsetY * RingSectorDirections[s].Y;
                if (predicted < first || predicted >= last) continue;
                responseSum += Math.Clamp(RingTrackResponse(sectorResponses[s], RingSectorDirections[s], candidate), -cap, cap);
                foreach (int p in sectorPeaks[s])
                {
                    if (Math.Abs(p - predicted) <= tolerance) { inliers++; break; }
                }
            }
            if (inliers >= RingTraceSectors / 6)
                scored.Add((candidate, inliers, responseSum));
        }

        // 1. Concentric seeds for nearly concentric weak shoulder rings.
        int length = sectorResponses[0].Length;
        var meanResponse = new double[length];
        double capValue = minimumResponse * 4;
        for (int r = first; r <= last; r++)
        {
            double sum = 0;
            for (int s = 0; s < RingTraceSectors; s++) sum += Math.Clamp(sectorResponses[s][r], -capValue, capValue);
            meanResponse[r] = sum / RingTraceSectors;
        }
        foreach (int peak in FindRingPeaks(meanResponse, first + 1, last - 1)
            .Where(p => meanResponse[p] >= minimumResponse * .3)
            .OrderByDescending(p => meanResponse[p]).Take(4))
        {
            Consider(new RingTrack(peak, 0, 0));
        }

        // 2. Closed-form 3-point sinusoidal RANSAC for eccentric rings whose concentric profile is smeared out.
        if (evenActive.Count >= 12)
        {
            var random = new Random(7331);
            for (int attempt = 0; attempt < 96; attempt++)
            {
                int i0 = evenActive[random.Next(evenActive.Count)];
                int i1 = evenActive[random.Next(evenActive.Count)];
                int i2 = evenActive[random.Next(evenActive.Count)];
                if (i0 == i1 || i1 == i2 || i0 == i2) continue;
                double c0 = RingSectorDirections[i0].X, s0 = RingSectorDirections[i0].Y;
                double c1 = RingSectorDirections[i1].X, s1 = RingSectorDirections[i1].Y;
                double c2 = RingSectorDirections[i2].X, s2 = RingSectorDirections[i2].Y;
                double det = (c1 - c0) * (s2 - s0) - (s1 - s0) * (c2 - c0);
                if (Math.Abs(det) < .2) continue;

                double r0 = sectorPeaks[i0][random.Next(sectorPeaks[i0].Length)];
                double r1 = sectorPeaks[i1][random.Next(sectorPeaks[i1].Length)];
                double r2 = sectorPeaks[i2][random.Next(sectorPeaks[i2].Length)];
                double ox = ((r1 - r0) * (s2 - s0) - (s1 - s0) * (r2 - r0)) / det;
                double oy = ((c1 - c0) * (r2 - r0) - (r1 - r0) * (c2 - c0)) / det;
                double radius = r0 - ox * c0 - oy * s0;
                Consider(new RingTrack(radius, ox, oy));
            }
        }

        var selected = new List<RingTrack>();
        foreach (var item in scored.OrderByDescending(x => x.Inliers).ThenByDescending(x => x.Score))
        {
            if (selected.Any(t => Math.Abs(t.Radius - item.Track.Radius) <= scaleSpan
                && Math.Abs(t.OffsetX - item.Track.OffsetX) <= scaleSpan
                && Math.Abs(t.OffsetY - item.Track.OffsetY) <= scaleSpan)) continue;
            selected.Add(item.Track);
            if (selected.Count == 5) break;
        }
        return selected;
    }

    private static RingBand? FindAlignedCandidateBand(double[] profile, int center, int searchRadius, double minimumProminence,
        double minimumTopologicalProminence = 0, int minimumWidth = 2)
    {
        int n = profile.Length;
        int searchStart = Math.Max(2, center - searchRadius);
        int searchEnd = Math.Min(n - 3, center + searchRadius);
        if (searchEnd <= searchStart) return null;

        // Require an actual two-sided radial peak after eccentric alignment so halo slope knees are rejected,
        // then bound [left, right] at half chord-height between [leftBase, rightBase] to prevent asymmetric halo bias.
        RingBand? best = null;
        foreach (int peak in FindRingPeaks(profile, searchStart, searchEnd))
        {
            RingBand topo = FindRingCandidateBand(profile, peak, 0, n - 1);
            if (topo.Prominence <= minimumTopologicalProminence || topo.LeftBase >= peak || topo.RightBase <= peak)
                continue;

            int lb = topo.LeftBase, rb = topo.RightBase;
            int span = Math.Max(1, rb - lb);
            double yl = profile[lb], yr = profile[rb];
            double Chord(int i) => yl + (yr - yl) * (i - lb) / span;

            // Tighten chord feet to the lower tangent inside [lb, rb] so adjacent shelves cannot widen the ring.
            for (int pass = 0; pass < 2; pass++)
            {
                int nextL = lb, nextR = rb;
                double minExL = 0, minExR = 0;
                for (int i = lb; i < peak; i++)
                {
                    double ex = profile[i] - Chord(i);
                    if (ex <= minExL + 1e-12) { minExL = ex; nextL = i; }
                }
                for (int i = peak + 1; i <= rb; i++)
                {
                    double ex = profile[i] - Chord(i);
                    if (ex <= minExR + 1e-12) { minExR = ex; nextR = i; }
                }
                if (nextL == lb && nextR == rb) break;
                lb = nextL; rb = nextR;
                span = Math.Max(1, rb - lb);
                yl = profile[lb]; yr = profile[rb];
            }

            int centeredPeak = peak;
            double maxChordExcess = profile[peak] - Chord(peak);
            for (int i = lb + 1; i < rb; i++)
            {
                double ex = profile[i] - Chord(i);
                if (ex > maxChordExcess) { maxChordExcess = ex; centeredPeak = i; }
            }
            if (maxChordExcess < minimumProminence) continue;
            double halfExcess = maxChordExcess * .5;
            int left = centeredPeak, right = centeredPeak;
            while (left > lb && profile[left - 1] - Chord(left - 1) >= halfExcess) left--;
            while (right < rb && profile[right + 1] - Chord(right + 1) >= halfExcess) right++;
            if (right - left < minimumWidth || left <= 0 || right >= n - 1) continue;

            var candidate = new RingBand(centeredPeak, left, right, lb, rb, maxChordExcess);
            if (best == null || candidate.Prominence > best.Prominence)
                best = candidate;
        }
        return best;
    }

    private static IReadOnlyList<RingReading> EstimateExtendedInInterval(float[] signal, int width, int height,
        RotatedRect primary, double step, double sampleRadius, double[][] sectorRaw, double[][] sectorResponses, int start, int gap,
        int scaleSpan, int windowSpan, int minimumBandWidth, bool isWideScale, double minimumResponse,
        RotatedRect? innerRegion, double innerLimit, RotatedRect? outerRegion, double outerLimit, CancellationToken token, bool circularTrack = false)
    {
        int length = sectorResponses[0].Length;
        double[] lowerRadii = RingDirectionalRadii(primary, innerRegion, innerLimit);
        double[] upperRadii = RingDirectionalRadii(primary, outerRegion, outerLimit);
        var sectorBounds = new (int First, int Last)[RingTraceSectors];
        int minFirst = length, maxLast = 0, usableSectors = 0;
        for (int s = 0; s < RingTraceSectors; s++)
        {
            int sFirst = Math.Max(start, (int)Math.Ceiling(lowerRadii[s] / step) + gap);
            int sLast = Math.Min(length - 3, (int)Math.Floor(upperRadii[s] / step) - gap);
            sectorBounds[s] = (sFirst, sLast);
            if (sLast - sFirst >= 6)
            {
                usableSectors++;
                if (sFirst < minFirst) minFirst = sFirst;
                if (sLast > maxLast) maxLast = sLast;
            }
        }
        if (usableSectors < RingTraceSectors * 2 / 3 || maxLast <= minFirst) return [];

        double maxOffset = circularTrack ? (maxLast - minFirst) * .5 : Math.Max(windowSpan, sampleRadius * .20);
        List<RingTrack> proposals = ProposeExtendedRingTracks(sectorRaw, sectorResponses, sectorBounds, minFirst, maxLast,
            sampleRadius, scaleSpan, maxOffset, minimumResponse, isWideScale, circularTrack, out double responseCap);
        if (proposals.Count == 0) return [];

        var accepted = new List<RingReading>();
        double radiusAgreement = Math.Max(3.0, scaleSpan * .55);
        double centerAgreement = Math.Max(4.0, scaleSpan * .7);
        double supportThreshold = minimumResponse * .45;
        RotatedRect outerBoundaryEllipse = outerRegion ?? primary;
        double outerGuard = Math.Max(2 * step, sampleRadius * .005 * step);
        double outerAllowedRadius = Math.Max(2 * step, outerLimit - outerGuard);

        foreach (var seed in proposals)
        {
            token.ThrowIfCancellationRequested();
            int searchLeft = Math.Max(minFirst, (int)Math.Floor(seed.Radius - maxOffset - scaleSpan));
            int searchRight = Math.Min(maxLast, (int)Math.Ceiling(seed.Radius + maxOffset + scaleSpan));
            var evenFit = RefineExtendedRingTrack(sectorResponses, sectorBounds, seed, searchLeft, searchRight, maxOffset, scaleSpan, minimumResponse, responseCap, 0);
            var oddFit = RefineExtendedRingTrack(sectorResponses, sectorBounds, seed, searchLeft, searchRight, maxOffset, scaleSpan, minimumResponse, responseCap, 1);
            double dx = evenFit.OffsetX - oddFit.OffsetX, dy = evenFit.OffsetY - oddFit.OffsetY;
            if (Math.Abs(evenFit.Radius - oddFit.Radius) > radiusAgreement
                || Math.Sqrt(dx * dx + dy * dy) > centerAgreement) continue;

            var quadrantSupport = new int[4];
            for (int i = 0; i < RingTraceSectors; i++)
            {
                var track = i % 2 == 0 ? oddFit : evenFit;
                double predicted = track.RadiusAt(RingSectorDirections[i]);
                if (predicted < sectorBounds[i].First || predicted > sectorBounds[i].Last) continue;
                if (RingTrackResponse(sectorResponses[i], predicted) > supportThreshold)
                    quadrantSupport[i * 4 / RingTraceSectors]++;
            }
            int supported = quadrantSupport.Sum();
            if (supported < RingTraceSectors * 2 / 3 || quadrantSupport.Min() < RingTraceSectors / 10) continue;

            double measuredRadius = (evenFit.Radius + oddFit.Radius) * .5;
            double offsetX = (evenFit.OffsetX + oddFit.OffsetX) * .5, offsetY = (evenFit.OffsetY + oddFit.OffsetY) * .5;
            if (Math.Sqrt(offsetX * offsetX + offsetY * offsetY) > measuredRadius * .75) continue;

            var center = RingPoint(primary, Math.Sqrt(offsetX * offsetX + offsetY * offsetY) * step, Math.Atan2(offsetY, offsetX));
            if (RingRadiusAt(outerBoundaryEllipse, center.X, center.Y) >= outerAllowedRadius) continue;

            var region = new RotatedRect(new Point2f((float)center.X, (float)center.Y),
                new Size2f((float)(primary.Size.Width * measuredRadius / sampleRadius),
                    (float)(primary.Size.Height * measuredRadius / sampleRadius)), primary.Angle);

            int expected = (int)Math.Round(measuredRadius);
            int firstRadius = Math.Max(2, expected - windowSpan);
            double regionSafeOuter = ComputeMaxInBoundsOuterFactor(region, measuredRadius * step, width, height);
            int maxSafeRadius = (int)Math.Floor(regionSafeOuter * measuredRadius) - 1;
            int lastRadius = Math.Min(expected + windowSpan, maxSafeRadius);
            if (expected - firstRadius < 4 || lastRadius - expected < 4) continue;

            int count = lastRadius - firstRadius + 1;
            double[] aligned = SampleRing(signal, width, height, region, step, lastRadius + 1, token, firstRadius);

            // Mask out ray samples that enter an already-detected neighbouring ring or the primary ring.
            var rayMinRadius = new int[RingAngles];
            var rayMaxRadius = new int[RingAngles];
            var outerClampSpec = new RingOuterClamp(outerBoundaryEllipse, outerAllowedRadius);
            for (int a = 0; a < RingAngles; a++)
            {
                double angle = a * 2 * Math.PI / RingAngles;
                double maxR = ClampRadiusAlongRay(region, lastRadius * step, angle, outerClampSpec) / step;
                rayMaxRadius[a] = Math.Clamp((int)Math.Floor(maxR), firstRadius - 1, lastRadius);
                if (innerRegion is { } innerEllipse)
                {
                    double minTarget = innerLimit + outerGuard;
                    var startPt = RingPoint(region, firstRadius * step, angle);
                    if (RingRadiusAt(innerEllipse, startPt.X, startPt.Y) >= minTarget)
                    {
                        rayMinRadius[a] = firstRadius;
                    }
                    else
                    {
                        int lo = firstRadius, hi = lastRadius + 1;
                        while (lo < hi)
                        {
                            int mid = (lo + hi) / 2;
                            var pt = RingPoint(region, mid * step, angle);
                            if (RingRadiusAt(innerEllipse, pt.X, pt.Y) >= minTarget) hi = mid;
                            else lo = mid + 1;
                        }
                        rayMinRadius[a] = lo;
                    }
                }
                else
                {
                    rayMinRadius[a] = firstRadius;
                }
            }

            var unoccludedMedian = new double[count];
            var usable = new bool[count];
            var scratch = new List<double>(RingAngles);
            for (int idx = 0; idx < count; idx++)
            {
                int r = firstRadius + idx;
                scratch.Clear();
                uint quadMask = 0;
                for (int a = 0; a < RingAngles; a++)
                {
                    if (r < rayMinRadius[a] || r > rayMaxRadius[a]) continue;
                    scratch.Add(aligned[a * count + idx]);
                    quadMask |= 1u << (a * 4 / RingAngles);
                }
                if (scratch.Count >= RingAngles * 3 / 8 && BitOperations.PopCount(quadMask) >= 2)
                {
                    usable[idx] = true;
                    unoccludedMedian[idx] = RingMedian(scratch.ToArray());
                }
            }

            int expectedIndex = expected - firstRadius;
            if (!usable[expectedIndex]) continue;
            int usableStart = expectedIndex, usableEnd = expectedIndex;
            while (usableStart > 0 && usable[usableStart - 1]) usableStart--;
            while (usableEnd + 1 < count && usable[usableEnd + 1]) usableEnd++;
            int usableLength = usableEnd - usableStart + 1;
            if (expectedIndex - usableStart < 4 || usableEnd - expectedIndex < 4) continue;

            var slice = new double[usableLength];
            Array.Copy(unoccludedMedian, usableStart, slice, 0, usableLength);
            double[] rawProfile = SmoothRingProfile(slice, Math.Max(1, sampleRadius * .0025));
            double[] bandProfile = SmoothRingProfile(slice, Math.Max(2, sampleRadius * (isWideScale ? .008 : .006)));

            int peakSearch = Math.Max(4, windowSpan * 2 / 3);
            double minTopoProminence = minimumResponse * (isWideScale ? 1.0 : .5);
            RingBand? band = FindAlignedCandidateBand(bandProfile, expectedIndex - usableStart, peakSearch,
                minimumResponse, minTopoProminence, minimumBandWidth);
            if (band == null) continue;

            int alignedFirst = firstRadius + usableStart;
            var imageBand = new RingBand(band.Peak + alignedFirst, band.Left + alignedFirst, band.Right + alignedFirst,
                band.LeftBase + alignedFirst, band.RightBase + alignedFirst, band.Prominence);
            if (!RingFitsBetweenExtended(primary, region, imageBand.Left * step, imageBand.Peak * step, imageBand.Right * step,
                step, innerRegion, innerLimit, outerRegion, outerLimit)) continue;
            if (!HasOppositeRayPeak(aligned, count, firstRadius, imageBand, sampleRadius, minimumResponse, rayMinRadius, rayMaxRadius)) continue;

            bool needsOuterClamp = false;
            for (int a = 0; a < RingAngles; a++)
            {
                if (rayMaxRadius[a] < imageBand.Right) { needsOuterClamp = true; break; }
            }
            RingOuterClamp? appliedClamp = needsOuterClamp ? outerClampSpec : null;

            RingReading reading = ReadClampedRingBand(aligned, count, imageBand, rayMinRadius, rayMaxRadius,
                bandProfile[band.LeftBase], bandProfile[band.RightBase], minimumResponse * .15, firstRadius);
            if (reading.Mean <= reading.Background || reading.Coverage < 2.0 / 3) continue;

            double combinedCoverage = Math.Min((double)supported / RingTraceSectors, reading.Coverage);
            var verified = reading with
            {
                Region = region,
                Coverage = combinedCoverage,
                Estimated = true,
                AlignedProfile = rawProfile,
                AlignedFirstRadius = alignedFirst,
                OuterClamp = appliedClamp,
            };
            int existingIndex = accepted.FindIndex(v => BandsOverlapOnPrimary(primary, v, verified, step));
            if (existingIndex < 0)
                accepted.Add(verified);
            else if (verified.Band.Prominence > accepted[existingIndex].Band.Prominence)
                accepted[existingIndex] = verified;
        }
        return accepted;
    }

    // Opposite rays cancel a planar illumination gradient. A monotone pupil edge then
    // stays monotone, even when the ordinary angular median changes rays with radius.
    private static bool HasOppositeRayPeak(double[] polar, int rayLength, int firstRadius, RingBand band,
        double sampleRadius, double minimumResponse, int[]? rayMin = null, int[]? rayMax = null)
    {
        const int half = RingAngles / 2;
        var pairs = new List<int>(half);
        for (int a = 0; a < half; a++)
        {
            int opposite = a + half;
            if (rayMin != null && (rayMin[a] > band.LeftBase || rayMin[opposite] > band.LeftBase)) continue;
            if (rayMax != null && (rayMax[a] < band.RightBase || rayMax[opposite] < band.RightBase)) continue;
            pairs.Add(a * rayLength);
        }
        // If the neighbouring ring masks most diameters, retain the masked sector validation.
        if (pairs.Count < half / 2) return true;

        var samples = new double[pairs.Count];
        var profile = new double[band.RightBase - band.LeftBase + 1];
        for (int i = 0; i < profile.Length; i++)
        {
            int r = band.LeftBase - firstRadius + i;
            for (int p = 0; p < pairs.Count; p++)
            {
                int index = pairs[p] + r;
                samples[p] = (polar[index] + polar[index + half * rayLength]) * .5;
            }
            profile[i] = RingMedian(samples);
        }
        var smooth = SmoothRingProfile(profile, Math.Max(1, sampleRadius * .0025));
        int first = Math.Max(1, band.Left - band.LeftBase);
        int end = Math.Min(smooth.Length - 1, band.Right - band.LeftBase + 1);
        return FindRingPeaks(smooth, first, end).Any(peak =>
            FindRingCandidateBand(smooth, peak, 0, smooth.Length - 1).Prominence >= minimumResponse * .15);
    }

    private static RingReading ReadClampedRingBand(double[] polar, int rayLength, RingBand band,
        int[] rayMinRadius, int[] rayMaxRadius, double fallbackLeftBaseValue, double fallbackRightBaseValue,
        double minimumContrast, int firstRadius)
    {
        double total = 0, totalBackground = 0, weights = 0;
        var sectors = new double[24];
        var sectorCounts = new int[24];
        for (int a = 0; a < RingAngles; a++)
        {
            int rayLeft = Math.Max(band.Left, rayMinRadius[a]);
            int rayRight = Math.Min(band.Right, rayMaxRadius[a]);
            if (rayRight < rayLeft) continue;

            int ray = a * rayLength - firstRadius;
            int leftBaseIndex = Math.Max(band.LeftBase, rayMinRadius[a]);
            double leftBaseValue = fallbackLeftBaseValue;
            if (leftBaseIndex <= rayLeft)
            {
                leftBaseValue = polar[ray + leftBaseIndex];
                for (int r = leftBaseIndex + 1; r < rayLeft; r++)
                    if (polar[ray + r] < leftBaseValue) { leftBaseValue = polar[ray + r]; leftBaseIndex = r; }
            }
            else
            {
                leftBaseIndex = band.LeftBase;
            }

            int rightBaseIndex = band.RightBase;
            double rightBaseValue = fallbackRightBaseValue;
            if (rayMaxRadius[a] > band.Right)
            {
                int maxBase = Math.Min(band.RightBase, rayMaxRadius[a]);
                rightBaseIndex = maxBase;
                rightBaseValue = polar[ray + maxBase];
                for (int r = band.Right + 1; r < maxBase; r++)
                    if (polar[ray + r] < rightBaseValue) { rightBaseValue = polar[ray + r]; rightBaseIndex = r; }
            }

            double sum = 0, background = 0, weight = 0;
            int denom = Math.Max(1, rightBaseIndex - leftBaseIndex);
            for (int r = rayLeft; r <= rayRight; r++)
            {
                double t = Math.Clamp((double)(r - leftBaseIndex) / denom, 0, 1);
                double b = leftBaseValue * (1 - t) + rightBaseValue * t;
                sum += polar[ray + r] * r;
                background += b * r;
                weight += r;
            }
            total += sum;
            totalBackground += background;
            weights += weight;
            int sectorIndex = a * sectors.Length / RingAngles;
            sectors[sectorIndex] += (sum - background) / Math.Max(1, weight);
            sectorCounts[sectorIndex]++;
        }
        int supportedSectors = 0;
        int validSectors = 0;
        for (int s = 0; s < sectors.Length; s++)
        {
            if (sectorCounts[s] == 0) continue;
            validSectors++;
            if (sectors[s] / sectorCounts[s] > minimumContrast) supportedSectors++;
        }
        double coverage = validSectors == 0 ? 0 : (double)supportedSectors / sectors.Length;
        return new RingReading(band, total / Math.Max(1, weights), totalBackground / Math.Max(1, weights), coverage);
    }

    private static List<RingTrack> ProposeExtendedRingTracks(double[][] sectorRaw, double[][] sectorResponses,
        (int First, int Last)[] sectorBounds, int minFirst, int maxLast, double sampleRadius, int scaleSpan,
        double maxOffset, double minimumResponse, bool isWideScale, bool circularTrack, out double responseCap)
    {
        double peakFloor = minimumResponse * .35;
        var sectorPeaks = new int[RingTraceSectors][];
        var evenActive = new List<int>();
        var topHeights = new List<double>(RingTraceSectors);
        for (int s = 0; s < RingTraceSectors; s++)
        {
            var (sFirst, sLast) = sectorBounds[s];
            int[] peaks = sLast - sFirst >= 4
                ? FindRingPeaks(sectorResponses[s], sFirst, sLast)
                    .Where(p => sectorResponses[s][p] >= peakFloor)
                    .OrderByDescending(p => sectorResponses[s][p])
                    .Take(3).ToArray()
                : [];
            sectorPeaks[s] = peaks;
            if (peaks.Length > 0) topHeights.Add(sectorResponses[s][peaks[0]]);
            if (s % 2 == 0 && peaks.Length > 0) evenActive.Add(s);
        }

        topHeights.Sort();
        double upperQuartile = topHeights.Count > 0 ? topHeights[topHeights.Count * 3 / 4] : 0;
        // Scale the outlier cap with the ring's own upper-quartile sector response so strong broad rings
        // do not flatten into a constant plateau under the 4x noise-floor clip.
        double cap = Math.Max(minimumResponse * 4, upperQuartile * 1.35);
        responseCap = cap;

        var scored = new List<(RingTrack Track, int Inliers, double Score)>();
        double tolerance = Math.Clamp(scaleSpan * .32, 3.5, 22.0);

        void Consider(RingTrack candidate)
        {
            double offset = Math.Sqrt(candidate.OffsetX * candidate.OffsetX + candidate.OffsetY * candidate.OffsetY);
            if (!double.IsFinite(offset) || offset > maxOffset || offset > candidate.Radius * .75
                || candidate.Radius < minFirst || candidate.Radius > maxLast)
                return;
            int inliers = 0;
            double responseSum = 0;
            for (int s = 0; s < RingTraceSectors; s += 2)
            {
                double predicted = candidate.RadiusAt(RingSectorDirections[s]);
                if (predicted < sectorBounds[s].First || predicted > sectorBounds[s].Last) continue;
                responseSum += Math.Clamp(RingTrackResponse(sectorResponses[s], predicted), -cap, cap);
                foreach (int p in sectorPeaks[s])
                {
                    if (Math.Abs(p - predicted) <= tolerance) { inliers++; break; }
                }
            }
            if (inliers >= RingTraceSectors / 6)
                scored.Add((candidate, inliers, responseSum));
        }

        int length = sectorResponses[0].Length;
        var meanResponse = new double[length];
        for (int r = minFirst; r <= maxLast; r++)
        {
            double sum = 0;
            int count = 0;
            for (int s = 0; s < RingTraceSectors; s++)
            {
                if (r < sectorBounds[s].First || r > sectorBounds[s].Last) continue;
                sum += Math.Clamp(sectorResponses[s][r], -cap, cap);
                count++;
            }
            meanResponse[r] = count >= RingTraceSectors / 2 ? sum / count : 0;
        }
        foreach (int peak in FindRingPeaks(meanResponse, minFirst + 1, maxLast - 1)
            .Where(p => meanResponse[p] >= minimumResponse * .3)
            .OrderByDescending(p => meanResponse[p]).Take(4))
        {
            Consider(new RingTrack(peak, 0, 0, circularTrack));
        }

        if (evenActive.Count >= 12)
        {
            var random = new Random(7331);
            for (int attempt = 0; attempt < 256; attempt++)
            {
                int i0 = evenActive[random.Next(evenActive.Count)];
                int i1 = evenActive[random.Next(evenActive.Count)];
                int i2 = evenActive[random.Next(evenActive.Count)];
                if (i0 == i1 || i1 == i2 || i0 == i2) continue;
                double c0 = RingSectorDirections[i0].X, s0 = RingSectorDirections[i0].Y;
                double c1 = RingSectorDirections[i1].X, s1 = RingSectorDirections[i1].Y;
                double c2 = RingSectorDirections[i2].X, s2 = RingSectorDirections[i2].Y;
                double det = (c1 - c0) * (s2 - s0) - (s1 - s0) * (c2 - c0);
                if (Math.Abs(det) < .2) continue;

                double r0 = sectorPeaks[i0][random.Next(sectorPeaks[i0].Length)];
                double r1 = sectorPeaks[i1][random.Next(sectorPeaks[i1].Length)];
                double r2 = sectorPeaks[i2][random.Next(sectorPeaks[i2].Length)];
                if (circularTrack)
                {
                    // Circumcenter of the three observed peaks in the primary ellipse's normalized plane.
                    double x0 = r0 * c0, y0 = r0 * s0;
                    double x1 = r1 * c1 - x0, y1 = r1 * s1 - y0;
                    double x2 = r2 * c2 - x0, y2 = r2 * s2 - y0;
                    double determinant = 2 * (x1 * y2 - x2 * y1);
                    if (Math.Abs(determinant) < 1) continue;
                    double q1 = x1 * x1 + y1 * y1, q2 = x2 * x2 + y2 * y2;
                    double dx = (q1 * y2 - y1 * q2) / determinant;
                    double dy = (x1 * q2 - q1 * x2) / determinant;
                    Consider(new RingTrack(Math.Sqrt(dx * dx + dy * dy), x0 + dx, y0 + dy, Circular: true));
                    continue;
                }
                double ox = ((r1 - r0) * (s2 - s0) - (s1 - s0) * (r2 - r0)) / det;
                double oy = ((c1 - c0) * (r2 - r0) - (r1 - r0) * (c2 - c0)) / det;
                double radius = r0 - ox * c0 - oy * s0;
                Consider(new RingTrack(radius, ox, oy));
            }
        }

        // Broad plateau rings have sharp rising inner cliffs even when their plateau tops are flat.
        // Propose tracks anchored to the inner rising edge and shift outward into the plateau.
        if (isWideScale)
        {
            int edgeSpan = Math.Max(3, (int)Math.Round(sampleRadius * .018));
            double edgeSigma = Math.Max(1.5, sampleRadius * .01);
            var edgeSectors = new List<(int Sector, int Radius)>();
            for (int s = 0; s < RingTraceSectors; s += 2)
            {
                int eFirst = Math.Max(3 * edgeSpan, sectorBounds[s].First);
                int eLast = Math.Min(length - 3 * edgeSpan - 1, sectorBounds[s].Last - edgeSpan);
                if (eLast - eFirst < 4 * edgeSpan) continue;
                double[] sm = SmoothRingProfile(sectorRaw[s], edgeSigma);
                double EdgeSlope(int r) => sm[r + edgeSpan] - sm[r - edgeSpan];
                int bestEdge = -1;
                double bestSlope = minimumResponse * 3;
                for (int r = eFirst; r <= eLast; r++)
                {
                    double sl = EdgeSlope(r);
                    if (sl <= bestSlope || sl <= EdgeSlope(r - 1) || sl < EdgeSlope(r + 1)) continue;
                    if (sl - Math.Max(EdgeSlope(r - 2 * edgeSpan), EdgeSlope(r + 2 * edgeSpan)) < minimumResponse * 1.5) continue;
                    bestEdge = r;
                    bestSlope = sl;
                }
                if (bestEdge > 0) edgeSectors.Add((s, bestEdge));
            }
            if (edgeSectors.Count >= 12)
            {
                var edgeRandom = new Random(9173);
                double edgeTolerance = Math.Max(4.0, edgeSpan * 1.1);
                RingTrack? bestEdgeTrack = null;
                int bestEdgeInliers = 0;
                for (int attempt = 0; attempt < 128; attempt++)
                {
                    var p0 = edgeSectors[edgeRandom.Next(edgeSectors.Count)];
                    var p1 = edgeSectors[edgeRandom.Next(edgeSectors.Count)];
                    var p2 = edgeSectors[edgeRandom.Next(edgeSectors.Count)];
                    if (p0.Sector == p1.Sector || p1.Sector == p2.Sector || p0.Sector == p2.Sector) continue;
                    double c0 = RingSectorDirections[p0.Sector].X, s0 = RingSectorDirections[p0.Sector].Y;
                    double c1 = RingSectorDirections[p1.Sector].X, s1 = RingSectorDirections[p1.Sector].Y;
                    double c2 = RingSectorDirections[p2.Sector].X, s2 = RingSectorDirections[p2.Sector].Y;
                    double det = (c1 - c0) * (s2 - s0) - (s1 - s0) * (c2 - c0);
                    if (Math.Abs(det) < .2) continue;
                    double ox = ((p1.Radius - p0.Radius) * (s2 - s0) - (s1 - s0) * (p2.Radius - p0.Radius)) / det;
                    double oy = ((c1 - c0) * (p2.Radius - p0.Radius) - (p1.Radius - p0.Radius) * (c2 - c0)) / det;
                    double edgeR = p0.Radius - ox * c0 - oy * s0;
                    double off = Math.Sqrt(ox * ox + oy * oy);
                    if (!double.IsFinite(off) || off > maxOffset || edgeR < minFirst) continue;
                    int edgeInliers = edgeSectors.Count(e =>
                        Math.Abs(e.Radius - (edgeR + ox * RingSectorDirections[e.Sector].X + oy * RingSectorDirections[e.Sector].Y)) <= edgeTolerance);
                    if (edgeInliers > bestEdgeInliers)
                    {
                        bestEdgeInliers = edgeInliers;
                        bestEdgeTrack = new RingTrack(edgeR, ox, oy);
                    }
                }
                if (bestEdgeTrack is { } edge && bestEdgeInliers >= RingTraceSectors / 4)
                {
                    Consider(edge with { Radius = edge.Radius + scaleSpan * .75 });
                    Consider(edge with { Radius = edge.Radius + scaleSpan });
                }
            }
        }

        double radiusDedup = Math.Max(4.0, scaleSpan * .45);
        double offsetDedup = Math.Clamp(scaleSpan * .3, 4.0, 18.0);
        var selected = new List<RingTrack>();
        foreach (var item in scored.OrderByDescending(x => x.Inliers).ThenByDescending(x => x.Score))
        {
            if (selected.Any(t => Math.Abs(t.Radius - item.Track.Radius) <= radiusDedup
                && Math.Abs(t.OffsetX - item.Track.OffsetX) <= offsetDedup
                && Math.Abs(t.OffsetY - item.Track.OffsetY) <= offsetDedup)) continue;
            selected.Add(item.Track);
            if (selected.Count == 6) break;
        }
        return selected;
    }

    private static RingTrack RefineExtendedRingTrack(double[][] responses, (int First, int Last)[] sectorBounds,
        RingTrack seed, int start, int end, double maxOffset, int scaleSpan, double minimumResponse, double responseCap, int parity)
    {
        int profileLength = responses[0].Length;
        var best = seed;
        double score = Score(best);
        double startDelta = 8;
        while (startDelta * 2 <= Math.Max(16, scaleSpan / 3.0)) startDelta *= 2;
        for (double delta = startDelta; delta >= .5; delta /= 2)
        {
            for (int iteration = 0; iteration < 8; iteration++)
            {
                var prior = best;
                for (int sign = -1; sign <= 1; sign += 2)
                {
                    double shift = sign * delta;
                    Try(prior with { Radius = prior.Radius + shift });
                    Try(prior with { OffsetX = prior.OffsetX + shift });
                    Try(prior with { OffsetY = prior.OffsetY + shift });
                }
                if (best == prior) break;
            }
        }
        return best;

        void Try(RingTrack candidate)
        {
            double candidateScore = Score(candidate);
            if (candidateScore > score)
            {
                score = candidateScore;
                best = candidate;
            }
        }

        double Score(RingTrack candidate)
        {
            double dx = candidate.OffsetX, dy = candidate.OffsetY;
            double offsetSquared = dx * dx + dy * dy;
            double offset = Math.Sqrt(offsetSquared);
            if (offset > maxOffset || offset > candidate.Radius * .75 || candidate.Radius < start || candidate.Radius > end
                || candidate.Radius - offset < 2 || candidate.Radius + offset >= profileLength - 2)
                return double.NegativeInfinity;
            double sum = 0;
            int active = 0;
            for (int i = parity; i < responses.Length; i += 2)
            {
                double predicted = candidate.RadiusAt(RingSectorDirections[i]);
                if (predicted < sectorBounds[i].First || predicted > sectorBounds[i].Last) continue;
                sum += Math.Clamp(RingTrackResponse(responses[i], predicted), -responseCap, responseCap);
                active++;
            }
            if (active < responses.Length / 4) return double.NegativeInfinity;
            return sum / (responses.Length / 2) - minimumResponse * .15 * offsetSquared / Math.Max(1, maxOffset * maxOffset);
        }
    }

    private static double RingBandBoundary(RotatedRect primary, RotatedRect? region, double radius, bool inner)
    {
        if (region is not { } fitted) return radius;
        double bound = inner ? double.PositiveInfinity : 0;
        foreach (var direction in RingSectorDirections)
        {
            var point = RingPoint(fitted, radius, Math.Atan2(direction.Y, direction.X));
            double at = RingRadiusAt(primary, point.X, point.Y);
            bound = inner ? Math.Min(bound, at) : Math.Max(bound, at);
        }
        return bound;
    }

    private static RingTrack RefineRingTrack(double[][] responses, RingTrack seed, int start, int end,
        double maxOffset, double minimumResponse, int parity)
    {
        int profileLength = responses[0].Length;
        var best = seed;
        double score = Score(best);
        for (double delta = 8; delta >= .5; delta /= 2)
        {
            for (int iteration = 0; iteration < 8; iteration++)
            {
                var prior = best;
                for (int sign = -1; sign <= 1; sign += 2)
                {
                    double shift = sign * delta;
                    Try(prior with { Radius = prior.Radius + shift });
                    Try(prior with { OffsetX = prior.OffsetX + shift });
                    Try(prior with { OffsetY = prior.OffsetY + shift });
                }
                if (best == prior) break;
            }
        }
        return best;

        void Try(RingTrack candidate)
        {
            double candidateScore = Score(candidate);
            if (candidateScore > score)
            {
                score = candidateScore;
                best = candidate;
            }
        }

        double Score(RingTrack candidate)
        {
            double dx = candidate.OffsetX, dy = candidate.OffsetY;
            double offsetSquared = dx * dx + dy * dy;
            double offset = Math.Sqrt(offsetSquared);
            if (offset > maxOffset || candidate.Radius < start || candidate.Radius > end
                || candidate.Radius - offset < 2 || candidate.Radius + offset >= profileLength - 2)
                return double.NegativeInfinity;
            double sum = 0;
            double cap = minimumResponse * 4;
            for (int i = parity; i < responses.Length; i += 2)
                sum += Math.Clamp(RingTrackResponse(responses[i], RingSectorDirections[i], candidate), -cap, cap);
            return sum / (responses.Length / 2) - minimumResponse * .15 * offsetSquared / Math.Max(1, maxOffset * maxOffset);
        }
    }

    private static double RingTrackResponse(double[] profile, (double X, double Y) direction, RingTrack candidate)
    {
        return RingTrackResponse(profile, candidate.RadiusAt(direction));
    }

    private static double RingTrackResponse(double[] profile, double radius)
    {
        int index = (int)radius;
        if ((uint)index >= (uint)(profile.Length - 1)) return 0;
        double fraction = radius - index;
        return profile[index] * (1 - fraction) + profile[index + 1] * fraction;
    }

    private static IEnumerable<RingBand> FindGhostSeeds(double[] profile, double[] coarseProfile,
        int start, int end, double requiredProminence)
    {
        var coarseBands = FindRingPeaks(coarseProfile, start, end)
            .Select(peak => FindRingCandidateBand(coarseProfile, peak, start, end))
            .Where(band => band.Prominence >= requiredProminence).ToArray();
        foreach (int peak in FindRingPeaks(profile, start, end))
        {
            RingBand band = FindRingCandidateBand(profile, peak, start, end);
            if (band.Prominence < requiredProminence || band.Right - band.Left < 2
                || band.Left <= start || band.Right >= end) continue;
            // Confirm the region at a second scale, allowing the top of a broad plateau to drift.
            if (coarseBands.Any(coarse => coarse.Left <= band.Right && band.Left <= coarse.Right)) yield return band;
        }
    }

    private static RingBand[][] FindRingTraceBands(double[] polar, int length, double primaryRadius,
        int start, double step, double requiredProminence, double primaryInnerRadius, int workers, CancellationToken token)
    {
        int traceEnd = Math.Min(length - 2, (int)(primaryInnerRadius / step) - 1);
        var result = new RingBand[RingTraceSectors][];
        double sigma = Math.Max(1, primaryRadius * .0025 / step);
        if (workers == 1)
            FillRingTraceBandRange(result, polar, length, start, traceEnd, sigma, requiredProminence, token, 0, result.Length);
        else
            ProcessRingRanges(result.Length, workers, token, (first, end) =>
                FillRingTraceBandRange(result, polar, length, start, traceEnd, sigma, requiredProminence, token, first, end));
        return result;
    }

    private static void FillRingTraceBandRange(RingBand[][] result, double[] polar, int length, int start, int traceEnd,
        double sigma, double requiredProminence, CancellationToken token, int first, int end)
    {
        const int anglesPerSector = RingAngles / RingTraceSectors;
        var sectorProfile = new double[length];
        var smooth = new double[length];
        var samples = new double[anglesPerSector];
        var bands = new List<RingBand>();
        // Peak detection reads the adjacent lower radius, and band extrema include traceEnd.
        int profileStart = start - 1, profileEnd = traceEnd + 1;
        for (int sector = first; sector < end; sector++)
        {
            token.ThrowIfCancellationRequested();
            FillRingMedianWindow(polar, sectorProfile, samples, sector * anglesPerSector, profileStart, profileEnd, sigma);
            SmoothRingProfile(sectorProfile, sigma, profileStart, profileEnd, smooth);
            // Follow all inner peaks so both horns of a displaced ring can
            // support a trace. Every proposed ring uses these same bands.
            bands.Clear();
            foreach (int peak in FindRingPeaks(smooth, start, traceEnd))
            {
                RingBand band = FindRingCandidateBand(smooth, peak, start, traceEnd);
                if (band.Prominence < requiredProminence || band.Right - band.Left < 2
                    || band.Left <= start || band.Right >= traceEnd) continue;
                bands.Add(band);
            }
            result[sector] = bands.ToArray();
        }
    }

    private static RingReading RefineGhostRing(float[] signal, int width, int height, RotatedRect primary,
        double[] polar, int length, RingBand seed, RingBand[][] traceBands, double step,
        double requiredProminence, double primaryInnerRadius, CancellationToken token)
    {
        var reading = TryRefineGhostRing(signal, width, height, primary, polar, length, seed, traceBands,
            step, requiredProminence, primaryInnerRadius, preferNearest: false, token);
        // A brighter neighbouring ring must not steal the trace of a weaker candidate.
        return reading.Region.HasValue ? reading : TryRefineGhostRing(signal, width, height, primary, polar,
            length, seed, traceBands, step, requiredProminence, primaryInnerRadius, preferNearest: true, token);
    }

    private static RingReading TryRefineGhostRing(float[] signal, int width, int height, RotatedRect primary,
        double[] polar, int length, RingBand seed, RingBand[][] traceBands, double step,
        double requiredProminence, double primaryInnerRadius, bool preferNearest, CancellationToken token)
    {
        var original = ReadRingBand(polar, length, seed, requiredProminence * .2);
        double primaryRadius = (primary.Size.Width + primary.Size.Height) / 4;
        int padding = Math.Max(seed.Right - seed.Left, (int)(primaryRadius * .1 / step));
        const int sectors = RingTraceSectors, anglesPerSector = RingAngles / sectors;
        var points = new List<Point2f>();
        for (int sector = 0; sector < sectors; sector++)
        {
            token.ThrowIfCancellationRequested();
            RingBand? nearest = null;
            foreach (RingBand band in traceBands[sector])
            {
                // Preserve the ring's identity when another brighter ring is nearby.
                if (nearest == null || (preferNearest
                    ? Math.Abs((band.Left + band.Right) * .5 - seed.Peak) < Math.Abs((nearest.Left + nearest.Right) * .5 - seed.Peak)
                    : band.Prominence > nearest.Prominence)) nearest = band;
            }
            if (nearest == null) continue;
            // Use the band centre: a flat maximum can wander across a broad ring under tiny noise.
            double radial = (nearest.Left + nearest.Right) * .5 * step;
            double angle = (sector * anglesPerSector + (anglesPerSector - 1) * .5) * 2 * Math.PI / RingAngles;
            var point = RingPoint(primary, radial, angle);
            points.Add(new Point2f((float)point.X, (float)point.Y));
        }
        if (points.Count < sectors * 2 / 3) return original;

        RotatedRect? robust = FitGhostEllipse(points, primaryRadius, Math.Max(2 * step, (seed.Right - seed.Left) * step * .1));
        if (!robust.HasValue) return original;
        RotatedRect fit = robust.Value;
        double residual = 0;
        for (int iteration = 0; iteration < 2; iteration++)
        {
            if (!IsUsableGhostEllipse(fit, primaryRadius)) return original;
            double radius = (fit.Size.Width + fit.Size.Height) / 4;
            double[] errors = points.Select(p => Math.Abs(RingRadiusAt(fit, p.X, p.Y) - radius)).ToArray();
            residual = RingMedian((double[])errors.Clone());
            double cutoff = Math.Max(2 * step, 4 * residual);
            var retained = points.Where((p, index) => errors[index] <= cutoff).ToList();
            if (retained.Count < sectors * 2 / 3) return original;
            points = retained;
            fit = Cv2.FitEllipse(points);
        }
        if (!IsUsableGhostEllipse(fit, primaryRadius)) return original;
        double fittedRadius = (fit.Size.Width + fit.Size.Height) / 4;
        if (Math.Abs(fittedRadius - seed.Peak * step) > padding * step)
            return original;
        double fitSafeOuter = ComputeMaxInBoundsOuterFactor(fit, fittedRadius, width, height);
        if (fitSafeOuter < 1.12) return original;

        // A concentric ring already has an unbiased geometry. Require shape displacement
        // larger than the fitted trace uncertainty before changing its measurement coordinates.
        double[] radii = Enumerable.Range(0, sectors).Select(i =>
        {
            var point = RingPoint(fit, (fit.Size.Width + fit.Size.Height) / 4, i * 2 * Math.PI / sectors);
            return RingRadiusAt(primary, point.X, point.Y);
        }).ToArray();
        double average = radii.Average();
        double displacement = Math.Sqrt(radii.Average(r => (r - average) * (r - average)));
        if (displacement <= Math.Max(2 * step, 3 * residual)) return original;

        int refinedLength = fitSafeOuter < 1.3
            ? (int)Math.Floor(fittedRadius * fitSafeOuter / step) + 1
            : (int)Math.Ceiling(fittedRadius * 1.3 / step) + 1;
        int expected = (int)Math.Round(fittedRadius / step);
        int searchLeft = Math.Max(3, expected - padding), searchRight = Math.Min(refinedLength - 2, expected + padding);
        if (searchRight <= searchLeft + 2) return original;
        var profile = new double[refinedLength];
        var values = new double[RingAngles];
        double sigma = Math.Max(1, primaryRadius * .0025 / step);
        var (firstRadius, endRadius) = RingMedianSupport(refinedLength, searchLeft - 1, searchRight + 1, sigma);
        double[] refinedPolar = SampleRing(signal, width, height, fit, step, refinedLength, token, firstRadius, endRadius);
        FillRingMedianWindow(refinedPolar, profile, values, 0, searchLeft - 1, searchRight + 1, sigma, firstRadius);
        profile = SmoothRingProfile(profile, sigma, searchLeft - 1, searchRight + 1);
        var refinedBands = FindRingPeaks(profile, searchLeft, searchRight)
            .Select(peak => FindRingCandidateBand(profile, peak, searchLeft, searchRight))
            .Where(band => band.Prominence >= requiredProminence && band.Left > searchLeft
                && band.Right < searchRight && band.Right - band.Left >= 2).ToArray();
        if (refinedBands.Length == 0) return original;
        // The primary-ring halo can rise above the weak peak near the search boundary.
        // Select an actual local peak belonging to this fitted ring, not that rising shoulder.
        RingBand refinedBand = refinedBands.MinBy(band => Math.Abs(band.Peak - expected))!;
        // The independently fitted region must stay inside the main image, not sample its bright edge.
        for (int i = 0; i < sectors; i++)
        {
            var point = RingPoint(fit, refinedBand.Right * step, i * 2 * Math.PI / sectors);
            if (RingRadiusAt(primary, point.X, point.Y) >= primaryInnerRadius) return original;
        }
        var reading = ReadRingBand(refinedPolar, endRadius - firstRadius, refinedBand, requiredProminence * .2, localBackground: true, firstRadius);
        // A nearby primary halo can raise the shared radial background on one side of a
        // displaced ring. Use the independently tracked sectors for its support check.
        double coverage = Math.Min((double)points.Count / sectors, reading.Coverage);
        if (coverage < 2.0 / 3) return original;
        int sliceCount = searchRight - searchLeft + 1;
        var alignedSlice = new double[sliceCount];
        Array.Copy(profile, searchLeft, alignedSlice, 0, sliceCount);
        return reading with { Region = fit, Coverage = coverage, AlignedProfile = alignedSlice, AlignedFirstRadius = searchLeft };
    }

    private static void FillRingMedianWindow(double[] polar, double[] profile, double[] samples, int firstAngle,
        int start, int endExclusive, double sigma, int firstRadius = 0)
    {
        var (first, end) = RingMedianSupport(profile.Length, start, endExclusive, sigma);
        int rayLength = polar.Length / RingAngles;
        for (int r = first; r < end; r++)
        {
            for (int a = 0, offset = firstAngle * rayLength + r - firstRadius; a < samples.Length; a++, offset += rayLength)
                samples[a] = polar[offset];
            profile[r] = RingMedian(samples);
        }
    }

    // Include the full Gaussian support for every requested radius.
    private static (int First, int End) RingMedianSupport(int length, int start, int endExclusive, double sigma)
    {
        int half = RingSmoothingRadius(sigma);
        return (Math.Max(0, start - half), Math.Min(length, endExclusive + half));
    }

    private static bool IsUsableGhostEllipse(RotatedRect ellipse, double primaryRadius)
        => float.IsFinite(ellipse.Center.X) && float.IsFinite(ellipse.Center.Y)
            && float.IsFinite(ellipse.Size.Width) && float.IsFinite(ellipse.Size.Height)
            && ellipse.Size.Width > 4 && ellipse.Size.Height > 4
            && Math.Min(ellipse.Size.Width, ellipse.Size.Height) / Math.Max(ellipse.Size.Width, ellipse.Size.Height) >= .6
            && Math.Max(ellipse.Size.Width, ellipse.Size.Height) < primaryRadius * 2;

    private static RotatedRect? FitGhostEllipse(List<Point2f> points, double primaryRadius, double tolerance, int minimumSupport = RingTraceSectors * 2 / 3)
    {
        // Neighbouring rings or dust can supply an occasional wrong radial peak. A plain
        // least-squares ellipse lets those points move the whole region; use bounded consensus first.
        var random = new Random(7331);
        RotatedRect? best = null;
        int bestCount = 0;
        double bestError = double.PositiveInfinity;
        var selected = new HashSet<int>();
        for (int attempt = 0; attempt < 64; attempt++)
        {
            selected.Clear();
            while (selected.Count < 6) selected.Add(random.Next(points.Count));
            RotatedRect ellipse = Cv2.FitEllipse(selected.Select(i => points[i]));
            if (!IsUsableGhostEllipse(ellipse, primaryRadius)) continue;
            double radius = (ellipse.Size.Width + ellipse.Size.Height) / 4;
            double[] errors = points.Select(p => Math.Abs(RingRadiusAt(ellipse, p.X, p.Y) - radius)).ToArray();
            int count = errors.Count(e => e <= tolerance);
            double error = errors.Where(e => e <= tolerance).Sum();
            if (count > bestCount || count == bestCount && error < bestError)
            { best = ellipse; bestCount = count; bestError = error; }
        }
        return bestCount >= minimumSupport ? best : null;
    }

    private static double RingRadiusAt(RotatedRect ellipse, double x, double y)
    {
        double rotation = ellipse.Angle * Math.PI / 180, cos = Math.Cos(rotation), sin = Math.Sin(rotation);
        double dx = x - ellipse.Center.X, dy = y - ellipse.Center.Y;
        double u = (dx * cos + dy * sin) / (ellipse.Size.Width / 2), v = (-dx * sin + dy * cos) / (ellipse.Size.Height / 2);
        return Math.Sqrt(u * u + v * v) * (ellipse.Size.Width + ellipse.Size.Height) / 4;
    }
}
