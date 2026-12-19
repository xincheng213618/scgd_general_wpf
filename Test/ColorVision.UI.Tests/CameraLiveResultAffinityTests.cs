using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Messages;
using ColorVision.Engine.MQTT;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Views;
using ColorVision.Engine.Services.PhyCameras.Group;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates;
using MQTTnet;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ColorVision.UI.Tests;

public sealed partial class CameraResultSelectionTests
{
    private const string FixtureCameraCode = "offline-camera-result-selection";

    [Fact]
    public async Task ManualCaptureOnlyPublishesASuccessfulImage()
    {
        using var databases = new CameraResultDatabases();
        var transport = DispatchProxy.Create<IMqttClient, SpectrumNdSelectionTests.CalibrationMqttClient>();
        var client = (SpectrumNdSelectionTests.CalibrationMqttClient)(object)transport;
        var control = new MQTTControl(transport);
        var fixture = WpfTestHost.Invoke(() => new ResultViewFixture(control, databases.Read, endpoint: databases.First));
        using var subscription = ObserveCameraBus(fixture.Device, out var results);
        try
        {
            Assert.True(await control.Connect().WaitAsync(Deadline));
            MsgRecord newCapture = await SendCameraCaptureAsync(fixture, client);
            MsgRecord failedCapture = await SendCameraCaptureAsync(fixture, client);

            await ReplyCameraCaptureAsync(fixture, client, newCapture, databases.MasterId, code: 102);
            await ReplyCameraCaptureAsync(fixture, client, newCapture, databases.MasterId, deviceCode: "other-camera");
            await ReplyCameraCaptureAsync(fixture, client, newCapture, databases.MasterId, code: 102, messageId: "external-camera-progress");
            Assert.Equal(MsgRecordState.Sended, newCapture.MsgRecordState);
            await ReplyCameraCaptureAsync(fixture, client, failedCapture, databases.MasterId, code: -1);
            Assert.Equal(MsgRecordState.Fail, await failedCapture.WorkerCompletion!.WaitAsync(Deadline));
            await PublishAndWaitForMarkerAsync(fixture, 91);

            Assert.Empty(results);
            Assert.Empty(databases.Reads);
            WpfTestHost.Invoke(() => Assert.Equal(91, Assert.Single(fixture.View.ViewResults).Id));

            await ReplyCameraCaptureAsync(fixture, client, newCapture, databases.MasterId);
            Assert.Equal(MsgRecordState.Success, await newCapture.WorkerCompletion!.WaitAsync(Deadline));
            await PublishAndWaitForMarkerAsync(fixture, 92);

            ResultMessage notice = Assert.Single(results);
            Assert.Same(databases.First, notice.DatabaseEndpoint);
            Assert.Same(fixture.Device, notice.SourceDevice);
            Assert.Same(fixture.Device.DService, notice.SourceService);
            Assert.Equal((databases.First, databases.MasterId), Assert.Single(databases.Reads));
            WpfTestHost.Invoke(() => Assert.Equal("A", Assert.Single(fixture.View.ViewResults, row => row.Id == databases.MasterId).ResultMsg));
        }
        finally
        {
            await control.DisconnectAsyncClient().WaitAsync(Deadline);
            WpfTestHost.Invoke(fixture.Dispose);
        }
    }

    [Fact]
    public async Task ExternalCaptureDisplaysWithoutCompletingThePendingRequest()
    {
        using var databases = new CameraResultDatabases();
        var transport = DispatchProxy.Create<IMqttClient, SpectrumNdSelectionTests.CalibrationMqttClient>();
        var client = (SpectrumNdSelectionTests.CalibrationMqttClient)(object)transport;
        var control = new MQTTControl(transport);
        var fixture = WpfTestHost.Invoke(() =>
        {
            var view = new ResultViewFixture(control, databases.Read, endpoint: databases.First);
            ViewCamera.Config.AutoRefreshView = false;
            return view;
        });
        try
        {
            Assert.True(await control.Connect().WaitAsync(Deadline));
            MsgRecord pending = await SendCameraCaptureAsync(fixture, client);
            await ReplyCameraCaptureAsync(fixture, client, pending, databases.MasterId, messageId: "external-camera");
            await PublishAndWaitForMarkerAsync(fixture, 92);
            Assert.Equal(MsgRecordState.Sended, pending.MsgRecordState);
            WpfTestHost.Invoke(() =>
            {
                Assert.Equal("A", Assert.Single(fixture.View.ViewResults, item => item.Id == databases.MasterId).ResultMsg);
                Assert.Null(fixture.List.SelectedItem);
            });
            Assert.Equal((databases.First, databases.MasterId), Assert.Single(databases.Reads));

            using var db = databases.First.CreateDbClient();
            int foreignId = db.Insertable(new MeasureResultImgModel { DeviceCode = "other-camera" }).ExecuteReturnIdentity();
            await ReplyCameraCaptureAsync(fixture, client, pending, foreignId, messageId: "wrong-camera-row");
            await PublishAndWaitForMarkerAsync(fixture, 93);
            WpfTestHost.Invoke(() => Assert.DoesNotContain(fixture.View.ViewResults, row => row.Id == foreignId));
        }
        finally
        {
            await control.DisconnectAsyncClient().WaitAsync(Deadline);
            WpfTestHost.Invoke(fixture.Dispose);
        }
    }

    [Fact]
    public async Task CameraViewRejectsTheRetiredOwnerAndServiceOfTheSameDeviceCode()
    {
        using var databases = new CameraResultDatabases();
        var transport = DispatchProxy.Create<IMqttClient, SpectrumNdSelectionTests.CalibrationMqttClient>();
        var control = new MQTTControl(transport);
        var fixture = WpfTestHost.Invoke(() => new ResultViewFixture(control, databases.Read, endpoint: databases.First));
        try
        {
            var retiredOwner = (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));
            retiredOwner.SysResourceModel = fixture.Device.SysResourceModel;
            retiredOwner.Config = fixture.Device.Config;
            using var retiredService = WpfTestHost.Invoke(() => new MQTTCamera(fixture.Device, control, (_, _) => { }));

            Publish(retiredOwner, fixture.Device.DService);
            Publish(fixture.Device, retiredService);
            await PublishAndWaitForMarkerAsync(fixture, 91);

            Assert.Empty(databases.Reads);
            WpfTestHost.Invoke(() => Assert.Equal(91, Assert.Single(fixture.View.ViewResults).Id));

            void Publish(DeviceCamera owner, MQTTCamera service) => ResultMessageBus.Default.PublishPersisted(
                ResultRoutes.Camera, ResultKinds.Image, fixture.Device.Code, "GetData", "previous-camera", "", 0,
                databases.MasterId, 100, databaseEndpoint: databases.First, sourceDevice: owner, sourceService: service);
        }
        finally { WpfTestHost.Invoke(fixture.Dispose); }
    }

    private static async Task<MsgRecord> SendCameraCaptureAsync(ResultViewFixture fixture, SpectrumNdSelectionTests.CalibrationMqttClient client)
    {
        MsgRecord record = WpfTestHost.Invoke(() => fixture.Device.DService.GetData([1], new CalibrationParam { Id = -1 }, new ParamBase { Id = -1 }));
        string wire = await client.Commands.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        var command = JObject.Parse(wire);
        Assert.Equal(record.MsgID, command.Value<string>("MsgID"));
        Assert.Equal("GetData", command.Value<string>("EventName"));
        return record;
    }

    private static Task ReplyCameraCaptureAsync(ResultViewFixture fixture, SpectrumNdSelectionTests.CalibrationMqttClient client,
        MsgRecord record, int masterId, int code = 0, string? deviceCode = null, string? messageId = null) =>
        client.ReplyAsync(record.SubscribeTopic, new MsgReturn
        {
            MsgID = messageId ?? record.MsgID, DeviceCode = deviceCode ?? fixture.Device.Code,
            EventName = "GetData", SerialNumber = record.MsgSend.SerialNumber, Code = code,
            Data = new JObject { ["MasterId"] = masterId, ["MasterResultType"] = 100 },
        }).WaitAsync(Deadline);

    private static IDisposable ObserveCameraBus(DeviceCamera device, out ConcurrentQueue<ResultMessage> results)
    {
        var messages = new ConcurrentQueue<ResultMessage>();
        results = messages;
        return ResultMessageBus.Default.Subscribe(message =>
        {
            if (message.Route == ResultRoutes.Camera && message.DeviceCode == device.Code && message.Attachment == null)
                messages.Enqueue(message);
        });
    }

    private static async Task PublishAndWaitForMarkerAsync(ResultViewFixture fixture, int id)
    {
        var presented = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WpfTestHost.Invoke(() => fixture.View.ViewResults.CollectionChanged += (_, change) =>
        {
            if (change.NewItems?[0] is ViewResultImage result && result.Id == id) presented.TrySetResult();
        });
        ResultMessageBus.Default.Publish(new(ResultRoutes.Camera, ResultKinds.Image, fixture.Device.Code, "GetData", "", "", 0,
            new ResultReference(id, 100), new MeasureResultImgModel { Id = id }));
        await presented.Task.WaitAsync(Deadline);
    }

    private sealed class CameraResultDatabases : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-camera-live-results-");

        internal CameraResultDatabases()
        {
            First = new(_ => true, () =>
            {
                BeforeOpen?.Invoke("A");
                return new SqlSugarClient(new ConnectionConfig
                {
                    ConnectionString = $"Data Source={Path.Combine(directory.FullName, "camera.db")};Pooling=False",
                    DbType = DbType.Sqlite, InitKeyType = InitKeyType.Attribute, IsAutoCloseConnection = true,
                });
            });
            using var db = First.CreateDbClient();
            db.CodeFirst.InitTables<MeasureResultImgModel>();
            MasterId = db.Insertable(new MeasureResultImgModel { DeviceCode = FixtureCameraCode, Result = "A" }).ExecuteReturnIdentity();
        }

        internal MySqlConnectedEndpoint First { get; }
        internal int MasterId { get; }
        internal ConcurrentQueue<(MySqlConnectedEndpoint Endpoint, int MasterId)> Reads { get; } = new();
        internal Action<string>? BeforeOpen { get; set; }

        internal MeasureResultImgModel? Read(MySqlConnectedEndpoint endpoint, int id)
        {
            Reads.Enqueue((endpoint, id));
            return MeasureImgResultDao.ReadResult(endpoint, id);
        }

        internal void SetFileUrl(MySqlConnectedEndpoint endpoint, string path)
        {
            using var db = endpoint.CreateDbClient();
            Assert.Equal(1, db.Updateable<MeasureResultImgModel>().SetColumns(row => row.FileUrl == path)
                .Where(row => row.Id == MasterId).ExecuteCommand());
        }

        public void Dispose()
        {
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }
}
