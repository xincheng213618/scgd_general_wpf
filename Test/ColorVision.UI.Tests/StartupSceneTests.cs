using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class StartupSceneTests
{
    [Fact]
    public void PausedArtworkRendersFirstPaletteAndReplacesLayersOnThemeChange()
    {
        StaTest.Run(() =>
        {
            var scene = new StartupScene();
            Assert.True(scene.MotionEnabled);
            Assert.True(scene.IsDark);
            scene.MotionEnabled = false;
            scene.IsDark = false;
            Assert.Equal(0, VisualTreeHelper.GetChildrenCount(scene));
            OpticalSceneAssert.StaticFrame(scene, "#F8FAFC");
            scene.IsDark = true;
            OpticalSceneAssert.StaticFrame(scene, "#050A14");
        });
    }
}

internal static class OpticalSceneAssert
{
    internal static void StaticFrame(FrameworkElement scene, string background)
    {
        var bounds = new Rect(0, 0, 820, 460);
        scene.Measure(bounds.Size);
        scene.Arrange(bounds);
        int count = VisualTreeHelper.GetChildrenCount(scene);
        Assert.Equal(SystemParameters.HighContrast ? 1 : 5, count);
        int cached = 0;
        for (int i = 0; i < count; i++)
        {
            var layer = (UIElement)VisualTreeHelper.GetChild(scene, i);
            Assert.False(layer.RenderTransform.HasAnimatedProperties);
            if (layer.CacheMode is BitmapCache) cached++;
        }
        Assert.Equal(SystemParameters.HighContrast ? 0 : 3, cached);

        // A corner pixel outside either illustration verifies the actual first-frame palette.
        var corner = new RenderTargetBitmap(1, 1, 96, 96, PixelFormats.Pbgra32);
        corner.Render(scene);
        byte[] pixel = new byte[4];
        corner.CopyPixels(pixel, 4, 0);
        Color expected = SystemParameters.HighContrast ? SystemColors.WindowColor : (Color)ColorConverter.ConvertFromString(background);
        Assert.Equal(expected, Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]));
    }
}
