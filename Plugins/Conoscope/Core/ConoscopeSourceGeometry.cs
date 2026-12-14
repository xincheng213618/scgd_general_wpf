using System;
using System.Windows;

namespace Conoscope.Core;

/// <summary>Geometry in the original polar pixels, independent of preview size and zoom.</summary>
internal readonly record struct ConoscopeSourceGeometry(string ModelName, Point Center, double MaxAngle, double PixelsPerDegree)
{
    public int Radius => (int)Math.Round(MaxAngle * PixelsPerDegree);

    public static ConoscopeSourceGeometry FromImage(ConoscopeModelProfile profile, int width, int height) =>
        new(profile.ModelType.ToString(), new Point(width / 2d, height / 2d), profile.MaxAngle, profile.GetConoscopeCoefficient(width, height));
}
