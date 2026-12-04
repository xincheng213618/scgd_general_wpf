#pragma warning disable OCVS002
using OpenCvSharp;
using System;
using System.Threading.Tasks;
using Point = System.Windows.Point;

namespace Conoscope.Core
{
    public enum ConoscopeCoordinateSystem
    {
        Polar = 0,
        HorizontalVertical = 1,
        NorthPolar = 2,
        EastPolar = 3
    }

    /// <summary>
    /// Cached reverse map from an Azimuthal, North Polar, or East Polar H/V preview to the source polar image.
    /// Source pixels remain authoritative; this object owns preview-only maps.
    /// </summary>
    internal sealed class ConoscopeHorizontalVerticalProjection : IDisposable
    {
        internal const int DefaultMaximumPreviewSide = 2049;

        private readonly Mat mapX;
        private readonly Mat mapY;
        private int disposed;

        private ConoscopeHorizontalVerticalProjection(
            int sourceWidth,
            int sourceHeight,
            Point sourceCenter,
            double sourcePixelsPerDegree,
            double maxPolarAngle,
            ConoscopeCoordinateSystem coordinateSystem,
            int outputSize)
        {
            SourceWidth = sourceWidth;
            SourceHeight = sourceHeight;
            SourceCenter = sourceCenter;
            SourcePixelsPerDegree = sourcePixelsPerDegree;
            MaxPolarAngle = maxPolarAngle;
            CoordinateSystem = coordinateSystem;
            OutputSize = outputSize;
            OutputCenter = new Point((outputSize - 1) / 2.0, (outputSize - 1) / 2.0);
            OutputRadius = (outputSize - 1) / 2.0;
            OutputPixelsPerDegree = OutputRadius / maxPolarAngle;

            mapX = new Mat(outputSize, outputSize, MatType.CV_32FC1);
            mapY = new Mat(outputSize, outputSize, MatType.CV_32FC1);
            InvalidMask = new Mat(outputSize, outputSize, MatType.CV_8UC1);
            try
            {
                BuildReverseMap();
            }
            catch
            {
                mapX.Dispose();
                mapY.Dispose();
                InvalidMask.Dispose();
                throw;
            }
        }

        public int SourceWidth { get; }
        public int SourceHeight { get; }
        public Point SourceCenter { get; }
        public double SourcePixelsPerDegree { get; }
        public double MaxPolarAngle { get; }
        public ConoscopeCoordinateSystem CoordinateSystem { get; }
        public int OutputSize { get; }
        public Point OutputCenter { get; }
        public double OutputRadius { get; }
        public double OutputPixelsPerDegree { get; }
        public Mat InvalidMask { get; }

        public static ConoscopeHorizontalVerticalProjection Create(
            int sourceWidth,
            int sourceHeight,
            Point sourceCenter,
            double sourcePixelsPerDegree,
            double maxPolarAngle,
            ConoscopeCoordinateSystem coordinateSystem,
            int maximumPreviewSide = DefaultMaximumPreviewSide)
        {
            if (sourceWidth <= 0 || sourceHeight <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sourceWidth));
            }

            if (!double.IsFinite(sourcePixelsPerDegree) || sourcePixelsPerDegree <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sourcePixelsPerDegree));
            }

            if (!double.IsFinite(maxPolarAngle) || maxPolarAngle <= 0 || maxPolarAngle >= 90)
            {
                throw new ArgumentOutOfRangeException(nameof(maxPolarAngle));
            }

            if (!IsProjectedCoordinateSystem(coordinateSystem))
            {
                throw new ArgumentOutOfRangeException(nameof(coordinateSystem));
            }

            int normalizedMaximum = Math.Max(3, maximumPreviewSide);
            if (normalizedMaximum % 2 == 0)
            {
                normalizedMaximum--;
            }

            int fullResolutionSide = checked((int)Math.Round(maxPolarAngle * sourcePixelsPerDegree) * 2 + 1);
            int outputSize = Math.Min(fullResolutionSide, normalizedMaximum);
            if (outputSize % 2 == 0)
            {
                outputSize--;
            }

            return new ConoscopeHorizontalVerticalProjection(
                sourceWidth,
                sourceHeight,
                sourceCenter,
                sourcePixelsPerDegree,
                maxPolarAngle,
                coordinateSystem,
                Math.Max(3, outputSize));
        }

        public Mat RemapGray8(Mat source)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            ArgumentNullException.ThrowIfNull(source);
            if (source.Empty() || source.Width != SourceWidth || source.Height != SourceHeight || source.Type() != MatType.CV_8UC1)
            {
                throw new ArgumentException("H/V preview requires a source-sized CV_8UC1 image.", nameof(source));
            }

            Mat output = new();
            try
            {
                if (SourceWidth < short.MaxValue && SourceHeight < short.MaxValue && OutputSize < short.MaxValue)
                {
                    Cv2.Remap(source, output, mapX, mapY, InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
                    output.SetTo(Scalar.All(0), InvalidMask);
                }
                else
                {
                    output.Create(OutputSize, OutputSize, MatType.CV_8UC1);
                    RemapLargeGray8(source, output, new Rect(0, 0, OutputSize, OutputSize));
                }
                return output;
            }
            catch
            {
                output.Dispose();
                throw;
            }
        }

        private unsafe void RemapLargeGray8(Mat source, Mat output, Rect region)
        {
            // OpenCV remap accepts signed-short dimensions. Split only the output regions
            // whose source bounds or output bounds exceed that limit.
            int left = SourceWidth, top = SourceHeight, right = 0, bottom = 0;
            for (int row = region.Y; row < region.Bottom; row++)
            {
                float* mapXRow = (float*)mapX.Ptr(row);
                float* mapYRow = (float*)mapY.Ptr(row);
                for (int column = region.X; column < region.Right; column++)
                {
                    float x = mapXRow[column], y = mapYRow[column];
                    if (x < 0 || y < 0)
                        continue;
                    left = (int)Math.Min(left, (double)x);
                    top = (int)Math.Min(top, (double)y);
                    // Include the right and bottom neighbors for bilinear interpolation.
                    right = (int)Math.Min(SourceWidth, Math.Max(right, (double)x + 2));
                    bottom = (int)Math.Min(SourceHeight, Math.Max(bottom, (double)y + 2));
                }
            }

            if (left >= right || top >= bottom)
            {
                using Mat emptyRegion = new(output, region);
                emptyRegion.SetTo(Scalar.All(0));
                return;
            }

            if (region.Width >= short.MaxValue || region.Height >= short.MaxValue
                || right - left >= short.MaxValue || bottom - top >= short.MaxValue)
            {
                if (region.Width >= region.Height)
                {
                    int half = region.Width / 2;
                    RemapLargeGray8(source, output, new Rect(region.X, region.Y, half, region.Height));
                    RemapLargeGray8(source, output, new Rect(region.X + half, region.Y, region.Width - half, region.Height));
                }
                else
                {
                    int half = region.Height / 2;
                    RemapLargeGray8(source, output, new Rect(region.X, region.Y, region.Width, half));
                    RemapLargeGray8(source, output, new Rect(region.X, region.Y + half, region.Width, region.Height - half));
                }
                return;
            }

            using Mat sourceRegion = new(source, new Rect(left, top, right - left, bottom - top));
            using Mat outputRegion = new(output, region);
            using Mat absoluteX = new(mapX, region), absoluteY = new(mapY, region);
            using Mat localX = new(), localY = new();
            Cv2.Subtract(absoluteX, Scalar.All(left), localX);
            Cv2.Subtract(absoluteY, Scalar.All(top), localY);
            Cv2.Remap(sourceRegion, outputRegion, localX, localY, InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
            using Mat invalidRegion = new(InvalidMask, region);
            outputRegion.SetTo(Scalar.All(0), invalidRegion);
        }

        public bool TryMapDisplayPointToSource(Point displayPoint, out Point sourcePoint, out double horizontalAngle, out double verticalAngle, out double polarAngle, out double azimuthAngle)
        {
            horizontalAngle = (displayPoint.X - OutputCenter.X) / OutputPixelsPerDegree;
            verticalAngle = (OutputCenter.Y - displayPoint.Y) / OutputPixelsPerDegree;
            return TryMapHorizontalVerticalToSource(
                CoordinateSystem,
                horizontalAngle,
                verticalAngle,
                SourceCenter,
                SourcePixelsPerDegree,
                MaxPolarAngle,
                SourceWidth,
                SourceHeight,
                out sourcePoint,
                out polarAngle,
                out azimuthAngle);
        }

        public static bool TryConvertHorizontalVerticalToPolar(
            ConoscopeCoordinateSystem coordinateSystem,
            double horizontalAngle,
            double verticalAngle,
            double maxPolarAngle,
            out double polarAngle,
            out double azimuthAngle)
        {
            polarAngle = double.NaN;
            azimuthAngle = double.NaN;
            if (!IsProjectedCoordinateSystem(coordinateSystem)
                || !double.IsFinite(horizontalAngle)
                || !double.IsFinite(verticalAngle)
                || !double.IsFinite(maxPolarAngle)
                || maxPolarAngle <= 0
                || maxPolarAngle >= 90
                || Math.Abs(horizontalAngle) >= 90
                || Math.Abs(verticalAngle) >= 90)
            {
                return false;
            }

            bool azimuthal = coordinateSystem == ConoscopeCoordinateSystem.HorizontalVertical;
            var horizontal = GetAxisProjection(horizontalAngle, azimuthal);
            var vertical = GetAxisProjection(verticalAngle, azimuthal);
            ComposeDirection(coordinateSystem, horizontal, vertical, out double x, out double y, out double z);
            polarAngle = GetPolarAngle(x, y, z);
            azimuthAngle = GetAzimuthAngle(x, y);
            return polarAngle <= maxPolarAngle + 0.000001;
        }

        public static bool TryConvertPolarToHorizontalVertical(
            ConoscopeCoordinateSystem coordinateSystem,
            double polarAngle,
            double azimuthAngle,
            double maxPolarAngle,
            out double horizontalAngle,
            out double verticalAngle)
        {
            horizontalAngle = double.NaN;
            verticalAngle = double.NaN;
            if (!IsProjectedCoordinateSystem(coordinateSystem)
                || !double.IsFinite(polarAngle)
                || !double.IsFinite(azimuthAngle)
                || !double.IsFinite(maxPolarAngle)
                || polarAngle < 0
                || polarAngle > maxPolarAngle + 0.000001
                || maxPolarAngle <= 0
                || maxPolarAngle >= 90)
            {
                return false;
            }

            double theta = DegreesToRadians(polarAngle);
            double phi = DegreesToRadians(azimuthAngle);
            double x = Math.Sin(theta) * Math.Cos(phi);
            double y = Math.Sin(theta) * Math.Sin(phi);
            double z = Math.Cos(theta);
            switch (coordinateSystem)
            {
                case ConoscopeCoordinateSystem.NorthPolar:
                    horizontalAngle = RadiansToDegrees(Math.Atan2(x, z));
                    verticalAngle = RadiansToDegrees(Math.Asin(Math.Clamp(y, -1, 1)));
                    break;
                case ConoscopeCoordinateSystem.EastPolar:
                    horizontalAngle = RadiansToDegrees(Math.Asin(Math.Clamp(x, -1, 1)));
                    verticalAngle = RadiansToDegrees(Math.Atan2(y, z));
                    break;
                default:
                    horizontalAngle = RadiansToDegrees(Math.Atan2(x, z));
                    verticalAngle = RadiansToDegrees(Math.Atan2(y, z));
                    break;
            }

            return double.IsFinite(horizontalAngle) && double.IsFinite(verticalAngle);
        }

        public static bool IsProjectedCoordinateSystem(ConoscopeCoordinateSystem coordinateSystem)
        {
            return coordinateSystem is ConoscopeCoordinateSystem.HorizontalVertical
                or ConoscopeCoordinateSystem.NorthPolar
                or ConoscopeCoordinateSystem.EastPolar;
        }

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            mapX.Dispose();
            mapY.Dispose();
            InvalidMask.Dispose();
            GC.SuppressFinalize(this);
        }

        private unsafe void BuildReverseMap()
        {
            bool azimuthal = CoordinateSystem == ConoscopeCoordinateSystem.HorizontalVertical;
            Parallel.For(0, OutputSize, () =>
            {
                // Build reusable terms on the same worker that uses them.
                var axes = new (double Projected, double Cosine)[OutputSize];
                for (int index = 0; index < OutputSize; ++index)
                    axes[index] = GetAxisProjection((index - OutputCenter.X) / OutputPixelsPerDegree, azimuthal);
                return axes;
            }, (row, _, axes) =>
            {
                float* mapXRow = (float*)mapX.Ptr(row);
                float* mapYRow = (float*)mapY.Ptr(row);
                byte* invalidRow = (byte*)InvalidMask.Ptr(row);
                // The square grid uses the same angles, reversed along the vertical axis.
                var vertical = axes[OutputSize - 1 - row];

                for (int column = 0; column < OutputSize; column++)
                {
                    ComposeDirection(CoordinateSystem, axes[column], vertical, out double x, out double y, out double z);
                    double polarAngle = GetPolarAngle(x, y, z);
                    Point sourcePoint = default;
                    bool isValid = polarAngle <= MaxPolarAngle + 0.000001
                        && TryMapPolarToSource(polarAngle, GetAzimuthAngle(x, y), SourceCenter, SourcePixelsPerDegree,
                            SourceWidth, SourceHeight, out sourcePoint);
                    mapXRow[column] = isValid ? (float)sourcePoint.X : -1;
                    mapYRow[column] = isValid ? (float)sourcePoint.Y : -1;
                    invalidRow[column] = isValid ? (byte)0 : (byte)255;
                }
                return axes;
            }, _ => { });
        }

        private static (double Projected, double Cosine) GetAxisProjection(double angle, bool azimuthal)
        {
            if (!(Math.Abs(angle) < 90)) return (double.NaN, double.NaN);
            double radians = DegreesToRadians(angle);
            return azimuthal ? (Math.Tan(radians), 1) : (Math.Sin(radians), Math.Cos(radians));
        }

        private static void ComposeDirection(ConoscopeCoordinateSystem coordinateSystem,
            (double Projected, double Cosine) horizontal, (double Projected, double Cosine) vertical, out double x, out double y, out double z)
        {
            switch (coordinateSystem)
            {
                case ConoscopeCoordinateSystem.NorthPolar:
                    x = vertical.Cosine * horizontal.Projected;
                    y = vertical.Projected;
                    z = vertical.Cosine * horizontal.Cosine;
                    break;
                case ConoscopeCoordinateSystem.EastPolar:
                    x = horizontal.Projected;
                    y = horizontal.Cosine * vertical.Projected;
                    z = horizontal.Cosine * vertical.Cosine;
                    break;
                default:
                    x = horizontal.Projected;
                    y = vertical.Projected;
                    z = 1;
                    break;
            }
        }

        private static double GetPolarAngle(double x, double y, double z)
            => RadiansToDegrees(Math.Atan2(Math.Sqrt(x * x + y * y), z));

        private static double GetAzimuthAngle(double x, double y)
        {
            // atan2 already limits the angle to one half-turn on either side of zero.
            double angle = RadiansToDegrees(Math.Atan2(y, x));
            return angle < 0 ? angle + 360 : angle;
        }

        internal static bool TryMapHorizontalVerticalToSource(
            ConoscopeCoordinateSystem coordinateSystem,
            double horizontalAngle,
            double verticalAngle,
            Point sourceCenter,
            double sourcePixelsPerDegree,
            double maxPolarAngle,
            int sourceWidth,
            int sourceHeight,
            out Point sourcePoint,
            out double polarAngle,
            out double azimuthAngle)
        {
            sourcePoint = default;
            if (!TryConvertHorizontalVerticalToPolar(coordinateSystem, horizontalAngle, verticalAngle, maxPolarAngle, out polarAngle, out azimuthAngle))
            {
                return false;
            }

            return TryMapPolarToSource(polarAngle, azimuthAngle, sourceCenter, sourcePixelsPerDegree, sourceWidth, sourceHeight, out sourcePoint);
        }

        private static bool TryMapPolarToSource(double polarAngle, double azimuthAngle, Point sourceCenter, double sourcePixelsPerDegree,
            int sourceWidth, int sourceHeight, out Point sourcePoint)
        {
            double radius = polarAngle * sourcePixelsPerDegree;
            double azimuthRadians = DegreesToRadians(azimuthAngle);
            sourcePoint = new Point(
                sourceCenter.X + radius * Math.Cos(azimuthRadians),
                sourceCenter.Y - radius * Math.Sin(azimuthRadians));
            return sourcePoint.X >= 0
                && sourcePoint.Y >= 0
                && sourcePoint.X <= sourceWidth - 1
                && sourcePoint.Y <= sourceHeight - 1;
        }

        private static double DegreesToRadians(double angle) => angle * Math.PI / 180.0;
        private static double RadiansToDegrees(double angle) => angle * 180.0 / Math.PI;
    }
}
