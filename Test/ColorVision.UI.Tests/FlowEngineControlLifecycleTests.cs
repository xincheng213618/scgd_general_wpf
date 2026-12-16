#pragma warning disable CA1707,CA1861
using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.Start;
using SqlSugar;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public class FlowEngineControlLifecycleTests
{
    [Fact]
    public void UnsafeSerialNumberUsesOneIdentityForStartLookupAndStop()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var control = new InspectableFlowEngineControl(editor, false, new FlowNodeManager());
            var start = CreateConnectedStart(editor, "SafeSN");

            var run = control.StartAsync("SafeSN", "P5QD0L??GLJ002Q").GetAwaiter().GetResult();
            Assert.True(run.Started);
            CVStartCFC action = Assert.IsType<CVStartCFC>(start.GetCFC("P5QD0L__GLJ002Q"));
            Assert.Equal("P5QD0L__GLJ002Q", action.SerialNumber);
            Assert.Same(action, start.GetCFC("P5QD0L??GLJ002Q"));

            control.Stop();
            var result = AwaitResult(run);
            Assert.Equal(FlowStatus.Canceled, result.Status);
            Assert.Equal(action.SerialNumber, result.SerialNumber);
            Assert.Same(action.TerminalResult, result);

            Assert.False(start.Running);
            Assert.False(control.IsRunning);
        });
    }

    [Fact]
    public void LocalStartNodeDoesNotRequireConnectionReady()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var nodeManager = new FlowNodeManager();
            using var control = new InspectableFlowEngineControl(editor, false, nodeManager);
            var start = CreateConnectedStart(editor, "Local");
            Assert.False(start.Ready);

            Assert.True(control.EnsureStartNodeReadyAsync("Local", TimeSpan.FromMilliseconds(100)).GetAwaiter().GetResult());
            Assert.True(control.StartAsync("Local", "SN-Local").GetAwaiter().GetResult().Started);
            Assert.True(start.Running);
        });
    }

    [Fact]
    public void ConnectionStartNodeIsTargetedAndCannotStartUntilReady()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var nodeManager = new FlowNodeManager();
            using var control = new InspectableFlowEngineControl(editor, false, nodeManager);
            var first = CreateStartNode("First");
            var selected = CreateStartNode("Selected");
            var sink = new StartSinkNode();
            sink.Create();
            first.RequiresReady = true;
            first.EnsureReadyHandler = _ => Task.FromResult(false);
            selected.RequiresReady = true;
            selected.EnsureReadyHandler = _ => Task.FromResult(true);
            editor.Nodes.Add(first);
            editor.Nodes.Add(selected);
            editor.Nodes.Add(sink);
            Assert.Equal(ConnectionStatus.Connected, selected.m_op_start.ConnectOption(sink.Input));

            var rejected = control.StartAsync("Selected", "SN-BeforeReady").GetAwaiter().GetResult();
            Assert.False(rejected.Started);
            Assert.Equal(FlowStatus.Failed, AwaitResult(rejected).Status);
            Assert.False(selected.Running);
            Assert.Equal(1, selected.EnsureReadyCallCount);

            selected.EnsureReadyHandler = _ =>
            {
                selected.Ready = true;
                return Task.FromResult(true);
            };
            Assert.True(control.StartAsync("Selected", "SN-Ready").GetAwaiter().GetResult().Started);
            Assert.Equal(0, first.EnsureReadyCallCount);
            Assert.Equal(2, selected.EnsureReadyCallCount);
            Assert.True(selected.Running);
        });
    }

    [Fact]
    public void AsyncReadinessUsesTheSelectedStartNode()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var nodeManager = new FlowNodeManager();
            using var engineControl = new InspectableFlowEngineControl(editor, false, nodeManager);
            var first = CreateStartNode("First");
            var selected = CreateStartNode("Selected");
            first.RequiresReady = true;
            first.EnsureReadyHandler = _ => Task.FromResult(true);
            selected.RequiresReady = true;
            selected.EnsureReadyHandler = _ => Task.FromResult(false);
            editor.Nodes.Add(first);
            editor.Nodes.Add(selected);

            bool started = engineControl.StartAsync("Selected", "SN-Selected").GetAwaiter().GetResult().Started;

            Assert.False(started);
            Assert.Equal(0, first.EnsureReadyCallCount);
            Assert.Equal(1, selected.EnsureReadyCallCount);
            Assert.False(first.Running);
            Assert.False(selected.Running);
            Assert.False(engineControl.IsRunning);
        });
    }

    [Fact]
    public void MeasurementBatchIsAvailableAtFirstDispatchAndIsolatedAcrossRunsWithTheSameCode()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var engineControl = new InspectableFlowEngineControl(editor, false, new FlowNodeManager());
            var start = CreateStartNode("Batch");
            var sink = new StartSinkNode();
            sink.Create();
            editor.Nodes.Add(start);
            editor.Nodes.Add(sink);
            Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(sink.Input));
            var endpoint = new MySqlConnectedEndpoint(_ => true, () => new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = "Data Source=:memory:",
                DbType = DbType.Sqlite,
            }));
            using var db = endpoint.CreateDbClient();
            string connectionString = db.CurrentConnectionConfig.ConnectionString;
            List<int?> dispatchedBatchIds = [];
            sink.Input.DataTransfer += (_, args) =>
            {
                if (args.TargetOption.Data is CVStartCFC { IsRunning: true } action)
                    dispatchedBatchIds.Add(FlowMeasurementBatch.ResolveId(new CVStartCFC(action), endpoint, _ => null));
            };

            FlowEngineRun Start(int? id)
            {
                var batch = id.HasValue ? new MeasureBatchModel
                {
                    Id = id.Value,
                    Code = "SN_1",
                    DatabaseEndpoint = endpoint,
                    FlowStartReceipt = new FlowMeasurementBatch("SN_1", id.Value, connectionString, Stopwatch.GetTimestamp(), endpoint)
                } : null;
                return engineControl.StartMeasurementAsync(start.NodeName, "SN?1", batch).GetAwaiter().GetResult();
            }

            void Stop(FlowEngineRun run)
            {
                Assert.True(run.Started);
                engineControl.Stop();
                Assert.Equal(FlowStatus.Canceled, run.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
            }

            var first = Start(41);
            Assert.False(Start(42).Started);
            Stop(first);
            Stop(Start(43));
            Stop(Start(null));
            engineControl.PersistResults = false;
            Stop(Start(44));

            Assert.Equal(new int?[] { 41, 43, null, null }, dispatchedBatchIds);
        });
    }

    [Fact]
    public void PersistedBatchReceiptKeepsItsDatabaseWhenReconnectPrecedesStart()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-flow-batch-start-");
        try
        {
            StaTest.Run(() =>
            {
                MySqlConnectedEndpoint? current = null;
                MySqlConnectedEndpoint MakeEndpoint(string file) => new(endpoint => ReferenceEquals(endpoint, current),
                    () => new SqlSugarClient(new ConnectionConfig
                    {
                        ConnectionString = $"Data Source={Path.Combine(directory.FullName, file)};Pooling=False",
                        DbType = DbType.Sqlite, InitKeyType = InitKeyType.Attribute, IsAutoCloseConnection = true,
                    }));
                var original = MakeEndpoint("original.db");
                var replacement = MakeEndpoint("replacement.db");
                using var originalDb = original.CreateDbClient();
                using var replacementDb = replacement.CreateDbClient();
                originalDb.CodeFirst.InitTables<MeasureBatchModel>();
                replacementDb.CodeFirst.InitTables<MeasureBatchModel>();

                current = original;
                var batch = new MeasureBatchModel { Code = "SN_1", Name = "original" };
                Func<SqlSugarClient> createOriginalClient = FlowMeasurementBatch.InsertForFlow(batch, original);
                var other = new MeasureBatchModel { Code = batch.Code, Name = "replacement" };
                other.Id = replacementDb.Insertable(other).ExecuteReturnIdentity();
                Assert.Equal(batch.Id, other.Id);
                current = replacement;
                Assert.False(original.IsCurrent);
                using (var client = createOriginalClient())
                    Assert.Equal("original", Assert.Single(client.Queryable<MeasureBatchModel>().ToList()).Name);

                using var editor = new STNodeEditor();
                using var engineControl = new InspectableFlowEngineControl(editor, false, new FlowNodeManager());
                var start = CreateStartNode("Batch");
                var sink = new StartSinkNode();
                sink.Create();
                editor.Nodes.Add(start);
                editor.Nodes.Add(sink);
                Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(sink.Input));
                List<(MySqlConnectedEndpoint? Endpoint, int? OriginalId, int? ReplacementId)> dispatched = [];
                sink.Input.DataTransfer += (_, args) =>
                {
                    if (args.TargetOption.Data is not CVStartCFC { IsRunning: true } action) return;
                    FlowMeasurementBatch.TryGetBoundEndpoint(action, out MySqlConnectedEndpoint? endpoint);
                    dispatched.Add((endpoint, FlowMeasurementBatch.ResolveId(action, original, _ => null),
                        FlowMeasurementBatch.ResolveId(action, replacement, _ => other.Id)));
                };

                var run = engineControl.StartMeasurementAsync(start.NodeName, "SN?1", batch).GetAwaiter().GetResult();
                Assert.True(run.Started);
                var first = Assert.Single(dispatched);
                Assert.Same(original, first.Endpoint);
                Assert.Equal(batch.Id, first.OriginalId);
                Assert.Null(first.ReplacementId);
                engineControl.Stop();
                Assert.Equal(FlowStatus.Canceled, run.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);

                Assert.Throws<InvalidOperationException>(() => engineControl.StartMeasurementAsync(start.NodeName, "SN?1", other).GetAwaiter().GetResult());
                Assert.Throws<InvalidOperationException>(() => engineControl.StartMeasurementAsync(start.NodeName, "different", batch).GetAwaiter().GetResult());
                Assert.False(engineControl.IsRunning);
                Assert.Single(dispatched);
            });
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    [Fact]
    public void StartReadinessWaitHasABoundedTimeout()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var nodeManager = new FlowNodeManager();
            using var control = new InspectableFlowEngineControl(editor, false, nodeManager);
            var start = CreateStartNode("MQTT");
            start.RequiresReady = true;
            start.EnsureReadyHandler = async cancellationToken =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return true;
            };
            editor.Nodes.Add(start);

            Stopwatch stopwatch = Stopwatch.StartNew();
            bool ready = control.EnsureStartNodeReadyAsync("MQTT", TimeSpan.FromMilliseconds(100)).GetAwaiter().GetResult();

            Assert.False(ready);
            Assert.InRange(stopwatch.ElapsedMilliseconds, 50, 2_000);
        });
    }

    [Fact]
    public void ReadinessSuccessAfterItsDeadlineDoesNotStartTheFlow()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var control = new InspectableFlowEngineControl(editor, false, new FlowNodeManager());
            var start = CreateStartNode("Late");
            var sink = new StartSinkNode();
            sink.Create();
            var deadlineReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reportReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            start.RequiresReady = true;
            start.EnsureReadyHandler = async token =>
            {
                using var registration = token.Register(() => deadlineReached.TrySetResult());
                return await reportReady.Task.ConfigureAwait(false);
            };
            editor.Nodes.Add(start);
            editor.Nodes.Add(sink);
            Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(sink.Input));

            TimeSpan testWait = TimeSpan.FromSeconds(5);
            Task<bool> readiness = control.EnsureStartNodeReadyAsync("Late", TimeSpan.FromMilliseconds(100));
            try
            {
                deadlineReached.Task.WaitAsync(testWait).GetAwaiter().GetResult();
                start.Ready = true;
            }
            finally
            {
                reportReady.TrySetResult(true);
            }

            bool ready = readiness.WaitAsync(testWait).GetAwaiter().GetResult();
            bool started = ready && control.StartAsync("Late", "SN-Late").GetAwaiter().GetResult().Started;
            Assert.False(ready);
            Assert.False(started);
            Assert.False(start.Running);
            Assert.False(control.IsRunning);
        });
    }

    [Fact]
    public void AttachIsIdempotentAndOnlyRegisteredStartNodesCanRun()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            editor.EnableHistory = true;
            var nodeManager = new FlowNodeManager();
            using var control = new InspectableFlowEngineControl(false, nodeManager);
            var startNode = CreateStartNode("Start-A");
            var sink = new StartSinkNode();
            sink.Create();
            editor.Nodes.Add(startNode);
            editor.Nodes.Add(sink);
            Assert.Equal(ConnectionStatus.Connected, startNode.m_op_start.ConnectOption(sink.Input));

            control.AttachNodeEditor(editor);
            control.AttachNodeEditor(editor);

            Assert.Equal(new[] { "Start-A" }, control.GetStartNodeNames());
            var first = control.StartAsync(startNode.NodeName, "SN-1").GetAwaiter().GetResult();
            Assert.True(first.Started);
            var old = Assert.IsType<CVStartCFC>(startNode.GetCFC("SN-1"));
            editor.Nodes.Remove(startNode);

            Assert.Equal(FlowStatus.Canceled, AwaitResult(first).Status);
            Assert.Empty(control.GetStartNodeNames());
            Assert.False(control.StartAsync(startNode.NodeName, "SN-2").GetAwaiter().GetResult().Started);

            editor.Nodes.Add(startNode);
            Assert.Equal(ConnectionStatus.Connected, startNode.m_op_start.ConnectOption(sink.Input));
            Assert.Equal(new[] { "Start-A" }, control.GetStartNodeNames());
            var next = control.StartAsync(startNode.NodeName, "SN-1").GetAwaiter().GetResult();
            Assert.True(next.Started);
            Assert.False(old.TryFinish());
            Assert.False(next.Completion.IsCompleted);
            Assert.True(startNode.GetCFC("SN-1").TryFinish());
            Assert.Equal(FlowStatus.Completed, AwaitResult(next).Status);

            control.DetachNodeEditor();
            Assert.Empty(control.GetStartNodeNames());
            Assert.False(control.StartAsync(startNode.NodeName, "SN-4").GetAwaiter().GetResult().Started);
            Assert.Equal(2, editor.Nodes.Count);
        });
    }

    [Fact]
    public void RemovingServerNodeConvergesServicesAndOnlyItsDeviceRegistration()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            editor.EnableHistory = true;
            var nodeManager = new FlowNodeManager();
            using var control = new InspectableFlowEngineControl(editor, false, nodeManager);
            var serverA = CreateServerNode("Service.Test", "S01", "D01");
            var serverB = CreateServerNode("Service.Test", "S02", "D02");
            editor.Nodes.Add(serverA);
            editor.Nodes.Add(serverB);

            Assert.Equal(new[] { "S01", "S02" }, control.GetServiceCodes("Service.Test"));

            UpdateDevices(nodeManager, ("Service.Test", "S01", "D01", "token-a1"), ("Service.Test", "S02", "D02", "token-b1"));
            Assert.Equal("token-a1", serverA.Token);
            Assert.Equal("token-b1", serverB.Token);

            editor.Nodes.Remove(serverA);

            Assert.Equal(new[] { "S02" }, control.GetServiceCodes("Service.Test"));
            serverA.Token = "removed";
            serverB.Token = "before-second-update";
            UpdateDevices(nodeManager, ("Service.Test", "S01", "D01", "token-a2"), ("Service.Test", "S02", "D02", "token-b2"));

            Assert.Equal("removed", serverA.Token);
            Assert.Equal("token-b2", serverB.Token);

            control.FlowClear();
            control.FlowClear();
            serverB.Token = "cleared";
            UpdateDevices(nodeManager, ("Service.Test", "S02", "D02", "token-b3"));

            Assert.Equal("cleared", serverB.Token);
            Assert.False(editor.CanUndo);
            Assert.False(editor.CanRedo);
            Assert.Empty(control.GetServiceCodes("Service.Test"));
            Assert.Empty(control.GetStartNodeNames());
            Assert.Equal(0, editor.Nodes.Count);
        });
    }

    [Fact]
    public void TokenRefreshUsesOneRegistrationSnapshotAcrossCallbacks() => StaTest.Run(() =>
    {
        var manager = new FlowNodeManager();
        var trigger = CreateServerNode("Service.Test", "S01", "D01");
        var departing = CreateServerNode("Service.Test", "S01", "D01");
        var arriving = CreateServerNode("Service.Test", "S01", "D01");
        var departingRegistration = new DeviceNode(departing);
        var arrivingRegistration = new DeviceNode(arriving);
        manager.AddDevice(new DeviceNode(trigger));
        manager.AddDevice(departingRegistration);
        UpdateDevices(manager, ("Service.Test", "S01", "D01", "warm"));

        trigger.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(trigger.Token) || trigger.Token != "before-change") return;
            Task.Run(() =>
            {
                Assert.True(manager.RemoveDevice(departingRegistration));
                manager.AddDevice(arrivingRegistration);
            }).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        };

        UpdateDevices(manager, ("Service.Test", "S01", "D01", "before-change"));
        Assert.Equal("before-change", departing.Token);
        Assert.NotEqual("before-change", arriving.Token);

        UpdateDevices(manager, ("Service.Test", "S01", "D01", "after-change"));
        Assert.Equal("before-change", departing.Token);
        Assert.Equal("after-change", trigger.Token);
        Assert.Equal("after-change", arriving.Token);

        manager.ClearDevice();
        UpdateDevices(manager, ("Service.Test", "S01", "D01", "cleared"));
        Assert.Equal("after-change", trigger.Token);
        Assert.Equal("after-change", arriving.Token);
    });

    [Fact]
    public void RemovingResolvedAnonymousServerRemovesItsOriginalRegistration()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            editor.EnableHistory = true;
            var nodeManager = new FlowNodeManager();
            using var control = new InspectableFlowEngineControl(editor, false, nodeManager);
            var server = CreateServerNode("Service.Test", string.Empty, string.Empty);
            editor.Nodes.Add(server);

            UpdateDevices(nodeManager, ("Service.Test", "S01", "D01", "resolved"));

            Assert.Equal("S01", server.NodeName);
            Assert.Equal("D01", server.DeviceCode);
            Assert.Equal("resolved", server.Token);

            editor.Nodes.Remove(server);
            server.Token = "removed";
            UpdateDevices(nodeManager, ("Service.Test", "S01", "D01", "stale"));

            Assert.Equal("removed", server.Token);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedDeviceRemovalKeepsCompletedMembershipChangesVisible(bool removeBatch) => StaTest.Run(() =>
    {
        var manager = new FlowNodeManager();
        var departing = CreateServerNode("Service.Test", "S01", "D01");
        var retained = CreateServerNode("Service.Test", "S01", "D02");
        var departingRegistration = new DeviceNode(departing);
        var failure = new InvalidOperationException("Device equality failed.");
        manager.AddDevice(departingRegistration);
        manager.AddDevice(new InspectingDeviceRegistration(retained, () =>
        {
            Refresh("during-removal");
            Assert.Equal("warm", departing.Token);
            Assert.Equal("during-removal", retained.Token);
            throw failure;
        }));
        Refresh("warm");

        Action remove = removeBatch
            ? () => manager.RemoveDevices([departingRegistration, new DeviceNode("absent", "Service.Test")])
            : () => manager.RemoveDevice(departingRegistration);
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(remove));

        Refresh("after-removal");
        Assert.Equal("warm", departing.Token);
        Assert.Equal("after-removal", retained.Token);

        void Refresh(string token) => UpdateDevices(manager,
            ("Service.Test", "S01", "D01", token), ("Service.Test", "S01", "D02", token));
    });

    private sealed class InspectingDeviceRegistration(CVBaseServerNode node, Action onCompare) : DeviceNode(node)
    {
        public override bool Equals(object? other)
        {
            onCompare();
            return base.Equals(other);
        }

        public override int GetHashCode()
        {
            onCompare();
            return base.GetHashCode();
        }
    }

    [Fact]
    public void RemovingRunningStartAllowsRemainingStartToRun()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var nodeManager = new FlowNodeManager();
            using var control = new InspectableFlowEngineControl(editor, false, nodeManager);
            var startA = CreateStartNode("Start-A");
            var startB = CreateStartNode("Start-B");
            var sink = new StartSinkNode();
            sink.Create();
            editor.Nodes.Add(startA);
            editor.Nodes.Add(startB);
            editor.Nodes.Add(sink);
            Assert.Equal(ConnectionStatus.Connected, startA.m_op_start.ConnectOption(sink.Input));
            Assert.Equal(ConnectionStatus.Connected, startB.m_op_start.ConnectOption(sink.Input));

            var first = control.StartAsync("Start-A", "SN-A1").GetAwaiter().GetResult();
            Assert.True(first.Started);
            var active = Assert.IsType<CVStartCFC>(startA.GetCFC("SN-A1"));
            Assert.True(control.IsRunning);

            editor.Nodes.Remove(startA);

            Assert.Equal(FlowStatus.Canceled, AwaitResult(first).Status);
            Assert.False(control.IsRunning);
            Assert.False(startA.Running);
            Assert.True(active.RuntimeResources.IsDisposed);
            Assert.True(control.StartAsync("Start-B", "SN-B").GetAwaiter().GetResult().Started);
            Assert.True(control.IsRunning);
            Assert.True(startB.Running);
        });
    }

    [Theory]
    [InlineData("SN_1")]
    [InlineData("SN-2")]
    public void ASecondStartCannotReplaceTheCurrentActionAndCanRetryAfterStop(string requestedSerial)
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var start = CreateConnectedStart(editor);
            var active = Assert.IsType<CVStartCFC>(start.TryStartRun("SN?1"));

            Assert.Null(start.TryStartRun(requestedSerial));
            Assert.Same(active, start.GetCFC("SN_1"));
            Assert.Null(start.GetCFC("SN-2"));
            Assert.False(active.Completion.IsCompleted);
            Assert.False(active.RuntimeResources.IsDisposed);

            start.DispatchCommand(ActionTypeEnum.Stop, "SN?1");
            Assert.Equal(FlowStatus.Canceled, active.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
            Assert.True(active.RuntimeResources.IsDisposed);
            var retry = Assert.IsType<CVStartCFC>(start.TryStartRun(requestedSerial));
            Assert.NotEqual(active.RuntimeResources.ExecutionId, retry.RuntimeResources.ExecutionId);
            Assert.True(retry.TryFinish());
        });
    }

    [Fact]
    public void AttachingEditorWithRunningStartPreservesSingleRunGate()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var nodeManager = new FlowNodeManager();
            var runningStart = CreateConnectedStart(editor, "Running");
            var waitingStart = CreateConnectedStart(editor, "Waiting");
            var active = Assert.IsType<CVStartCFC>(runningStart.TryStartRun("SN-Running"));
            using var control = new InspectableFlowEngineControl(false, nodeManager);

            control.AttachNodeEditor(editor);
            Assert.False(control.StartAsync("Waiting", "SN-Waiting").GetAwaiter().GetResult().Started);

            Assert.True(control.IsRunning);
            Assert.False(waitingStart.Running);
            runningStart.DispatchCommand(ActionTypeEnum.Stop, "SN-Running");
            Assert.Equal(FlowStatus.Canceled, active.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
            Assert.True(control.StartAsync("Waiting", "SN-Waiting").GetAwaiter().GetResult().Started);
        });
    }

    [Fact]
    public void EditorHistoryChangeInvalidatesLoadedCanvasCache()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            editor.EnableHistory = true;
            var nodeManager = new FlowNodeManager();
            using var control = new InspectableFlowEngineControl(editor, false, nodeManager);
            var start = CreateStartNode("Start");
            editor.Nodes.Add(start);
            control.SeedLoadedCanvasCache();

            start.Left += 10;

            Assert.Equal(0, control.LoadedCanvasCount);
        });
    }

    [Fact]
    public void UndoReAddKeepsAutoGeneratedStartName()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            editor.EnableHistory = true;
            var nodeManager = new FlowNodeManager();
            using var control = new InspectableFlowEngineControl(editor, true, nodeManager);
            var start = CreateStartNode("Original");
            editor.Nodes.Add(start);
            string generatedName = start.NodeName;
            Assert.NotEqual("Original", generatedName);
            editor.Nodes.Remove(start);

            editor.Undo();

            Assert.Equal(1, editor.Nodes.Count);
            Assert.Same(start, editor.Nodes[0]);
            Assert.Equal(generatedName, start.NodeName);
            Assert.Equal(new[] { generatedName }, control.GetStartNodeNames());
        });
    }

    [Fact]
    public void SwitchingAndDisposingControlDoNotMutateHostEditors()
    {
        StaTest.Run(() =>
        {
            using var firstEditor = new STNodeEditor();
            using var secondEditor = new STNodeEditor();
            var nodeManager = new FlowNodeManager();
            var firstStart = CreateStartNode("First");
            var secondStart = CreateStartNode("Second");
            var secondServer = CreateServerNode("Service.Test", "S01", "D01");
            firstEditor.Nodes.Add(firstStart);
            secondEditor.Nodes.Add(secondStart);
            secondEditor.Nodes.Add(secondServer);
            var control = new InspectableFlowEngineControl(false, nodeManager);

            control.FlowClear();
            control.AttachNodeEditor(firstEditor);
            Assert.Equal(new[] { "First" }, control.GetStartNodeNames());

            control.DetachNodeEditor(secondEditor);
            Assert.Equal(new[] { "First" }, control.GetStartNodeNames());

            control.AttachNodeEditor(secondEditor);
            Assert.Equal(new[] { "Second" }, control.GetStartNodeNames());
            Assert.Equal(1, firstEditor.Nodes.Count);
            Assert.Equal(2, secondEditor.Nodes.Count);

            firstEditor.Nodes.Add(CreateStartNode("Ignored"));
            Assert.Equal(new[] { "Second" }, control.GetStartNodeNames());

            control.Dispose();
            control.Dispose();
            secondServer.Token = "disposed";
            UpdateDevices(nodeManager, ("Service.Test", "S01", "D01", "stale"));

            Assert.Empty(control.GetStartNodeNames());
            Assert.Equal("disposed", secondServer.Token);
            Assert.Equal(2, secondEditor.Nodes.Count);
            Assert.Throws<ObjectDisposedException>(() => control.AttachNodeEditor(firstEditor));
        });
    }

    [Fact]
    public void StopConvergesStartAndControlRunningStateAcrossRegistryRebuild()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var nodeManager = new FlowNodeManager();
            using var control = new InspectableFlowEngineControl(editor, false, nodeManager);
            var start = CreateConnectedStart(editor);

            var run = control.StartAsync("Start", "SN-1").GetAwaiter().GetResult();
            Assert.True(run.Started);
            Assert.True(start.Running);
            Assert.True(control.IsRunning);

            control.Stop();
            Assert.Equal(FlowStatus.Canceled, AwaitResult(run).Status);
            Assert.False(start.Running);
            Assert.False(control.IsRunning);

            var otherStart = CreateStartNode("Other");
            editor.Nodes.Add(otherStart);
            editor.Nodes.Remove(otherStart);

            Assert.False(control.IsRunning);
            Assert.True(control.StartAsync("Start", "SN-2").GetAwaiter().GetResult().Started);
            Assert.True(start.Running);
            Assert.True(control.IsRunning);
        });
    }

    [Fact]
    public void StoppingAnActiveFlowReleasesResourcesAndRejectsLateCompletionAfterSameSerialRestart()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var control = new InspectableFlowEngineControl(editor, false, new FlowNodeManager());
            var start = CreateConnectedStart(editor);
            const string serialNumber = "SN-REUSED";

            var firstRun = control.StartAsync(start.NodeName, serialNumber).GetAwaiter().GetResult();
            Assert.True(firstRun.Started);
            CVStartCFC first = Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber));
            var lateBranch = new CVStartCFC(first);
            var resource = new DisposableProbe();
            first.RuntimeResources.Set("resource", resource);

            control.Stop();
            var canceled = AwaitResult(firstRun);

            Assert.True(first.RuntimeResources.StopToken.IsCancellationRequested);
            Assert.True(resource.IsDisposed);
            Assert.Equal(FlowStatus.Canceled, canceled.Status);
            Assert.Same(first.TerminalResult, canceled);
            Assert.False(control.IsRunning);
            var retry = control.StartAsync(start.NodeName, serialNumber).GetAwaiter().GetResult();
            Assert.True(retry.Started);
            CVStartCFC next = Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber));

            Assert.False(lateBranch.TryFinish());
            Assert.Same(canceled, lateBranch.TerminalResult);
            Assert.Same(next, start.GetCFC(serialNumber));
            Assert.True(control.IsRunning);
            Assert.False(retry.Completion.IsCompleted);
            Assert.True(next.TryFinish());
            var completed = AwaitResult(retry);
            Assert.Equal(FlowStatus.Completed, completed.Status);
            Assert.Same(next.TerminalResult, completed);
            Assert.NotEqual(canceled.ExecutionId, completed.ExecutionId);
            Assert.False(control.IsRunning);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResourceCleanupFailuresStillReleaseOtherResourcesAndPublishTheRunOutcome(bool stop)
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var control = new InspectableFlowEngineControl(editor, false, new FlowNodeManager());
            var start = CreateConnectedStart(editor);
            const string serialNumber = "SN-CLEANUP";
            var run = control.StartAsync(start.NodeName, serialNumber).GetAwaiter().GetResult();
            Assert.True(run.Started);
            CVStartCFC action = Assert.IsType<CVStartCFC>(start.GetCFC(serialNumber));
            var first = new ThrowingDisposableProbe();
            var second = new ThrowingDisposableProbe();
            action.RuntimeResources.Set("first", first);
            action.RuntimeResources.Set("second", second);

            if (stop)
                control.Stop();
            else
                Assert.True(action.TryFinish());

            var result = AwaitResult(run);
            Assert.Equal(1, first.DisposeCount);
            Assert.Equal(1, second.DisposeCount);
            Assert.True(action.RuntimeResources.StopToken.IsCancellationRequested);
            Assert.Same(action.TerminalResult, result);
            Assert.Equal(stop ? FlowStatus.Canceled : FlowStatus.Completed, result.Status);
            Assert.False(start.Running);
            Assert.False(control.IsRunning);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancelingOneWaiterCannotSuppressCompletionOrBlockTheNextRun(bool stop)
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var control = new InspectableFlowEngineControl(false, new FlowNodeManager());
            var start = CreateConnectedStart(editor);
            control.AttachNodeEditor(editor);
            const string serial = "SN-OBSERVER";
            var run = control.StartAsync(start.NodeName, serial).GetAwaiter().GetResult();
            Assert.True(run.Started);
            CVStartCFC action = Assert.IsType<CVStartCFC>(start.GetCFC(serial));
            using var observer = new CancellationTokenSource();
            var wait = action.Completion.WaitAsync(observer.Token);
            observer.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => wait.GetAwaiter().GetResult());
            Assert.False(action.Completion.IsCompleted);
            Assert.False(run.Completion.IsCompleted);
            Assert.True(control.IsRunning);

            if (stop)
                control.Stop();
            else
                Assert.True(action.TryFinish());

            var result = AwaitResult(run);
            Assert.Same(action.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(), result);
            Assert.Equal(stop ? FlowStatus.Canceled : FlowStatus.Completed, result.Status);
            Assert.Equal(serial, result.SerialNumber);
            Assert.False(control.IsRunning);
            var next = control.StartAsync(start.NodeName, serial).GetAwaiter().GetResult();
            Assert.True(next.Started);
            Assert.False(next.Completion.IsCompleted);
        });
    }

    [Fact]
    public void StartWithoutConnectedOutputDoesNotRemainRunning()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var nodeManager = new FlowNodeManager();
            using var control = new InspectableFlowEngineControl(editor, false, nodeManager);
            var start = CreateStartNode("Start");
            editor.Nodes.Add(start);

            var rejected = control.StartAsync(start.NodeName, "SN-1").GetAwaiter().GetResult();
            Assert.False(rejected.Started);
            Assert.Equal(FlowStatus.Failed, AwaitResult(rejected).Status);
            Assert.False(control.StartAsync(start.NodeName, "SN-2").GetAwaiter().GetResult().Started);

            Assert.False(start.Running);
            Assert.False(control.IsRunning);
        });
    }

    [Fact]
    public void RemovingRunningStartCancelsItsActionAndDisposesRuntimeResources()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var nodeManager = new FlowNodeManager();
            using var control = new InspectableFlowEngineControl(editor, false, nodeManager);
            var start = CreateConnectedStart(editor);
            var action = Assert.IsType<CVStartCFC>(start.TryStartRun("SN-1"));
            var resource = new DisposableProbe();
            action.RuntimeResources.Set("probe", resource);

            editor.Nodes.Remove(start);

            Assert.Equal(FlowStatus.Canceled, action.FlowStatus);
            Assert.Equal(FlowStatus.Canceled, action.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
            Assert.True(action.RuntimeResources.IsDisposed);
            Assert.True(resource.IsDisposed);
            Assert.False(start.Running);
            Assert.False(control.IsRunning);
        });
    }

    [Fact]
    public void StartRenameAndUndoRebuildStartRegistry()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            editor.EnableHistory = true;
            var nodeManager = new FlowNodeManager();
            using var control = new InspectableFlowEngineControl(editor, false, nodeManager);
            var start = CreateStartNode("Before");
            editor.Nodes.Add(start);
            editor.ClearHistory();

            start.NodeName = "After";

            Assert.Equal(new[] { "After" }, control.GetStartNodeNames());
            editor.Undo();
            Assert.Equal("Before", start.NodeName);
            Assert.Equal(new[] { "Before" }, control.GetStartNodeNames());
        });
    }

    [Fact]
    public void ServerIdentityChangesReindexServicesAndDeviceRegistration()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            editor.EnableHistory = true;
            var nodeManager = new FlowNodeManager();
            using var control = new InspectableFlowEngineControl(editor, false, nodeManager);
            var server = CreateServerNode("Service.Old", "S01", "D01");
            editor.Nodes.Add(server);
            editor.ClearHistory();

            server.NodeType = "Service.New";
            server.NodeName = "S02";
            server.DeviceCode = "D02";

            Assert.Empty(control.GetServiceCodes("Service.Old"));
            Assert.Equal(new[] { "S02" }, control.GetServiceCodes("Service.New"));
            server.Token = "unchanged";
            UpdateDevices(nodeManager, ("Service.Old", "S01", "D01", "stale"));
            Assert.Equal("unchanged", server.Token);
            UpdateDevices(nodeManager, ("Service.New", "S02", "D02", "current"));
            Assert.Equal("current", server.Token);

            editor.Undo();
            Assert.Equal("D01", server.DeviceCode);
            editor.Undo();
            Assert.Equal("S01", server.NodeName);
            server.NodeType = "Service.Old";
            Assert.Equal("Service.Old", server.NodeType);
            Assert.Equal(new[] { "S01" }, control.GetServiceCodes("Service.Old"));
        });
    }

    [Fact]
    public void ReplacingHostRemovesOnlyItsNamedAndAnonymousDeviceRegistrations()
    {
        StaTest.Run(() =>
        {
            using var oldHost = new CVNodeContainer();
            using var retainedHost = new CVNodeContainer();
            using var newHost = new CVNodeContainer();
            var detached = CreateServerNode("Service.Shared", "S01", "D01");
            var detachedAnonymous = CreateServerNode("Service.Anonymous", "", "");
            var retained = CreateServerNode("Service.Shared", "S01", "D01");
            var retainedAnonymous = CreateServerNode("Service.Anonymous", "", "");
            var replacement = CreateServerNode("Service.Shared", "S01", "D01");
            oldHost.Nodes.Add(detached);
            oldHost.Nodes.Add(detachedAnonymous);
            retainedHost.Nodes.Add(retained);
            retainedHost.Nodes.Add(retainedAnonymous);
            newHost.Nodes.Add(replacement);
            var nodeManager = new FlowNodeManager();
            using var control = new FlowEngineControl(oldHost, false, nodeManager);
            using var other = new FlowEngineControl(retainedHost, false, nodeManager);

            control.AttachNodeContainer(newHost);
            UpdateDevices(nodeManager,
                ("Service.Shared", "S01", "D01", "current-named"),
                ("Service.Anonymous", "S02", "D02", "current-anonymous"));

            Assert.NotEqual("current-named", detached.Token);
            Assert.NotEqual("current-anonymous", detachedAnonymous.Token);
            Assert.Equal(string.Empty, detachedAnonymous.DeviceCode);
            Assert.Equal("current-named", retained.Token);
            Assert.Equal("current-named", replacement.Token);
            Assert.Equal("current-anonymous", retainedAnonymous.Token);
            Assert.Equal("D02", retainedAnonymous.DeviceCode);
        });
    }

    [Fact]
    public void GraphChangesInvalidateCacheWhenHistoryIsDisabled()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            Assert.False(editor.EnableHistory);
            var nodeManager = new FlowNodeManager();
            using var control = new InspectableFlowEngineControl(editor, false, nodeManager);
            var start = CreateStartNode("Start");
            var sink = new StartSinkNode();
            sink.Create();
            editor.Nodes.Add(start);
            editor.Nodes.Add(sink);
            control.SeedLoadedCanvasCache();

            sink.Title = "Changed";
            Assert.Equal(0, control.LoadedCanvasCount);

            control.SeedLoadedCanvasCache();
            sink.Left += 10;
            Assert.Equal(0, control.LoadedCanvasCount);

            control.SeedLoadedCanvasCache();
            Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(sink.Input));

            Assert.Equal(0, control.LoadedCanvasCount);
        });
    }

    [Fact]
    public void StopForTeardownRejectsNewActionsUntilTeardownCompletes()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var start = CreateConnectedStart(editor);
            var activeAction = Assert.IsType<CVStartCFC>(start.TryStartRun("SN-1"));
            using var resource = new BlockingDisposableProbe();
            activeAction.RuntimeResources.Set("blocking", resource);

            Task stopTask = Task.Run(start.StopForTeardown);
            try
            {
                Assert.True(resource.Entered.Wait(TimeSpan.FromSeconds(5)));
                Assert.False(activeAction.Completion.IsCompleted);
                Assert.Null(start.TryStartRun("SN-2"));
            }
            finally
            {
                resource.Release.Set();
            }

            stopTask.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Assert.False(start.Running);
            Assert.True(activeAction.RuntimeResources.IsDisposed);
            Assert.Equal(FlowStatus.Canceled, activeAction.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
            var retry = Assert.IsType<CVStartCFC>(start.TryStartRun("SN-2"));
            Assert.True(retry.TryFinish());
        });
    }

    [Fact]
    public void StopForTeardownReleasesTheStartEvenWhenStatusPublicationFails()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var start = CreateConnectedStart(editor);
            var action = Assert.IsType<CVStartCFC>(start.TryStartRun("SN-1"));
            var resource = new DisposableProbe();
            action.RuntimeResources.Set("probe", resource);
            start.ThrowOnPublish = true;

            Assert.Throws<InvalidOperationException>(start.StopForTeardown);

            Assert.False(start.Running);
            Assert.True(resource.IsDisposed);
            Assert.Equal(FlowStatus.Canceled, action.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
            start.ThrowOnPublish = false;
            var retry = Assert.IsType<CVStartCFC>(start.TryStartRun("SN-1"));
            Assert.True(retry.TryFinish());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GraphTeardownReleasesBothStartsWhenOneFailsToPublish(bool detach)
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            using var control = new InspectableFlowEngineControl(editor, false, new FlowNodeManager());
            var first = CreateConnectedStart(editor, "First");
            var second = CreateConnectedStart(editor, "Second");
            var firstAction = Assert.IsType<CVStartCFC>(first.TryStartRun("SN-1"));
            var secondAction = Assert.IsType<CVStartCFC>(second.TryStartRun("SN-2"));
            var firstResource = new DisposableProbe();
            var secondResource = new DisposableProbe();
            firstAction.RuntimeResources.Set("first", firstResource);
            secondAction.RuntimeResources.Set("second", secondResource);
            first.ThrowOnPublish = true;

            if (detach)
                control.DetachNodeEditor();
            else
                control.FlowClear();

            Assert.Equal(1, first.PublishFailures);
            Assert.False(first.Running);
            Assert.False(second.Running);
            Assert.False(control.IsRunning);
            Assert.True(firstResource.IsDisposed);
            Assert.True(secondResource.IsDisposed);
            Assert.Equal(FlowStatus.Canceled, firstAction.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
            Assert.Equal(FlowStatus.Canceled, secondAction.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Status);
        });
    }

    [Fact]
    public void WorkerCompletionMeasuresStartNodeOnlyOnEditorDispatcher()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var start = CreateConnectedStart(editor);

            int editorThreadId = Environment.CurrentManagedThreadId;
            CVStartCFC action = Assert.IsType<CVStartCFC>(start.TryStartRun("SN-Worker"));
            start.RecordLayoutThreads = true;
            var completionTask = Task.Run(() => action.TryFinish());
            PumpDispatcherUntilCompleted(editor.Dispatcher, completionTask.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.True(completionTask.GetAwaiter().GetResult());
            Assert.True(action.Completion.IsCompletedSuccessfully);
            Assert.Same(action.TerminalResult, action.Completion.GetAwaiter().GetResult());
            Assert.Equal(FlowStatus.Completed, action.TerminalResult.Status);
            Assert.False(start.Running);
            Assert.NotEmpty(start.LayoutThreadIds);
            Assert.All(start.LayoutThreadIds, threadId => Assert.Equal(editorThreadId, threadId));
        });
    }

    [Fact]
    public void UnrelatedNodeChurnCannotDisruptWorkerCompletion()
    {
        StaTest.Run(() =>
        {
            using var editor = new STNodeEditor();
            var nodeManager = new FlowNodeManager();
            using var control = new InspectableFlowEngineControl(editor, false, nodeManager);
            var stableStart = CreateConnectedStart(editor, "Stable");
            var churnNodes = Enumerable.Range(0, 64).Select(index => CreateStartNode($"Churn-{index}")).ToArray();
            foreach (var node in churnNodes)
            {
                editor.Nodes.Add(node);
            }
            var run = control.StartAsync(stableStart.NodeName, "SN-Stable").GetAwaiter().GetResult();
            Assert.True(run.Started);
            var action = Assert.IsType<CVStartCFC>(stableStart.GetCFC("SN-Stable"));
            using var gate = new ManualResetEventSlim();
            Task completionTask = Task.Run(() =>
            {
                gate.Wait();
                Assert.True(action.TryFinish());
                for (int i = 0; i < 2_000; i++)
                    Assert.False(action.TryFinish());
            });

            gate.Set();
            for (int i = 0; i < 2_000; i++)
            {
                TestStartNode node = churnNodes[i % churnNodes.Length];
                editor.Nodes.Remove(node);
                editor.Nodes.Add(node);
            }

            PumpDispatcherUntilCompleted(editor.Dispatcher, completionTask.WaitAsync(TimeSpan.FromSeconds(10)));
            var result = AwaitResult(run);
            Assert.Same(action.TerminalResult, result);
            Assert.Equal(FlowStatus.Completed, result.Status);
            Assert.False(control.IsRunning);
            Assert.Equal(churnNodes.Length + 1, control.GetStartNodeNames().Length);
        });
    }

    private static FlowRunResult AwaitResult(FlowEngineRun run) =>
        run.Completion.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();

    private static void PumpDispatcherUntilCompleted(Dispatcher dispatcher, Task task)
    {
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(
            _ => dispatcher.BeginInvoke(
                DispatcherPriority.ContextIdle,
                new Action(() => frame.Continue = false)),
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static TestStartNode CreateStartNode(string name)
    {
        var node = new TestStartNode(name);
        node.Create();
        return node;
    }

    private static TestStartNode CreateConnectedStart(STNodeEditor editor, string name = "Start")
    {
        var start = CreateStartNode(name);
        var sink = new StartSinkNode();
        sink.Create();
        editor.Nodes.Add(start);
        editor.Nodes.Add(sink);
        Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(sink.Input));
        return start;
    }

    private static TestServerNode CreateServerNode(string serviceType, string serviceCode, string deviceCode)
    {
        var node = new TestServerNode(serviceType, serviceCode, deviceCode);
        node.Create();
        return node;
    }

    private static void UpdateDevices(FlowNodeManager nodeManager, params (string Type, string Code, string Device, string Token)[] devices)
    {
        var services = devices
            .GroupBy(device => (device.Type, device.Code, device.Token))
            .Select(group =>
            {
                var service = new MQTTServiceInfo
                {
                    ServiceType = group.Key.Type,
                    ServiceCode = group.Key.Code,
                    Token = group.Key.Token
                };
                foreach (var device in group)
                {
                    service.AddDevice(device.Device, device.Device);
                }
                return service;
            })
            .ToList();
        nodeManager.UpdateDevice(services);
    }

    private sealed class InspectableFlowEngineControl : FlowEngineControl
    {
        public InspectableFlowEngineControl(bool isAutoStartName, FlowNodeManager nodeManager)
            : base(isAutoStartName, nodeManager)
        {
        }

        public InspectableFlowEngineControl(STNodeEditor nodeEditor, bool isAutoStartName, FlowNodeManager nodeManager)
            : base(nodeEditor, isAutoStartName, nodeManager)
        {
        }

        public string[] GetServiceCodes(string serviceType)
        {
            return services.TryGetValue(serviceType, out ServiceNode? service)
                ? service.MQTTServices.Keys.OrderBy(code => code).ToArray()
                : Array.Empty<string>();
        }

        public int LoadedCanvasCount => loadedCanvas.Count;

        public void SeedLoadedCanvasCache()
        {
            loadedCanvas["cached"] = new byte[] { 1 };
        }
    }

    private sealed class TestStartNode : BaseStartNode
    {
        public TestStartNode(string name)
            : base("Test start")
        {
            NodeName = name;
        }

        public int PublishFailures { get; private set; }

        public bool ThrowOnPublish { get; set; }

        public bool RequiresReady { get; set; }

        public bool RecordLayoutThreads { get; set; }

        public System.Collections.Concurrent.ConcurrentQueue<int> LayoutThreadIds { get; } = new();

        public int EnsureReadyCallCount { get; private set; }

        public Func<CancellationToken, Task<bool>>? EnsureReadyHandler { get; set; }

        public override bool RequiresConnectionReady => RequiresReady;

        public override Task<bool> EnsureReadyAsync(CancellationToken cancellationToken = default)
        {
            EnsureReadyCallCount++;
            return EnsureReadyHandler?.Invoke(cancellationToken) ?? base.EnsureReadyAsync(cancellationToken);
        }

        public override void DoPublishStatus(string msg)
        {
            if (ThrowOnPublish)
            {
                PublishFailures++;
                throw new InvalidOperationException("Test finishing failure.");
            }
        }

        protected override System.Drawing.Size GetDefaultNodeSize(System.Drawing.Graphics graphics)
        {
            if (RecordLayoutThreads)
            {
                LayoutThreadIds.Enqueue(Environment.CurrentManagedThreadId);
            }
            return base.GetDefaultNodeSize(graphics);
        }
    }

    private sealed class DisposableProbe : IDisposable
    {
        public bool IsDisposed { get; private set; }

        public void Dispose()
        {
            IsDisposed = true;
        }
    }

    private sealed class ThrowingDisposableProbe : IDisposable
    {
        public int DisposeCount { get; private set; }

        public void Dispose()
        {
            DisposeCount++;
            throw new InvalidOperationException("Test resource cleanup failure.");
        }
    }

    private sealed class BlockingDisposableProbe : IDisposable
    {
        public ManualResetEventSlim Entered { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public void Dispose()
        {
            Entered.Set();
            Release.Wait(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class TestServerNode : CVBaseServerNode
    {
        public TestServerNode(string serviceType, string serviceCode, string deviceCode)
            : base("Test server", serviceType, serviceCode, deviceCode)
        {
        }
    }

    private sealed class StartSinkNode : STNode
    {
        public STNodeOption Input { get; private set; } = STNodeOption.Empty;

        protected override void OnCreate()
        {
            base.OnCreate();
            Input = InputOptions.Add("IN", typeof(CVStartCFC), bSingle: false);
        }
    }
}
