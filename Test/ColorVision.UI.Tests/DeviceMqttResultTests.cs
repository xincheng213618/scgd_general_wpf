using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Messages;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Services.Devices.Calibration;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.SMU.Dao;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using ColorVision.Engine.Services.RC;
using ColorVision.Engine.Templates.Jsons.BinocularFusion;
using ColorVision.Themes;
using MQTTMessageLib.FileServer;
using MQTTnet;
using MQTTnet.Adapter;
using MQTTnet.Diagnostics.Logger;
using MQTTnet.Formatter;
using MQTTnet.Implementations;
using MQTTnet.Packets;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System.Collections.Specialized;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows;

namespace ColorVision.UI.Tests;

public sealed class DeviceMqttResultTests
{
    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(-1, true)]
    public Task AlgorithmHistoryShowsPersistedResult(int code, bool background) => WithViews(async token =>
    {
        using var device = new DeviceAlgorithm(Resource("algorithm"));
        device.ViewRegistration.IsVisible = true;
        device.ResultDatabaseEndpoint = Database(new AlgResultMasterModel
        {
            DeviceCode = device.Code, ImgFileType = ViewResultAlgType.ARVR_BinocularFusion,
            ResultCode = code, Result = "persisted description", CreateDate = DateTime.Now
        });
        var view = device.View;
        view.Config.AutoRefreshView = false;
        await PresentAsync(device.DService, view.ViewResults, "ARVR.BinocularFusion", code, background, token, () =>
            new AlgorithmBinocularFusion(device).SendCommand(new() { Id = 1, Name = "test" }, "", "", "input.tiff", FileExtType.Tif));

        var row = Assert.Single(view.ViewResults);
        Assert.Equal(1, row.Id);
        Assert.Equal(ViewResultAlgType.ARVR_BinocularFusion, row.ResultType);
        Assert.Equal(code, row.ResultCode);
        Assert.Equal("persisted description", row.ResultDesc);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task CalibrationShowsFailureWithoutAnImage(bool background) => WithViews(async token =>
    {
        using var device = new DeviceCalibration(Resource("calibration"));
        device.ViewRegistration.IsVisible = true;
        device.ResultDatabaseEndpoint = Database(new MeasureResultImgModel { DeviceCode = device.Code, ResultCode = -7, Result = "no image" });
        var rows = device.View.ViewResults;
        await PresentAsync(device.DService, rows, "Calibration", -7, background, token, () =>
            device.DService.Calibration(new(), "input.tiff", FileExtType.Tif, 1, "test", "batch", 1, 1, 1));

        var row = Assert.Single(rows);
        Assert.Equal(-7, row.ResultCode);
        Assert.Equal("no image", row.ResultMsg);
    });

    [Theory]
    [InlineData("GetData", false)]
    [InlineData("EQE.GetData", true)]
    [InlineData("GetDataAuto", true)]
    [InlineData("EQE.GetDataAuto", true)]
    public Task FailedSpectrumShowsTheRecordWithoutChangingIntegrationTime(string operation, bool background) => WithViews(async token =>
    {
        using var device = new DeviceSpectrum(Resource("spectrum"));
        device.DisplayConfig.UseLocalSpectrum = false;
        device.DisplayConfig.IntTime = 27;
        device.ViewRegistration.IsVisible = true;
        device.ResultDatabaseEndpoint = Database(new SpectumResultEntity
        {
            DeviceCode = device.Code, IntTime = 99, fPL = "[broken", CreateDate = DateTime.Now
        });
        var rows = device.View.ViewResults;
        Notify(device.DService, "GetData", 102);
        await PresentAsync(device.DService, rows, operation, -9, background, token, () =>
            device.DService.PublishAsyncClient(new MsgSend { EventName = operation }));

        var row = Assert.Single(rows);
        Assert.Equal(1, row.Id);
        Assert.Contains("diagnostic", row.Failure);
        Assert.Empty(row.SpectralDatas);
        Assert.Equal(27, device.DisplayConfig.IntTime);
    });

    [Theory]
    [InlineData("GetDataAuto", 102, 0)]
    [InlineData("EQE.GetDataAuto", 0, 0)]
    [InlineData("GetData", 0, -3)]
    public Task SpectrumOnlyAppliesValidSamples(string operation, int code, int storedCode) => WithViews(async token =>
    {
        using var device = new DeviceSpectrum(Resource("spectrum"));
        device.DisplayConfig.UseLocalSpectrum = false;
        device.DisplayConfig.IntTime = 27;
        device.ViewRegistration.IsVisible = true;
        device.ResultDatabaseEndpoint = Database(new SpectumResultEntity
        {
            DeviceCode = device.Code, ResultCode = storedCode, IntTime = 99, fPL = "[0,1]",
            fSpect1 = 500, fSpect2 = 501, fInterval = 1, CreateDate = DateTime.Now
        });
        var rows = device.View.ViewResults;
        var added = RowAdded(rows);
        Notify(device.DService, operation, code);
        await added.WaitAsync(token);
        var row = Assert.Single(rows);
        if (storedCode == 0)
        {
            Assert.Null(row.Failure);
            Assert.NotEmpty(row.SpectralDatas);
            Assert.Equal(99, device.DisplayConfig.IntTime);
        }
        else
        {
            Assert.Contains("-3", row.Failure);
            Assert.Empty(row.SpectralDatas);
            Assert.Equal(27, device.DisplayConfig.IntTime);
        }
    });

    [Theory]
    [InlineData("GetData", false)]
    [InlineData("GetData", true)]
    [InlineData("Scan", false)]
    [InlineData("Scan", true)]
    public Task SmuFailureShowsTheRecordWithoutReplacingReadout(string operation, bool background) => WithViews(async token =>
    {
        using var device = new DeviceSMU(Resource("smu"));
        device.DisplayConfig.UseLocalSmu = false;
        device.DisplayConfig.V = 4;
        device.DisplayConfig.I = 5;
        device.ViewRegistration.IsVisible = true;
        device.ResultDatabaseEndpoint = operation == "Scan"
            ? Database(new SmuScanModel { DeviceCode = device.Code, VResult = "[broken", CreateDate = DateTime.Now })
            : Database(new SMUResultModel { DeviceCode = device.Code, CreateDate = DateTime.Now });
        var rows = device.View.ViewResults;
        Notify(device.DService, operation, 102);
        await PresentAsync(device.DService, rows, operation, -5, background, token, () =>
            device.DService.PublishAsyncClient(new MsgSend { EventName = operation }));

        var row = Assert.Single(rows);
        Assert.Equal(1, row.Id);
        Assert.Equal(operation, row.Type);
        Assert.Contains("diagnostic", row.Failure);
        Assert.Empty(row.SMUDatas);
        Assert.Equal(4, device.DisplayConfig.V);
        Assert.Equal(5, device.DisplayConfig.I);
    });

    private static SysResourceModel Resource(string name) => new() { Id = -2, Code = "offline-" + name, Value = "{}" };

    private static Task RowAdded(INotifyCollectionChanged rows)
    {
        var added = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rows.CollectionChanged += (_, e) => { if (e.NewItems != null) added.TrySetResult(); };
        return added.Task;
    }

    private static MySqlConnectedEndpoint Database<T>(T row) where T : class, new() => new(_ => true, () =>
    {
        var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = "Data Source=:memory:;Pooling=False", DbType = DbType.Sqlite });
        db.CodeFirst.InitTables<T>();
        db.Insertable(row).ExecuteCommand();
        return db;
    });

    private static Task WithViews(Func<CancellationToken, Task> test) => WpfTestHost.Invoke(async () =>
    {
        var previous = ConfigService.Instance;
        var resources = Application.Current.Resources.MergedDictionaries;
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            ServiceConfig.Instance.RegistrationCenterServiceInfo.FileVersion = "4.2.2.1029";
            foreach (var dictionary in theme) resources.Add(dictionary);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await test(deadline.Token);
        }
        finally
        {
            foreach (var dictionary in theme) resources.Remove(dictionary);
            TestEnvironment.SetConfig(previous);
        }
    });

    private static void Notify(MQTTServiceBase service, string operation, int code) =>
        service.MsgReturnReceived!(new MsgReturn
        {
            DeviceCode = service.DeviceCode, EventName = operation, Code = code, Message = "diagnostic",
            Data = new JObject { ["MasterId"] = "1" }
        });

    private static async Task PresentAsync(MQTTServiceBase service, INotifyCollectionChanged rows, string operation, int code,
        bool background, CancellationToken token, Func<MsgRecord> send)
    {
        var added = RowAdded(rows);
        if (background)
        {
            Notify(service, operation, code);
            await added.WaitAsync(token);
            return;
        }

        // Exercise the manual request and its matched reply without contacting the workstation broker.
        var mqtt = service.MQTTControl;
        Assert.False(mqtt.MQTTClient.IsConnected);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var options = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port)
            .WithProtocolVersion(MqttProtocolVersion.V311).Build();
        var connecting = mqtt.MQTTClient.ConnectAsync(options, token);
        using var peer = await listener.AcceptTcpClientAsync(token);
        using var channel = new MqttChannelAdapter(
            new MqttTcpChannel(peer.GetStream(), peer.Client.LocalEndPoint, peer.Client.RemoteEndPoint, null),
            new MqttPacketFormatterAdapter(MqttProtocolVersion.V311, new MqttBufferWriter(4096, 65536)), MqttNetNullLogger.Instance);
        await channel.ReceivePacketAsync(token);
        await channel.SendPacketAsync(new MqttConnAckPacket(), token);
        await connecting;
        try
        {
            service.SendTopic = "test/device/cmd";
            service.SubscribeTopic = "test/device/status";
            var record = send();
            await channel.ReceivePacketAsync(token);
            string reply = JsonConvert.SerializeObject(new
            {
                record.MsgID, service.DeviceCode, record.MsgSend.EventName, Code = code, Message = "diagnostic",
                Data = new { MasterId = 1 }
            });
            await channel.SendPacketAsync(new MqttPublishPacket { Topic = record.SubscribeTopic, Payload = new(Encoding.UTF8.GetBytes(reply)) }, token);
            Assert.Equal(code == 0 ? MsgRecordState.Success : MsgRecordState.Fail, await record.WorkerCompletion!.WaitAsync(token));
            // The queued result still belongs to this MQTT connection until the row is presented.
            await added.WaitAsync(token);
        }
        finally { await mqtt.DisconnectAsyncClient(); }
    }
}
