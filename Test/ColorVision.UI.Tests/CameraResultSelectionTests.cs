using ColorVision.Core;
using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Media;
using ColorVision.Engine.MQTT;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Views;
using ColorVision.Engine.Services.POI;
using ColorVision.FileIO;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Layers;
using ColorVision.Themes;
using SqlSugar;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed partial class CameraResultSelectionTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(true, null, "red", "cie-srgb")]
    [InlineData(false, null, "green", "composite")]
    [InlineData(false, "cie-srgb", "blue", "cie-srgb")]
    [InlineData(true, "composite", "cie-x", "composite")]
    [InlineData(true, null, "cie-y", "cie-srgb")]
    [InlineData(false, "cie-srgb", "cie-z", "cie-srgb")]
    public Task ChannelInspectionLeavesTheNextCaptureAndFileInThePreviousDisplayMode(
        bool enableTrueColor, string? manualMode, string channel, string expectedMode) => WpfTestHost.Invoke(async () =>
    {
        using var fixture = new ResultViewFixture();
        var view = fixture.View.ImageView;
        CvcieDisplayConfig.Current.EnableTrueColor = enableTrueColor;
        Assert.True(await CreateColorPreview().ShowAsync(view));
        if (manualMode != null) await Select(manualMode);
        await Select(channel);
        Assert.Equal(channel, view.SelectedLayer?.Id);

        Assert.True(await CreateColorPreview(30).ShowAsync(view));
        Assert.Equal(expectedMode, view.SelectedLayer?.Id);
        Assert.Equal(30f, await ReadCaptureLuminanceAsync(view));

        await Select(channel);
        string path = Path.Combine(fixture.DirectoryPath, "next.cvraw");
        using var raw = RawColorCalibrationTests.CreateRaw(3, 2, 16, 3);
        Assert.True(CVFileUtil.WriteCIEFile(path, raw));
        var transform = RawColorTransformV1.Create();
        transform.InterleavedBgr = 1;
        transform.Coefficients = [1, 0, 0, 0, 1, 0, 0, 0, 1];
        CameraFileTestData.WriteCalibration(path, ColorCalibrationSnapshot.Create(transform, 3, 2, 16, raw.Exp, "display"), true);
        var channelFormat = Assert.IsAssignableFrom<BitmapSource>(view.Presentation.DisplaySource).Format;
        fixture.SelectResult(1, path);
        if (view.IsDisplayingPreviousImage)
            Assert.Equal(channelFormat, Assert.IsAssignableFrom<BitmapSource>(view.Presentation.DisplaySource).Format);
        await view.ImageOpenCompletion.WaitAsync(Deadline);
        Assert.Equal(expectedMode, view.SelectedLayer?.Id);
        Assert.Equal(expectedMode == "cie-srgb" ? PixelFormats.Bgr24 : PixelFormats.Rgb48,
            Assert.IsAssignableFrom<BitmapSource>(view.Presentation.DisplaySource).Format);

        // Looking at a channel must not turn the current global default into a manual override.
        CvcieDisplayConfig.Current.EnableTrueColor = !enableTrueColor;
        Assert.True(await CreateColorPreview().ShowAsync(view));
        Assert.Equal(manualMode ?? (enableTrueColor ? "composite" : "cie-srgb"), view.SelectedLayer?.Id);

        Task Select(string id) => EmbeddedCalibratedImageTests.SelectFileLayer(view,
            Assert.Single(view.ComboBoxLayers.Items.Cast<ImageLayerDescriptor>(), layer => layer.Id == id));
    });

    [Fact]
    public Task TrueColorCaptureAndCachedHistoryPublishOnlyTheRequestedPixels() => WpfTestHost.Invoke(async () =>
    {
        using var fixture = new ResultViewFixture();
        var view = fixture.View.ImageView;
        CvcieDisplayConfig.Current.EnableTrueColor = true;
        var preview = CreateColorPreview();
        var formats = new List<PixelFormat>();
        view.ImageSourceLoaded += (_, args) => formats.Add(((BitmapSource)args.Source).Format);

        await fixture.View.ShowLocalResultAsync(new MeasureResultImgModel { Id = 1 }, preview, forceDisplay: true, focusFrame: false);
        Assert.Equal(PixelFormats.Bgr24, Assert.Single(formats));
        var capture = Assert.Single(fixture.View.ViewResults);
        fixture.SelectResult(2, fixture.ValidImage);
        await view.ImageOpenCompletion;

        formats.Clear();
        TaskCompletionSource displayed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        view.ImageSourceLoaded += (_, _) => displayed.TrySetResult();
        fixture.List.SelectedItem = capture;
        await displayed.Task.WaitAsync(Deadline);
        Assert.Equal(PixelFormats.Bgr24, Assert.Single(formats));
        Assert.Equal("cie-srgb", view.SelectedLayer?.Id);
        Assert.True(view.Config.GetProperties<bool>("HasCieMeasurements"));
        Assert.Equal(CVType.Raw, view.Config.GetProperties<CVType>("FileExtType"));
        Assert.Equal(16, view.Config.GetProperties<int>("CVRawSourceBpp"));
        Assert.Equal(21.26729f, await ReadCaptureLuminanceAsync(view), 4);
    });

    [Fact]
    public Task ChoosingOriginalDuringTrueColorConversionUsesTheNewRawFrame() => WpfTestHost.Invoke(async () =>
    {
        using var fixture = new ResultViewFixture();
        var view = fixture.View.ImageView;
        CvcieDisplayConfig.Current.EnableTrueColor = true;
        Assert.True(await CreateColorPreview().ShowAsync(view));

        TaskCompletionSource raw = new(TaskCreationOptions.RunContinuationsAsynchronously);
        view.ImageSourceLoaded += (_, args) =>
        {
            if (((BitmapSource)args.Source).Format == PixelFormats.Rgb48) raw.TrySetResult();
        };
        Task<bool> next = CreateColorPreview(30).ShowAsync(view);
        view.ComboBoxLayers.SelectedItem = Assert.Single(view.ComboBoxLayers.Items.Cast<ImageLayerDescriptor>(), layer => layer.Id == "composite");
        Assert.True(await next.WaitAsync(Deadline));
        await raw.Task.WaitAsync(Deadline);
        Assert.Equal("composite", view.SelectedLayer?.Id);
        Assert.Equal(30f, await ReadCaptureLuminanceAsync(view));
    });

    [Fact]
    public Task SelectingHistoryDuringTrueColorConversionKeepsTheSelectedImage() => WpfTestHost.Invoke(async () =>
    {
        using var fixture = new ResultViewFixture();
        var view = fixture.View.ImageView;
        CvcieDisplayConfig.Current.EnableTrueColor = true;
        fixture.SelectResult(1, fixture.ValidImage);
        await view.ImageOpenCompletion;
        var history = fixture.List.SelectedItem;

        Task capture = fixture.View.ShowLocalResultAsync(new MeasureResultImgModel { Id = 2 }, CreateColorPreview(), forceDisplay: true, focusFrame: false);
        fixture.List.SelectedItem = history;
        await Task.WhenAll(capture, view.ImageOpenCompletion).WaitAsync(Deadline);

        Assert.Same(history, fixture.List.SelectedItem);
        Assert.Equal(PixelFormats.Gray8, Assert.IsAssignableFrom<BitmapSource>(view.ViewBitmapSource).Format);
        Assert.Equal(fixture.ValidImage, view.Config.GetProperties<string>(ImageViewPropertyKeys.FilePath));
    });

    [Fact]
    public Task InvalidTrueColorCaptureFallsBackToTheCurrentRaw() => WpfTestHost.Invoke(async () =>
    {
        using var fixture = new ResultViewFixture();
        var view = fixture.View.ImageView;
        CvcieDisplayConfig.Current.EnableTrueColor = true;
        Assert.True(await CreateColorPreview().ShowAsync(view));
        Assert.Equal("cie-srgb", view.SelectedLayer?.Id);

        Assert.True(await CreateColorPreview(float.NaN).ShowAsync(view));
        Assert.Equal("composite", view.SelectedLayer?.Id);
        var bitmap = Assert.IsAssignableFrom<BitmapSource>(view.ViewBitmapSource);
        Assert.Equal(PixelFormats.Rgb48, bitmap.Format);
        ushort[] pixels = new ushort[3];
        bitmap.CopyPixels(pixels, 6, 0);
        Assert.Equal(new ushort[] { 100, 0, 0 }, pixels);
    });

    private static async Task<float> ReadCaptureLuminanceAsync(ImageView view)
    {
        var opener = Assert.IsType<CVRawOpen>(view.ImageContentCapability);
        var probe = Assert.IsType<CvcieProbeResult>(await opener.CalculateProbeAsync(new(0, 0, 1, 1, PoiMeasurementShape.Point), default));
        return probe.Measurement.Y;
    }

    private static LocalCameraPreview CreateColorPreview(float luminance = 21.26729f)
    {
        using var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
        {
            Width = 1, Height = 1, Channels = 3, SourceBpp = 16, CieBpp = 32,
            Exposure = [1, 1, 1], PrimaryBufferKind = LocalFrameBufferKind.CvCie,
        }, 6, 3 * sizeof(float));
        using var lease = frame.Acquire();
        Marshal.Copy(new short[] { 0, 0, 100 }, 0, lease.RawPointer, 3);
        Marshal.Copy(new float[] { 41.24564f, luminance, 1.93339f }, 0, lease.CiePointer, 3);
        return LocalCameraPreview.Create(frame);
    }

    [Fact]
    public Task CameraHistoryReturnsOnlyTheNewestFiftyRows()
    {
        return WpfTestHost.Invoke(async () =>
        {
            var endpoint = new MySqlConnectedEndpoint(_ => true, () => CreateResultDatabase(FixtureCameraCode, 52, "history"));
            using var fixture = new ResultViewFixture(endpoint: endpoint);
            fixture.Device.CameraBackend.SetPreference(false);

            Func<Task> refresh = fixture.View.PrepareCaptureHistoryRefresh(endpoint, () => true);
            await refresh().WaitAsync(Deadline);

            Assert.Equal(Enumerable.Range(3, 50).Reverse(), fixture.View.ViewResults.Select(result => result.Id));
        });
    }

    private static SqlSugarClient CreateResultDatabase(string cameraCode, int rows, string label, int resultCode = 0)
    {
        var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = "Data Source=:memory:", DbType = DbType.Sqlite,
            IsAutoCloseConnection = false, InitKeyType = InitKeyType.Attribute });
        db.CodeFirst.InitTables<MeasureResultImgModel>();
        for (int number = 1; number <= rows; number++)
            db.Insertable(new MeasureResultImgModel { DeviceCode = cameraCode, Result = $"{label}-{number}", ResultCode = resultCode }).ExecuteReturnIdentity();
        return db;
    }

    [Fact]
    public Task ClosingStandaloneRawViewerKeepsCameraHistoryAndAnalysisAvailable() => WpfTestHost.Invoke(async () =>
    {
        using var fixture = new ResultViewFixture();
        var camera = fixture.View.ImageView;
        CvcieDisplayConfig.Current.EnableTrueColor = false;
        string path = Path.Combine(fixture.DirectoryPath, "capture.cvraw");
        using var raw = RawColorCalibrationTests.CreateRaw(19, 9, 8, 3);
        raw.Data[0] = 75;
        Assert.True(CVFileUtil.WriteCIEFile(path, raw));

        fixture.SelectResult(1, path);
        await camera.ImageOpenCompletion;
        var analysis = Assert.Single(camera.IEditorToolFactory.IEditorTools, tool => tool.GuidId == "AnalysisWorkbench");
        using (var preview = await CVRawOpen.PrepareFirstRawAsync(path, CancellationToken.None))
        {
            Assert.NotNull(preview);
            using var viewer = ImageView.CreateForFile(path, preview.Attach);
            PoiImageViewComponent.SetIsTemplateSelectorEnabled(viewer, false);
            await viewer.ImageOpenCompletion;
            var viewerAnalysis = Assert.Single(viewer.IEditorToolFactory.IEditorTools, tool => tool.GuidId == "AnalysisWorkbench");
            Assert.NotSame(analysis, viewerAnalysis);
            Assert.True(viewer.TryOpenImage(fixture.ValidImage));
            await viewer.ImageOpenCompletion;
        }

        Assert.Equal(path, camera.Config.FilePath);
        using var frame = camera.AcquireImageFrame();
        Assert.NotNull(frame);
        Assert.Equal(75, Marshal.ReadByte(frame.Image.pData));
        Assert.Same(analysis, camera.IEditorToolFactory.GetIEditorTool("AnalysisWorkbench"));
        Assert.True(analysis.Command!.CanExecute(null));
    }).WaitAsync(Deadline);

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("unsupported")]
    [InlineData("no-path")]
    public async Task UnreadableHistoryClearsThePreviousCaptureAndReportsTheSelectedRow(string failure)
    {
        await WpfTestHost.Invoke(async () =>
        {
            using var fixture = new ResultViewFixture();
            string badPath = failure switch
            {
                "missing" => Path.Combine(fixture.DirectoryPath, "missing.png"),
                "corrupt" => fixture.WriteUnsupportedData("corrupt.png"),
                "unsupported" => fixture.WriteUnsupportedData("capture.cv-unsupported-test"),
                _ => string.Empty,
            };
            fixture.SelectResult(1, fixture.ValidImage);
            await fixture.View.ImageView.ImageOpenCompletion;
            ImageSource prior = Assert.IsAssignableFrom<BitmapSource>(fixture.View.ImageView.ViewBitmapSource);

            fixture.SelectResult(2, badPath);
            if (failure is "missing" or "corrupt")
                await Assert.ThrowsAnyAsync<Exception>(() => fixture.View.ImageView.ImageOpenCompletion);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            Assert.Null(fixture.View.ImageView.ImageShow.Source);
            Assert.Null(fixture.View.ImageView.ViewBitmapSource);
            Assert.Null(fixture.View.ImageView.EditorContext.IImageOpen);
            Assert.Equal(Visibility.Visible, fixture.Error.Visibility);
            Assert.Contains("ID 2", fixture.Error.Text);

            fixture.SelectResult(3, fixture.ValidImage);
            await fixture.View.ImageView.ImageOpenCompletion;
            Assert.NotSame(prior, Assert.IsAssignableFrom<BitmapSource>(fixture.View.ImageView.ViewBitmapSource));
            Assert.Equal(Visibility.Collapsed, fixture.Error.Visibility);
        });
    }

    private sealed class ResultViewFixture : IDisposable
    {
        private readonly IConfigService _previousConfig = ConfigService.Instance;
        private readonly List<ResourceDictionary> _dictionaries = [];
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("CV-camera-result-selection-");

        internal DeviceCamera Device { get; }
        internal ViewCamera View { get; }
        internal ListView List { get; }
        internal TextBlock Error { get; }
        internal string DirectoryPath => _directory.FullName;
        internal string ValidImage { get; }

        internal ResultViewFixture(MQTTControl? mqtt = null, MySqlConnectedEndpoint? endpoint = null)
        {
            try
            {
                TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
                foreach (string uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
                {
                    var dictionary = new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) };
                    _dictionaries.Add(dictionary);
                    Application.Current.Resources.MergedDictionaries.Add(dictionary);
                }

                ValidImage = Path.Combine(DirectoryPath, "valid.png");
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2, 2, 96, 96, PixelFormats.Gray8, null, new byte[4], 2)));
                using (FileStream file = File.Create(ValidImage))
                    encoder.Save(file);

                Device = new DeviceCamera(new SysResourceModel { Id = -2, Code = FixtureCameraCode, Value = "{}" });
                Device.ViewRegistration.IsVisible = true;
                Device.ResultDatabaseEndpoint = endpoint;
                if (mqtt != null)
                {
                    Device.CameraBackend.SetPreference(false);
                    Device.DService.Dispose();
                    Device.DService = new MQTTCamera(Device, mqtt);
                    Device.DService.SetServiceRoute("test/camera/cmd", "test/camera/status", null);
                }
                View = new ViewCamera(Device, deferInitialization: true);
                View.EnsureInitialized();
                List = (ListView)View.FindName("listView1");
                Error = (TextBlock)View.FindName("HistoryImageError");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void SelectResult(int id, string path)
        {
            var result = new ViewResultImage { Id = id, FileUrl = path };
            View.ViewResults.Add(result);
            List.SelectedItem = result;
        }

        internal string WriteUnsupportedData(string name)
        {
            string path = Path.Combine(DirectoryPath, name);
            File.WriteAllText(path, "This file has no readable pixels.");
            return path;
        }

        public void Dispose()
        {
            if (Device != null)
                Device.DisplayConfig.IsLocalVideoOpen = false;
            View?.Dispose();
            Device?.Dispose();
            foreach (ResourceDictionary dictionary in _dictionaries)
                Application.Current.Resources.MergedDictionaries.Remove(dictionary);
            TestEnvironment.SetConfig(_previousConfig);
            foreach (FileInfo file in _directory.EnumerateFiles())
                file.Delete();
            _directory.Delete();
        }
    }
}
