using ColorVision.Engine.Messages;
using ColorVision.Engine.MQTT;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using MQTTnet;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public partial class ScheduledDeviceJobHelperTests
{
    private static readonly TimeSpan CaptureDeadline = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ScheduledWaitCompletesAfterWorkerCleanupWhileUiNotificationIsBlocked()
    {
        var transport = DispatchProxy.Create<IMqttClient, SpectrumNdSelectionTests.CalibrationMqttClient>();
        var client = (SpectrumNdSelectionTests.CalibrationMqttClient)(object)transport;
        var control = new MQTTControl(transport);
        using var service = new MQTTServiceBase(control) { SendTopic = "scheduler/test/cmd", SubscribeTopic = "scheduler/test/status" };
        var cleanupStarted = new TaskCompletionSource<MsgRecordState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowUi = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiNotified = new TaskCompletionSource<MsgRecordState>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task blocker = Task.CompletedTask;
        int cleanupFinished = 0;
        try
        {
            Assert.True(await control.Connect().WaitAsync(CaptureDeadline));
            MsgRecord record = WpfTestHost.Invoke(() => service.PublishAsyncClient(new MsgSend
            {
                EventName = "GetData", CompleteWithoutDispatcher = true,
            }));
            await client.Commands.Reader.ReadAsync().AsTask().WaitAsync(CaptureDeadline);
            Assert.Equal(MsgRecordState.Sended, record.MsgRecordState);
            record.BeforeWorkerCompletion(state =>
            {
                cleanupStarted.TrySetResult(state);
                allowCleanup.Task.GetAwaiter().GetResult();
                Volatile.Write(ref cleanupFinished, 1);
            });
            record.MsgRecordStateChanged += (_, state) => uiNotified.TrySetResult(state);

            Assert.Same(record.WorkerCompletion, ScheduledDeviceJobHelper.GetTerminalCompletion(record));
            Task<MsgRecordState> waiting = ScheduledDeviceJobHelper.WaitForTerminalStateAsync(record, CaptureDeadline, CancellationToken.None);
            blocker = BlockDispatcher(uiBlocked, allowUi.Task);
            await uiBlocked.Task.WaitAsync(CaptureDeadline);

            await Task.Run(() => client.ReplyAsync(record.SubscribeTopic, new MsgReturn
            {
                MsgID = record.MsgID, EventName = "GetData", Code = 0,
            })).WaitAsync(CaptureDeadline);
            Assert.Equal(MsgRecordState.Success, await cleanupStarted.Task.WaitAsync(CaptureDeadline));
            Assert.False(waiting.IsCompleted);
            Assert.False(uiNotified.Task.IsCompleted);
            await Assert.ThrowsAsync<TimeoutException>(() => ScheduledDeviceJobHelper.WaitForTerminalStateAsync(
                record, TimeSpan.Zero, CancellationToken.None));

            allowCleanup.TrySetResult();
            Assert.Equal(MsgRecordState.Success, await waiting);
            Assert.Equal(1, Volatile.Read(ref cleanupFinished));
            Assert.False(uiNotified.Task.IsCompleted);

            allowUi.TrySetResult();
            Assert.Equal(MsgRecordState.Success, await uiNotified.Task.WaitAsync(CaptureDeadline));
        }
        finally
        {
            allowCleanup.TrySetResult();
            allowUi.TrySetResult();
            await blocker.WaitAsync(CaptureDeadline);
            await control.DisconnectAsyncClient().WaitAsync(CaptureDeadline);
        }
    }

    private static Task BlockDispatcher(TaskCompletionSource blocked, Task allowUi)
    {
        Dispatcher dispatcher = WpfTestHost.Invoke(() => Application.Current.Dispatcher);
        return dispatcher.InvokeAsync(() =>
        {
            blocked.TrySetResult();
            allowUi.GetAwaiter().GetResult();
        }, DispatcherPriority.Send).Task;
    }
}
