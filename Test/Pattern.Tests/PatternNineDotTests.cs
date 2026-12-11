using OpenCvSharp;
using Pattern.NineDot;
using System.Windows.Media;

namespace Pattern.Tests;

public sealed class PatternNineDotTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PartialShapesClipToTheCenteredViewport(bool useRectangle)
    {
        const int width = 20;
        const int height = 14;
        const int fieldWidth = 13;
        const int fieldHeight = 9;
        int left = (width - fieldWidth) / 2;
        int top = (height - fieldHeight) / 2;
        int[] centerXs = [0, 6, 13];
        int[] centerYs = [0, 4, 9];
        var pattern = new PatternNineDot
        {
            Config = new PatternNineDotConfig
            {
                MainBrush = Brushes.Blue,
                AltBrush = Brushes.Red,
                SizeMode = PatternSizeMode.ByPixelSize,
                PixelWidth = fieldWidth,
                PixelHeight = fieldHeight,
                MarginRatioX = 0,
                MarginRatioY = 0,
                UseRectangle = useRectangle,
                RectWidth = 4,
                RectHeight = 3,
                Radius = 1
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
                bool onShape = false;
                foreach (int centerY in centerYs)
                {
                    foreach (int centerX in centerXs)
                    {
                        int dx = localX - centerX;
                        int dy = localY - centerY;
                        onShape |= useRectangle
                            ? dx >= -2 && dx <= 1 && dy >= -1 && dy <= 1
                            : dx * dx + dy * dy <= 1;
                    }
                }

                Vec3b expected = withinField && onShape ? new(0, 0, 255) : new(255, 0, 0);
                Assert.Equal(expected, image.At<Vec3b>(y, x));
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void RenderedGridUsesMidpointRoundingAndSkipsZeroRows(int rows)
    {
        var pattern = new PatternNineDot
        {
            Config = new PatternNineDotConfig
            {
                MainBrush = Brushes.Blue,
                AltBrush = Brushes.Red,
                SizeMode = PatternSizeMode.ByPixelSize,
                PixelWidth = 5,
                PixelHeight = 5,
                MarginRatioX = 0,
                MarginRatioY = 0,
                Radius = 0,
                Rows = rows,
                Cols = 3
            }
        };
        using Mat image = pattern.Gen(5, 5);

        for (int y = 0; y < image.Rows; y++)
        {
            for (int x = 0; x < image.Cols; x++)
            {
                Vec3b expected = rows > 0 && (x is 0 or 2) && (y is 0 or 2) ? new(0, 0, 255) : new(255, 0, 0);
                Assert.Equal(expected, image.At<Vec3b>(y, x));
            }
        }
    }
}
