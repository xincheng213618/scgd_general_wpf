using ColorVision.Archive.SpectralContinuum;
using System.Windows;
using System.Windows.Media;

namespace ColorVision.UI.Tests.Archive;

public sealed class SpectrumSceneTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StaticArtworkRendersWhenLayoutPrecedesLoaded(bool dark)
    {
        StaTest.Run(() =>
        {
            var scene = new SpectrumScene { IsDark = dark, MotionEnabled = false };
            var bounds = new Rect(0, 0, 880, 590);
            scene.Measure(bounds.Size);
            scene.Arrange(bounds);
            try
            {
                scene.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                // No resize, pointer or animation tick should be needed to see the first frame.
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
