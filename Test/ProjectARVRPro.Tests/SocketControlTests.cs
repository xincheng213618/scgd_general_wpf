using ColorVision.SocketProtocol;
using ColorVision.UI;
using ProjectARVRPro.PluginConfig;
using ProjectARVRPro.Process;
using ProjectARVRPro.Services;
using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace ProjectARVRPro.Tests;

[CollectionDefinition(nameof(SocketControlTestGroup), DisableParallelization = true)]
public sealed class SocketControlTestGroup { }

[Collection(nameof(SocketControlTestGroup))]
public sealed class SocketControlTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData("_isFlowStartPending")]
    [InlineData("_isFlowLifecycleActive")]
    [InlineData("_isRunAllRunning")]
    [InlineData("IsSwitchRun")]
    public async Task StartingAnotherSocketTestWhileBusyPreservesTheRunningSession(string busyField)
    {
        using var running = await LoopbackPair.OpenAsync();
        using var competing = await LoopbackPair.OpenAsync();

        ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            const BindingFlags privateStatic = BindingFlags.Static | BindingFlags.NonPublic;
            const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            FieldInfo processSingleton = typeof(ProcessManager).GetField("_instance", privateStatic)!;
            FieldInfo resultSingleton = typeof(ViewResultManager).GetField("_instance", privateStatic)!;
            object? previousProcesses = processSingleton.GetValue(null);
            object? previousResults = resultSingleton.GetValue(null);
            IConfigService previousConfig = ConfigService.Instance;
            ARVRWindow previousWindow = ProjectWindowInstance.WindowInstance;
            SocketControl previousControl = SocketControl.Current;

            // Keep both accepted and rejected handler paths detached from the host database, devices and configuration files.
            var resultManager = (ViewResultManager)RuntimeHelpers.GetUninitializedObject(typeof(ViewResultManager));
            resultManager.ViewResluts = [];
            resultManager.Config = new ViewResultManagerConfig();
            var processManager = (ProcessManager)RuntimeHelpers.GetUninitializedObject(typeof(ProcessManager));
            typeof(ProcessManager).GetField("<ProcessGroups>k__BackingField", privateInstance)!.SetValue(processManager,
                new ObservableCollection<ProcessGroup> { new() { ProcessMetas = [new ProcessMeta { IsEnabled = true }] } });
            var config = (ProjectARVRProConfig)RuntimeHelpers.GetUninitializedObject(typeof(ProjectARVRProConfig));
            var configHandler = new ConfigHandler { IsAutoSave = false };
            configHandler.Configs[typeof(ProjectARVRProConfig)] = config;

            try
            {
                ConfigService.SetInstance(configHandler);
                processSingleton.SetValue(null, processManager);
                resultSingleton.SetValue(null, resultManager);
                SocketControl.Current = new SocketControl();
                var window = (ARVRWindow)RuntimeHelpers.GetUninitializedObject(typeof(ARVRWindow));
                typeof(ARVRWindow).GetField("<BatchFinalization>k__BackingField", privateInstance)!.SetValue(window, new FlowBatchFinalization());
                var acknowledgement = new SwitchPgAcknowledgement();
                typeof(ARVRWindow).GetField("_switchPgAcknowledgement", privateInstance)!.SetValue(window, acknowledgement);
                ProjectWindowInstance.WindowInstance = window;

                var initialize = new FlowInit();
                SocketResponse accepted = initialize.Handle(running.Stream, new SocketRequest
                {
                    EventName = initialize.EventName, MsgID = "start-running", SerialNumber = "SN-RUNNING",
                });
                Assert.Equal("SwitchPG", accepted.EventName);
                Assert.Equal("SN-RUNNING", accepted.SerialNumber);
                accepted.AfterSend!();
                PropertyInfo objectiveProperty = typeof(ARVRWindow).GetProperty("ObjectiveTestResult", privateInstance)!;
                PropertyInfo resultProperty = typeof(ARVRWindow).GetProperty("CurrentFlowResult", privateInstance)!;
                object? originalObjective = objectiveProperty.GetValue(window);
                var originalResult = new ProjectARVRReuslt { SN = "SN-RUNNING", BatchId = 17 };
                resultProperty.SetValue(window, originalResult);
                typeof(ARVRWindow).GetField(busyField, privateInstance)!.SetValue(window, true);

                AssertBusy(initialize);
                AssertBusy(new FlowSocketMsgHandle());

                Assert.Same(originalObjective, objectiveProperty.GetValue(window));
                Assert.Same(originalResult, resultProperty.GetValue(window));
                Assert.Equal("SN-RUNNING", config.SN);
                Assert.Same(running.Stream, SocketControl.Current.Stream);
                Assert.True(acknowledgement.IsAwaiting(running.Stream));

                void AssertBusy(ISocketJsonHandler handler)
                {
                    var request = new SocketRequest
                    {
                        EventName = handler.EventName, MsgID = "start-competing", SerialNumber = "SN-COMPETING",
                        Params = Guid.NewGuid().ToString("N"),
                    };
                    SocketResponse response = handler.Handle(competing.Stream, request);
                    Assert.Equal(-4, response.Code);
                    Assert.Equal(request.EventName, response.EventName);
                    Assert.Equal(request.MsgID, response.MsgID);
                    Assert.Equal(request.SerialNumber, response.SerialNumber);
                    Assert.Null(response.AfterSend);
                }
            }
            finally
            {
                ProjectWindowInstance.WindowInstance = previousWindow;
                SocketControl.Current = previousControl;
                processSingleton.SetValue(null, previousProcesses);
                resultSingleton.SetValue(null, previousResults);
                ConfigService.SetInstance(previousConfig);
            }
        });
    }

    [Fact]
    public async Task JsonVidValidationAndBusyRepliesDoNotTakeOverTheFlowConnection()
    {
        using var stationA = await LoopbackPair.OpenAsync();
        using var stationB = await LoopbackPair.OpenAsync();
        SocketControl previous = SocketControl.Current;
        SocketControl.Current = new SocketControl { Stream = stationB.Stream };
        try
        {
            int dispatches = 0;
            var handler = new MeasureVidSocket(_ =>
            {
                dispatches++;
                return Task.FromResult<(bool Busy, ObjectiveTestItem? Result)>((true, null));
            });
            var request = new SocketRequest { EventName = "MeasureVID", MsgID = "vid-002" };
            Assert.Equal(-1, handler.Handle(stationA.Stream, request).Code);
            Assert.Equal(0, dispatches);

            request.SerialNumber = "SN002";
            SocketResponse busy = handler.Handle(stationA.Stream, request);
            Assert.Equal(-4, busy.Code);
            Assert.Equal(request.MsgID, busy.MsgID);
            Assert.Equal(request.SerialNumber, busy.SerialNumber);
            Assert.Equal(1, dispatches);
            Assert.Same(stationB.Stream, SocketControl.Current.Stream);
        }
        finally { SocketControl.Current = previous; }
    }

    [Fact]
    public async Task NonExecutingRequestsReplyNormallyWithoutStealingTheAsyncResultConnection()
    {
        using var stationA = await LoopbackPair.OpenAsync();
        using var stationB = await LoopbackPair.OpenAsync();
        SocketControl previous = SocketControl.Current;
        var control = new SocketControl { Stream = stationB.Stream };
        SocketControl.Current = control;
        try
        {
            // Both requests return their ordinary errors. Neither has an asynchronous result to own.
            var request = new SocketRequest { EventName = "SetProcessEnable", SerialNumber = "A", Params = "" };
            SocketResponse first = new SetProcessEnableSocket().Handle(stationA.Stream, request);
            SocketResponse repeated = new SetProcessEnableSocket().Handle(stationA.Stream, request);
            SocketResponse group = new SwitchGroupSocket().Handle(stationA.Stream,
                new SocketRequest { EventName = "SwitchGroup", Params = "" });
            Assert.Equal(-1, first.Code);
            Assert.Equal(first.Code, repeated.Code);
            Assert.Equal("A", first.SerialNumber);
            Assert.Equal(-1, group.Code);
            Assert.Same(stationB.Stream, control.Stream);
            control.Stream.Write(Encoding.UTF8.GetBytes("B-result;"));
            Assert.Equal("B-result;", await stationB.ReadAsync("B-result;"));
        }
        finally { SocketControl.Current = previous; }
    }

    [Fact]
    public async Task AnotherStationsRequestDoesNotInvalidateTheExistingImageSwitchAcknowledgement()
    {
        using var stationA = await LoopbackPair.OpenAsync();
        using var stationB = await LoopbackPair.OpenAsync();
        SocketControl previousControl = SocketControl.Current;
        var control = new SocketControl { Stream = stationB.Stream };
        SocketControl.Current = control;
        try
        {
            var sent = new TaskCompletionSource<SocketResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            var service = new ExternalImageSwitchService(() => control.Stream, response => sent.TrySetResult(response));
            Task<ExternalImageSwitchResult> pending = service.ExecuteAsync("B", 1, 5000, 0, true, CancellationToken.None);
            SocketResponse message = await sent.Task.WaitAsync(Timeout);
            new SwitchGroupSocket().Handle(stationA.Stream, new SocketRequest { EventName = "SwitchGroup", Params = "" });
            Assert.True(service.TryComplete(stationB.Stream, Acknowledgement(message)));
            Assert.Equal(message.MsgID, (await pending.WaitAsync(Timeout)).MsgID);
        }
        finally { SocketControl.Current = previousControl; }
    }

    [Fact]
    public async Task DisconnectedImageSwitchCanBeExecutedAgainWithoutAStuckPendingRequest()
    {
        using var original = new MemoryStream();
        using var reconnected = new MemoryStream();
        Stream active = original;
        bool disconnect = true;
        ExternalImageSwitchService service = null!;
        service = new ExternalImageSwitchService(() => active, message =>
        {
            if (disconnect) { original.Dispose(); active = reconnected; }
            else Assert.True(service.TryComplete(active, Acknowledgement(message)));
        });
        await Assert.ThrowsAsync<IOException>(() => service.ExecuteAsync("B", 1, 5000, 0, true, CancellationToken.None));
        disconnect = false;
        Assert.Equal("B", (await service.ExecuteAsync("B", 1, 5000, 0, true, CancellationToken.None)).SerialNumber);
    }

    private static SocketRequest Acknowledgement(SocketResponse message) => new()
    {
        EventName = ExternalImageSwitchService.CompletionEvent, MsgID = message.MsgID, SerialNumber = message.SerialNumber
    };

    private sealed class LoopbackPair(TcpClient peer, TcpClient server) : IDisposable
    {
        internal NetworkStream Stream { get; } = server.GetStream();

        internal static async Task<LoopbackPair> OpenAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var peer = new TcpClient();
            try
            {
                await peer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port).WaitAsync(Timeout);
                return new(peer, await listener.AcceptTcpClientAsync().WaitAsync(Timeout));
            }
            catch { peer.Dispose(); throw; }
            finally { listener.Stop(); }
        }

        internal async Task<string> ReadAsync(string expected)
        {
            byte[] bytes = new byte[Encoding.UTF8.GetByteCount(expected)];
            await peer.GetStream().ReadExactlyAsync(bytes).AsTask().WaitAsync(Timeout);
            return Encoding.UTF8.GetString(bytes);
        }

        public void Dispose() { server.Dispose(); peer.Dispose(); }
    }
}
