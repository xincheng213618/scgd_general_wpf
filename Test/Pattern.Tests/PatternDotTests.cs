using OpenCvSharp;
using Pattern.Dot;
using System.Windows.Media;

namespace Pattern.Tests;

public sealed class PatternDotTests
{
    [Theory]
    [InlineData(false, PatternSizeMode.ByPixelSize)]
    [InlineData(true, PatternSizeMode.ByPixelSize)]
    [InlineData(false, PatternSizeMode.ByFieldOfView)]
    [InlineData(true, PatternSizeMode.ByFieldOfView)]
    public void PartialDotMatrixKeepsItsLocalClippingAndCenteredPlacement(bool useRectangle, PatternSizeMode sizeMode)
    {
        const int width = 15;
        const int height = 12;
        const int fieldWidth = 6;
        const int fieldHeight = 5;
        int left = (width - fieldWidth) / 2;
        int top = (height - fieldHeight) / 2;
        var pattern = new PatternDot
        {
            Config = new PatternDotConfig
            {
                MainBrush = Brushes.Blue,
                AltBrush = Brushes.Red,
                SizeMode = sizeMode,
                PixelWidth = fieldWidth,
                PixelHeight = fieldHeight,
                FieldOfViewX = .41,
                FieldOfViewY = .45,
                Spacing = 2,
                Radius = 1,
                UseRectangle = useRectangle,
                RectWidth = 3,
                RectHeight = 2,
                XIndex = -1,
                YIndex = -1,
                Rows = 2,
                Cols = 3
            }
        };

        using Mat image = pattern.Gen(height, width);

        Assert.Equal(height, image.Rows);
        Assert.Equal(width, image.Cols);
        Assert.Equal(MatType.CV_8UC3, image.Type());
        Assert.True(image.IsContinuous());
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int localX = x - left;
                int localY = y - top;
                bool withinField = localX >= 0 && localX < fieldWidth && localY >= 0 && localY < fieldHeight;
                // Centers are -1, 1, 3, and 5 horizontally and -1, 1, and 3 vertically.
                // Radius-one circles reach adjacent even pixels. The legacy rectangles
                // start at their clamped upper-left coordinates and cover rows 0 through 3.
                bool onDot = useRectangle ? localY < 4 : localX % 2 == 1 || localY % 2 == 1;
                Vec3b expected = withinField && onDot ? new(0, 0, 255) : new(255, 0, 0);
                Assert.Equal(expected, image.At<Vec3b>(y, x));
            }
        }
    }

    [Theory]
    [InlineData(0.0, 1.0)]
    [InlineData(1.0, 0.0)]
    public void ZeroExtentPartialFieldRetainsItsValidation(double fieldOfViewX, double fieldOfViewY)
    {
        var pattern = new PatternDot();
        pattern.Config.FieldOfViewX = fieldOfViewX;
        pattern.Config.FieldOfViewY = fieldOfViewY;

        Assert.Throws<ArgumentException>(() => pattern.Gen(3, 4));
    }
}
