using ColorVision.ImageEditor.Cie;
using Conoscope.Core;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Conoscope.Analysis
{
    public sealed record MeasurementPoint(
        string Key,
        string Name,
        ImageMeasurement Measurement,
        double? AzimuthDegrees,
        double? PolarDegrees,
        double? RadiusDegrees);

    public sealed record MeasurementCapture(
        string SlotName,
        string SourceLabel,
        IReadOnlyList<MeasurementPoint> Points)
    {
        public int PointCount => Points.Count;
    }

    public sealed record ColorGamutPointResult(
        int Index,
        string PointKey,
        string PointName,
        double? AzimuthDegrees,
        double? PolarDegrees,
        double? RadiusDegrees,
        ImageMeasurement Red,
        ImageMeasurement Green,
        ImageMeasurement Blue,
        double SampleArea,
        double StandardArea,
        double CoveragePercent)
    {
        public CieChromaticity RedChromaticity => new(Red.Chromaticity.x, Red.Chromaticity.y);
        public CieChromaticity GreenChromaticity => new(Green.Chromaticity.x, Green.Chromaticity.y);
        public CieChromaticity BlueChromaticity => new(Blue.Chromaticity.x, Blue.Chromaticity.y);
    }

    public sealed record ColorGamutComputationResult(ColorGamutStandard Standard, IReadOnlyList<ColorGamutPointResult> Points)
    {
        internal string? AlignmentNotice { get; init; }
        public double AverageCoveragePercent => Points.Count == 0 ? 0 : Points.Average(item => item.CoveragePercent);
        public double MinimumCoveragePercent => Points.Count == 0 ? 0 : Points.Min(item => item.CoveragePercent);
        public double MaximumCoveragePercent => Points.Count == 0 ? 0 : Points.Max(item => item.CoveragePercent);
    }

    public sealed record ContrastPointResult(
        int Index,
        string PointKey,
        string PointName,
        double? AzimuthDegrees,
        double? PolarDegrees,
        double? RadiusDegrees,
        ImageMeasurement White,
        ImageMeasurement Black,
        double Ratio)
    {
        public string RatioText => double.IsFinite(Ratio) ? $"{Ratio:F3}:1" : Properties.Resources.Invalid;
    }

    public sealed record ContrastComputationResult(IReadOnlyList<ContrastPointResult> Points)
    {
        internal string? AlignmentNotice { get; init; }
        public double AverageRatio => Points.Count == 0 ? 0 : Points.Average(item => item.Ratio);
        public double MinimumRatio => Points.Count == 0 ? 0 : Points.Min(item => item.Ratio);
        public double MaximumRatio => Points.Count == 0 ? 0 : Points.Max(item => item.Ratio);
    }

    public static class ConoscopeAnalysis
    {
        public static ColorGamutComputationResult CalculateColorGamut(MeasurementCapture redCapture, MeasurementCapture greenCapture, MeasurementCapture blueCapture, ColorGamutStandard standard)
        {
            ArgumentNullException.ThrowIfNull(standard);
            double standardArea = TriangleArea(standard.Red, standard.Green, standard.Blue);
            if (standardArea <= 0)
            {
                throw new InvalidOperationException(CompositeFormatCache.Format(Properties.Resources.StandardGamutAreaInvalid, standard.Name));
            }

            var alignedPoints = MeasurementCaptureAlignment.Align(out string? notice, redCapture, greenCapture, blueCapture);
            List<ColorGamutPointResult> results = new(alignedPoints.Count);

            foreach (AlignedPointSet alignedPoint in alignedPoints)
            {
                ImageMeasurement red = alignedPoint.Points[0].Measurement;
                ImageMeasurement green = alignedPoint.Points[1].Measurement;
                ImageMeasurement blue = alignedPoint.Points[2].Measurement;
                double sampleArea = TriangleArea(ToPoint(red), ToPoint(green), ToPoint(blue));

                results.Add(new ColorGamutPointResult(
                    alignedPoint.Index,
                    alignedPoint.DisplayPoint.Key,
                    alignedPoint.DisplayPoint.Name,
                    alignedPoint.DisplayPoint.AzimuthDegrees,
                    alignedPoint.DisplayPoint.PolarDegrees,
                    alignedPoint.DisplayPoint.RadiusDegrees,
                    red,
                    green,
                    blue,
                    sampleArea,
                    standardArea,
                    sampleArea / standardArea * 100.0));
            }

            return new ColorGamutComputationResult(standard, results) { AlignmentNotice = notice };
        }

        public static ContrastComputationResult CalculateContrast(MeasurementCapture whiteCapture, MeasurementCapture blackCapture)
        {
            var alignedPoints = MeasurementCaptureAlignment.Align(out string? notice, whiteCapture, blackCapture);
            List<ContrastPointResult> results = new(alignedPoints.Count);

            foreach (AlignedPointSet alignedPoint in alignedPoints)
            {
                ImageMeasurement white = alignedPoint.Points[0].Measurement;
                ImageMeasurement black = alignedPoint.Points[1].Measurement;
                if (black.Luminance <= 0)
                {
                    throw new InvalidOperationException(Properties.Resources.BlackLuminanceMustBePositive);
                }

                results.Add(new ContrastPointResult(
                    alignedPoint.Index,
                    alignedPoint.DisplayPoint.Key,
                    alignedPoint.DisplayPoint.Name,
                    alignedPoint.DisplayPoint.AzimuthDegrees,
                    alignedPoint.DisplayPoint.PolarDegrees,
                    alignedPoint.DisplayPoint.RadiusDegrees,
                    white,
                    black,
                    white.Luminance / black.Luminance));
            }

            return new ContrastComputationResult(results) { AlignmentNotice = notice };
        }

        private static ChromaticityPoint ToPoint(ImageMeasurement measurement)
        {
            return new ChromaticityPoint(measurement.Chromaticity.x, measurement.Chromaticity.y);
        }

        private static double TriangleArea(ChromaticityPoint red, ChromaticityPoint green, ChromaticityPoint blue)
        {
            return Math.Abs((red.X * (green.Y - blue.Y) + green.X * (blue.Y - red.Y) + blue.X * (red.Y - green.Y)) / 2.0);
        }
    }

    internal sealed record AlignedPointSet(int Index, MeasurementPoint DisplayPoint, IReadOnlyList<MeasurementPoint> Points);

    internal static class MeasurementCaptureAlignment
    {
        internal static bool TryIndex(MeasurementCapture capture, out Dictionary<string, MeasurementPoint> points, out string? error)
        {
            points = new(capture.PointCount, StringComparer.Ordinal);
            foreach (MeasurementPoint point in capture.Points)
            {
                if (!points.TryAdd(point.Key, point))
                {
                    error = CompositeFormatCache.Format(Properties.Resources.MsgMeasurementDuplicateFocusPoint, capture.SlotName, point.Name);
                    return false;
                }
            }

            error = null;
            return true;
        }

        internal static IReadOnlyList<AlignedPointSet> Align(out string? notice, params MeasurementCapture[] captures)
        {
            if (captures == null || captures.Length == 0)
            {
                throw new ArgumentException(Conoscope.Properties.Resources.MsgNoMeasurementDataToAlign, paramName: nameof(captures));
            }

            if (captures.Any(capture => capture.Points.Count == 0))
            {
                throw new InvalidOperationException(Conoscope.Properties.Resources.MsgEmptyMeasurementDataCannotAlignFocusPoints);
            }

            var byKey = new Dictionary<string, MeasurementPoint>[captures.Length];
            for (int i = 0; i < captures.Length; i++)
            {
                if (!TryIndex(captures[i], out byKey[i], out string? error))
                    throw new InvalidOperationException(error);
            }

            notice = null;
            List<MeasurementCapture> multiPointCaptures = captures.Where(capture => capture.Points.Count > 1).ToList();
            if (multiPointCaptures.Count == 0)
            {
                MeasurementPoint displayPoint = captures[0].Points[0];
                return new[]
                {
                    new AlignedPointSet(1, displayPoint, captures.Select(capture => capture.Points[0]).ToArray())
                };
            }

            // Keep the first multi-point capture's order, even when the other slots are reordered.
            var sharedKeys = multiPointCaptures[0].Points.Select(point => point.Key)
                .Where(key => byKey.All(index => index.Count == 1 || index.ContainsKey(key))).ToArray();
            AlignedPointSet[] points;
            if (sharedKeys.Length > 0)
            {
                if (multiPointCaptures.Any(capture => capture.PointCount != sharedKeys.Length))
                {
                    var omitted = multiPointCaptures.SelectMany(capture => capture.Points)
                        .Select(point => point.Key).Except(sharedKeys, StringComparer.Ordinal).ToArray();
                    notice = CompositeFormatCache.Format(Properties.Resources.MsgMeasurementPartialMatch, sharedKeys.Length, omitted.Length)
                        + "  " + string.Join(", ", omitted);
                }

                points = sharedKeys.Select((key, index) =>
                {
                    var aligned = captures.Select((capture, slot) => capture.PointCount == 1
                        ? capture.Points[0] : byKey[slot][key]).ToArray();
                    // A broadcast from a differently named point must not supply display coordinates.
                    var display = aligned.FirstOrDefault(point => point.Key == key
                        && (point.AzimuthDegrees.HasValue || point.PolarDegrees.HasValue || point.RadiusDegrees.HasValue))
                        ?? aligned.First(point => point.Key == key);
                    return new AlignedPointSet(index + 1, display, aligned);
                }).ToArray();
            }
            else if (multiPointCaptures.All(capture => capture.PointCount == multiPointCaptures[0].PointCount))
            {
                notice = Properties.Resources.MsgMeasurementOrderMatch;
                points = Enumerable.Range(0, multiPointCaptures[0].PointCount)
                    .Select(index => new AlignedPointSet(
                        index + 1,
                        multiPointCaptures[0].Points[index],
                        captures.Select(capture => capture.Points.Count == 1 ? capture.Points[0] : capture.Points[index]).ToArray()))
                    .ToArray();
            }
            else
            {
                throw new InvalidOperationException(Properties.Resources.FocusPointMismatchError);
            }

            if (multiPointCaptures.Count < captures.Length)
            {
                string slots = string.Join(", ", captures.Where(capture => capture.PointCount == 1).Select(capture => capture.SlotName));
                string broadcast = CompositeFormatCache.Format(Properties.Resources.MsgMeasurementSinglePoint, slots);
                notice = notice == null ? broadcast : notice + Environment.NewLine + broadcast;
            }

            return points;
        }
    }
}
