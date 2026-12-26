using ColorVision.Core;
using ColorVision.Engine.Media;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.FileIO;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Layers;
using ColorVision.ImageEditor.Tif;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class CalibratedRawDisplayTests
{
    [Fact]
    public Task CaptureLabelFollowsMeasurementPlanesEvenWhenTheRgbLayoutDoesNotChange() => WpfTestHost.Invoke(async () =>
    {
        using var view = CreateView();
        foreach (var (planes, expected) in new[] { (3, "RAW+"), (0, "RAW"), (1, "RAW+") })
        {
            using var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
            {
                Width = 3, Height = 2, Channels = 3, SourceBpp = 8, CieBpp = 32, Exposure = [1, 1, 1],
                PrimaryBufferKind = planes == 0 ? LocalFrameBufferKind.CvRaw : LocalFrameBufferKind.CvCie,
            }, 18, 6 * planes * sizeof(float));
            Assert.True(await LocalCameraPreview.Create(frame).ShowAsync(view));
            var source = Assert.Single(view.ComboBoxLayers.Items.Cast<ImageLayerDescriptor>(), layer => layer.Id == "composite");
            Assert.Equal(expected, source.DisplayName);
        }
    });

    [Theory]
    [InlineData(8, true, true)]
    [InlineData(8, false, false)]
    [InlineData(16, true, false)]
    [InlineData(16, false, true)]
    public async Task CalibratedRawShowsTrueColorAndKeepsRawIdentity(int bpp, bool interleavedBgr, bool enableTrueColor)
    {
        const int width = 9, height = 7;
        const byte full = 100;
        string path = Path.Combine(Path.GetTempPath(), $"cv-raw-display-{Guid.NewGuid():N}.cvraw");
        using CVCIEFile raw = RawColorCalibrationTests.CreateRaw(width, height, bpp, 3);
        Array.Clear(raw.Data);
        // Put red, green, and blue samples in three successive pixels, in the file's native layout.
        for (int channel = 0; channel < 3; channel++)
        {
            int sampleIndex = interleavedBgr ? channel * 3 + 2 - channel : channel * width * height + channel;
            if (bpp == 8) raw.Data[sampleIndex] = full;
            else BinaryPrimitives.WriteUInt16LittleEndian(raw.Data.AsSpan(sampleIndex * sizeof(ushort)), full);
        }
        Assert.True(CVFileUtil.WriteCIEFile(path, raw));
        RawColorTransformV1 transform = RawColorTransformV1.Create();
        transform.InterleavedBgr = interleavedBgr ? 1 : 0;
        transform.Coefficients = [0.4124564, 0.3575761, 0.1804375, 0.2126729, 0.7151522, 0.0721750, 0.0193339, 0.1191920, 0.9503041];
        var calibration = ColorCalibrationSnapshot.Create(transform, width, height, bpp, raw.Exp, "display");
        CameraFileTestData.WriteCalibration(path, calibration, canReplay: true);
        byte[] original = File.ReadAllBytes(path);
        IConfigService previous = ConfigService.Instance;
        ImageView? view = null;
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler());
            view = WpfTestHost.Invoke(CreateView);
            WpfTestHost.Invoke(() =>
            {
                CvcieDisplayConfig.Current.EnableTrueColor = enableTrueColor;
                CvcieDisplayConfig.Current.BrightnessMode = CvcieBrightnessMode.ReferenceWhite;
                CvcieDisplayConfig.Current.ReferenceWhiteLuminance = full;
            });
            await DisplayAsync(view, () => view.OpenImage(path));
            WpfTestHost.Invoke(() => Assert.Equal(enableTrueColor ? "cie-srgb" : "composite", view.SelectedLayer!.Id));
            if (!enableTrueColor)
            {
                WpfTestHost.Invoke(() => AssertRawComposite(view, bpp, full));
                await SelectLayer("cie-srgb");
            }
            WpfTestHost.Invoke(() =>
            {
                AssertTrueColor(view);
                Assert.Contains("CIE XYZ", Assert.IsType<string>(view.ComboBoxLayers.ToolTip));
            });
            await SelectLayer("composite");
            WpfTestHost.Invoke(() =>
            {
                AssertRawComposite(view, bpp, full);
                Assert.Equal("RAW+", view.SelectedLayer?.DisplayName);
                Assert.False(view.Config.GetProperties<bool>("IsCVCIE"));
                Assert.True(view.Config.GetProperties<bool>("HasCieMeasurements"));
                Assert.Equal(CVType.Raw, Assert.IsType<CVCIEFile>(view.Config.GetProperties<CVCIEFile>("meta")).FileExtType);
                Assert.Equal(path, view.Config.GetProperties<string>(ImageViewPropertyKeys.FilePath));
            });
            Assert.Equal(original, File.ReadAllBytes(path));

            Task SelectLayer(string id) => DisplayAsync(view, () =>
                view.ComboBoxLayers.SelectedItem = Assert.Single(view.ComboBoxLayers.Items.Cast<ImageLayerDescriptor>(), layer => layer.Id == id));
        }
        finally
        {
            if (view != null) WpfTestHost.Invoke(view.Dispose);
            TestEnvironment.SetConfig(previous);
            File.Delete(path);
        }

        static void AssertRawComposite(ImageView view, int bpp, byte full)
        {
            var bitmap = Assert.IsType<WriteableBitmap>(view.ViewBitmapSource);
            Assert.Equal(bpp == 8 ? PixelFormats.Bgr24 : PixelFormats.Rgb48, bitmap.Format);
            int bytesPerChannel = bpp / 8;
            byte[] pixels = new byte[4 * 3 * bytesPerChannel];
            bitmap.CopyPixels(new Int32Rect(0, 0, 4, 1), pixels, pixels.Length, 0);
            ushort Sample(int pixel, int channel) => bpp == 8
                ? pixels[pixel * 3 + channel]
                : BinaryPrimitives.ReadUInt16LittleEndian(pixels.AsSpan((pixel * 3 + channel) * 2));
            // Pixel 0 = Red, Pixel 1 = Green, Pixel 2 = Blue; Bgr24 stores B,G,R while Rgb48 stores R,G,B.
            Assert.Equal(full, Sample(0, bpp == 8 ? 2 : 0));
            Assert.Equal(full, Sample(1, 1));
            Assert.Equal(full, Sample(2, bpp == 8 ? 0 : 2));
            Assert.Equal(0, Sample(3, 0));
        }

        static void AssertTrueColor(ImageView view)
        {
            var bitmap = Assert.IsType<WriteableBitmap>(view.ViewBitmapSource);
            Assert.Equal(PixelFormats.Bgr24, bitmap.Format);
            Assert.Equal(width, bitmap.PixelWidth);
            Assert.Equal(height, bitmap.PixelHeight);
            byte[] pixels = new byte[12];
            bitmap.CopyPixels(new Int32Rect(0, 0, 4, 1), pixels, pixels.Length, 0);
            Assert.Equal(new byte[] { 0, 0, 255, 0, 255, 0, 255, 0, 0, 0, 0, 0 }, pixels);
        }
    }

    [Theory]
    [InlineData(8, true)]
    [InlineData(16, true)]
    [InlineData(8, false)]
    [InlineData(16, false)]
    public async Task LargeRawCompositePreservesEveryRowOnOpenAndReplacement(int bpp, bool interleaved)
    {
        // Both layouts exceed the large-copy threshold and have padding at the end of each WPF row.
        const int width = 2049;
        int height = bpp == 8 ? 1370 : 685;
        string pathPrefix = Path.Combine(Path.GetTempPath(), $"cv-raw-rows-{Guid.NewGuid():N}");
        string[] paths = [pathPrefix + "-1.cvraw", pathPrefix + "-2.cvraw"];
        using CVCIEFile raw = RawColorCalibrationTests.CreateRaw(width, height, bpp, 3);
        RawColorTransformV1 transform = RawColorTransformV1.Create();
        transform.InterleavedBgr = interleaved ? 1 : 0;
        var calibration = ColorCalibrationSnapshot.Create(transform, width, height, bpp, raw.Exp, "raw-display");
        IConfigService previous = ConfigService.Instance;
        ImageView? view = null;
        ImageFrameLease? first = null;
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler());
            view = WpfTestHost.Invoke(CreateView);
            WpfTestHost.Invoke(() => CvcieDisplayConfig.Current.EnableTrueColor = false);
            var pixels = new byte[raw.Data.Length];
            var expected = new byte[pixels.Length];
            foreach (var path in paths)
            {
                // Different images of exactly the same size catch stale rows on replacement.
                raw.Data[0]++;
                raw.Data[^1]++;
                Assert.True(CVFileUtil.WriteCIEFile(path, raw));
                CameraFileTestData.WriteCalibration(path, calibration, canReplay: interleaved);
                await WpfTestHost.Invoke(() =>
                {
                    Assert.True(view.TryOpenImage(path));
                    return view.ImageOpenCompletion;
                }).WaitAsync(TimeSpan.FromSeconds(10));
                WpfTestHost.Invoke(() =>
                {
                    Assert.Equal("composite", view.SelectedLayer?.Id);
                    Assert.Equal(interleaved, view.Config.GetProperties<bool>("HasCieMeasurements"));
                    var bitmap = Assert.IsType<WriteableBitmap>(view.ViewBitmapSource);
                    Assert.Equal(bpp == 8 ? PixelFormats.Bgr24 : PixelFormats.Rgb48, bitmap.Format);
                    bitmap.CopyPixels(pixels, width * 3 * (bpp / 8), 0);
                });
                int sampleBytes = bpp / 8;
                int plane = width * height;
                for (int i = 0; i < plane; i++)
                {
                    for (int rgb = 0; rgb < 3; rgb++)
                    {
                        int src = interleaved ? i * 3 + (2 - rgb) : plane * rgb + i;
                        int dst = i * 3 + (bpp == 8 ? 2 - rgb : rgb);
                        raw.Data.AsSpan(src * sampleBytes, sampleBytes).CopyTo(expected.AsSpan(dst * sampleBytes));
                    }
                }
                Assert.True(expected.AsSpan().SequenceEqual(pixels));

                // The display can be reused while an earlier algorithm still owns the first snapshot.
                if (first == null) first = Assert.IsType<ImageFrameLease>(view.AcquireImageFrame());
                else
                {
                    using var current = Assert.IsType<ImageFrameLease>(view.AcquireImageFrame());
                    int offset = (interleaved == (bpp == 8) ? 0 : 2) * sampleBytes;
                    Assert.NotEqual(first.Revision, current.Revision);
                    Assert.Equal(unchecked((byte)(raw.Data[0] - 1)), Marshal.ReadByte(first.Image.pData, offset));
                    Assert.Equal(raw.Data[0], Marshal.ReadByte(current.Image.pData, offset));
                }
            }
        }
        finally
        {
            first?.Dispose();
            if (view != null) WpfTestHost.Invoke(view.Dispose);
            TestEnvironment.SetConfig(previous);
            foreach (var path in paths) File.Delete(path);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task DefaultTrueColorKeepsRawDisplayWhenXyzIsIncompleteOrCannotRender(int channels)
    {
        string path = Path.Combine(Path.GetTempPath(), $"cv-raw-display-fallback-{Guid.NewGuid():N}.cvraw");
        using CVCIEFile raw = RawColorCalibrationTests.CreateRaw(9, 7, 16, channels);
        RawColorTransformV1 transform = RawColorTransformV1.Create();
        transform.Channels = channels;
        transform.Kind = channels == 1 ? 2 : 0;
        transform.Coefficients[0] = channels == 1 ? 1 : double.MaxValue;
        Assert.True(CVFileUtil.WriteCIEFile(path, raw));
        CameraFileTestData.WriteCalibration(path, ColorCalibrationSnapshot.Create(transform, raw.Cols, raw.Rows, raw.Bpp, raw.Exp, "display-fallback"), true);
        IConfigService previous = ConfigService.Instance;
        ImageView? view = null;
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler());
            view = WpfTestHost.Invoke(CreateView);
            WpfTestHost.Invoke(() => CvcieDisplayConfig.Current.EnableTrueColor = true);
            await DisplayAsync(view, () => view.OpenImage(path));
            WpfTestHost.Invoke(() =>
            {
                Assert.Equal("composite", view.SelectedLayer!.Id);
                Assert.Equal("RAW+", view.SelectedLayer.DisplayName);
                if (channels == 1) Assert.Contains("CIE Y", Assert.IsType<string>(view.ComboBoxLayers.ToolTip));
                Assert.Equal(16 * channels, Assert.IsType<WriteableBitmap>(view.ViewBitmapSource).Format.BitsPerPixel);
                Assert.True(view.Config.GetProperties<bool>("HasCieMeasurements"));
                Assert.Equal(channels == 3, view.ComboBoxLayers.Items.Cast<ImageLayerDescriptor>().Any(layer => layer.Id == "cie-srgb"));
            });
        }
        finally
        {
            if (view != null) WpfTestHost.Invoke(view.Dispose);
            TestEnvironment.SetConfig(previous);
            File.Delete(path);
        }
    }

    internal static ImageView CreateView()
    {
        var created = CreateViewWithTools();
        created.IEditorToolFactory.IEditorTools.Clear();
        return created;
    }

    internal static ImageView CreateViewWithTools()
    {
        Application app = Application.Current;
        app.Resources["TextBox.Small"] = new Style(typeof(TextBox));
        app.Resources["ComboBox.Small"] = new Style(typeof(ComboBox));
        app.Resources["ToolBarBaseStyle"] = new Style(typeof(ToolBar));
        app.Resources["ToolBarImage"] = new Style(typeof(Image));
        app.Resources["BaseStyle"] = new Style(typeof(Control));
        app.Resources["RangeSliderBaseStyle"] = new Style(typeof(HandyControl.Controls.RangeSlider));
        app.Resources["bool2VisibilityConverter"] = new BooleanToVisibilityConverter();
        return new ImageView();
    }

    private static async Task DisplayAsync(ImageView view, Action action)
    {
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLoaded(object? sender, ImageViewImageSourceLoadedEventArgs args) => completion.TrySetResult();
        WpfTestHost.Invoke(() => { view.ImageSourceLoaded += OnLoaded; action(); });
        try { await completion.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { WpfTestHost.Invoke(() => view.ImageSourceLoaded -= OnLoaded); }
    }
}
