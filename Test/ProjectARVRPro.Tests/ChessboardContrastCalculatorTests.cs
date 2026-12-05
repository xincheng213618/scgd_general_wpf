using ColorVision.Engine.Templates.POI;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using ProjectARVRPro.Process.Chessboard;

namespace ProjectARVRPro.Tests;

public sealed class ChessboardContrastCalculatorTests
{
    [Fact]
    public void AutoPreservesSpatialOrderAndStableTiesWhileAggregatingTheTwoColors()
    {
        PoiResultCIExyuvData[] points =
        [
            Point("bottom-right", 35, 20, 110),
            Point("tie-first", 20, 10, 90),
            Point("bottom-middle", 20, 21, 8),
            Point("tie-second", 20, 10, 4),
            Point("top-left", 10, 11, 3),
            Point("bottom-left", 5, 22, 100),
        ];

        ChessboardContrastCalculationResult result = ChessboardContrastCalculator.Calculate(
            points, 2, 3, ChessboardFirstPointColor.Auto, 0.01, allowNegativeCorrectedDarkLuminance: false);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(ChessboardCellColor.Black, result.ResolvedFirstPointColor);
        Assert.Equal(
            new[] { "top-left", "tie-first", "tie-second", "bottom-left", "bottom-middle", "bottom-right" },
            result.ClassifiedPoints.Select(point => point.Point.Name));
        Assert.Equal(
            new[] { ChessboardCellColor.Black, ChessboardCellColor.White, ChessboardCellColor.Black,
                ChessboardCellColor.White, ChessboardCellColor.Black, ChessboardCellColor.White },
            result.ClassifiedPoints.Select(point => point.CellColor));
        Assert.Equal(100, result.BrightLuminance);
        Assert.Equal(90, result.BrightMinLuminance);
        Assert.Equal(110, result.BrightMaxLuminance);
        Assert.Equal(5, result.RawDarkLuminance);
        Assert.Equal(3, result.DarkMinLuminance);
        Assert.Equal(8, result.DarkMaxLuminance);
        Assert.Equal(25, result.CorrectedContrast);
    }

    [Fact]
    public void AggregatesFiniteLuminanceInClassificationOrder()
    {
        PoiResultCIExyuvData[] points =
        [
            Point("dark-first", 0, 0, double.MaxValue),
            Point("bright-first", 1, 0, 100),
            Point("dark-second", 2, 0, -double.MaxValue),
            Point("bright-second", 3, 0, 100),
            Point("dark-third", 4, 0, 3),
            Point("bright-third", 5, 0, 100),
        ];

        ChessboardContrastCalculationResult result = ChessboardContrastCalculator.Calculate(
            points, 1, 6, ChessboardFirstPointColor.Black, 0.005, allowNegativeCorrectedDarkLuminance: false);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, result.RawDarkLuminance);
        Assert.Equal(0.5, result.CorrectedDarkLuminance);
        Assert.Equal(200, result.CorrectedContrast);
    }

    private static PoiResultCIExyuvData Point(string name, int x, int y, double luminance) => new()
    {
        Name = name,
        Point = new PoiPoint(0, 0, name, PoiShape.Circle, x, y, 2, 2),
        Y = luminance,
    };
}
