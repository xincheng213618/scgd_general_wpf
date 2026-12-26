using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Documents;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.Draw.Special;
using ColorVision.ImageEditor.Presentation;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class ImageDrawingSurfaceTests
{
    [Fact]
    public void GridLinesStayAnchoredToTheImageAndUseTheViewsCalibration() => WpfTestHost.Invoke(() =>
    {
        using DrawCanvas canvas = new() { Source = new WriteableBitmap(640, 480, 96, 96, PixelFormats.Gray8, null) };
        Zoombox viewport = new() { Child = canvas };
        viewport.Measure(new Size(150, 110));
        viewport.Arrange(new Rect(0, 0, 150, 110));
        DrawEditorContext context = new(canvas, viewport);
        using ToolReferenceLine tool = new(context);
        ReferenceLine line = tool.ReferenceLine;
        line.Attribute.IsShowLockedText = false;
        line.Mode = (ReferenceLineMode)5;
        tool.IsChecked = true;

        static IEnumerable<Drawing> Leaves(Drawing drawing) =>
            drawing is DrawingGroup group ? group.Children.SelectMany(Leaves) : [drawing];
        IEnumerable<LineGeometry> Lines() => Leaves(line.Drawing).OfType<GeometryDrawing>()
            .Select(drawing => drawing.Geometry).OfType<LineGeometry>();
        IEnumerable<string> Labels() => Leaves(line.Drawing).OfType<GlyphRunDrawing>()
            .Select(drawing => new string(drawing.GlyphRun.Characters.ToArray()));

        Assert.Equal(ReferenceLineMode.GridLines, line.Mode);
        Assert.Contains(Lines(), l => l.StartPoint.X == 40 && l.EndPoint.X == 40);
        Assert.Contains(Lines(), l => l.StartPoint.Y == 40 && l.EndPoint.Y == 40);
        viewport.Zoom(new Point(), new Vector(2, 2));
        viewport.Pan(new Vector(-170, -90));
        Assert.Contains(Lines(), l => l.StartPoint.X == 100 && l.EndPoint.X == 100);
        Assert.Contains(Lines(), l => l.StartPoint.Y == 60 && l.EndPoint.Y == 60);
        Assert.Contains("100", Labels());
        context.Calibration.ActualLength = 0.5;
        context.Calibration.IsUsePhysicalUnit = true;
        Assert.Contains("50", Labels());
        Assert.DoesNotContain("100", Labels());

        viewport.Pan(new Vector(1000, 0));
        Assert.Empty(Lines());
    });

    [Theory]
    [InlineData(192, 48, 1.125, 3.0, 1.25, 5.75, 2, 1, 3, 4, false)]
    [InlineData(96, 96, 2.75, 3.75, 0.5, 0.5, 2, 3, 2, 2, false)]
    [InlineData(192, 48, -0.75, 6.0, 5.75, 13.0, 0, 3, 8, 5, false)]
    [InlineData(96, 96, 6.25, 1.0, 2.25, 1.0, 3, 2, 2, 2, true)]
    public void RectangleCropReplacesTheImageWithThePixelsCoveredByTheAnnotation(double dpiX, double dpiY,
        double left, double top, double width, double height, int pixelX, int pixelY, int pixelWidth, int pixelHeight, bool stretch)
    {
        WpfTestHost.Invoke(() =>
        {
            byte[] original = Enumerable.Range(0, 64).Select(value => (byte)value).ToArray();
            BitmapSource source = BitmapSource.Create(8, 8, dpiX, dpiY, PixelFormats.Gray8, null, original, 8);
            using DrawCanvas canvas = new() { Source = source };
            using ImageDocument document = new(canvas.Dispatcher);
            document.AssignSource(source);
            void SetSource(ImageSource? pixels)
            {
                document.AssignSource(pixels);
                canvas.Source = pixels;
            }
            ImageProcessingContext context = new(new ImageViewConfig(), canvas, canvas.Dispatcher,
                new ImageProcessingContextBinding
                {
                    IsInitialized = () => true,
                    GetDocumentInstanceId = () => document.Id,
                    IsDisposed = () => document.IsDisposed,
                    GetImageRevision = () => document.Revision,
                    AcquireImageFrame = () => null,
                    IsCurrentImageRevision = document.IsCurrent,
                    NotifySourcePixelsChanged = () => { },
                    CommitSourcePixels = SetSource,
                    GetViewBitmapSource = () => document.Source,
                    SetViewBitmapSource = SetSource,
                    GetSelectedLayerSourceChannelIndex = () => -1,
                    SetImageSource = SetSource,
                    UpdateZoomAndScale = () => { },
                }, ImageAlgorithmPlatform.Runtime, new ImagePresentation(document, canvas));
            if (stretch)
            {
                canvas.Stretch = Stretch.Fill;
                canvas.Measure(new Size(16, 4));
                canvas.Arrange(new Rect(0, 0, 16, 4));
            }
            DVRectangle rectangle = new(new RectangleProperties { Rect = new Rect(left, top, width, height) });
            canvas.AddVisualCommand(rectangle);
            var menu = new DVRectangleDVContextMenu(canvas, context);
            MenuItem crop = Assert.Single(menu.GetContextMenuItems(rectangle));
            MenuItem replace = Assert.Single(crop.Items.OfType<MenuItem>(),
                item => Equals(item.Header, ColorVision.ImageEditor.DisplayText.Get("裁剪并替换当前图像")));

            replace.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            BitmapSource cropped = Assert.IsAssignableFrom<BitmapSource>(canvas.Source);
            Assert.Equal(pixelWidth, cropped.PixelWidth);
            Assert.Equal(pixelHeight, cropped.PixelHeight);
            Assert.Equal(PixelFormats.Gray8, cropped.Format);
            byte[] pixels = new byte[pixelWidth * pixelHeight];
            cropped.CopyPixels(pixels, pixelWidth, 0);
            byte[] expected = [.. Enumerable.Range(pixelY, pixelHeight)
                .SelectMany(row => original.AsSpan(row * 8 + pixelX, pixelWidth).ToArray())];
            Assert.Equal(expected, pixels);
            Assert.Empty(canvas.Visuals);
        });
    }

    [Fact]
    public void FailedRectangleCropEncodingPreservesExistingImage()
    {
        WpfTestHost.Invoke(() =>
        {
            string directory = Directory.CreateTempSubdirectory("ColorVision-crop-save-").FullName;
            string path = Path.Combine(directory, "crop.jpg");
            try
            {
                BitmapSource valid = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Gray8, null, new byte[16], 4);
                BitmapSource oversized = BitmapSource.Create(1, 65536, 96, 96, PixelFormats.Gray8, null, new byte[65536], 1);
                DVRectangleDVContextMenu.EncodeAndSave(valid, path);
                byte[] original = File.ReadAllBytes(path);
                Assert.NotEmpty(original);

                Assert.NotNull(Record.Exception(() => DVRectangleDVContextMenu.EncodeAndSave(oversized, path)));

                Assert.Equal(original, File.ReadAllBytes(path));
                Assert.Equal([path], Directory.GetFiles(directory));
            }
            finally
            {
                foreach (string file in Directory.GetFiles(directory)) File.Delete(file);
                Directory.Delete(directory);
            }
        });
    }
}
