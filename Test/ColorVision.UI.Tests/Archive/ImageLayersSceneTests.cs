using ColorVision.Archive.ImageLayers;
using System.Windows;
using System.Windows.Media;

namespace ColorVision.UI.Tests.Archive;

public sealed class ImageLayersSceneTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StaticArtworkRendersWhenLayoutPrecedesLoaded(bool dark)
    {
        StaTest.Run(() =>
        {
            var scene = new ImageLayersScene { IsDark = dark, MotionEnabled = false };
            var bounds = new Rect(0, 0, 880, 530);
            scene.Measure(bounds.Size);
            scene.Arrange(bounds);
            try
            {
                scene.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                // Repeat the same layout without a resize, pointer event or animation tick.
                scene.Arrange(bounds);
                var drawing = VisualTreeHelper.GetDrawing(scene);
                Assert.Equal(!SystemParameters.HighContrast, drawing is { Bounds.IsEmpty: false });
            }
            finally
            {
                scene.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            }
        });
    }
}
