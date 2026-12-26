using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Media;
using ColorVision.Engine.MQTT;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Views;
using ColorVision.FileIO;
using ColorVision.ImageEditor;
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
