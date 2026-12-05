using ColorVision.Algorithms;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace ColorVision.ImageEditor.Algorithms
{
    /// <summary>Shared pixel-center ROI projection and clipping used by local analysis providers.</summary>
    internal sealed class AlgorithmPixelRoi
    {
        private const double BoundaryTolerance = 1e-9;
        private const int MinimumCircleScanlineWidth = 32;
        private const int MaximumCircleScanlines = 65_536; // At most 512 KiB of scanline bounds.
        private AlgorithmPixelRoiKind Kind { get; init; }
        private double Left { get; init; }
        private double Top { get; init; }
        private double Right { get; init; }
        private double Bottom { get; init; }
        private double CenterX { get; init; }
        private double CenterY { get; init; }
        private double RadiusX { get; init; }
        private double RadiusY { get; init; }
        private IReadOnlyList<AlgorithmPoint> Points { get; init; } = Array.Empty<AlgorithmPoint>();
        private bool _containsUsesScanlines;
        private int _circleScanlineFirstY;

        public int MinimumX { get; private init; }
        public int MinimumY { get; private init; }
        public int MaximumXExclusive { get; private init; }
        public int MaximumYExclusive { get; private init; }
        public bool WasClipped { get; private init; }
        public bool IsEmpty => MinimumX >= MaximumXExclusive || MinimumY >= MaximumYExclusive;
        public required AlgorithmGeometry Geometry { get; init; }

        public static AlgorithmPixelRoi WholeImage(AlgorithmImageBuffer image, string geometryId = "comparison-region") => new()
        {
            Kind = AlgorithmPixelRoiKind.Rectangle,
            Left = 0,
            Top = 0,
            Right = image.Width,
            Bottom = image.Height,
            MinimumX = 0,
            MinimumY = 0,
            MaximumXExclusive = image.Width,
            MaximumYExclusive = image.Height,
            Geometry = new AlgorithmGeometry(geometryId, AlgorithmGeometryKind.Rectangle, [new(0, 0), new(image.Width, image.Height)]),
        };

        public static AlgorithmPixelRoi Create(AlgorithmRoi roi, AlgorithmImageBuffer image)
            => Create(roi, image.Width, image.Height, image.DpiX, image.DpiY);

        internal static AlgorithmPixelRoi Create(AlgorithmRoi roi, int width, int height, double dpiX, double dpiY)
        {
            AlgorithmPixelRoi raw = roi switch
            {
                RectangleAlgorithmRoi rectangle => CreateRectangle(rectangle, dpiX, dpiY),
                CircleAlgorithmRoi circle => CreateCircle(circle, dpiX, dpiY),
                PolygonAlgorithmRoi polygon => CreatePolygon(polygon, dpiX, dpiY),
                _ => throw new ArgumentOutOfRangeException(nameof(roi)),
            };
            int minimumX = Math.Clamp(raw.MinimumX, 0, width);
            int minimumY = Math.Clamp(raw.MinimumY, 0, height);
            int maximumX = Math.Clamp(raw.MaximumXExclusive, 0, width);
            int maximumY = Math.Clamp(raw.MaximumYExclusive, 0, height);
            return new AlgorithmPixelRoi
            {
                Kind = raw.Kind,
                Left = raw.Left,
                Top = raw.Top,
                Right = raw.Right,
                Bottom = raw.Bottom,
                CenterX = raw.CenterX,
                CenterY = raw.CenterY,
                RadiusX = raw.RadiusX,
                RadiusY = raw.RadiusY,
                Points = raw.Points,
                MinimumX = minimumX,
                MinimumY = minimumY,
                MaximumXExclusive = maximumX,
                MaximumYExclusive = maximumY,
                WasClipped = minimumX != raw.MinimumX || minimumY != raw.MinimumY
                    || maximumX != raw.MaximumXExclusive || maximumY != raw.MaximumYExclusive,
                Geometry = raw.Geometry,
            };
        }

        public bool Contains(int x, int y) => Kind switch
        {
            AlgorithmPixelRoiKind.Rectangle => x >= Left && x < Right && y >= Top && y < Bottom,
            AlgorithmPixelRoiKind.Circle when _containsUsesScanlines => ContainsCircleScanline(x, y),
            AlgorithmPixelRoiKind.Circle => ContainsCircle(x, y),
            AlgorithmPixelRoiKind.Polygon when _containsUsesScanlines => PreparedPolygon!.Contains(x, y),
            AlgorithmPixelRoiKind.Polygon => ContainsPolygon(x, y),
            _ => false,
        };

        internal (int Start, int End)[]? CircleScanlines { get; private set; }
        internal PolygonScanlines? PreparedPolygon { get; private set; }

        internal AlgorithmPixelRoi WithPolygonScanlines(CancellationToken token,
            (int MinimumX, int MinimumY, int MaximumXExclusive, int MaximumYExclusive)? samplingBounds = null)
        {
            if (Kind != AlgorithmPixelRoiKind.Polygon || IsEmpty) return this;
            var (left, top, right, bottom) = samplingBounds ?? (MinimumX, MinimumY, MaximumXExclusive, MaximumYExclusive);
            var scanlines = PolygonScanlines.Create(Points, left, top, right, bottom, BoundaryTolerance, token);
            if (scanlines == null) return this;
            var prepared = (AlgorithmPixelRoi)MemberwiseClone();
            prepared.PreparedPolygon = scanlines;
            prepared._containsUsesScanlines = samplingBounds.HasValue;
            return prepared;
        }

        internal AlgorithmPixelRoi WithCircleScanlines(CancellationToken token,
            (int MinimumX, int MinimumY, int MaximumXExclusive, int MaximumYExclusive)? samplingBounds = null)
        {
            if (Kind != AlgorithmPixelRoiKind.Circle || IsEmpty) return this;
            var (left, top, right, bottom) = samplingBounds ?? (MinimumX, MinimumY, MaximumXExclusive, MaximumYExclusive);
            if (right - left < MinimumCircleScanlineWidth || bottom - top > MaximumCircleScanlines
                || !double.IsFinite(CenterX) || !double.IsFinite(CenterY)
                || !double.IsFinite(RadiusX) || RadiusX <= 0 || !double.IsFinite(RadiusY) || RadiusY <= 0)
                return this;

            var scanlines = new (int Start, int End)[bottom - top];
            int closestX = (int)Math.Clamp(Math.Round(CenterX), left, right - 1);
            for (int y = top; y < bottom; y++)
            {
                if (((y - top) & 31) == 0) token.ThrowIfCancellationRequested();
                if (!ContainsCircle(closestX, y)) continue;

                // Membership is monotonic on each side of the closest sample.
                int low = left, high = closestX;
                while (low < high)
                {
                    int middle = low + (high - low) / 2;
                    if (ContainsCircle(middle, y)) high = middle;
                    else low = middle + 1;
                }
                int start = low;
                low = closestX;
                high = right - 1;
                while (low < high)
                {
                    int middle = low + (high - low + 1) / 2;
                    if (ContainsCircle(middle, y)) low = middle;
                    else high = middle - 1;
                }
                scanlines[y - top] = (start, low + 1);
            }
            // The display runner can reuse the original region across executions.
            var prepared = (AlgorithmPixelRoi)MemberwiseClone();
            prepared.CircleScanlines = scanlines;
            prepared._circleScanlineFirstY = top;
            prepared._containsUsesScanlines = samplingBounds.HasValue;
            return prepared;
        }

        private bool ContainsCircle(int x, int y)
            => Math.Pow((x - CenterX) / RadiusX, 2) + Math.Pow((y - CenterY) / RadiusY, 2) <= 1 + BoundaryTolerance;

        private bool ContainsCircleScanline(int x, int y)
        {
            var scanlines = CircleScanlines!;
            int row = y - _circleScanlineFirstY;
            if ((uint)row >= (uint)scanlines.Length) return false;
            var (start, end) = scanlines[row];
            return x >= start && x < end;
        }

        public (int MinimumX, int MinimumY, int MaximumXExclusive, int MaximumYExclusive) GetSamplingBounds(AlgorithmImageBuffer image)
        {
            // Contains accepts boundary samples beyond the nominal geometry. Circle
            // tolerance is normalized by its radii, so one extra pixel is not enough
            // for a very large circle. r * tolerance bounds r * (sqrt(1+tolerance)-1);
            // the additional pixel also covers endpoint rounding. Keep nominal bounds
            // and clipping metadata unchanged for callers that expose that geometry.
            int padding = Kind switch
            {
                AlgorithmPixelRoiKind.Circle => (int)Math.Min(int.MaxValue, Math.Ceiling(Math.Max(RadiusX, RadiusY) * BoundaryTolerance) + 1),
                // Extreme off-image vertices can overflow the existing ray-crossing
                // arithmetic. Preserve its Contains result across the entire frame.
                AlgorithmPixelRoiKind.Polygon => Points.Any(point => Math.Abs(point.X) > int.MaxValue || Math.Abs(point.Y) > int.MaxValue) ? int.MaxValue : 1,
                _ => 0,
            };
            return (Math.Max(0, MinimumX - padding), Math.Max(0, MinimumY - padding),
                (int)Math.Min(image.Width, (long)MaximumXExclusive + padding), (int)Math.Min(image.Height, (long)MaximumYExclusive + padding));
        }

        private bool ContainsPolygon(double x, double y)
        {
            bool inside = false;
            for (int current = 0, previous = Points.Count - 1; current < Points.Count; previous = current++)
            {
                AlgorithmPoint a = Points[previous];
                AlgorithmPoint b = Points[current];
                if (OnSegment(x, y, a, b)) return true;
                bool crosses = (a.Y > y) != (b.Y > y)
                    && x < (b.X - a.X) * (y - a.Y) / (b.Y - a.Y) + a.X;
                if (crosses) inside = !inside;
            }
            return inside;
        }

        private static bool OnSegment(double x, double y, AlgorithmPoint a, AlgorithmPoint b)
        {
            double cross = (x - a.X) * (b.Y - a.Y) - (y - a.Y) * (b.X - a.X);
            if (Math.Abs(cross) > BoundaryTolerance) return false;
            return x >= Math.Min(a.X, b.X) - BoundaryTolerance && x <= Math.Max(a.X, b.X) + BoundaryTolerance
                && y >= Math.Min(a.Y, b.Y) - BoundaryTolerance && y <= Math.Max(a.Y, b.Y) + BoundaryTolerance;
        }

        private static AlgorithmPixelRoi CreateRectangle(RectangleAlgorithmRoi roi, double dpiX, double dpiY)
        {
            AlgorithmPoint origin = AlgorithmCoordinates.ToPixel(new AlgorithmPoint(roi.X, roi.Y), roi.CoordinateSpace, dpiX, dpiY);
            AlgorithmPoint end = AlgorithmCoordinates.ToPixel(new AlgorithmPoint(roi.X + roi.Width, roi.Y + roi.Height), roi.CoordinateSpace, dpiX, dpiY);
            double left = Math.Min(origin.X, end.X);
            double top = Math.Min(origin.Y, end.Y);
            double right = Math.Max(origin.X, end.X);
            double bottom = Math.Max(origin.Y, end.Y);
            return new AlgorithmPixelRoi
            {
                Kind = AlgorithmPixelRoiKind.Rectangle,
                Left = left,
                Top = top,
                Right = right,
                Bottom = bottom,
                MinimumX = (int)Math.Floor(left),
                MinimumY = (int)Math.Floor(top),
                MaximumXExclusive = (int)Math.Ceiling(right),
                MaximumYExclusive = (int)Math.Ceiling(bottom),
                Geometry = new AlgorithmGeometry("roi", AlgorithmGeometryKind.Rectangle, [new(left, top), new(right, bottom)]),
            };
        }

        private static AlgorithmPixelRoi CreateCircle(CircleAlgorithmRoi roi, double dpiX, double dpiY)
        {
            AlgorithmPoint center = AlgorithmCoordinates.ToPixel(roi.Center, roi.CoordinateSpace, dpiX, dpiY);
            double radiusX = roi.CoordinateSpace == AlgorithmCoordinateSpace.Pixel ? roi.Radius : roi.Radius * dpiX / 25.4;
            double radiusY = roi.CoordinateSpace == AlgorithmCoordinateSpace.Pixel ? roi.Radius : roi.Radius * dpiY / 25.4;
            AlgorithmGeometry geometry;
            if (Math.Abs(radiusX - radiusY) <= 1e-9)
            {
                geometry = new AlgorithmGeometry("roi", AlgorithmGeometryKind.Circle, [center], Radius: radiusX);
            }
            else
            {
                AlgorithmPoint[] points = Enumerable.Range(0, 64).Select(index =>
                {
                    double angle = index * Math.PI * 2 / 64;
                    return new AlgorithmPoint(center.X + Math.Cos(angle) * radiusX, center.Y + Math.Sin(angle) * radiusY);
                }).ToArray();
                geometry = new AlgorithmGeometry("roi", AlgorithmGeometryKind.Polygon, points);
            }
            return new AlgorithmPixelRoi
            {
                Kind = AlgorithmPixelRoiKind.Circle,
                CenterX = center.X,
                CenterY = center.Y,
                RadiusX = radiusX,
                RadiusY = radiusY,
                MinimumX = (int)Math.Floor(center.X - radiusX),
                MinimumY = (int)Math.Floor(center.Y - radiusY),
                MaximumXExclusive = checked((int)Math.Floor(center.X + radiusX) + 1),
                MaximumYExclusive = checked((int)Math.Floor(center.Y + radiusY) + 1),
                Geometry = geometry,
            };
        }

        private static AlgorithmPixelRoi CreatePolygon(PolygonAlgorithmRoi roi, double dpiX, double dpiY)
        {
            AlgorithmPoint[] points = roi.Points
                .Select(point => AlgorithmCoordinates.ToPixel(point, roi.CoordinateSpace, dpiX, dpiY))
                .ToArray();
            double minimumX = points.Min(point => point.X);
            double minimumY = points.Min(point => point.Y);
            double maximumX = points.Max(point => point.X);
            double maximumY = points.Max(point => point.Y);
            return new AlgorithmPixelRoi
            {
                Kind = AlgorithmPixelRoiKind.Polygon,
                Points = points,
                MinimumX = (int)Math.Floor(minimumX),
                MinimumY = (int)Math.Floor(minimumY),
                MaximumXExclusive = checked((int)Math.Floor(maximumX) + 1),
                MaximumYExclusive = checked((int)Math.Floor(maximumY) + 1),
                Geometry = new AlgorithmGeometry("roi", AlgorithmGeometryKind.Polygon, points),
            };
        }

        private enum AlgorithmPixelRoiKind { Rectangle, Circle, Polygon }
    }
}
