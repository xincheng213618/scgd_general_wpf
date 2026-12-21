using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Messages;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.Engine.Templates.POI;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.Themes;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class ServiceWorkbenchTests
{
    private sealed class OfflineService(ConfigAlgorithm config) : MQTTAlgorithm(config)
    {
        internal MsgRecord Pending { get; private set; } = null!;
        internal JObject Request { get; private set; } = null!;

        internal override MsgRecord PublishAsyncClient(MsgSend message, double timeout = 30000)
        {
            Request = JObject.FromObject((object)message.Params);
            return Pending = new MsgRecord(completeWithoutDispatcher: true) { MsgRecordState = MsgRecordState.Sended };
        }
    }

    [Fact]
    public Task MtfRunsInPlaceAndDisplaysOnlyTheSubmittedImagesReading() => WpfTestHost.Invoke<Task>(async () =>
    {
        var previous = ConfigService.Instance;
        var original = (TemplateMTF2.Params, TemplatePoi.Params);
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        var directory = Directory.CreateTempSubdirectory("cv-inline-").FullName;
        string image = Path.Combine(directory, "stripes.png"), second = Path.Combine(directory, "next.png");
        string json = Path.Combine(directory, "mtf.json"), database = Path.Combine(directory, "results.db");
        var host = new Window { ShowActivated = false, ShowInTaskbar = false, Opacity = 0, Width = 573, Height = 640 };
        var manager = ServiceManager.GetInstance();
        var devices = manager.DeviceServices;
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            TemplatePoi.Params = [];
            TemplateMTF2.Params = [];
            foreach (var resource in theme) Application.Current.Resources.MergedDictionaries.Add(resource);
            using var device = new DeviceAlgorithm(new SysResourceModel { Id = -2, Code = "offline", Value = "{}" });
            device.DService.Dispose();
            var service = new OfflineService(device.Config) { DeviceStatus = DeviceStatusType.Opened };
            device.DService = service;
            manager.DeviceServices = [device];
            device.ResultDatabaseEndpoint = new MySqlConnectedEndpoint(_ => true, () => new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={database};Pooling=False", DbType = DbType.Sqlite,
                IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute
            }));
            File.WriteAllText(json, """{"result":[{"name":"Center_0F_H","mtfValue":0.009867},{"name":"RightUp_0.5F_H","mtfValue":0.0078549}]}""");
            using var db = device.ResultDatabaseEndpoint.CreateDbClient();
            db.CodeFirst.InitTables(typeof(AlgResultMasterModel), typeof(DetailCommonModel));
            int id = db.Insertable(new AlgResultMasterModel
            {
                ImgFileType = ViewResultAlgType.MTF, version = "2.0", ImgFile = image, DeviceCode = device.Code,
                TName = "MTF_H_new1", ResultCode = 0, TotalTime = 21, CreateDate = DateTime.Now
            }).ExecuteReturnIdentity();
            db.Insertable(new DetailCommonModel { PId = id, ResultJson = new JObject { ["ResultFileName"] = json }.ToString() }).ExecuteCommand();
            using var view = CalibratedRawDisplayTests.CreateView();
            view.IEditorToolFactory.IIEditorToolContextMenus = [new DisplayAlgorithmImageContextMenu(view.EditorContext)];
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(new WriteableBitmap(20, 20, 96, 96, PixelFormats.Gray8, null)));
            using (var stream = File.Create(image)) png.Save(stream);
            File.Copy(image, second);
            Assert.True(view.TryOpenImage(image));
            await view.ImageOpenCompletion;
            using var panel = new AnalysisWorkbenchPanel(view.EditorContext, new());
            host.Content = new Grid { Children = { view, panel } };
            host.Show();
            TemplateMTF2.Params = [new("MTF_H", new() { Name = "MTF_H" }), new("MTF_H_new1", new() { Name = "MTF_H_new1" })];
            TemplatePoi.Params = [new("POI_MTF_H", new() { Name = "POI_MTF_H" })];
            panel.ServiceModeButton.IsChecked = true;
            panel.SearchBox.Text = "MTF2.0";
            host.UpdateLayout();
            var controls = Descendants(panel.Parameters).OfType<ComboBox>().Where(c => c.IsVisible).ToArray();
            Assert.Equal(2, controls.Length);
            controls[0].SelectedIndex = 1;
            service.DeviceStatus = DeviceStatusType.Unauthorized;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.False(panel.RunButton.IsEnabled);
            service.DeviceStatus = DeviceStatusType.Opened;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(panel.RunButton.IsEnabled);
            panel.RunButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(panel.RunButton.IsEnabled);
            Assert.Equal(image, service.Request.Value<string>("ImgFileName"));
            Assert.Equal("MTF_H_new1", service.Request["TemplateParam"]?["Name"]?.ToString());
            Assert.Equal("POI_MTF_H", service.Request["POITemplateParam"]?["Name"]?.ToString());
            Assert.Empty(Application.Current.Windows.OfType<DisplayAlgorithmWindow>());
            Assert.False(panel.Results.IsVisible);
            host.Hide();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            host.Show();
            service.Pending.CompleteWithResponse(new MsgReturn { Code = 0, Data = new JObject { ["MasterId"] = id } });
            await WaitForReady(panel);
            Assert.Contains("Center_0F_H", panel.ResultText.Text);
            Assert.Contains(0.009867.ToString("F6"), panel.ResultText.Text);
            Assert.True(panel.ExportCsvButton.IsVisible);

            // A different device's diagnostic row must never be shown for this image.
            int other = db.Insertable(new AlgResultMasterModel
            {
                ImgFileType = ViewResultAlgType.MTF, version = "2.0", DeviceCode = "other",
                Result = "another device", ResultCode = -1, CreateDate = DateTime.Now
            }).ExecuteReturnIdentity();
            panel.RunButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            service.Pending.CompleteWithResponse(new MsgReturn { Code = 0, Data = new JObject { ["MasterId"] = other } });
            await WaitForReady(panel);
            Assert.False(panel.ExportCsvButton.IsVisible);
            Assert.DoesNotContain("another device", panel.ResultText.Text);
            Assert.DoesNotContain("Center_0F_H", panel.ResultText.Text);

            panel.RunButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var late = service.Pending;
            Assert.False(panel.Results.IsVisible);
            Assert.True(view.TryOpenImage(second));
            await view.ImageOpenCompletion;
            await WaitForReady(panel);
            late.CompleteWithResponse(new MsgReturn { Code = 0, Data = new JObject { ["MasterId"] = id } });
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.False(panel.Results.IsVisible);
            panel.RunButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(second, service.Request.Value<string>("ImgFileName"));
            Assert.Equal("MTF_H_new1", service.Request["TemplateParam"]!["Name"]!.ToString());
            service.Pending.CompleteWithResponse(new MsgReturn { Code = -1, Message = "offline failure" });
            await WaitForReady(panel);
            Assert.Contains("offline failure", panel.ResultText.Text);
            Assert.False(panel.ExportCsvButton.IsVisible);
            panel.RunButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            service.Pending.MsgRecordState = MsgRecordState.Timeout;
            await WaitForReady(panel);
            Assert.False(panel.ExportCsvButton.IsVisible);
            Assert.True(panel.Results.IsVisible);
            Assert.DoesNotContain("offline failure", panel.ResultText.Text);

            // Closing and opening the workbench reuses the panel. A late reply must not populate it.
            panel.RunButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var grid = (Grid)host.Content;
            grid.Children.Remove(panel);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            grid.Children.Add(panel);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await WaitForReady(panel);
            service.Pending.CompleteWithResponse(new MsgReturn { Code = 0, Data = new JObject { ["MasterId"] = id } });
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.False(panel.Results.IsVisible);
        }
        finally
        {
            host.Close();
            manager.DeviceServices = devices;
            (TemplateMTF2.Params, TemplatePoi.Params) = original;
            foreach (var resource in theme) Application.Current.Resources.MergedDictionaries.Remove(resource);
            TestEnvironment.SetConfig(previous);
            foreach (var path in new[] { image, second, json, database }) File.Delete(path);
            Directory.Delete(directory);
        }
    });

    private static async Task WaitForReady(AnalysisWorkbenchPanel panel)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!panel.RunButton.IsEnabled) await Task.Delay(10, timeout.Token);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject element)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
        {
            var child = VisualTreeHelper.GetChild(element, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}
