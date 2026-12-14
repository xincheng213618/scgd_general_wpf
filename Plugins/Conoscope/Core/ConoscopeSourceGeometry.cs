using System;
using System.Windows;

namespace Conoscope.Core;

/// <summary>Geometry in the original polar pixels, independent of preview size and zoom.</summary>
internal readonly record struct ConoscopeSourceGeometry(string ModelName, Point Center, double MaxAngle, double PixelsPerDegree)
{
    public int Radius => (int)Math.Round(MaxAngle * PixelsPerDegree);

    public static ConoscopeSourceGeometry FromImage(ConoscopeModelProfile profile, int width, int height) =>
        new(profile.ModelType.ToString(), new Point(width / 2d, height / 2d), profile.MaxAngle, profile.GetConoscopeCoefficient(width, height));

    internal static Point PointOnCircle(Point center, double radius, double angle)
    {
        double radians = angle * Math.PI / 180.0;
        return new Point(center.X + radius * Math.Cos(radians), center.Y - radius * Math.Sin(radians));
    }

    internal static (Point Start, Point End) Diameter(Point center, double radius, double angle)
    {
        Point positive = PointOnCircle(center, radius, angle);
        Point negative = new(center.X - (positive.X - center.X), center.Y - (positive.Y - center.Y));
        return (positive, negative);
    }
}
