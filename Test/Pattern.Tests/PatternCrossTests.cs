using OpenCvSharp;
using Pattern.Cross;
using System.Windows.Media;

namespace Pattern.Tests;

public sealed class PatternCrossTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PartialFieldKeepsTheEntireCrossInsideTheOriginalCenteredViewport(bool useFieldPositions)
    {
        const int width = 20;
        const int height = 14;
        const int fieldWidth = 13;
        const int fieldHeight = 9;
        int left = (width - fieldWidth) / 2;
        int top = (height - fieldHeight) / 2;
        var pattern = new PatternCross
        {
            Config = new PatternCrossConfig
            {
                MainBrush = Brushes.Blue,
                AltBrush = Brushes.Red,
                HorizontalWidth = 4,
                VerticalWidth = 3,
                HorizontalLength = 7,
                VerticalLength = 6,
                SizeMode = PatternSizeMode.ByPixelSize,
                PixelWidth = fieldWidth,
                PixelHeight = fieldHeight,
                FieldX = useFieldPositions ? [.8, .25] : [],
                FieldY = useFieldPositions ? [.75] : []
            }
        };

        using Mat image = pattern.Gen(height, width);

        Assert.Equal(height, image.Rows);
        Assert.Equal(width, image.Cols);
        Assert.Equal(MatType.CV_8UC3, image.Type());
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int localX = x - left;
                int localY = y - top;
                bool withinField = localX >= 0 && localX < fieldWidth && localY >= 0 && localY < fieldHeight;
                bool onCross = useFieldPositions
                    ? localX < 3 || (localX >= 9 && localX < 12)
                        || ((localY < 3 || localY >= 5) && (localX < 5 || localX >= 7))
                    : (localX >= 5 && localX < 8) || (localY >= 2 && localY < 6);
                Vec3b expected = withinField && onCross ? new(0, 0, 255) : new(255, 0, 0);
                Assert.Equal(expected, image.At<Vec3b>(y, x));
            }
        }
    }

    [Fact]
    public void EmptyHorizontalArmLeavesTheVerticalArmUnchanged()
    {
        var pattern = new PatternCross();
        pattern.Config.FieldX = [.5];
        pattern.Config.FieldY = [.5];
        pattern.Config.HorizontalLength = 0;

        const int height = 14;
        const int width = 20;
        using Mat image = pattern.Gen(height, width);

        Assert.Equal(height, image.Rows);
        Assert.Equal(width, image.Cols);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                Vec3b expected = x is 5 or 15 ? new(255, 255, 255) : new(0, 0, 0);
                Assert.Equal(expected, image.At<Vec3b>(y, x));
            }
        }
    }
}
