using ColorVision.UI.Tests;
using OpenCvSharp;
using Pattern.LinePairMTF;
using System.Windows.Media;

namespace Pattern.Tests;

public sealed class PatternLinePairMtfTests
{
    [Theory]
    [InlineData(257, 3, 65_537, 1, false)]
    [InlineData(3, 257, 65_537, -1, false)]
    [InlineData(23, 17, int.MaxValue, 715_827_882, true)]
    [InlineData(23, 17, int.MaxValue, 536_870_911, true)]
    [InlineData(17, 23, int.MaxValue, -536_870_911, true)]
    public void OversizedStripesRetainLegacyPhaseAndClipping(int width, int height, int length, int thickness, bool wrapOrigin)
    {
        WpfTestHost.Invoke(() =>
        {
            int centerX = width / 2;
            int centerY = height / 2;
            double fieldX = wrapOrigin ? ((double)int.MaxValue + centerX - 7) / centerX : 0.73;
            double fieldY = wrapOrigin ? ((double)int.MaxValue + centerY - 2) / centerY : 0.83;
            var pattern = new PatternLinePairMTF
            {
                Config = new PatternLinePairMTFConfig
                {
                    FieldX = [fieldX],
                    FieldY = [fieldY],
                    LineLength = length,
                    LineThickness = thickness,
                    LineBrush = Brushes.White,
                    BackgroundBrush = Brushes.Black
                }
            };

            using Mat image = pattern.Gen(height, width);
            int left = unchecked((int)(centerX - centerX * fieldX));
            int right = unchecked((int)(centerX + centerX * fieldX));
            int top = unchecked((int)(centerY - centerY * fieldY));
            int bottom = unchecked((int)(centerY + centerY * fieldY));
            for (int row = 0; row < height; row++)
            {
                for (int col = 0; col < width; col++)
                {
                    bool visible = DrawsPixel(col, row, left, top, length, thickness)
                        || DrawsPixel(col, row, right, top, length, thickness)
                        || DrawsPixel(col, row, left, bottom, length, thickness)
                        || DrawsPixel(col, row, right, bottom, length, thickness);
                    Assert.Equal(visible ? new Vec3b(255, 255, 255) : default, image.At<Vec3b>(row, col));
                }
            }
        });
    }

    private static bool DrawsPixel(int col, int row, int centerX, int centerY, int length, int thickness)
    {
        // Invert the legacy Int32 offsets for each quadrant without scanning undrawn pixels.
        int left = unchecked(col - (centerX - length));
        int right = unchecked(col - centerX);
        int top = unchecked(row - (centerY - length));
        int bottom = unchecked(row - centerY);

        return (Inside(left) && Inside(top) && (top / thickness) % 2 == 0)
            || (Inside(right) && Inside(bottom) && (bottom / thickness) % 2 == 0)
            || (Inside(right) && Inside(top) && (right / thickness) % 2 == 0)
            || (Inside(left) && Inside(bottom) && (left / thickness) % 2 == 0);

        bool Inside(int offset) => offset >= 0 && offset < length;
    }
}
