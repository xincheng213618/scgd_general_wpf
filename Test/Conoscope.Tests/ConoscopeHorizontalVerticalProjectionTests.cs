using Conoscope.Core;
using OpenCvSharp;
using Point = System.Windows.Point;

namespace Conoscope.Tests;

public sealed class ConoscopeHorizontalVerticalProjectionTests
{
    [Theory]
    [InlineData(30, 0, 30, 0)]
    [InlineData(0, 30, 30, 90)]
    [InlineData(-30, 0, 30, 180)]
    [InlineData(0, -30, 30, 270)]
    [InlineData(45, 45, 54.735610317, 45)]
    public void ConvertsHorizontalVerticalAnglesToPolarAngles(double horizontal, double vertical, double expectedPolar, double expectedAzimuth)
    {
        Assert.True(ConoscopeHorizontalVerticalProjection.TryConvertHorizontalVerticalToPolar(
            ConoscopeCoordinateSystem.HorizontalVertical,
            horizontal,
            vertical,
            60,
            out double polar,
            out double azimuth));

        Assert.Equal(expectedPolar, polar, 6);
        Assert.Equal(expectedAzimuth, azimuth, 6);
    }

    [Fact]
    public void RejectsRoundedSquareCornersOutsideThePolarField()
    {
        Assert.False(ConoscopeHorizontalVerticalProjection.TryConvertHorizontalVerticalToPolar(
            ConoscopeCoordinateSystem.HorizontalVertical,
            55,
            55,
            60,
            out double polar,
            out _));
        Assert.True(polar > 60);
    }

    [Theory]
    [InlineData(ConoscopeCoordinateSystem.HorizontalVertical, 0, 0)]
    [InlineData(ConoscopeCoordinateSystem.HorizontalVertical, 30, 25)]
    [InlineData(ConoscopeCoordinateSystem.NorthPolar, 59, 135)]
    [InlineData(ConoscopeCoordinateSystem.NorthPolar, 40, 275)]
    [InlineData(ConoscopeCoordinateSystem.EastPolar, 59, 135)]
    [InlineData(ConoscopeCoordinateSystem.EastPolar, 40, 275)]
    public void PolarAndHorizontalVerticalConversionsRoundTrip(ConoscopeCoordinateSystem coordinateSystem, double polar, double azimuth)
    {
        Assert.True(ConoscopeHorizontalVerticalProjection.TryConvertPolarToHorizontalVertical(
            coordinateSystem,
            polar,
            azimuth,
            60,
            out double horizontal,
            out double vertical));
        Assert.True(ConoscopeHorizontalVerticalProjection.TryConvertHorizontalVerticalToPolar(
            coordinateSystem,
            horizontal,
            vertical,
            60,
            out double actualPolar,
            out double actualAzimuth));

        Assert.Equal(polar, actualPolar, 6);
        if (polar > 0)
        {
            Assert.Equal(azimuth, actualAzimuth, 6);
        }
    }

    [Theory]
    [InlineData(ConoscopeCoordinateSystem.NorthPolar, 50.768479516, 37.761243907)]
    [InlineData(ConoscopeCoordinateSystem.EastPolar, 37.761243907, 50.768479516)]
    [InlineData(ConoscopeCoordinateSystem.HorizontalVertical, 50.768479516, 50.768479516)]
    public void ProjectedCoordinatesFollowTheManualFormulas(ConoscopeCoordinateSystem coordinateSystem, double expectedHorizontal, double expectedVertical)
    {
        Assert.True(ConoscopeHorizontalVerticalProjection.TryConvertPolarToHorizontalVertical(
            coordinateSystem,
            60,
            45,
            60,
            out double horizontal,
            out double vertical));

        Assert.Equal(expectedHorizontal, horizontal, 6);
        Assert.Equal(expectedVertical, vertical, 6);
    }

    [Theory]
    [InlineData(ConoscopeCoordinateSystem.HorizontalVertical, true)]
    [InlineData(ConoscopeCoordinateSystem.NorthPolar, false)]
    [InlineData(ConoscopeCoordinateSystem.EastPolar, false)]
    public void CoordinateSystemsHaveTheirOwnValidDomain(ConoscopeCoordinateSystem coordinateSystem, bool expectedValid)
    {
        bool valid = ConoscopeHorizontalVerticalProjection.TryConvertHorizontalVerticalToPolar(
            coordinateSystem,
            50,
            50,
            60,
            out _,
            out _);

        Assert.Equal(expectedValid, valid);
    }

    [Fact]
    public void PolarIsNotAcceptedAsAProjectedCoordinateSystem()
    {
        Assert.False(ConoscopeHorizontalVerticalProjection.TryConvertPolarToHorizontalVertical(
            ConoscopeCoordinateSystem.Polar,
            30,
            45,
            60,
            out _,
            out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => ConoscopeHorizontalVerticalProjection.Create(
            101,
            101,
            new Point(50, 50),
            50 / 60.0,
            60,
            ConoscopeCoordinateSystem.Polar,
            maximumPreviewSide: 101));
    }

    [Fact]
    public void ProjectionCapsPreviewAndMapsCenterBackToSourceCenter()
    {
        using ConoscopeHorizontalVerticalProjection projection = ConoscopeHorizontalVerticalProjection.Create(
            9568,
            6380,
            new Point(4784, 3190),
            6380 / 120.0,
            60,
            ConoscopeCoordinateSystem.NorthPolar);

        Assert.Equal(ConoscopeHorizontalVerticalProjection.DefaultMaximumPreviewSide, projection.OutputSize);
        Assert.Equal(ConoscopeCoordinateSystem.NorthPolar, projection.CoordinateSystem);
        Assert.True(projection.TryMapDisplayPointToSource(
            projection.OutputCenter,
            out Point sourcePoint,
            out double horizontal,
            out double vertical,
            out double polar,
            out _));
        Assert.Equal(projection.SourceCenter.X, sourcePoint.X, 6);
        Assert.Equal(projection.SourceCenter.Y, sourcePoint.Y, 6);
        Assert.Equal(0, horizontal, 6);
        Assert.Equal(0, vertical, 6);
        Assert.Equal(0, polar, 6);
    }

    [Theory]
    [InlineData(ConoscopeCoordinateSystem.HorizontalVertical)]
    [InlineData(ConoscopeCoordinateSystem.NorthPolar)]
    [InlineData(ConoscopeCoordinateSystem.EastPolar)]
    public void RemapProducesSquareGrayPreviewAndBlackInvalidCorners(ConoscopeCoordinateSystem coordinateSystem)
    {
        using Mat source = new(101, 101, MatType.CV_8UC1, Scalar.All(200));
        using ConoscopeHorizontalVerticalProjection projection = ConoscopeHorizontalVerticalProjection.Create(
            101,
            101,
            new Point(50, 50),
            50 / 60.0,
            60,
            coordinateSystem,
            maximumPreviewSide: 101);
        using Mat preview = projection.RemapGray8(source);

        Assert.Equal(101, preview.Rows);
        Assert.Equal(101, preview.Cols);
        Assert.Equal(200, preview.At<byte>(50, 50));
        Assert.Equal(0, preview.At<byte>(0, 0));
        Assert.Equal(200, preview.At<byte>(50, 100));
    }

    [Theory]
    [InlineData(32767, 128, ConoscopeCoordinateSystem.HorizontalVertical)]
    [InlineData(40000, 128, ConoscopeCoordinateSystem.NorthPolar)]
    [InlineData(128, 40000, ConoscopeCoordinateSystem.EastPolar)]
    public void OversizeRemapMatchesOpenCvOnAStridedSource(int width, int height, ConoscopeCoordinateSystem coordinateSystem)
    {
        const int patchSize = 128;
        using Mat backing = new(height + 2, width + 4, MatType.CV_8UC1, Scalar.All(255));
        using Mat source = new(backing, new Rect(2, 1, width, height));
        using Mat patch = new(source, new Rect(width - patchSize, height - patchSize, patchSize, patchSize));
        Assert.False(source.IsContinuous());
        for (int row = 0; row < patchSize; row++)
        for (int column = 0; column < patchSize; column++)
            patch.Set(row, column, (byte)((row * 17 + column * 7) % 251));

        using var projection = ConoscopeHorizontalVerticalProjection.Create(width, height, new Point(width - 5.375, height - 2.0625),
            0.75, 60, coordinateSystem, maximumPreviewSide: 91);
        int size = projection.OutputSize;
        float[,] x = new float[size, size], y = new float[size, size];
        for (int row = 0; row < size; row++)
        for (int column = 0; column < size; column++)
        {
            bool valid = projection.TryMapDisplayPointToSource(new Point(column, row), out Point point,
                out _, out _, out _, out _);
            // Translate the stored float map to a small ROI while retaining its original precision.
            x[row, column] = valid ? (float)point.X - (width - patchSize) : -1;
            y[row, column] = valid ? (float)point.Y - (height - patchSize) : -1;
        }

        using Mat mapX = Mat.FromArray(x), mapY = Mat.FromArray(y);
        using Mat expected = new();
        Cv2.Remap(patch, expected, mapX, mapY, InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
        using Mat actual = projection.RemapGray8(source);
        Assert.Equal(0, Cv2.Norm(expected, actual, NormTypes.INF));
        Assert.Equal(0, actual.At<byte>(0, 0));
        Assert.NotEqual(0, actual.At<byte>(size / 2, size / 2));
    }

    [Fact]
    public void RemapSplitsTheOutputWhenItsSourceFootprintSpansMoreThanOneRegion()
    {
        const int width = 40001, height = 128, size = 41;
        using Mat source = new(height, width, MatType.CV_8UC1, Scalar.All(57));
        using Mat right = new(source, new Rect(20000, 0, 20001, height));
        right.SetTo(Scalar.All(173));
        using var projection = ConoscopeHorizontalVerticalProjection.Create(width, height, new Point(20000, 64),
            330, 60, ConoscopeCoordinateSystem.HorizontalVertical, maximumPreviewSide: size);
        using Mat actual = projection.RemapGray8(source);

        for (int column = 0; column < size; column++)
            Assert.Equal(column < size / 2 ? 57 : 173, actual.At<byte>(size / 2, column));
        Assert.Equal(0, actual.At<byte>(0, 0));
    }

    [Theory]
    [InlineData(ConoscopeCoordinateSystem.HorizontalVertical)]
    [InlineData(ConoscopeCoordinateSystem.NorthPolar)]
    [InlineData(ConoscopeCoordinateSystem.EastPolar)]
    public void ReverseMapMatchesScalarSamplingOnAnOffCenterGrid(ConoscopeCoordinateSystem coordinateSystem)
    {
        const int width = 43, height = 31;
        byte[,] samples = new byte[height, width];
        for (int row = 0; row < height; row++)
        for (int column = 0; column < width; column++)
            samples[row, column] = (byte)((row * 17 + column * 7) % 251);
        using Mat source = Mat.FromArray(samples);
        using var projection = ConoscopeHorizontalVerticalProjection.Create(width, height, new Point(17.5, 11.25),
            0.37, 63, coordinateSystem, maximumPreviewSide: 37);
        int size = projection.OutputSize;
        float[,] x = new float[size, size], y = new float[size, size];
        byte[,] invalid = new byte[size, size];
        for (int row = 0; row < size; row++)
        for (int column = 0; column < size; column++)
        {
            bool valid = projection.TryMapDisplayPointToSource(new Point(column, row), out Point point,
                out _, out _, out _, out _);
            x[row, column] = valid ? (float)point.X : -1;
            y[row, column] = valid ? (float)point.Y : -1;
            invalid[row, column] = valid ? (byte)0 : (byte)255;
        }

        using Mat mapX = Mat.FromArray(x), mapY = Mat.FromArray(y), mask = Mat.FromArray(invalid);
        using Mat expected = new();
        Cv2.Remap(source, expected, mapX, mapY, InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
        expected.SetTo(Scalar.All(0), mask);
        using Mat actual = projection.RemapGray8(source);
        Assert.Equal(0, Cv2.Norm(mask, projection.InvalidMask, NormTypes.INF));
        Assert.Equal(0, Cv2.Norm(expected, actual, NormTypes.INF));
    }
}
