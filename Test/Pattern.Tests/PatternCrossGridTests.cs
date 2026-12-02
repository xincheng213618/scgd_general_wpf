using OpenCvSharp;
using Pattern.CrossGrid;
using System.Windows.Media;
using Xunit;

namespace Pattern.Tests;

public sealed class PatternCrossGridTests
{
    [Theory]
    [InlineData(CrossGridDrawMode.ByCount, 7, 4, 5, 2, 2)]
    [InlineData(CrossGridDrawMode.ByCount, 30, 40, 1, 2, 0)]
    [InlineData(CrossGridDrawMode.BySpacing, 2, 3, 2, 5, 3)]
    [InlineData(CrossGridDrawMode.BySpacing, 99, 0, 5, 3, 20)]
    public void CenteredGridPreservesLinePhaseAndAsymmetricClipping(
        CrossGridDrawMode mode, int horizontal, int vertical, int horizontalThickness, int verticalThickness, int edgeOffset)
    {
        const int width = 22, height = 18, fieldWidth = 17, fieldHeight = 13, edgeThickness = 4;
        Color background = Color.FromArgb(45, 123, 11, 177);
        Color line = Color.FromArgb(81, 73, 216, 101);
        var pattern = new PatternCrossGrid
        {
            Config = new PatternCrossGridConfig
            {
                SizeMode = PatternSizeMode.ByPixelSize, PixelWidth = fieldWidth, PixelHeight = fieldHeight,
                DrawMode = mode, NumLinesHorizontal = horizontal, NumLinesVertical = vertical,
                SpacingHorizontal = horizontal, SpacingVertical = vertical,
                HorizontalLineWidth = horizontalThickness, VerticalLineWidth = verticalThickness,
                AddEdgeLines = true, EdgeOffsetPx = edgeOffset, EdgeThickness = edgeThickness,
                BackgroundBrush = new SolidColorBrush(background), LineBrush = new SolidColorBrush(line)
            }
        };

        using Mat expected = new(height, width, MatType.CV_8UC3, new Scalar(background.B, background.G, background.R));
        using Mat field = expected[new Rect((width - fieldWidth) / 2, (height - fieldHeight) / 2, fieldWidth, fieldHeight)];
        foreach (int center in Centers(fieldHeight, horizontal)) Draw(center, horizontalThickness, horizontalAxis: true);
        foreach (int center in Centers(fieldWidth, vertical)) Draw(center, verticalThickness, horizontalAxis: false);
        if (edgeOffset > 0 && edgeOffset < fieldHeight)
        {
            Draw(edgeOffset, edgeThickness, horizontalAxis: true);
            Draw(fieldHeight - edgeOffset, edgeThickness, horizontalAxis: true);
        }
        if (edgeOffset > 0 && edgeOffset < fieldWidth)
        {
            Draw(edgeOffset, edgeThickness, horizontalAxis: false);
            Draw(fieldWidth - edgeOffset, edgeThickness, horizontalAxis: false);
        }

        using Mat actual = pattern.Gen(height, width);

        Assert.Equal(0, Cv2.Norm(expected, actual, NormTypes.INF));

        System.Collections.Generic.IEnumerable<int> Centers(int length, int setting)
        {
            if (setting <= 0) yield break;
            if (mode == CrossGridDrawMode.ByCount)
            {
                for (int i = 1; i <= setting; i++)
                    yield return (int)(i * length / (double)(setting + 1));
            }
            else
            {
                yield return length / 2;
                for (int i = 1; i * setting < length / 2; i++)
                {
                    yield return length / 2 - i * setting;
                    yield return length / 2 + i * setting;
                }
            }
        }

        void Draw(int center, int thickness, bool horizontalAxis)
        {
            int extent = horizontalAxis ? fieldHeight : fieldWidth;
            int start = center - thickness / 2;
            if (start < 0 || start >= extent) return;
            int length = System.Math.Min(extent - start, thickness);
            var rect = horizontalAxis ? new Rect(0, start, fieldWidth, length) : new Rect(start, 0, length, fieldHeight);
            Cv2.Rectangle(field, rect, new Scalar(line.B, line.G, line.R), -1);
        }
    }

    [Theory]
    [InlineData(1, 255)]
    [InlineData(int.MaxValue, 0)]
    public void OversizedLineCountHasBoundedCoverage(int thickness, int expected)
    {
        var pattern = new PatternCrossGrid();
        pattern.Config.NumLinesHorizontal = int.MaxValue;
        pattern.Config.HorizontalLineWidth = thickness;
        pattern.Config.NumLinesVertical = 0;

        using Mat actual = pattern.Gen(19, 23);
        using Mat uniform = new(19, 23, MatType.CV_8UC3, Scalar.All(expected));

        Assert.Equal(0, Cv2.Norm(uniform, actual, NormTypes.INF));
    }
}
