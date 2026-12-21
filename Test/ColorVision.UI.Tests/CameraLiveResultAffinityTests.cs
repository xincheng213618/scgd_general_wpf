using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Messages;
using ColorVision.Engine.MQTT;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.PhyCameras.Group;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates;
using MQTTnet;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;
using System.Reflection;

namespace ColorVision.UI.Tests;

public sealed partial class CameraResultSelectionTests
{
    private const string FixtureCameraCode = "offline-camera-result-selection";

    [Fact]
    public async Task CaptureShowsPersistedFailuresAndSkipsProgressOrMissingIds()
    {
        const int masterId = 1;
        bool opened = false;
        var endpoint = new MySqlConnectedEndpoint(_ => true, () =>
        {
            Volatile.Write(ref opened, true);
            var db = CreateResultDatabase(FixtureCameraCode, 3, "capture");
            db.Updateable<MeasureResultImgModel>().SetColumns(row => row.ResultCode == -1).Where(row => row.Id > 1).ExecuteCommand();
            return db;
        });
        var transport = DispatchProxy.Create<IMqttClient, SpectrumNdSelectionTests.CalibrationMqttClient>();
        var client = (SpectrumNdSelectionTests.CalibrationMqttClient)(object)transport;
        var control = new MQTTControl(transport);
        var fixture = WpfTestHost.Invoke(() => new ResultViewFixture(control, endpoint));
        using var subscription = ObserveCameraBus(fixture.Device, out var results);
        try
        {
            Assert.True(await control.Connect().WaitAsync(Deadline));
            MsgRecord newCapture = await SendCameraCaptureAsync(fixture, client);
            MsgRecord failedCapture = await SendCameraCaptureAsync(fixture, client);

            await ReplyCameraCaptureAsync(fixture, client, newCapture, masterId, code: 102);
            await ReplyCameraCaptureAsync(fixture, client, newCapture, masterId, deviceCode: "other-camera");
            await ReplyCameraCaptureAsync(fixture, client, newCapture, masterId, code: 102, messageId: "external-camera-progress");
            Assert.Equal(MsgRecordState.Sended, newCapture.MsgRecordState);
            await ReplyCameraCaptureAsync(fixture, client, failedCapture, 0, code: -1);
            Assert.Equal(MsgRecordState.Fail, await failedCapture.WorkerCompletion!.WaitAsync(Deadline));
            await PublishAndWaitForMarkerAsync(fixture, 91);

            Assert.Empty(results);
            Assert.False(Volatile.Read(ref opened));
            WpfTestHost.Invoke(() => Assert.Equal(91, Assert.Single(fixture.View.ViewResults).Id));

            await ReplyCameraCaptureAsync(fixture, client, newCapture, masterId);
            Assert.Equal(MsgRecordState.Success, await newCapture.WorkerCompletion!.WaitAsync(Deadline));
            await PublishAndWaitForMarkerAsync(fixture, 92);

            ResultMessage notice = Assert.Single(results);
            Assert.Same(endpoint, notice.DatabaseEndpoint);
            Assert.Same(fixture.Device, notice.SourceDevice);
            Assert.Same(fixture.Device.DService, notice.SourceService);
            WpfTestHost.Invoke(() => Assert.Equal("capture-1", Assert.Single(fixture.View.ViewResults, row => row.Id == masterId).ResultMsg));

            MsgRecord diagnostic = await SendCameraCaptureAsync(fixture, client);
            var prompted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            WpfTestHost.Invoke(() => DisplayCamera.TrackRemoteCaptureFailure(fixture.Device.DService, diagnostic, () => true,
                () => fixture.View.PrepareCaptureHistoryRefresh(endpoint, () => true), _ => { }, (_, _) =>
                {
                    prompted.TrySetResult();
                    return Task.CompletedTask;
                }));
            await ReplyCameraCaptureAsync(fixture, client, diagnostic, 2, code: -1);
            Assert.Equal(MsgRecordState.Fail, await diagnostic.WorkerCompletion!.WaitAsync(Deadline));
            await prompted.Task.WaitAsync(Deadline);
            await PublishAndWaitForMarkerAsync(fixture, 93);
            WpfTestHost.Invoke(() =>
            {
                var row = Assert.Single(fixture.View.ViewResults, result => result.Id == 2);
                Assert.Equal(-1, row.ResultCode);
                Assert.Equal("capture-2", row.ResultMsg);
                Assert.DoesNotContain(fixture.View.ViewResults, result => result.Id == 3);
            });

            await ReplyCameraCaptureAsync(fixture, client, diagnostic, 3, code: -1, messageId: "external-camera-failure");
            await PublishAndWaitForMarkerAsync(fixture, 94);
            WpfTestHost.Invoke(() => Assert.Equal(-1, Assert.Single(fixture.View.ViewResults, result => result.Id == 3).ResultCode));
        }
        finally
        {
            await control.DisconnectAsyncClient().WaitAsync(Deadline);
            WpfTestHost.Invoke(fixture.Dispose);
        }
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
}
