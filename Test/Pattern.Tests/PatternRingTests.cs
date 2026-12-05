using OpenCvSharp;
using Pattern.Ring;
using System.Windows.Media;

namespace Pattern.Tests;

public sealed class PatternRingTests
{
    [Theory]
    [InlineData(RingRadiusMode.ByPixelRadius, false, 0, 0, 1)]
    [InlineData(RingRadiusMode.ByRadiusRatio, true, 14, 11, 5)]
    [InlineData(RingRadiusMode.ByRadiusRatio, true, 53, -2, -1)]
    public void CroppedRingMatchesAntialiasedStandaloneViewport(
        RingRadiusMode mode, bool customCenter, int centerX, int centerY, int ringWidth)
    {
        const int width = 51, height = 40, fieldWidth = 33, fieldHeight = 29;
        Color background = Color.FromArgb(27, 21, 94, 155);
        var pattern = new PatternRing
        {
            Config = new PatternRingConfig
            {
                MainBrush = new SolidColorBrush(background), AltBrush = new SolidColorBrush(Color.FromArgb(177, 219, 69, 5)),
                SizeMode = PatternSizeMode.ByPixelSize, PixelWidth = fieldWidth, PixelHeight = fieldHeight,
                RadiusMode = mode, PixelRadii = [-1, 1, 5, 10, 14], RadiusRatios = [.01, .27, .72, 1],
                UseCustomCenter = customCenter, CenterX = centerX, CenterY = centerY, RingWidth = ringWidth,
                DrawCenterLine = true, CenterLineWidth = 3
            }
        };

        using Mat standalone = pattern.Gen(fieldHeight, fieldWidth);
        using Mat expected = new(height, width, MatType.CV_8UC3, new Scalar(background.B, background.G, background.R));
        using Mat viewport = expected[new Rect((width - fieldWidth) / 2, (height - fieldHeight) / 2, fieldWidth, fieldHeight)];
        standalone.CopyTo(viewport);

        using Mat actual = pattern.Gen(height, width);

        Assert.Equal(0, Cv2.Norm(expected, actual, NormTypes.INF));
    }
}
