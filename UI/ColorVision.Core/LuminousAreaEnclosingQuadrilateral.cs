// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.Core
{
    internal static class LuminousAreaEnclosingQuadrilateral
    {
        private const int CornerCount = 4;
        private const double DistanceTolerance = 1e-7;

        private readonly record struct SupportingLine(LuminousAreaPoint Normal, double Offset);

        internal static IReadOnlyList<LuminousAreaPoint> Calculate(IReadOnlyList<LuminousAreaPoint> contour, RoiRect bounds)
        {
            double left = contour.Min(point => point.X);
            double right = contour.Max(point => point.X);
            double top = contour.Min(point => point.Y);
            double bottom = contour.Max(point => point.Y);
            IReadOnlyList<LuminousAreaPoint> best = [new(left, top), new(right, top), new(right, bottom), new(left, bottom)];
            if (!LuminousAreaResultParser.TryValidateOrderedCorners(best, out _))
                throw new InvalidOperationException("曲边发光区无法生成有效的外接四边形。");

            double bestArea = (right - left) * (bottom - top);
            // Seed the sides from extrema in several orientations. Move each line outward
            // to support the entire contour, including rounded tips between seed directions.
            for (int orientation = 0; orientation < 4; orientation++)
            {
                double startAngle = orientation * Math.PI / 8;
                var tips = new LuminousAreaPoint[CornerCount];
                for (int index = 0; index < CornerCount; index++)
                {
                    double angle = startAngle + index * Math.PI / 2;
                    LuminousAreaPoint direction = new(Math.Cos(angle), Math.Sin(angle));
                    tips[index] = contour.MaxBy(point => Dot(point, direction));
                }

                IReadOnlyList<LuminousAreaPoint>? candidate = Enclose(contour, tips);
                // A straight enclosure may extend beyond the image when the field is clipped.
                // Retain the bounding rectangle if a tighter candidate leaves the search area.
                if (candidate == null || candidate.Any(point => point.X < bounds.X || point.X > bounds.X + bounds.Width - 1
                    || point.Y < bounds.Y || point.Y > bounds.Y + bounds.Height - 1))
                    continue;
                double area = Area(candidate);
                if (area < bestArea)
                {
                    best = candidate;
                    bestArea = area;
                }
            }

            return best;
        }

        private static IReadOnlyList<LuminousAreaPoint>? Enclose(IReadOnlyList<LuminousAreaPoint> contour, LuminousAreaPoint[] tips)
        {
            var sides = new SupportingLine[CornerCount];
            for (int index = 0; index < CornerCount; index++)
            {
                LuminousAreaPoint a = tips[index];
                LuminousAreaPoint b = tips[(index + 1) % CornerCount];
                double length = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
                if (length < DistanceTolerance)
                    return null;
                LuminousAreaPoint normal = new((b.Y - a.Y) / length, (a.X - b.X) / length);
                sides[index] = new(normal, contour.Max(point => Dot(point, normal)));
            }

            var vertices = new LuminousAreaPoint[CornerCount];
            for (int index = 0; index < CornerCount; index++)
            {
                SupportingLine previous = sides[(index + CornerCount - 1) % CornerCount];
                SupportingLine current = sides[index];
                double determinant = Cross(previous.Normal, current.Normal);
                if (determinant < DistanceTolerance)
                    return null;
                LuminousAreaPoint vertex = new(
                    (previous.Offset * current.Normal.Y - previous.Normal.Y * current.Offset) / determinant,
                    (previous.Normal.X * current.Offset - previous.Offset * current.Normal.X) / determinant);
                if (sides.Any(side => Dot(vertex, side.Normal) > side.Offset + DistanceTolerance))
                    return null;
                vertices[index] = vertex;
            }

            IReadOnlyList<LuminousAreaPoint> ordered = LuminousAreaResultParser.OrderCorners(vertices);
            return LuminousAreaResultParser.TryValidateOrderedCorners(ordered, out _) ? ordered : null;
        }

        private static double Area(IReadOnlyList<LuminousAreaPoint> points) =>
            (Cross(points[0], points[1]) + Cross(points[1], points[2]) +
             Cross(points[2], points[3]) + Cross(points[3], points[0])) / 2;

        private static double Dot(LuminousAreaPoint a, LuminousAreaPoint b) => a.X * b.X + a.Y * b.Y;
        private static double Cross(LuminousAreaPoint a, LuminousAreaPoint b) => a.X * b.Y - a.Y * b.X;
    }
}
