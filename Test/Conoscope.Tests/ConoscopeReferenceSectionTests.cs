using Conoscope.Core;
using Conoscope.Presentation;
using OpenCvSharp;
using System.IO;
using Point = System.Windows.Point;

namespace Conoscope.Tests;

public sealed class ConoscopeReferenceSectionTests
{
    // Frozen live-curve rules. Non-square dimensions and a fractional center exercise
    // the legacy mirror, truncation, midpoint rounding and edge-clamping conventions.
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 37.125)]
    [InlineData(false, 90)]
    [InlineData(false, 179.8)]
    [InlineData(true, 0)]
    [InlineData(true, 26.25)]
    [InlineData(true, 60)]
    public void LivePolarSamplesKeepTheLegacyPositionAndPixelForEveryPreview(bool circle, double angle)
    {
        const int rows = 113, columns = 201;
        using Mat y = new(rows, columns, MatType.CV_32FC1);
        for (int row = 0; row < rows; row++)
            for (int column = 0; column < columns; column++)
                y.Set(row, column, (float)(row * 1000 + column));

        Point center = new(columns / 2d, rows / 2d);
        ConoscopeSourceGeometry geometry = new("VA60", center, 60, 1.7);
        double radians = angle * Math.PI / 180;
        double endX = center.X + geometry.Radius * Math.Cos(radians);
        double endY = center.Y - geometry.Radius * Math.Sin(radians);
        double startX = center.X - (endX - center.X);
        double startY = center.Y - (endY - center.Y);
        double dx = endX - startX, dy = endY - startY;
        int count = circle ? 360 : (int)Math.Sqrt(dx * dx + dy * dy);
        foreach (var preview in Enum.GetValues<ConoscopeCoordinateSystem>())
        {
            ConoscopeReferenceSection section = new(preview, circle ? ConoscopeCoordinateReferenceMode.PolarCircle : ConoscopeCoordinateReferenceMode.AzimuthLine, angle);
            var (positions, values) = section.Sample(geometry, new(null, y, null), ExportChannel.Y);
            Assert.Equal(count, positions.Length);
            Assert.Equal(count, values.Length);
            for (int i = 0; i < count; i++)
            {
                double t = i / (double)(count - 1);
                double position = circle ? i * 360d / count : -60 + t * 60 * 2;
                double phi = position * Math.PI / 180;
                double x = circle ? center.X + angle * 1.7 * Math.Cos(phi) : startX + t * dx;
                double yPos = circle ? center.Y - angle * 1.7 * Math.Sin(phi) : startY + t * dy;
                int column = Math.Clamp((int)Math.Round(x), 0, columns - 1);
                int row = Math.Clamp((int)Math.Round(yPos), 0, rows - 1);
                Assert.Equal(BitConverter.DoubleToInt64Bits(position), BitConverter.DoubleToInt64Bits(positions[i]));
                Assert.Equal((double)(row * 1000 + column), values[i]);
            }
        }
    }

    [Theory]
    [InlineData(ConoscopeCoordinateReferenceMode.AzimuthLine)]
    [InlineData(ConoscopeCoordinateReferenceMode.PolarCircle)]
    [InlineData(ConoscopeCoordinateReferenceMode.FixedHorizontal)]
    [InlineData(ConoscopeCoordinateReferenceMode.FixedVertical)]
    public void CurrentExportUsesTheRequestedStepRegardlessOfTheDisplayedGrid(ConoscopeCoordinateReferenceMode mode)
    {
        using Mat y = new(121, 121, MatType.CV_32FC1, Scalar.All(5));
        ConoscopeReferenceSection section = new(ConoscopeCoordinateSystem.NorthPolar, mode, 11);
        ConoscopeSourceGeometry geometry = new("VA60", new(60, 60), 60, 1);
        ConoscopeChannels channels = new(null, y, null);
        var (positions, values) = section.Sample(geometry, channels, ExportChannel.Y);
        var current = new ConoscopeReferenceSeries(section, geometry, ExportChannel.Y, positions, values, 0, "test.cvraw", "sample");
        string path = Path.GetTempFileName();
        try
        {
            ConoscopeDocumentExport.WriteSection(path, current, ConoscopeExportSource.CreateBorrowedContext(geometry, channels),
                new() { StepDegrees = 3, IncludeMetadata = false });
            var rows = File.ReadAllLines(path).Where(line => !line.StartsWith('#')).Skip(1).ToArray();
            Assert.NotEqual(positions.Length, rows.Length);
            Assert.Equal(section.IsCircle ? 121 : 41, rows.Length);
        }
        finally { File.Delete(path); }
    }
}
