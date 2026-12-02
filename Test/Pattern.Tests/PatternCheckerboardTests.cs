using OpenCvSharp;
using Pattern.Checkerboard;
using System.Windows.Media;
using Xunit;

namespace Pattern.Tests;

public sealed class PatternCheckerboardTests
{
    [Theory]
    [InlineData(CheckerboardSizeMode.ByGridCount, 24, 20, 8, 5)]
    [InlineData(CheckerboardSizeMode.ByGridCount, 17, 11, 5, 4)]
    [InlineData(CheckerboardSizeMode.ByGridCount, 17, 11, 42, 29)]
    [InlineData(CheckerboardSizeMode.ByCellSize, 17, 11, 4, 3)]
    [InlineData(CheckerboardSizeMode.ByCellSize, 17, 11, 48, 3)]
    public void CheckerboardMatchesClippedRectanglesForEachCellParity(
        CheckerboardSizeMode layout, int fieldWidth, int fieldHeight, int columnsOrCellWidth, int rowsOrCellHeight)
    {
        const int width = 24, height = 20;
        Color main = Color.FromArgb(91, 147, 66, 21);
        Color alternate = Color.FromArgb(123, 34, 103, 213);
        Color background = Color.FromArgb(255, 171, 41, 118);
        var pattern = new PatternCheckerboard
        {
            Config = new PatternCheckerboardConfig
            {
                CheckerboardSizeMode = layout,
                GridX = columnsOrCellWidth, GridY = rowsOrCellHeight,
                CellW = columnsOrCellWidth, CellH = rowsOrCellHeight,
                SizeMode = PatternSizeMode.ByPixelSize, PixelWidth = fieldWidth, PixelHeight = fieldHeight,
                MainBrush = new SolidColorBrush(main), AltBrush = new SolidColorBrush(alternate), BackGroundBrush = new SolidColorBrush(background)
            }
        };

        using Mat expected = new(height, width, MatType.CV_8UC3, new Scalar(background.B, background.G, background.R));
        using Mat field = expected[new Rect((width - fieldWidth) / 2, (height - fieldHeight) / 2, fieldWidth, fieldHeight)];
        field.SetTo(new Scalar(main.B, main.G, main.R));
        bool byGrid = layout == CheckerboardSizeMode.ByGridCount;
        double cellWidth = byGrid ? (double)fieldWidth / columnsOrCellWidth : columnsOrCellWidth;
        double cellHeight = byGrid ? (double)fieldHeight / rowsOrCellHeight : rowsOrCellHeight;
        double columns = byGrid ? columnsOrCellWidth : System.Math.Max(1, fieldWidth / cellWidth);
        double rows = byGrid ? rowsOrCellHeight : System.Math.Max(1, fieldHeight / cellHeight);
        for (int y = 0; y < rows; y++)
        {
            for (int x = (y + 1) % 2; x < columns; x += 2)
            {
                double left = x * cellWidth, top = y * cellHeight;
                double w = x == columns - 1 ? fieldWidth - left : cellWidth;
                double h = y == rows - 1 ? fieldHeight - top : cellHeight;
                Cv2.Rectangle(field, new Rect((int)left, (int)top, (int)System.Math.Ceiling(w), (int)System.Math.Ceiling(h)),
                    new Scalar(alternate.B, alternate.G, alternate.R), -1);
            }
        }

        using Mat actual = pattern.Gen(height, width);

        Assert.Equal(0, Cv2.Norm(expected, actual, NormTypes.INF));
    }

    [Theory]
    [InlineData(0, 3, nameof(PatternCheckerboardConfig.CellW))]
    [InlineData(3, 0, nameof(PatternCheckerboardConfig.CellH))]
    public void ZeroCellSizeIsRejectedBeforeGeneratingTheImage(int cellWidth, int cellHeight, string parameter)
    {
        var pattern = new PatternCheckerboard();
        pattern.Config.CheckerboardSizeMode = CheckerboardSizeMode.ByCellSize;
        pattern.Config.CellW = cellWidth;
        pattern.Config.CellH = cellHeight;

        Assert.Throws<System.ArgumentOutOfRangeException>(parameter, () => pattern.Gen(12, 12));
    }
}
