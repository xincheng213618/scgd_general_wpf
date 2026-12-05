using ColorVision.ImageEditor;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class PixelValueOverlayTests
{
    private static readonly FieldInfo CachedDrawing = typeof(PixelValueOverlay)
        .GetField("_cachedDrawing", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Fact]
    public void FrozenPixelsReuseDrawingUntilTheViewOrSourceChanges()
    {
        WpfTestHost.Invoke(() =>
        {
            using ImageView view = CreateView(CreateBitmap(21, frozen: true));
            PixelValueOverlay overlay = Assert.IsType<PixelValueOverlay>(view.FindName("PixelValueOverlay"));

            // The image starts away from the viewport origin, and the overlay starts hidden.
            DrawingGroup first = Refresh(overlay);
            Assert.Equal(Visibility.Visible, overlay.Visibility);
            Assert.Same(first, Refresh(overlay));

            view.Zoombox1.Pan(new Vector(12, 7));
            DrawingGroup panned = Refresh(overlay);
            Assert.NotSame(first, panned);
            Assert.NotEqual(first.Bounds, panned.Bounds);

            view.Zoombox1.ContentMatrix = new Matrix(68, 0, 0, 68, 29, 29);
            DrawingGroup zoomed = Refresh(overlay);
            Assert.NotSame(panned, zoomed);

            view.SetImageSource(CreateBitmap(91, frozen: true), enableEditorImageServices: false, configureDefaultLayerController: false);
            DrawingGroup replacement = Refresh(overlay);
            Assert.NotSame(zoomed, replacement);
            Assert.Same(replacement, Refresh(overlay));

            view.Zoombox1.Pan(new Vector(1000, 0));
            overlay.Refresh();
            Assert.NotEqual(Visibility.Visible, overlay.Visibility);
            Assert.Null(CachedDrawing.GetValue(overlay));
            view.Zoombox1.Pan(new Vector(-1000, 0));
            Assert.NotSame(replacement, Refresh(overlay));
        });
    }

    [Fact]
    public void WritingNewPixelsIntoTheSameBitmapUpdatesTheDrawing()
    {
        WpfTestHost.Invoke(() =>
        {
            WriteableBitmap bitmap = CreateBitmap(21, frozen: false);
            using ImageView view = CreateView(bitmap);
            PixelValueOverlay overlay = Assert.IsType<PixelValueOverlay>(view.FindName("PixelValueOverlay"));
            DrawingGroup first = Refresh(overlay);

            bitmap.WritePixels(new Int32Rect(0, 0, 3, 3), new byte[9], 3, 0);

            DrawingGroup updated = Refresh(overlay);
            Assert.NotSame(first, updated);
            Assert.NotEqual(first.Bounds, updated.Bounds);
        });
    }

    private static DrawingGroup Refresh(PixelValueOverlay overlay)
    {
        overlay.Refresh();
        DrawingGroup drawing = Assert.IsType<DrawingGroup>(CachedDrawing.GetValue(overlay));
        Assert.NotEmpty(drawing.Children);
        return drawing;
    }

    private static WriteableBitmap CreateBitmap(byte value, bool frozen)
    {
        var bitmap = new WriteableBitmap(3, 3, 96, 96, PixelFormats.Gray8, null);
        byte[] pixels = new byte[9];
        Array.Fill(pixels, value);
        bitmap.WritePixels(new Int32Rect(0, 0, 3, 3), pixels, 3, 0);
        if (frozen) bitmap.Freeze();
        return bitmap;
    }

    private static ImageView CreateView(WriteableBitmap bitmap)
    {
        var resources = Application.Current.Resources;
        resources["TextBox.Small"] = new Style(typeof(TextBox));
        resources["ComboBox.Small"] = new Style(typeof(ComboBox));
        resources["ToolBarBaseStyle"] = new Style(typeof(ToolBar));
        resources["ToolBarImage"] = new Style(typeof(Image));
        resources["BaseStyle"] = new Style(typeof(Control));
        resources["RangeSliderBaseStyle"] = new Style(typeof(HandyControl.Controls.RangeSlider));
        resources["bool2VisibilityConverter"] = new BooleanToVisibilityConverter();

        var view = new ImageView();
        view.SetImageSource(bitmap, enableEditorImageServices: false, configureDefaultLayerController: false);
        RenderOptions.SetBitmapScalingMode(view.ImageShow, BitmapScalingMode.NearestNeighbor);
        view.Zoombox1.ContentMatrix = new Matrix(64, 0, 0, 64, 17, 22);
        view.Measure(new Size(400, 300));
        view.Arrange(new Rect(0, 0, 400, 300));
        view.UpdateLayout();
        return view;
    }
}
