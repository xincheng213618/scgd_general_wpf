using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Filters;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class GrayGainTests
{
    [Fact]
    public void InterpolatesBetweenAnchorsAndRejectsInvalidPresets()
    {
        var curve = new GrayGainCurve([new(0, 1), new(64, 3), new(255, 1)]);
        Assert.Equal(2, curve.GainAt(32));
        Assert.Equal(3, curve.GainAt(64));
        Assert.Equal(1, curve.GainAt(255));
        Assert.Throws<ArgumentException>(() => new GrayGainCurve([new(1, 1), new(255, 1)]));
        Assert.Throws<ArgumentException>(() => new GrayGainCurve([new(0, 1), new(0, 2), new(255, 1)]));
        Assert.Throws<ArgumentException>(() => new GrayGainCurve([new(0, double.NaN), new(255, 1)]));
    }

    [Fact]
    public void RenderedGainFollowsTheRegionWithoutChangingPixelsOrAnnotations()
    {
        WpfTestHost.Invoke(() =>
        {
            using var view = CalibratedRawDisplayTests.CreateView();
            const int width = 96, height = 64;
            var pixels = Enumerable.Repeat((byte)64, width * height).ToArray();
            var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, pixels, width);
            view.SetImageSource(source, enableEditorImageServices: false, configureDefaultLayerController: false);
            var context = view.EditorContext;
            var canvas = context.DrawCanvas;
            canvas.Measure(new Size(width, height));
            canvas.Arrange(new Rect(0, 0, width, height));
            var roi = new DVRectangle();
            roi.Attribute.Rect = new Rect(8, 8, 32, 24);
            roi.Attribute.Brush = Brushes.Transparent;
            canvas.AddVisual(roi);
            var menu = new GrayGainDrawingMenu(context.ProcessingContext);
            Assert.Single(menu.GetContextMenuItems(roi));
            var mark = new DrawingVisual();
            using (var dc = mark.RenderOpen())
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(55, 55, 55)), null, new Rect(10, 10, 6, 6));
            canvas.AddVisual(mark);

            int Gray(int x, int y)
            {
                var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                canvas.RenderSnapshot(target);
                byte[] buffer = new byte[4];
                target.CopyPixels(new Int32Rect(x, y, 1, 1), buffer, 4, 0);
                return buffer[0];
            }

            Assert.Equal(64, Gray(22, 20));
            var gain = context.ProcessingContext.DisplayEffects.GrayGain;
            var curve = new GrayGainCurve([new(0, 1), new(64, 2), new(255, 1)]);
            gain.Apply(curve, roi);
            Assert.Equal(2, menu.GetContextMenuItems(roi).Count());
            Assert.InRange(Gray(22, 20), 126, 130);
            Assert.Equal(64, Gray(75, 20));
            Assert.Equal(55, Gray(12, 12));
            roi.Attribute.Rect = new Rect(52, 8, 32, 24);
            Assert.Equal(64, Gray(22, 20));
            Assert.InRange(Gray(75, 20), 126, 130);
            canvas.RemoveVisual(roi);
            Assert.Equal(64, Gray(75, 20));

            var circle = new DVCircle();
            circle.Attribute.Center = new Point(38, 32);
            circle.Attribute.Radius = 20;
            circle.Attribute.Brush = Brushes.Transparent;
            canvas.AddVisual(circle);
            gain.Apply(curve, circle);
            Assert.InRange(Gray(38, 32), 126, 130);
            Assert.Equal(64, Gray(54, 48));
            gain.Apply(curve, null);
            Assert.InRange(Gray(75, 20), 126, 130);
            Assert.Same(source, canvas.Source);
            byte[] after = new byte[pixels.Length];
            source.CopyPixels(after, width, 0);
            Assert.Equal(pixels, after);
            view.SetImageSource(source.Clone(), enableEditorImageServices: false, configureDefaultLayerController: false);
            Assert.False(gain.IsActive);
            Assert.Null(canvas.ImageEffect);
        });
    }
}
