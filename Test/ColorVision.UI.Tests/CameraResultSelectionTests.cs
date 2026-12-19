using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.MQTT;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Views;
using ColorVision.Themes;
using SqlSugar;
using System.IO;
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

    private static MySqlConnectedEndpoint CreateEndpoint(Func<MySqlConnectedEndpoint, bool> isCurrent) =>
        new(isCurrent, () => throw new InvalidOperationException("The result reader must use the offline test double."));

    private static SqlSugarClient CreateResultDatabase(string cameraCode, int rows, string label)
    {
        var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = "Data Source=:memory:", DbType = DbType.Sqlite,
            IsAutoCloseConnection = false, InitKeyType = InitKeyType.Attribute });
        db.CodeFirst.InitTables<MeasureResultImgModel>();
        for (int number = 1; number <= rows; number++)
            db.Insertable(new MeasureResultImgModel { DeviceCode = cameraCode, Result = $"{label}-{number}" }).ExecuteReturnIdentity();
        return db;
    }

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

        internal ResultViewFixture(MQTTControl? mqtt = null, Func<MySqlConnectedEndpoint, int, MeasureResultImgModel?>? readResult = null,
            Func<MySqlConnectedEndpoint, List<MeasureResultImgModel>>? readHistory = null,
            MySqlConnectedEndpoint? endpoint = null)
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
                Device.ResultDatabaseEndpoint = endpoint ?? (readResult != null || readHistory != null ? CreateEndpoint(_ => true) : null);
                if (mqtt != null)
                {
                    Device.CameraBackend.SetPreference(false);
                    Device.Config.SendTopic = "test/camera/cmd";
                    Device.Config.SubscribeTopic = "test/camera/status";
                    Device.DService.Dispose();
                    Device.DService = new MQTTCamera(Device, mqtt, (_, _) => { });
                }
                View = new ViewCamera(Device, deferInitialization: true, readResult, readHistory);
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
