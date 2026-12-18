using FlowEngineLib;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;
using ColorVision.SocketProtocol;
using ColorVision.UI;
using ProjectARVRPro.PluginConfig;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Blank;
using ProjectARVRPro.Services;
using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;

namespace ProjectARVRPro.Tests;

[CollectionDefinition(nameof(SocketControlTestGroup), DisableParallelization = true)]
public sealed class SocketControlTestGroup { }

[Collection(nameof(SocketControlTestGroup))]
public sealed class SocketControlTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CompletedResultPanelShowsOnlyTheRecordedTimestamp(bool passed, bool hasRecordedTime)
    {
        await WithSocketWindowAsync((window, _, _) =>
        {
            var output = new RichTextBox();
            typeof(ARVRWindow).GetField("outputText", PrivateInstance)!.SetValue(window, output);
            typeof(ARVRWindow).GetField("SNtextBox", PrivateInstance)!.SetValue(window, new TextBox());
            typeof(ProcessManager).GetField("<Processes>k__BackingField", PrivateInstance)!
                .SetValue(ProcessManager.GetInstance(), new ObservableCollection<IProcess>());

            DateTime recorded = hasRecordedTime ? new DateTime(2016, 9, 16, 12, 30, 45) : default;
            window.GenoutputText(new ProjectARVRReuslt
            {
                Model = "White51_Test", SN = "SN-HISTORY", FlowStatus = FlowStatus.Completed,
                Result = passed, CreateTime = recorded,
            });

            Paragraph heading = Assert.IsType<Paragraph>(output.Document.Blocks.FirstBlock);
            string timestamp = hasRecordedTime ? $"{recorded:yyyy/MM/dd HH:mm:ss}" : "-";
            Assert.Equal($"Model:White51_Test  SN:SN-HISTORY  {timestamp}", Assert.IsType<Run>(heading.Inlines.FirstInline).Text);
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData("_isFlowStartPending")]
    [InlineData("_isFlowLifecycleActive")]
    [InlineData("_isFlowCompletionPending")]
    [InlineData("_runAllSessionPrepared")]
    [InlineData("_isRunAllRunning")]
    [InlineData("IsSwitchRun")]
    public async Task StartingAnotherSocketTestWhileBusyPreservesTheRunningSession(string busyField)
    {
        using var running = await LoopbackPair.OpenAsync();
        using var competing = await LoopbackPair.OpenAsync();

        await WithSocketWindowAsync(async (window, config, acknowledgement) =>
        {
            var initialize = new FlowInit();
            SocketResponse accepted = initialize.Handle(running.Stream, new SocketRequest
            {
                EventName = initialize.EventName, MsgID = "start-running", SerialNumber = "SN-RUNNING",
            });
            Assert.Equal("SwitchPG", accepted.EventName);
            Assert.Equal("SN-RUNNING", accepted.SerialNumber);
            accepted.AfterSend!();
            PropertyInfo objectiveProperty = typeof(ARVRWindow).GetProperty("ObjectiveTestResult", PrivateInstance)!;
            PropertyInfo resultProperty = typeof(ARVRWindow).GetProperty("CurrentFlowResult", PrivateInstance)!;
            object? originalObjective = objectiveProperty.GetValue(window);
            var originalResult = new ProjectARVRReuslt { SN = "SN-RUNNING", BatchId = 17 };
            resultProperty.SetValue(window, originalResult);
            FieldInfo field = typeof(ARVRWindow).GetField(busyField, PrivateInstance)!;
            field.SetValue(window, true);
            Assert.False(await Task.Run(window.CanStartFromCommand));

            AssertBusy(initialize);
            AssertBusy(new FlowSocketMsgHandle());

            Assert.Same(originalObjective, objectiveProperty.GetValue(window));
            Assert.Same(originalResult, resultProperty.GetValue(window));
            Assert.Equal("SN-RUNNING", config.SN);
            Assert.Same(running.Stream, SocketControl.Current.Stream);
            Assert.True(acknowledgement.IsAwaiting(running.Stream));
            field.SetValue(window, false);
            Assert.True(await Task.Run(window.CanStartFromCommand));

            void AssertBusy(ISocketJsonHandler handler)
            {
                var request = new SocketRequest
                {
                    EventName = handler.EventName, MsgID = "start-competing", SerialNumber = "SN-COMPETING",
                    Params = Guid.NewGuid().ToString("N"),
                };
                SocketResponse response = handler.Handle(competing.Stream, request);
                AssertBusyResponse(request, response);
                Assert.Null(response.AfterSend);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacySocketStartReservesTheRequestedTemplateUntilDispatch(bool replaceWindow)
    {
        using var requester = await LoopbackPair.OpenAsync();
        using var otherStation = await LoopbackPair.OpenAsync();

        await WithSocketWindowAsync(async (window, config, _) =>
        {
            config.SN = "EXISTING-SN";
            SocketControl.Current.Stream = otherStation.Stream;
            var requested = new TemplateModel<FlowParam>("REQUESTED-" + Guid.NewGuid().ToString("N"), new FlowParam());
            var selected = new TemplateModel<FlowParam>("SELECTED-" + Guid.NewGuid().ToString("N"), new FlowParam());
            var templatePicker = new ComboBox { ItemsSource = new[] { requested, selected }, SelectedItem = selected };
            typeof(ARVRWindow).GetField("FlowTemplate", PrivateInstance)!.SetValue(window, templatePicker);
            FieldInfo flowStarting = typeof(ARVRWindow).GetField("_isFlowStartPending", PrivateInstance)!;
            templatePicker.SelectionChanged += (_, _) =>
            {
                // Observe the requested selection at dispatch, then stop the synthetic window before engine startup.
                if (ReferenceEquals(templatePicker.SelectedItem, requested))
                    flowStarting.SetValue(window, true);
            };
            TemplateFlow.Params.Add(requested);
            TemplateFlow.Params.Add(selected);
            try
            {
                var handler = new FlowSocketMsgHandle();
                var first = new SocketRequest { EventName = "  ", MsgID = "legacy-first", Params = requested.Key, SerialNumber = "IGNORED-SN" };
                var second = new SocketRequest { EventName = "  ", MsgID = "legacy-second", Params = selected.Key, SerialNumber = "OTHER-SN" };
                var wrongCase = new SocketRequest { EventName = "  ", MsgID = "legacy-wrong-key", Params = requested.Key.ToLowerInvariant() };
                Assert.Equal(-2, handler.Handle(requester.Stream, wrongCase).Code);
                SocketResponse accepted = handler.Handle(requester.Stream, first);
                SocketResponse busy = handler.Handle(otherStation.Stream, second);
                Assert.Equal(0, accepted.Code);
                Assert.Equal(first.EventName, accepted.EventName);
                Assert.Equal(first.MsgID, accepted.MsgID);
                Assert.Equal("Run " + requested.Key, accepted.Msg);
                AssertBusyResponse(second, busy);
                Assert.True(window.IsTestExecutionBusy);
                Assert.Same(selected, templatePicker.SelectedItem);
                Assert.Same(otherStation.Stream, SocketControl.Current.Stream);

                if (replaceWindow)
                    ProjectWindowInstance.WindowInstance = null!;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                Assert.Same(replaceWindow ? selected : requested, templatePicker.SelectedItem);
                Assert.Same(replaceWindow ? otherStation.Stream : requester.Stream, SocketControl.Current.Stream);
                Assert.Equal("EXISTING-SN", config.SN);
                flowStarting.SetValue(window, false);
                Assert.False(window.IsTestExecutionBusy);
            }
            finally
            {
                TemplateFlow.Params.Remove(requested);
                TemplateFlow.Params.Remove(selected);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyStartWithUnavailableConfiguredParserRejectsBeforeGraphDispatch(bool configuredOnStep)
    {
        using var requester = await LoopbackPair.OpenAsync();
        using var originalStation = await LoopbackPair.OpenAsync();

        await WithSocketWindowAsync(async (window, config, _) =>
        {
            const string unavailableType = "OptionalVendor.UnavailableInspectionParser";
            var template = new TemplateModel<FlowParam>("UNAVAILABLE-" + Guid.NewGuid().ToString("N"), new FlowParam());
            var templatePicker = new ComboBox { ItemsSource = new[] { template } };
            typeof(ARVRWindow).GetField("FlowTemplate", PrivateInstance)!.SetValue(window, templatePicker);
            FieldInfo flowStarting = typeof(ARVRWindow).GetField("_isFlowStartPending", PrivateInstance)!;
            // Keep a regression from touching actual graph startup even if it launches the template.
            templatePicker.SelectionChanged += (_, _) => flowStarting.SetValue(window, true);
            SocketControl.Current.Stream = originalStation.Stream;
            config.SN = "EXISTING-SN";

            var meta = new ProcessMeta { Name = "Inspection", FlowTemplate = template.Key, UnresolvedProcessTypeFullName = unavailableType };
            ProcessManager manager = ProcessManager.GetInstance();
            if (configuredOnStep)
            {
                manager.ProcessMetas.Add(meta);
                manager.ResultParserMetas.Add(new ProcessMeta { FlowTemplate = template.Key, Process = new BlankProcess() });
            }
            else
            {
                manager.ResultParserMetas.Add(meta);
            }

            TemplateFlow.Params.Add(template);
            try
            {
                var handler = new FlowSocketMsgHandle();
                var request = new SocketRequest { EventName = handler.EventName, MsgID = "unavailable-parser", Params = template.Key };
                SocketResponse response = handler.Handle(requester.Stream, request);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                Assert.Equal(-2, response.Code);
                Assert.Equal(request.MsgID, response.MsgID);
                Assert.Contains(unavailableType, response.Msg, StringComparison.Ordinal);
                Assert.Null(response.AfterSend);
                Assert.Null(templatePicker.SelectedItem);
                Assert.Same(originalStation.Stream, SocketControl.Current.Stream);
                Assert.Equal("EXISTING-SN", config.SN);
                Assert.False(window.IsTestExecutionBusy);
            }
            finally
            {
                TemplateFlow.Params.Remove(template);
            }
        });
    }

    [Theory]
    [InlineData("running")]
    [InlineData("prepared-switch")]
    [InlineData("sent-switch")]
    public async Task ManagementWritesCannotChangeTheActiveMeasurementPlan(string state)
    {
        using var running = await LoopbackPair.OpenAsync();
        using var configurationClient = await LoopbackPair.OpenAsync();

        await WithSocketWindowAsync((window, _, acknowledgement) =>
        {
            var manager = ProcessManager.GetInstance();
            ProcessGroup original = manager.ProcessGroups[0];
            original.Name = "Running group";
            var remainingStep = new ProcessMeta { Name = "Remaining step", IsEnabled = true };
            original.ProcessMetas.Add(remainingStep);
            var otherGroup = new ProcessGroup { Name = "Next group" };
            manager.ProcessGroups.Add(otherGroup);

            SocketResponse initial = new FlowInit().Handle(running.Stream, new SocketRequest
            {
                EventName = "ProjectARVRInit", MsgID = "start-flow", SerialNumber = "SN-A"
            });
            Assert.Equal("SwitchPG", initial.EventName);
            FieldInfo flowRunning = typeof(ARVRWindow).GetField("_isFlowLifecycleActive", PrivateInstance)!;
            if (state == "running")
            {
                acknowledgement.Clear();
                flowRunning.SetValue(window, true);
            }
            else if (state == "sent-switch")
            {
                initial.AfterSend!();
            }

            var getRequest = new SocketRequest { EventName = "GetProcessEnable", MsgID = "get-existing" };
            var setRequest = new SocketRequest
            {
                EventName = "SetProcessEnable", MsgID = "disable-remaining", Params = """{"Items":[{"Index":1,"IsEnabled":false}]}"""
            };
            var groupRequest = new SocketRequest { EventName = "SwitchGroup", MsgID = "switch-group", Params = otherGroup.Name };
            var set = new SetProcessEnableSocket();
            var switchGroup = new SwitchGroupSocket();

            AssertBusyResponse(setRequest, set.Handle(configurationClient.Stream, setRequest));
            AssertBusyResponse(groupRequest, switchGroup.Handle(configurationClient.Stream, groupRequest));
            SocketResponse query = new GetProcessEnableSocket().Handle(configurationClient.Stream, getRequest);
            Assert.Equal(0, query.Code);
            var queryData = Assert.IsType<ProcessEnableData>((object?)query.Data);
            Assert.Equal(original.Name, queryData.ActiveGroupName);
            Assert.True(queryData.Items[1].IsEnabled);
            Assert.Same(original, manager.ActiveGroup);
            Assert.True(remainingStep.IsEnabled);
            Assert.Same(running.Stream, SocketControl.Current.Stream);

            flowRunning.SetValue(window, false);
            if (state != "running")
                running.Stream.Dispose();

            Assert.Equal(0, set.Handle(configurationClient.Stream, setRequest).Code);
            Assert.False(remainingStep.IsEnabled);
            Assert.Equal(0, switchGroup.Handle(configurationClient.Stream, groupRequest).Code);
            Assert.Same(otherGroup, manager.ActiveGroup);
            return Task.CompletedTask;
        });
    }

    internal static Task WithSocketWindowAsync(Func<ARVRWindow, ProjectARVRProConfig, SwitchPgAcknowledgement, Task> action) =>
        ArvrDrawingOverlayCompatibilityTests.RunAsyncOnStaThread(async () =>
        {
            const BindingFlags privateStatic = BindingFlags.Static | BindingFlags.NonPublic;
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
            typeof(ProcessManager).GetField("<ProcessGroups>k__BackingField", PrivateInstance)!.SetValue(processManager,
                new ObservableCollection<ProcessGroup> { new() { ProcessMetas = [new ProcessMeta { IsEnabled = true }] } });
            typeof(ProcessManager).GetField("<ResultParserMetas>k__BackingField", PrivateInstance)!.SetValue(processManager,
                new ObservableCollection<ProcessMeta>());
            typeof(ProcessManager).GetField("_suppressPersistence", PrivateInstance)!.SetValue(processManager, true);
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
                typeof(ARVRWindow).GetField("<BatchFinalization>k__BackingField", PrivateInstance)!.SetValue(window, new FlowBatchFinalization());
                var acknowledgement = new SwitchPgAcknowledgement();
                typeof(ARVRWindow).GetField("_switchPgAcknowledgement", PrivateInstance)!.SetValue(window, acknowledgement);
                ProjectWindowInstance.WindowInstance = window;
                await action(window, config, acknowledgement);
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

    private static void AssertBusyResponse(SocketRequest request, SocketResponse response)
    {
        Assert.Equal(-4, response.Code);
        Assert.Equal(request.EventName, response.EventName);
        Assert.Equal(request.MsgID, response.MsgID);
        Assert.Equal(request.SerialNumber, response.SerialNumber);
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
