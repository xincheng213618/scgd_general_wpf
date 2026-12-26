using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace ColorVision.Core
{
    public enum FovMeasurementMode
    {
        [Description("四角（默认）")]
        FourCorners = 0,

        [Description("轮廓（曲边/非四边形）")]
        CurvedBoundary = 1
    }

    public sealed record FovBoundaryGeometry
    {
        public required IReadOnlyList<LuminousAreaPoint> Contour { get; init; }
        public required LuminousAreaPoint Center { get; init; }
        public required LuminousAreaPoint Left { get; init; }
        public required LuminousAreaPoint Right { get; init; }
        public required LuminousAreaPoint Top { get; init; }
        public required LuminousAreaPoint Bottom { get; init; }
        /// <summary>LT, RT, RB, LB endpoints. FOV uses four distinct contour tips when available, otherwise the measured centre chords.</summary>
        public required IReadOnlyList<LuminousAreaPoint> DiagonalPoints { get; init; }
    }

    /// <summary>
    /// Field-of-view values from four corners or an independently detected contour.
    /// Corners are empty in contour mode; its measurement endpoints are in Boundary.
    /// </summary>
    public sealed record FovMeasurement
    {
        public required IReadOnlyList<LuminousAreaPoint> Corners { get; init; }
        public double DiagonalFovDegrees { get; init; }
        public double HorizontalFovDegrees { get; init; }
        public double VerticalFovDegrees { get; init; }
        public double DirectionalHorizontalFovDegrees { get; init; }
        public double DirectionalVerticalFovDegrees { get; init; }
        public double LeftDownToRightUpDegrees { get; init; }
        public double LeftUpToRightDownDegrees { get; init; }
        public double FovDist { get; init; }
        public double CameraDegrees { get; init; }
        public FovMeasurementMode Mode { get; init; }
        public FovBoundaryGeometry? Boundary { get; init; }
    }

    public sealed record FovCalculationResult
    {
        public required FovMeasurement Measurement { get; init; }
        public LuminousAreaDetectionResult? Detection { get; init; }
        public LuminousAreaDetectionResult? CoarseDetection { get; init; }
        public bool UsedProvidedCorners { get; init; }
        public bool UsedContourCorners { get; init; }
        public double LuminanceBoundaryRatio { get; init; }
        public string BoundaryMode => Measurement.Mode == FovMeasurementMode.CurvedBoundary
            ? "CurvedBoundary" : UsedProvidedCorners ? "UpstreamCorners" : "RobustV2";
    }

    /// <summary>
    /// Shared FOV geometry used by ImageView and Flow.
    /// </summary>
    public static class FovCalculator
    {
        public static FovCalculationResult DetectAndCalculate(
            HImage image,
            RoiRect roi,
            double fovDist,
            double cameraDegrees,
            FovMeasurementMode mode,
            double minimumConfidence = 0.25,
            IReadOnlyList<LuminousAreaPoint>? coarseCorners = null)
        {
            if (mode == FovMeasurementMode.CurvedBoundary)
            {
                ValidateCalibration(fovDist, cameraDegrees);
                var boundary = FovCurvedBoundaryDetector.Detect(image, roi);
                return CalculateFromBoundary(boundary.Geometry, fovDist, cameraDegrees,
                    boundary.Detection.Confidence, boundary.Detection.Diagnostic);
            }
            if (mode != FovMeasurementMode.FourCorners)
                throw new ArgumentOutOfRangeException(nameof(mode), "Unsupported FOV measurement mode.");
            return DetectAndCalculate(image, roi, fovDist, cameraDegrees, minimumConfidence, coarseCorners: coarseCorners);
        }

        // Preserve the original public signature for already compiled callers.
        public static FovCalculationResult DetectAndCalculate(
            HImage image,
            RoiRect roi,
            double fovDist,
            double cameraDegrees,
            double minimumConfidence = 0.25,
            double luminanceBoundaryRatio = FovLuminousAreaDetector.DefaultBoundaryRatio,
            IReadOnlyList<LuminousAreaPoint>? coarseCorners = null)
        {
            ValidateCalibration(fovDist, cameraDegrees);
            if (!double.IsFinite(minimumConfidence) || minimumConfidence < 0 || minimumConfidence > 1)
                throw new ArgumentOutOfRangeException(nameof(minimumConfidence), "Minimum confidence must be between 0 and 1.");
            // Retain the ratio argument for saved/calling-code compatibility only.
            // Geometric FOV must not replace valid edges with an internal isophote.

            LuminousAreaDetectionResult? coarseDetection = null;
            IReadOnlyList<LuminousAreaPoint> seedCorners;
            if (coarseCorners == null)
            {
                coarseDetection = LuminousAreaNative.DetectV2(image, roi, minimumConfidence);
                if (!coarseDetection.Success || !coarseDetection.HasValidCorners)
                {
                    string reason = string.IsNullOrWhiteSpace(coarseDetection.FailureReason)
                        ? "The luminous area was not found."
                        : coarseDetection.FailureReason;
                    throw new InvalidOperationException(reason);
                }
                if (!coarseDetection.Confidence.HasValue || !double.IsFinite(coarseDetection.Confidence.Value)
                    || coarseDetection.Confidence.Value < minimumConfidence)
                {
                    throw new InvalidOperationException($"Luminous-area confidence is below the required value {minimumConfidence:F3}.");
                }
                seedCorners = coarseDetection.Corners;
            }
            else
            {
                if (!LuminousAreaResultParser.TryValidateOrderedCorners(coarseCorners, out string geometryError))
                    throw new ArgumentException($"FOV coarse corners are invalid: {geometryError}", nameof(coarseCorners));
                seedCorners = coarseCorners;
            }

            return new FovCalculationResult
            {
                Measurement = Calculate(seedCorners, fovDist, cameraDegrees),
                Detection = coarseDetection,
                UsedProvidedCorners = coarseCorners != null,
            };
        }

        public static FovCalculationResult CalculateFromCorners(
            IReadOnlyList<LuminousAreaPoint> corners,
            double fovDist,
            double cameraDegrees) => new()
        {
            Measurement = Calculate(corners, fovDist, cameraDegrees),
            UsedProvidedCorners = true
        };

        public static FovCalculationResult CalculateFromBoundary(
            FovBoundaryGeometry geometry,
            double fovDist,
            double cameraDegrees,
            double? edgeContrast,
            string diagnostic)
        {
            ValidateBoundary(geometry, fovDist, cameraDegrees);
            var corners = FindDistinctCorners(geometry);
            if (corners != null) geometry = geometry with { DiagonalPoints = corners };

            return new FovCalculationResult
            {
                Measurement = MeasureEndpoints(geometry, fovDist, cameraDegrees),
                UsedContourCorners = corners != null,
                Detection = new LuminousAreaDetectionResult(true, "CurvedBoundary", null, edgeContrast, null, string.Empty, null,
                    diagnostic: $"{diagnostic} Diagonal={(corners != null ? "ContourCorners" : "CenterLines")}.")
            };
        }

        /// <summary>Replay the actual endpoint pairs saved with a measurement, including legacy centre chords.</summary>
        public static FovMeasurement CalculateFromSavedEndpoints(FovBoundaryGeometry geometry, double fovDist, double cameraDegrees)
        {
            ValidateBoundary(geometry, fovDist, cameraDegrees);
            return MeasureEndpoints(geometry, fovDist, cameraDegrees);
        }

        private static void ValidateBoundary(FovBoundaryGeometry geometry, double fovDist, double cameraDegrees)
        {
            ArgumentNullException.ThrowIfNull(geometry);
            ValidateCalibration(fovDist, cameraDegrees);
            if (geometry.Contour is not { Count: >= 3 } || !geometry.Contour.All(IsFinitePoint)
                || geometry.DiagonalPoints is not { Count: 4 } || !geometry.DiagonalPoints.All(IsFinitePoint)
                || !IsFinitePoint(geometry.Center) || !IsFinitePoint(geometry.Left) || !IsFinitePoint(geometry.Right)
                || !IsFinitePoint(geometry.Top) || !IsFinitePoint(geometry.Bottom))
                throw new ArgumentException("FOV contour or measurement endpoints are invalid.", nameof(geometry));
        }

        private static FovMeasurement MeasureEndpoints(FovBoundaryGeometry geometry, double fovDist, double cameraDegrees)
        {
            double diagonal1 = PixelDistanceToDegrees(Distance(geometry.DiagonalPoints[3], geometry.DiagonalPoints[1]), fovDist, cameraDegrees);
            double diagonal2 = PixelDistanceToDegrees(Distance(geometry.DiagonalPoints[0], geometry.DiagonalPoints[2]), fovDist, cameraDegrees);
            return new FovMeasurement
            {
                Corners = Array.Empty<LuminousAreaPoint>(),
                Mode = FovMeasurementMode.CurvedBoundary,
                Boundary = geometry,
                FovDist = fovDist,
                CameraDegrees = cameraDegrees,
                HorizontalFovDegrees = PixelDistanceToDegrees(geometry.Contour.Max(point => point.X) - geometry.Contour.Min(point => point.X), fovDist, cameraDegrees),
                VerticalFovDegrees = PixelDistanceToDegrees(geometry.Contour.Max(point => point.Y) - geometry.Contour.Min(point => point.Y), fovDist, cameraDegrees),
                DirectionalHorizontalFovDegrees = PixelDistanceToDegrees(Distance(geometry.Left, geometry.Right), fovDist, cameraDegrees),
                DirectionalVerticalFovDegrees = PixelDistanceToDegrees(Distance(geometry.Top, geometry.Bottom), fovDist, cameraDegrees),
                DiagonalFovDegrees = (diagonal1 + diagonal2) / 2,
                LeftDownToRightUpDegrees = diagonal1,
                LeftUpToRightDownDegrees = diagonal2
            };
        }

        // The contour is sampled at variable angular intervals, with extra samples
        // around folds. Compare chords in pixels, never offsets in the point list.
        private static IReadOnlyList<LuminousAreaPoint>? FindDistinctCorners(FovBoundaryGeometry geometry)
        {
            IReadOnlyList<LuminousAreaPoint> ring = geometry.Contour;
            LuminousAreaPoint center = geometry.Center;
            if (ring.Count < 4) return null;

            // Two opposite ends of the field split the remaining arc into two
            // sides. Use a support direction local to each bend, so a rotated
            // field can have two tips in the same image quadrant.
            var first = ring.MaxBy(p => Distance(center, p));
            var third = ring.MaxBy(p => Distance(first, p));
            double Side(LuminousAreaPoint p) =>
                (p.X - first.X) * (third.Y - first.Y) - (p.Y - first.Y) * (third.X - first.X);
            LuminousAreaPoint[] seed = [first, ring.MaxBy(Side), third, ring.MinBy(Side)];
            var tips = new LuminousAreaPoint[4];
            Span<int> indices = stackalloc int[4];
            double shortSide = double.MaxValue;
            for (int i = 0; i < 4; i++)
            {
                var p = seed[i];
                var a = seed[(i + 3) % 4];
                var b = seed[(i + 1) % 4];
                double left = Distance(p, a), right = Distance(p, b);
                if (left < 1 || right < 1) return null;
                shortSide = Math.Min(shortSide, right);
                double x = (p.X - a.X) / left + (p.X - b.X) / right;
                double y = (p.Y - a.Y) / left + (p.Y - b.Y) / right;
                int best = 0;
                for (int j = 1; j < ring.Count; j++)
                    if ((ring[j].X - ring[best].X) * x + (ring[j].Y - ring[best].Y) * y > 0) best = j;
                indices[i] = best;
                tips[i] = ring[best];
            }

            // An extremum of an ellipse is smooth. A chamfer usually splits a
            // right angle into two 45-degree turns. Require one concentrated
            // turn at both scales, with stable approaches on the two sides.
            // A short chord spans 2% of a side, with an eight-pixel floor for blur and pixel steps.
            double near = Math.Max(8, 0.02 * shortSide);
            double far = 3 * near;
            if (shortSide <= 2 * far) return null;
            foreach (int index in indices)
            {
                LuminousAreaPoint point = ring[index];
                var before = ChordEnd(index, -1, near);
                var after = ChordEnd(index, 1, near);
                var left = ChordEnd(index, -1, far);
                var right = ChordEnd(index, 1, far);
                // Blur spreads the turn at an obtuse corner. Require at least
                // 60 degrees overall, with three quarters of the turn (up to
                // 60 degrees) already visible on the shorter chords.
                double nearTurn = Math.PI - Angle(before, point, after);
                double farTurn = Math.PI - Angle(left, point, right);
                if (farTurn < Math.PI / 3 || nearTurn < Math.Min(Math.PI / 3, 0.75 * farTurn)
                    || Angle(left, point, before) > Math.PI / 6 || Angle(after, point, right) > Math.PI / 6)
                    return null;
            }

            // A fifth distinct bend (including an inward notch) makes the
            // four-corner interpretation ambiguous. Retain both centre lines.
            for (int i = 0; i < ring.Count; i++)
            {
                LuminousAreaPoint point = ring[i];
                if (Distance(point, tips[0]) <= far || Distance(point, tips[1]) <= far
                    || Distance(point, tips[2]) <= far || Distance(point, tips[3]) <= far) continue;
                if (Angle(ChordEnd(i, -1, near), point, ChordEnd(i, 1, near)) <= 5 * Math.PI / 6
                    && Angle(ChordEnd(i, -1, far), point, ChordEnd(i, 1, far)) <= 5 * Math.PI / 6)
                    return null;
            }

            var ordered = LuminousAreaResultParser.OrderCorners(tips);
            return LuminousAreaResultParser.TryValidateOrderedCorners(ordered, out _) ? ordered : null;

            LuminousAreaPoint ChordEnd(int start, int direction, double reach)
            {
                LuminousAreaPoint origin = ring[start], last = origin;
                double distance = 0;
                int i = start;
                for (int step = 1; step < ring.Count; step++)
                {
                    i = (i + direction + ring.Count) % ring.Count;
                    LuminousAreaPoint next = ring[i];
                    double length = Distance(origin, next);
                    if (length >= reach)
                    {
                        double fraction = (reach - distance) / (length - distance);
                        return new(last.X + fraction * (next.X - last.X), last.Y + fraction * (next.Y - last.Y));
                    }
                    last = next;
                    distance = length;
                }
                return origin;
            }

            static double Angle(LuminousAreaPoint a, LuminousAreaPoint b, LuminousAreaPoint c)
            {
                double x = a.X - b.X, y = a.Y - b.Y, u = c.X - b.X, v = c.Y - b.Y;
                return Math.Atan2(Math.Abs(x * v - y * u), x * u + y * v);
            }
        }

        private static bool IsFinitePoint(LuminousAreaPoint point) => double.IsFinite(point.X) && double.IsFinite(point.Y);

        public static FovMeasurement Calculate(
            IReadOnlyList<LuminousAreaPoint> corners,
            double fovDist,
            double cameraDegrees)
        {
            ArgumentNullException.ThrowIfNull(corners);
            ValidateCalibration(fovDist, cameraDegrees);
            if (corners.Count != 4)
                throw new ArgumentException("FOV calculation requires four corners in LT, RT, RB, LB order.", nameof(corners));
            if (corners.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y)))
                throw new ArgumentException("FOV corners must contain finite coordinates.", nameof(corners));
            if (!LuminousAreaResultParser.TryValidateOrderedCorners(corners, out string geometryError))
                throw new ArgumentException($"FOV corners are invalid: {geometryError}", nameof(corners));

            LuminousAreaPoint lt = corners[0];
            LuminousAreaPoint rt = corners[1];
            LuminousAreaPoint rb = corners[2];
            LuminousAreaPoint lb = corners[3];
            LuminousAreaPoint left = Midpoint(lt, lb);
            LuminousAreaPoint right = Midpoint(rt, rb);
            LuminousAreaPoint up = Midpoint(lt, rt);
            LuminousAreaPoint down = Midpoint(lb, rb);

            double top = PixelDistanceToDegrees(Distance(lt, rt), fovDist, cameraDegrees);
            double bottom = PixelDistanceToDegrees(Distance(lb, rb), fovDist, cameraDegrees);
            double leftEdge = PixelDistanceToDegrees(Distance(lt, lb), fovDist, cameraDegrees);
            double rightEdge = PixelDistanceToDegrees(Distance(rt, rb), fovDist, cameraDegrees);
            double leftDownToRightUp = PixelDistanceToDegrees(Distance(lb, rt), fovDist, cameraDegrees);
            double leftUpToRightDown = PixelDistanceToDegrees(Distance(lt, rb), fovDist, cameraDegrees);

            return new FovMeasurement
            {
                Corners = corners.Select(point => new LuminousAreaPoint(point.X, point.Y)).ToArray(),
                HorizontalFovDegrees = (top + bottom) / 2,
                VerticalFovDegrees = (leftEdge + rightEdge) / 2,
                DiagonalFovDegrees = (leftDownToRightUp + leftUpToRightDown) / 2,
                DirectionalHorizontalFovDegrees = PixelDistanceToDegrees(Distance(left, right), fovDist, cameraDegrees),
                DirectionalVerticalFovDegrees = PixelDistanceToDegrees(Distance(up, down), fovDist, cameraDegrees),
                LeftDownToRightUpDegrees = leftDownToRightUp,
                LeftUpToRightDownDegrees = leftUpToRightDown,
                FovDist = fovDist,
                CameraDegrees = cameraDegrees
            };
        }

        public static double PixelDistanceToDegrees(double pixelDistance, double fovDist, double cameraDegrees)
        {
            ValidateCalibration(fovDist, cameraDegrees);
            if (!double.IsFinite(pixelDistance) || pixelDistance < 0)
                throw new ArgumentOutOfRangeException(nameof(pixelDistance), "Pixel distance must be a finite non-negative value.");
            return 2 * Math.Atan(pixelDistance / fovDist * Math.Tan(cameraDegrees / 2 * Math.PI / 180)) * 180 / Math.PI;
        }

        public static double SensorLengthToDegrees(double sensorLengthMillimeters, double focalLengthMillimeters)
        {
            if (!double.IsFinite(sensorLengthMillimeters) || sensorLengthMillimeters <= 0)
                throw new ArgumentOutOfRangeException(nameof(sensorLengthMillimeters), "Sensor length must be a finite positive value.");
            if (!double.IsFinite(focalLengthMillimeters) || focalLengthMillimeters <= 0)
                throw new ArgumentOutOfRangeException(nameof(focalLengthMillimeters), "Focal length must be a finite positive value.");
            return 2 * Math.Atan(sensorLengthMillimeters / (2 * focalLengthMillimeters)) * 180 / Math.PI;
        }

        public static double EquivalentFocalLengthPixels(double fovDist, double cameraDegrees)
        {
            ValidateCalibration(fovDist, cameraDegrees);
            return fovDist / (2 * Math.Tan(cameraDegrees / 2 * Math.PI / 180));
        }

        public static void ValidateCalibration(double fovDist, double cameraDegrees)
        {
            if (!double.IsFinite(fovDist) || fovDist <= 0)
                throw new ArgumentOutOfRangeException(nameof(fovDist), "FovDist must be a finite positive pixel extent.");
            if (!double.IsFinite(cameraDegrees) || cameraDegrees <= 0 || cameraDegrees >= 180)
                throw new ArgumentOutOfRangeException(nameof(cameraDegrees), "Camera degrees must be between 0 and 180 degrees.");
        }

        private static LuminousAreaPoint Midpoint(LuminousAreaPoint first, LuminousAreaPoint second) =>
            new((first.X + second.X) / 2, (first.Y + second.Y) / 2);

        private static double Distance(LuminousAreaPoint first, LuminousAreaPoint second)
        {
            double dx = second.X - first.X;
            double dy = second.Y - first.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }
    }
}
