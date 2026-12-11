using ColorVision.Engine.Media;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.FileIO;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Output;
using ColorVision.ImageEditor.Tif;
using ColorVision.ImageEditor.Draw.Ruler;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

/// <summary>Screenshot records describe capture provenance, never replayable source samples.</summary>
public sealed class ScreenshotParameterTests
{
    [Theory]
    [InlineData(1, 31, 19, 192, 48)]
    [InlineData(2, 31, 19, 192, 48)]
    [InlineData(2, 32, 20, 96, 96)]
    [InlineData(2, 32, 20, 192, 48)]
    [InlineData(2, 31, 20, 96, 96)]
    public async Task Rgb48ResultPngMatchesWpfRenderingWithFractionalOverlayEdges(
        int divisor, int width, int height, double dpiX, double dpiY)
    {
        string path = Path.Combine(Path.GetTempPath(), $"cv-rgb48-shot-{Guid.NewGuid():N}.png");
        var (captured, expected, outputWidth, outputHeight) = WpfTestHost.Invoke(() =>
        {
            ushort[] pixels = new ushort[width * height * 3];
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = (ushort)((i * 31_997) % 65_536);
            BitmapSource source = BitmapSource.Create(width, height, dpiX, dpiY, PixelFormats.Rgb48, null, pixels, width * 6);
            source.Freeze();

            DrawingGroup overlay = new();
            using (DrawingContext context = overlay.Open())
                context.DrawEllipse(new SolidColorBrush(Color.FromArgb(122, 10, 189, 74)),
                    new Pen(Brushes.Yellow, 0.65), new Point(source.Width / 2 + 0.3, source.Height / 2), 5.3, 7.1);
            overlay.Freeze();

            Size sceneSize = new(source.Width, source.Height);
            int outputWidth = (width + divisor - 1) / divisor;
            int outputHeight = (height + divisor - 1) / divisor;
            DrawingVisual reference = new();
            using (DrawingContext context = reference.RenderOpen())
            {
                context.PushTransform(new ScaleTransform(outputWidth / (double)width, outputHeight / (double)height));
                context.DrawImage(source, new Rect(sceneSize));
                context.DrawDrawing(overlay);
                context.Pop();
            }
            RenderTargetBitmap baseline = new(outputWidth, outputHeight, dpiX, dpiY, PixelFormats.Pbgra32);
            baseline.Render(reference);
            byte[] expected = new byte[outputWidth * outputHeight * 4];
            baseline.CopyPixels(expected, outputWidth * 4, 0);
            return (ImageViewSnapshot.Create(overlay, source, width, height, dpiX, dpiY, sceneSize), expected, outputWidth, outputHeight);
        });

        using ImageViewSnapshot snapshot = captured;
        try
        {
            await ImageView.SaveSnapshotWithOptionsAsync(snapshot, path, new() { ScaleDivisor = divisor });
            WpfTestHost.Invoke(() =>
            {
                using var stream = File.OpenRead(path);
                BitmapSource frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                Assert.Equal((outputWidth, outputHeight), (frame.PixelWidth, frame.PixelHeight));
                byte[] actual = new byte[expected.Length];
                new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0).CopyPixels(actual, outputWidth * 4, 0);
                Assert.Equal(expected, actual);
            });
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task NativeCvRawOpenUsesPersistedCameraAndCalibrationSummaryForScreenshot()
    {
        string rawPath = Path.Combine(Path.GetTempPath(), $"cv-shot-{Guid.NewGuid():N}.cvraw");
        string pngPath = Path.ChangeExtension(rawPath, ".png");
        ImageView view = WpfTestHost.Invoke(CreateView);
        try
        {
            var parameters = Parameters();
            using CVCIEFile raw = RawColorCalibrationTests.CreateRaw(4, 4, 16, 1);
            Assert.True(CVFileUtil.WriteCVRaw(rawPath, raw));
            CameraFileTestData.WriteCalibration(rawPath, parameters.Calibration!.ToObject<ColorCalibrationSnapshot>()!, true);
            CameraFileTestData.WriteAcquisition(rawPath, parameters.Acquisition);
            Task completion = WpfTestHost.Invoke(() =>
            {
                view.Config.SetImageMetadata(ImageViewPropertyKeys.CameraModel, "previous-camera");
                view.IEditorToolFactory.IImageOpens[".cvraw"] = new CVRawOpen(view.EditorContext);
                view.OpenImage(rawPath);
                return view.ImageOpenCompletion;
            });
            await completion;
            WpfTestHost.Invoke(() =>
            {
                Assert.Equal("captured-model", view.Config.GetProperties<string>("ColorVision.Camera.Model"));
                Assert.Null(view.Config.GetProperties<string>(ImageViewPropertyKeys.CameraModel));
                Assert.Equal(ImageCalibrationConfig.DefaultKey, ImageCalibrationService.ResolveCalibrationKey(view.Config));
            });
            var snapshot = WpfTestHost.Invoke(() => Assert.IsType<ImageViewSnapshot>(view.CaptureSnapshotForBackgroundSave(false)));
            await ImageView.SaveSnapshotAsync(snapshot, pngPath);
            WpfTestHost.Invoke(() =>
            {
                var record = ReadRecord(pngPath);
                AssertRecordOnly(record);
                Assert.Equal("SN-123", record.Acquisition!.Camera!.CameraId);
                Assert.Equal("模板一🌈", record.CalibrationSummary!.Template);
                Assert.Equal("原始.dat", Assert.Single(record.CalibrationSummary.Sources).FileName);
            });
        }
        finally { WpfTestHost.Invoke(view.Dispose); File.Delete(rawPath); File.Delete(pngPath); }
    }

    [Theory]
    [InlineData(ImageViewSnapshotFormat.Png)]
    [InlineData(ImageViewSnapshotFormat.Jpeg)]
    public async Task BackgroundScreenshotKeepsCapturedRecordsAfterViewClosesAndCannotReplay(ImageViewSnapshotFormat format)
    {
        string path = Path.Combine(Path.GetTempPath(), $"cv-shot-{Guid.NewGuid():N}." + (format == ImageViewSnapshotFormat.Png ? "png" : "jpg"));
        ImageView view = WpfTestHost.Invoke(CreateView);
        ImageView? reopened = null;
        try
        {
            var parameters = Parameters();
            await Publish(view, parameters);
            ImageViewSnapshot snapshot = WpfTestHost.Invoke(() =>
            {
                Assert.True(view.Config.GetProperties<bool>("HasCieMeasurements"));
                var captured = Assert.IsType<ImageViewSnapshot>(view.CaptureSnapshotForBackgroundSave(false));
                parameters.Acquisition!.Exposure[0] = 999;
                parameters.CalibrationSummary!.Sources[0] = new() { FileName = "later.dat" };
                view.Dispose();
                return captured;
            });
            await ImageView.SaveSnapshotWithOptionsAsync(snapshot, path, new() { Format = format, ScaleDivisor = 2 });
            WpfTestHost.Invoke(() =>
            {
                var record = ReadRecord(path);
                AssertRecordOnly(record);
                Assert.Equal("相机一", record.Acquisition!.Camera!.DeviceName);
                Assert.Equal("SN-123", record.Acquisition.Camera.CameraId);
                Assert.Equal(10, record.Acquisition.Exposure[0]);
                Assert.Equal("原始.dat", Assert.Single(record.CalibrationSummary!.Sources).FileName);
                Assert.Equal("模板一🌈", record.CalibrationSummary.Template);
                Assert.Equal(4, record.Rows);
                Assert.Equal(2, record.RenderedOutput!.Width);
                Assert.Equal(2, record.RenderedOutput.Height);
                reopened = CreateView();
                reopened.Config.FilePath = path;
            });
            await WpfTestHost.Invoke(() => new CommonImageOpen(reopened!.EditorContext).OpenImageAsync(reopened.EditorContext, path));
            WpfTestHost.Invoke(() =>
            {
                Assert.NotNull(reopened!.ViewBitmapSource);
                Assert.False(reopened.Config.GetProperties<bool>("HasCieMeasurements"));
                Assert.False(reopened.Config.GetProperties<bool>("IsCVCIE"));
                Assert.Null(reopened.ImageContentCapability);
                Assert.NotNull(reopened.Config.GetProperties<string>("ColorVision.CalibrationSummary"));
            });
        }
        finally
        {
            WpfTestHost.Invoke(view.Dispose);
            if (reopened != null) WpfTestHost.Invoke(reopened.Dispose);
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ImmediateAndDetachedBitmapScreenshotSaveShareTheRecordOnlyContract()
    {
        string path = Path.Combine(Path.GetTempPath(), $"cv-shot-{Guid.NewGuid():N}.png");
        ImageView view = WpfTestHost.Invoke(CreateView);
        try
        {
            await Publish(view, Parameters());
            BitmapSource snapshot = WpfTestHost.Invoke(() =>
            {
                view.ImageShow.Measure(new Size(4, 4));
                view.ImageShow.Arrange(new Rect(0, 0, 4, 4));
                view.Save(path);
                AssertRecordOnly(ReadRecord(path));
                return Assert.IsAssignableFrom<BitmapSource>(view.CaptureSnapshot());
            });
            WpfTestHost.Invoke(view.Clear);
            await ImageView.SaveSnapshotAsync(snapshot, path);
            WpfTestHost.Invoke(() => AssertRecordOnly(ReadRecord(path)));
        }
        finally { WpfTestHost.Invoke(view.Dispose); File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotsDescribeTheVisibleImageAfterReplacementFilesFailToOpen(bool calibrated)
    {
        string prefix = Path.Combine(Path.GetTempPath(), $"cv-shot-open-{Guid.NewGuid():N}");
        string failedPath = prefix + "-missing.png";
        string replacementPath = prefix + "-replacement.png";
        string immediatePath = prefix + "-immediate.png";
        string backgroundPath = prefix + "-background.png";
        ImageView view = WpfTestHost.Invoke(CreateView);
        try
        {
            ColorVisionTiffParameters? parameters = calibrated ? Parameters() : null;
            if (parameters != null) parameters.InputFileName = "fixture.tiff";
            await Publish(view, parameters, dpi: 120);
            var original = WpfTestHost.Invoke(() => view.ViewBitmapSource);

            foreach (string path in new[] { failedPath, replacementPath })
                await Assert.ThrowsAsync<FileNotFoundException>(() => WpfTestHost.Invoke(() =>
                {
                    view.OpenImage(path);
                    return view.ImageOpenCompletion;
                }));

            var (immediate, background) = WpfTestHost.Invoke(() =>
            {
                Assert.Same(original, view.ViewBitmapSource);
                if (parameters != null)
                {
                    parameters.Acquisition!.Exposure[0] = 999;
                    parameters.CalibrationSummary!.Sources[0] = new() { FileName = "later.dat" };
                }
                view.ImageShow.Measure(new Size(4, 4));
                view.ImageShow.Arrange(new Rect(0, 0, 4, 4));
                return (Assert.IsAssignableFrom<BitmapSource>(view.CaptureSnapshot()),
                    Assert.IsType<ImageViewSnapshot>(view.CaptureSnapshotForBackgroundSave(includeOverlays: false)));
            });
            using (background)
            {
                await ImageView.SaveSnapshotAsync(immediate, immediatePath);
                await ImageView.SaveSnapshotAsync(background, backgroundPath);
            }
            WpfTestHost.Invoke(() =>
            {
                foreach (string path in new[] { immediatePath, backgroundPath })
                {
                    var record = ReadRecord(path);
                    AssertRecordOnly(record);
                    Assert.Equal("fixture.tiff", record.InputFileName);
                    Assert.Equal(4, record.Rows);
                    Assert.Equal(16, record.Bpp);
                    Assert.Equal(calibrated ? "SN-123" : null, record.Acquisition?.Camera?.CameraId);
                    if (calibrated)
                    {
                        Assert.Equal(10, record.Acquisition!.Exposure[0]);
                        Assert.Equal("原始.dat", Assert.Single(record.CalibrationSummary!.Sources).FileName);
                    }
                    else Assert.Null(record.CalibrationSummary);
                }
                Assert.Equal(120, immediate.DpiX);
                Assert.Equal(120, background.DpiY);
            });

            await WpfTestHost.Invoke(() =>
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2, 2, 96, 96, PixelFormats.Gray8, null, new byte[4], 2)));
                using (FileStream stream = File.Create(replacementPath)) encoder.Save(stream);
                view.OpenImage(replacementPath);
                return view.ImageOpenCompletion;
            });
            var recovered = WpfTestHost.Invoke(() => Assert.IsType<ImageViewSnapshot>(view.CaptureSnapshotForBackgroundSave(false)));
            using (recovered) await ImageView.SaveSnapshotAsync(recovered, backgroundPath);
            WpfTestHost.Invoke(() =>
            {
                var record = ReadRecord(backgroundPath);
                Assert.Equal(Path.GetFileName(replacementPath), record.InputFileName);
                Assert.Equal(2, record.Rows);
                Assert.Null(record.Acquisition);
                Assert.Null(record.CalibrationSummary);
            });
        }
        finally
        {
            WpfTestHost.Invoke(view.Dispose);
            File.Delete(replacementPath);
            File.Delete(immediatePath);
            File.Delete(backgroundPath);
        }
    }

    private static void AssertRecordOnly(ColorVisionTiffParameters record)
    {
        Assert.Equal("display", record.PixelRole);
        Assert.Equal("Snapshot", record.ExportedChannel);
        Assert.Null(record.Calibration);
        Assert.Null(record.PixelSha256);
        Assert.Null(record.PixelLayout);
        Assert.Null(record.MeasurementChannel);
        Assert.Equal(0, record.PixelChannels);
        Assert.DoesNotContain("Coefficients", record.ToJson(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CanReplay", record.ToJson(), StringComparison.OrdinalIgnoreCase);
    }

    private static ColorVisionTiffParameters ReadRecord(string path)
    {
        using var stream = File.OpenRead(path);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        Assert.True(ColorVisionTiffParameters.TryRead(frame.Metadata as BitmapMetadata, out var record));
        return record!;
    }

    private static Task Publish(ImageView view, ColorVisionTiffParameters? parameters, double dpi = 96) => WpfTestHost.Invoke(() =>
    {
        BitmapSource pixels = BitmapSource.Create(4, 4, dpi, dpi, PixelFormats.Gray16, null, Enumerable.Repeat((ushort)10000, 16).ToArray(), 8);
        pixels.Freeze();
        if (parameters != null)
        {
            parameters.PixelLayout = pixels.Format.ToString();
            parameters.PixelSha256 = ColorVisionPixelBinding.ComputeSha256(pixels);
        }
        view.Config.FilePath = "fixture.tiff";
        return view.PublishDecodedImageContentAsync(new(pixels, parameters, "fixture.tiff"), pixels);
    });

    private static ColorVisionTiffParameters Parameters()
    {
        var summary = new ImageCalibrationSummary
        {
            Template = "模板一🌈", Sources = [new() { FileName = "原始.dat", FileSha256 = new string('A', 64) }]
        };
        var calibration = new ColorCalibrationSnapshot
        {
            Width = 4, Height = 4, RawBpp = 16, Channels = 1, TransformKind = 2,
            Coefficients = [2, 0, 0, 0, 0, 0, 0, 0, 0], Exposure = [10, 10, 10], Template = summary.Template!, Provenance = summary
        };
        return new()
        {
            SourceType = "CVRAW", Rows = 4, Cols = 4, Bpp = 16, SourceChannels = 1,
            PixelRole = "calibration-input", PixelChannels = 1, Calibration = JToken.FromObject(calibration),
            Acquisition = new()
            {
                Camera = new() { DeviceName = "相机一", CameraId = "SN-123", Model = "captured-model", Manufacturer = "captured-maker" }, Exposure = [10], ExposureUnit = "ms"
            },
            CalibrationSummary = summary
        };
    }

    private static ImageView CreateView()
    {
        Application app = Application.Current;
        app.Resources["TextBox.Small"] = new Style(typeof(TextBox));
        app.Resources["ComboBox.Small"] = new Style(typeof(ComboBox));
        app.Resources["ToolBarBaseStyle"] = new Style(typeof(ToolBar));
        app.Resources["ToolBarImage"] = new Style(typeof(Image));
        app.Resources["BaseStyle"] = new Style(typeof(Control));
        app.Resources["RangeSliderBaseStyle"] = new Style(typeof(HandyControl.Controls.RangeSlider));
        app.Resources["bool2VisibilityConverter"] = new BooleanToVisibilityConverter();
        ImageView view = new() { EnableEditorImageServices = false };
        view.IEditorToolFactory.IEditorTools.Clear();
        view.RegisterImageContentProvider(new CalibratedImageContentProvider());
        return view;
    }
}
