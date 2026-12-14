// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace ColorVision.ImageEditor.Algorithms;

public sealed partial class DisplayMetrologyProvider
{
    // A unilateral rising contour can be useful to inspect even when its outer flank cannot
    // be separated from a neighbouring ghost. Its geometry supplies no photometric band.
    private static RotatedRect? FindOccludedGhostContour(double[] polar, int length, RotatedRect primary, double step,
        RingReading outerRing, double requiredProminence, float[] signal, int width, int height, bool calibrated, CancellationToken token,
        out double coverage, out (double Mean, double Coverage)? initial)
    {
        coverage = 0;
        initial = null;
        double radius = (primary.Size.Width + primary.Size.Height) / 4;
        double sigma = Math.Max(1, radius * .01 / step);
        int span = Math.Max(3, (int)Math.Round(radius * .018 / step));
        int guard = Math.Max(2 * span, 2 * (outerRing.Band.Right - outerRing.Band.Left));
        int start = Math.Max(3 * span, (int)Math.Ceiling(radius * .15 / step));
        double[] boundary = RingDirectionalRadii(primary, outerRing.Region, outerRing.Band.Left * step);
        double tolerance = Math.Max(2 * step, span * step);
        var edge = new Point2f?[RingTraceSectors];
        var even = new List<Point2f>();
        var odd = new List<Point2f>();
        var samples = new double[RingAngles / RingTraceSectors];
        var profile = new double[length];

        for (int sector = 0; sector < RingTraceSectors; sector++)
        {
            token.ThrowIfCancellationRequested();
            int end = Math.Min(length - 3 * span - 1, (int)Math.Floor(boundary[sector] / step) - guard);
            if (end - start < 4 * span) continue;
            int profileStart = start - 3 * span;
            FillRingMedianWindow(polar, profile, samples, sector * samples.Length, profileStart, end + 3 * span + 1, sigma);
            double[] smoothed = SmoothRingProfile(profile, sigma, profileStart, end + 3 * span + 1);
            double Slope(int r) => smoothed[r + span] - smoothed[r - span];

            // A localized gradient maximum rejects linear or convex halos and the excluded
            // upstream shoulder of the measured outer ring. Both flanks of the slope must turn.
            int best = -1;
            double strongest = 2 * requiredProminence;
            for (int r = start; r <= end; r++)
            {
                double strength = Slope(r);
                if (strength <= strongest || strength <= Slope(r - 1) || strength < Slope(r + 1)) continue;
                if (strength - Math.Max(Slope(r - 2 * span), Slope(r + 2 * span)) < requiredProminence) continue;
                best = r;
                strongest = strength;
            }
            if (best < 0) continue;

            double angle = 2 * Math.PI * (sector + .45) / RingTraceSectors;
            var point = RingPoint(primary, best * step, angle);
            var pixel = new Point2f((float)point.X, (float)point.Y);
            edge[sector] = pixel;
            (sector % 2 == 0 ? even : odd).Add(pixel);
        }

        const int halfSupport = RingTraceSectors / 3;
        if (even.Count < halfSupport || odd.Count < halfSupport) return null;
        var evenFit = FitGhostEllipse(even, radius, tolerance, halfSupport);
        var oddFit = FitGhostEllipse(odd, radius, tolerance, halfSupport);
        if (evenFit == null || oddFit == null) return null;

        var inliers = new List<Point2f>();
        var support = new int[4];
        for (int sector = 0; sector < RingTraceSectors; sector++)
        {
            if (edge[sector] is not { } pixel) continue;
            RotatedRect heldOut = sector % 2 == 0 ? oddFit.Value : evenFit.Value;
            double fittedRadius = (heldOut.Size.Width + heldOut.Size.Height) / 4;
            if (Math.Abs(RingRadiusAt(heldOut, pixel.X, pixel.Y) - fittedRadius) > tolerance) continue;
            inliers.Add(pixel);
            int quadrant = sector * 4 / RingTraceSectors;
            support[quadrant]++;
        }

        if (inliers.Count < 2 * halfSupport || support.Min() < RingTraceSectors / 8) return null;
        var contour = Cv2.FitEllipse(inliers);
        if (!IsUsableGhostEllipse(contour, radius)) return null;
        var outerCenter = outerRing.Region?.Center ?? primary.Center;
        double dx = contour.Center.X - outerCenter.X, dy = contour.Center.Y - outerCenter.Y;
        if (dx * dx + dy * dy <= 4 * tolerance * tolerance) return null;
        if (!TryMeasureInnerFlank(signal, width, height, primary, contour, outerRing, step, requiredProminence, calibrated, token, out initial))
            return null;
        coverage = (double)inliers.Count / RingTraceSectors;
        return contour;
    }

    private static bool TryMeasureInnerFlank(float[] signal, int width, int height, RotatedRect primary, RotatedRect contour,
        RingReading outerRing, double step, double requiredProminence, bool calibrated, CancellationToken token,
        out (double Mean, double Coverage)? initial)
    {
        initial = null;
        double radius = (primary.Size.Width + primary.Size.Height) / 4;
        double contourRadius = (contour.Size.Width + contour.Size.Height) / 4;
        int edge = (int)Math.Round(contourRadius / step);
        double sigma = Math.Max(1, .01 * radius / step);
        int span = Math.Max(3, (int)Math.Round(.018 * radius / step));
        if (edge < 6 * span) return false;

        // Equal angular sectors must follow the fitted inner ring. A displaced ring subtends a different
        // angle at the primary centre, which otherwise biases the apparent length of its visible arc.
        double[] outerEdge = RingDirectionalRadii(contour, outerRing.Region ?? primary, outerRing.Band.Left * step);
        double maxRadius = outerEdge.Max();
        double safeRadius = maxRadius * Math.Min(1, ComputeMaxInBoundsOuterFactor(contour, maxRadius, width, height));
        if (safeRadius < contourRadius) return false;
        int length = (int)Math.Floor(safeRadius / step) + 1;
        int guard = Math.Max(RingSmoothingRadius(sigma), outerRing.Band.Right - outerRing.Band.Left);
        double[] polar = SampleRing(signal, width, height, contour, step, length, token);
        var returnSupport = new int[4];
        var profile = new double[length];
        var smooth = new double[length];
        var samples = new double[RingAngles / RingTraceSectors];
        var quadrantSupport = new int[4];
        double sum = 0, weight = 0;

        for (int sector = 0; sector < RingTraceSectors; sector++)
        {
            token.ThrowIfCancellationRequested();
            int start = edge + span;
            int end = Math.Min(length - 1 - RingSmoothingRadius(sigma), (int)Math.Floor(outerEdge[sector] / step) - guard);
            if (end - start + 1 < 2 * span) continue;
            int firstAngle = sector * samples.Length;
            FillRingMedianWindow(polar, profile, samples, firstAngle, edge - 6 * span, end + 1, sigma);
            SmoothRingProfile(profile, sigma, edge - 6 * span, end + 1, smooth);

            // Follow the fitted rising edge to a two-sided peak before the neighbouring ring.
            // A sector ending on a rising shoulder supplies no photometric band.
            if (smooth[start] - smooth[edge - span] < 2 * requiredProminence) continue;
            // Subtract the dark-side slope so a tilted background beyond a pupil cannot supply a return.
            double backgroundSlope = smooth[edge - 4 * span] - smooth[edge - 6 * span];
            double returnThreshold = Math.Min(0, backgroundSlope) - requiredProminence;
            bool hasReturn = false;
            for (int r = edge + 2 * span; r <= end - span; r++)
            {
                if (smooth[r + span] - smooth[r - span] >= returnThreshold) continue;
                hasReturn = true;
                break;
            }
            if (!hasReturn) continue;
            returnSupport[sector * 4 / RingTraceSectors]++;
            if (!calibrated) continue;

            RingBand? band = null;
            foreach (int peak in FindRingPeaks(smooth, start, end))
            {
                var candidate = FindRingCandidateBand(smooth, peak, edge - 3 * span, end);
                double rise = smooth[peak] - smooth[candidate.LeftBase];
                // A small ripple on top of the rising edge does not define its outer flank.
                if (candidate.LeftBase > start || candidate.Prominence < Math.Max(2 * requiredProminence, .1 * rise)
                    || candidate.Right - candidate.Left + 1 < 2 * span) continue;
                if (band == null || candidate.Prominence > band.Prominence) band = candidate;
            }
            if (band == null) continue;

            // The smooth profile only selects the sector interval. Integrate all original Y
            // samples with their polar area weights; keep the local background in the estimate.
            for (int angle = firstAngle; angle < firstAngle + samples.Length; angle++)
            {
                int offset = angle * length;
                for (int r = band.Left; r <= band.Right; r++)
                {
                    sum += polar[offset + r] * r;
                    weight += r;
                }
            }
            quadrantSupport[sector * 4 / RingTraceSectors]++;
        }

        static bool EnoughArc(int[] counts) => counts.Sum() >= RingTraceSectors / 3
            && counts.Count(count => count >= RingTraceSectors / 16) >= 2;
        if (!EnoughArc(returnSupport)) return false;
        if (EnoughArc(quadrantSupport) && double.IsFinite(sum) && sum > 0 && weight > 0)
            initial = (sum / weight, (double)quadrantSupport.Sum() / RingTraceSectors);
        return true;
    }
}
