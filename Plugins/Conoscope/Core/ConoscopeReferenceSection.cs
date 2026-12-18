using System;
using System.Windows;

namespace Conoscope.Core;

// A live diameter follows the original pixel grid even when the image preview is projected.
// The configurable CSV export deliberately uses its own angular step.
internal readonly record struct ConoscopeReferenceSection(
    ConoscopeCoordinateSystem CoordinateSystem, ConoscopeCoordinateReferenceMode Mode, double Angle)
{
    internal const double CrossSectionStep = 0.1;
    internal bool IsCircle => Mode == ConoscopeCoordinateReferenceMode.PolarCircle;
    internal bool IsFixed => Mode is ConoscopeCoordinateReferenceMode.FixedHorizontal or ConoscopeCoordinateReferenceMode.FixedVertical;
    internal ConoscopeFixedAxis FixedAxis => Mode == ConoscopeCoordinateReferenceMode.FixedHorizontal
        ? ConoscopeFixedAxis.Horizontal : ConoscopeFixedAxis.Vertical;

    internal static ConoscopeReferenceSection From(ConoscopeCoordinateAxisParam axis, ConoscopeCoordinateSystem system, double maxAngle)
        => new(system, axis.ReferenceMode, axis.ReferenceMode switch
        {
            ConoscopeCoordinateReferenceMode.FixedHorizontal => axis.ReferenceHorizontalAngle,
            ConoscopeCoordinateReferenceMode.FixedVertical => axis.ReferenceVerticalAngle,
            ConoscopeCoordinateReferenceMode.AzimuthLine => ConoscopeCoordinateAxisParam.NormalizeAzimuthAngle(axis.ReferenceAngle),
            _ => Math.Clamp(axis.ReferenceRadiusAngle, 0, maxAngle)
        });

    internal (double[] Positions, double[] Values) Sample(ConoscopeSourceGeometry geometry, ConoscopeChannels channels, ExportChannel channel)
    {
        if (channels.GetUnavailableReason(channel) != null) return ([], []);
        var source = ConoscopeExportSource.CreateBorrowedContext(geometry, channels);
        if (IsFixed)
        {
            if (!ConoscopeHorizontalVerticalProjection.IsProjectedCoordinateSystem(CoordinateSystem)) return ([], []);
            var section = ConoscopeHorizontalVerticalCrossSection.Sample(source, CoordinateSystem, FixedAxis, Angle, CrossSectionStep);
            double[] degrees = new double[section.Count], values = new double[section.Count];
            for (int i = 0; i < section.Count; i++)
            {
                degrees[i] = section[i].PositionDegrees;
                values[i] = ConoscopeHorizontalVerticalCrossSection.GetValue(section[i], channel, channels);
            }
            return (degrees, values);
        }

        if (IsCircle)
        {
            const int count = 360;
            double radius = Angle * geometry.PixelsPerDegree;
            double[] degrees = new double[count], values = new double[count];
            for (int i = 0; i < count; i++)
            {
                degrees[i] = i;
                values[i] = At(ConoscopeSourceGeometry.PointOnCircle(geometry.Center, radius, degrees[i]));
            }
            return (degrees, values);
        }

        // Preserve legacy ordering, truncation of the length, and rounding at the pixel edges.
        var (positive, negative) = ConoscopeSourceGeometry.Diameter(geometry.Center, geometry.Radius, Angle);
        Vector delta = positive - negative;
        int length = (int)Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
        if (length <= 1) return ([], []);
        double[] positions = new double[length], samples = new double[length];
        for (int i = 0; i < length; i++)
        {
            double t = i / (double)(length - 1);
            positions[i] = -geometry.MaxAngle + t * geometry.MaxAngle * 2;
            samples[i] = At(new Point(negative.X + t * delta.X, negative.Y + t * delta.Y));
        }
        return (positions, samples);

        double At(Point point)
        {
            int x = Math.Clamp((int)Math.Round(point.X), 0, source.ImageWidth - 1);
            int y = Math.Clamp((int)Math.Round(point.Y), 0, source.ImageHeight - 1);
            return channels.GetPixelValue(x, y, source.ReadXyz(x, y), channel);
        }
    }
}
