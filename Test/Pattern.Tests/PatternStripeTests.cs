using OpenCvSharp;
using Pattern;
using Pattern.Stripe;
using System.Windows.Media;
using Xunit;

namespace Pattern.Tests;

public sealed class PatternStripeTests
{
    [Theory]
    [InlineData(StripeMode.Horizontal, PatternSizeMode.ByFieldOfView, 2)]
    [InlineData(StripeMode.Vertical, PatternSizeMode.ByPixelSize, 2)]
    [InlineData(StripeMode.Horizontal, PatternSizeMode.ByPixelSize, int.MaxValue)]
    [InlineData(StripeMode.Vertical, PatternSizeMode.ByFieldOfView, int.MaxValue)]
    public void CenteredStripesPreservePhaseAndClipAtTheFieldEdge(StripeMode stripeMode, PatternSizeMode sizeMode, int stripeWidth)
    {
        const int width = 20;
        const int height = 14;
        const int fieldWidth = 13;
        const int fieldHeight = 9;
        const int spacing = 4;
        int left = (width - fieldWidth) / 2;
        int top = (height - fieldHeight) / 2;
        var mainPixel = new Vec3b(144, 91, 14);
        var altPixel = new Vec3b(19, 175, 220);
        var pattern = new PatternStripe
        {
            Config = new PatternStripeConfig
            {
                MainBrush = new SolidColorBrush(Color.FromArgb(23, 14, 91, 144)),
                AltBrush = new SolidColorBrush(Color.FromArgb(110, 220, 175, 19)),
                StripeMode = stripeMode,
                HorizontalSpacing = spacing,
                VerticalSpacing = spacing,
                HorizontalWidth = stripeWidth,
                VerticalWidth = stripeWidth,
                SizeMode = sizeMode,
                FieldOfViewX = .69,
                FieldOfViewY = .69,
                PixelWidth = fieldWidth,
                PixelHeight = fieldHeight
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
                bool withinField = x >= left && x < left + fieldWidth && y >= top && y < top + fieldHeight;
                int phase = stripeMode == StripeMode.Horizontal ? (y - top) % spacing : (x - left) % spacing;
                Assert.Equal(withinField && phase < stripeWidth ? altPixel : mainPixel, image.At<Vec3b>(y, x));
            }
        }
    }

    [Fact]
    public void EmptyFullWidthAndEmptyPartialFieldRetainTheirExistingBehavior()
    {
        var pattern = new PatternStripe();
        using Mat empty = pattern.Gen(14, 0);

        Assert.Equal(14, empty.Rows);
        Assert.Equal(0, empty.Cols);
        Assert.Equal(MatType.CV_8UC3, empty.Type());

        pattern.Config.FieldOfViewX = 0;
        Assert.Throws<System.ArgumentException>(() => pattern.Gen(14, 20));
    }
}
