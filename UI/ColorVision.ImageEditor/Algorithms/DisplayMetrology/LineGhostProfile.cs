// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Algorithms;
using OpenCvSharp;
using System;
using System.Linq;
using System.Threading;

namespace ColorVision.ImageEditor.Algorithms;

public sealed partial class DisplayMetrologyProvider
{
    // Replay the actual five bands (including a shortened aperture) in original pixel coordinates.
    // Plot measured intensities, never a synthesized pair of peaks from the fitted positions.
    internal static (double[] Positions, double[] Values) ReadLineProfile(AlgorithmImageBuffer strip, LineGhostPoint point,
        bool vertical, bool calibrated, CancellationToken token)
    {
        const int bands = 5;
        int size = point.SampleLength / bands;
        int across = vertical ? strip.Width : strip.Height;
        int origin = vertical ? point.X : point.Y;
        var signal = new ProfileSignal(strip, calibrated, new Rect(0, 0, strip.Width, strip.Height), token);
        var profiles = new double[bands][];
        for (int b = 0; b < bands; b++)
        {
            token.ThrowIfCancellationRequested();
            profiles[b] = ProjectLineBand(signal, vertical, 0, across, b * size, size);
        }

        // Align the strips at their band centres. Keep both fitted positions as interpolation
        // knots, so markers sit on the measured trace even when the centres are subpixel.
        double step = point.Slope * size;
        int margin = Math.Max(16, (int)Math.Ceiling(point.DistancePx / 2));
        int start = Math.Max(origin + (int)Math.Ceiling(2 * Math.Abs(step)), (int)Math.Floor(Math.Min(point.Primary, point.Ghost)) - margin);
        int end = Math.Min(origin + across - 1 - (int)Math.Ceiling(2 * Math.Abs(step)), (int)Math.Ceiling(Math.Max(point.Primary, point.Ghost)) + margin);
        double[] positions = Enumerable.Range(start, end - start + 1).Select(x => (double)x)
            .Append(point.Primary).Append(point.Ghost).Distinct().Order().ToArray();
        var values = new double[positions.Length];
        for (int i = 0; i < positions.Length; i++)
        {
            double sum = 0;
            for (int b = 0; b < bands; b++)
            {
                double x = positions[i] - origin + (b - 2) * step;
                int left = Math.Min((int)x, across - 2);
                var profile = profiles[b];
                sum += profile[left] + (x - left) * (profile[left + 1] - profile[left]);
            }
            values[i] = sum / bands;
        }
        return (positions, values);
    }
}
