using ColorVision.Engine.FlowProcessing.Nodes;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Runtime;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.IO;
using System.Text.Json;
using System.Threading.Channels;

namespace ColorVision.UI.Tests;

public sealed class CommandLineScriptNodeTests
{
    private const string SerialNumber = "script-stop-test";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScriptDoesNotStartWhenFlowStopsBeforeWorkerDispatch(bool stopBeforeDispatch)
    {
        DirectoryInfo workDirectory = Directory.CreateTempSubdirectory("ColorVision-script-node-");
        string marker = Path.Combine(workDirectory.FullName, "script-started.txt");
        try
        {
            var script = new CommandLineScriptNode
            {
                ScriptType = CommandLineScriptType.Cmd,
                CommandText = "echo started>script-started.txt",
                WorkingDirectory = workDirectory.FullName,
            };
            using var graph = new ScriptFlow(script);
            if (stopBeforeDispatch)
            {
                // The run event is synchronous and precedes queuing the script worker.
                script.nodeRunEvent += (_, _) => graph.Start.DispatchCommand(ActionTypeEnum.Stop, SerialNumber);
            }

            var action = graph.StartRun();
            var result = await graph.ScriptFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var outcome = (await action.Completion.WaitAsync(TimeSpan.FromSeconds(10))).Status;

            Assert.Equal(!stopBeforeDispatch, File.Exists(marker));
            Assert.Equal(stopBeforeDispatch ? FlowStatus.Canceled : FlowStatus.Completed, outcome);
            Assert.Equal(stopBeforeDispatch ? FlowFailureKind.Canceled : null, result.FailureKind);
        }
        finally
        {
            File.Delete(marker);
            workDirectory.Delete();
        }
    }

    [Fact]
    public async Task ScriptResultIsDiscardedWhenTheProcessExitsAfterStop()
    {
        string gateName = $@"Local\ColorVision-ScriptNode-{Guid.NewGuid():N}";
        using var entered = new EventWaitHandle(false, EventResetMode.ManualReset, gateName + "-Entered");
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, gateName + "-Release");
        DirectoryInfo workDirectory = Directory.CreateTempSubdirectory("ColorVision-script-node-");
        string scriptFile = Path.Combine(workDirectory.FullName, "hold.ps1");
        try
        {
            File.WriteAllText(scriptFile, $$"""
                $entered = [System.Threading.EventWaitHandle]::OpenExisting('{{gateName}}-Entered')
                $release = [System.Threading.EventWaitHandle]::OpenExisting('{{gateName}}-Release')
                $null = $entered.Set()
                if (-not $release.WaitOne(15000)) { exit 3 }
                Write-Output 'finished'
                """);
            var script = new ObservedScriptNode { ScriptType = CommandLineScriptType.PowerShell, ScriptFile = scriptFile };
            using var graph = new ScriptFlow(script);
            var action = graph.StartRun();
            Assert.True(await Task.Run(() => entered.WaitOne(TimeSpan.FromSeconds(10))));
            Assert.Same(action, graph.Start.GetCFC(SerialNumber));

            graph.Start.DispatchCommand(ActionTypeEnum.Stop, SerialNumber);
            release.Set();
            var result = await graph.ScriptFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(SpinWait.SpinUntil(() => !script.HasPendingRun(SerialNumber), TimeSpan.FromSeconds(10)));

            Assert.Equal(FlowStatus.Canceled, (await action.Completion.WaitAsync(TimeSpan.FromSeconds(10))).Status);
            Assert.DoesNotContain(action.Data.Keys, key => key.EndsWith(".Result", StringComparison.Ordinal));
            Assert.Equal(1, graph.DownstreamTransfers); // Only the stop notification reaches downstream.
            Assert.Equal(FlowFailureKind.Canceled, result.FailureKind);
        }
        finally
        {
            release.Set();
            File.Delete(scriptFile);
            workDirectory.Delete();
        }
    }

    [Fact]
    public async Task CanceledScriptAndRetryWithTheSameSerialUseTheirOwnDiagnosticMessages()
    {
        string gateName = $@"Local\ColorVision-ScriptNode-{Guid.NewGuid():N}";
        using var firstEntered = new EventWaitHandle(false, EventResetMode.ManualReset, gateName + "-First-Entered");
        using var firstRelease = new EventWaitHandle(false, EventResetMode.ManualReset, gateName + "-First-Release");
        using var retryEntered = new EventWaitHandle(false, EventResetMode.ManualReset, gateName + "-Retry-Entered");
        using var retryRelease = new EventWaitHandle(false, EventResetMode.ManualReset, gateName + "-Retry-Release");
        DirectoryInfo workDirectory = Directory.CreateTempSubdirectory("ColorVision-script-node-");
        string scriptFile = Path.Combine(workDirectory.FullName, "hold.ps1");
        TimeSpan deadline = TimeSpan.FromSeconds(10);
        try
        {
            File.WriteAllText(scriptFile, """
                param([string]$Gate)
                $entered = [System.Threading.EventWaitHandle]::OpenExisting($Gate + '-Entered')
                $release = [System.Threading.EventWaitHandle]::OpenExisting($Gate + '-Release')
                $null = $entered.Set()
                if (-not $release.WaitOne(30000)) { exit 3 }
                """);
            var script = new ObservedScriptNode
            {
                ScriptType = CommandLineScriptType.PowerShell,
                ScriptFile = scriptFile,
                Arguments = $"-Gate {gateName}-First",
            };
            using var graph = new ScriptFlow(script);
            var started = new List<FlowEngineNodeRunEventArgs>();
            var completed = Channel.CreateUnbounded<FlowEngineNodeEndEventArgs>();
            script.nodeRunEvent += (_, args) => started.Add(args);
            script.nodeEndEvent += (_, args) => completed.Writer.TryWrite(args);

            var action = graph.StartRun();
            Assert.True(await Task.Run(() => firstEntered.WaitOne(deadline)));
            graph.Start.DispatchCommand(ActionTypeEnum.Stop, SerialNumber);
            Assert.Equal(FlowStatus.Canceled, (await action.Completion.WaitAsync(deadline)).Status);

            script.Arguments = $"-Gate {gateName}-Retry";
            var retry = graph.StartRun();
            Assert.True(await Task.Run(() => retryEntered.WaitOne(deadline)));
            firstRelease.Set();
            FlowEngineNodeEndEventArgs canceled = await completed.Reader.ReadAsync().AsTask().WaitAsync(deadline);
            Assert.Equal(FlowFailureKind.Canceled, canceled.FailureKind);

            retryRelease.Set();
            FlowEngineNodeEndEventArgs succeeded = await completed.Reader.ReadAsync().AsTask().WaitAsync(deadline);
            Assert.Equal(0, succeeded.RecvStatusCode);
            Assert.Equal(FlowStatus.Completed, (await retry.Completion.WaitAsync(deadline)).Status);
            Assert.NotEqual(action.RuntimeResources.ExecutionId, retry.RuntimeResources.ExecutionId);
            Assert.True(SpinWait.SpinUntil(() => !script.HasPendingRun(SerialNumber), deadline));

            Assert.Equal(2, started.Count);
            Assert.All(started, args => Assert.Equal(SerialNumber, args.SerialNumber));
            Assert.Equal(SerialNumber, canceled.SerialNumber);
            Assert.Equal(SerialNumber, succeeded.SerialNumber);
            Assert.NotEqual(started[0].SendMsgId, started[1].SendMsgId);
            Assert.Equal(started[0].SendMsgId, canceled.RecvMsgId);
            Assert.Equal(started[1].SendMsgId, succeeded.RecvMsgId);
            Assert.Equal(SerialNumber, script.LastResponseId);
        }
        finally
        {
            firstRelease.Set();
            retryRelease.Set();
            File.Delete(scriptFile);
            workDirectory.Delete();
        }
    }

    [Fact]
    public async Task ScriptTimeoutPublishesTimeoutDiagnosisAlongsideTheFlowOutcome()
    {
        var script = new ObservedScriptNode
        {
            ScriptType = CommandLineScriptType.PowerShell,
            CommandText = "Start-Sleep -Seconds 30",
            MaxTime = 500,
        };
        using var graph = new ScriptFlow(script);
        TimeSpan deadline = TimeSpan.FromSeconds(10);

        var action = graph.StartRun();
        FlowEngineNodeEndEventArgs result = await graph.ScriptFinished.Task.WaitAsync(deadline);
        Assert.Equal(FlowStatus.OverTime, (await action.Completion.WaitAsync(deadline)).Status);
        Assert.True(SpinWait.SpinUntil(() => !script.HasPendingRun(SerialNumber), deadline));

        Assert.Equal(-2, result.RecvStatusCode);
        Assert.Equal(FlowFailureKind.Timeout, result.FailureKind);
    }

    [Fact]
    public async Task ScriptNonzeroExitRemainsAnOrdinaryFailure()
    {
        var script = new ObservedScriptNode { ScriptType = CommandLineScriptType.Cmd, CommandText = "exit /b 7" };
        using var graph = new ScriptFlow(script);
        TimeSpan deadline = TimeSpan.FromSeconds(10);

        var action = graph.StartRun();
        FlowEngineNodeEndEventArgs result = await graph.ScriptFinished.Task.WaitAsync(deadline);
        Assert.Equal(FlowStatus.Failed, (await action.Completion.WaitAsync(deadline)).Status);
        Assert.True(SpinWait.SpinUntil(() => !script.HasPendingRun(SerialNumber), deadline));

        Assert.Equal(-1, result.RecvStatusCode);
        Assert.Null(result.FailureKind);
    }

    [Theory]
    [InlineData(0, "", "")]
    [InlineData(17, "stdout-0123456789", "stderr-0123456789")]
    public async Task ScriptDrainsBothRedirectedPipesAfterReachingTheCaptureLimit(int maxChars, string stdout, string stderr)
    {
        DirectoryInfo workDirectory = Directory.CreateTempSubdirectory("ColorVision-script-node-");
        string scriptFile = Path.Combine(workDirectory.FullName, "output.cmd");
        try
        {
            File.WriteAllText(scriptFile, """
                @echo off
                for /L %%i in (1,1,2048) do (
                    echo stdout-0123456789012345678901234567890123456789012345678901234567890123456789
                    >&2 echo stderr-0123456789012345678901234567890123456789012345678901234567890123456789
                )
                exit /b 0
                """);
            var script = new ObservedScriptNode
            {
                ScriptType = CommandLineScriptType.Cmd,
                ScriptFile = scriptFile,
                MaxOutputChars = maxChars,
                MaxTime = 10_000,
            };
            using var graph = new ScriptFlow(script);
            TimeSpan deadline = TimeSpan.FromSeconds(15);

            var action = graph.StartRun();
            FlowEngineNodeEndEventArgs result = await graph.ScriptFinished.Task.WaitAsync(deadline);
            Assert.Equal(FlowStatus.Completed, (await action.Completion.WaitAsync(deadline)).Status);
            Assert.Equal(0, result.RecvStatusCode);
            using var payload = JsonDocument.Parse(result.RecvPayload!);
            Assert.Equal(stdout, payload.RootElement.GetProperty("StandardOutput").GetString());
            Assert.Equal(stderr, payload.RootElement.GetProperty("StandardError").GetString());
        }
        finally
        {
            File.Delete(scriptFile);
            workDirectory.Delete();
        }
    }

    [Fact]
    public async Task StopFromScriptCompletionObserverPreventsDownstreamTransfer()
    {
        var script = new ObservedScriptNode { ScriptType = CommandLineScriptType.Cmd, CommandText = "exit /b 0" };
        using var graph = new ScriptFlow(script);
        script.nodeEndEvent += (_, _) => graph.Start.DispatchCommand(ActionTypeEnum.Stop, SerialNumber);

        var action = graph.StartRun();
        var result = await graph.ScriptFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(FlowStatus.Canceled, (await action.Completion.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        Assert.True(SpinWait.SpinUntil(() => !script.HasPendingRun(SerialNumber), TimeSpan.FromSeconds(10)));

        Assert.Equal(0, result.RecvStatusCode);
        Assert.Equal(1, graph.DownstreamTransfers);
    }

    private sealed class ObservedScriptNode : CommandLineScriptNode
    {
        public string? LastResponseId => svrRecvResp?.Id;
        public bool HasPendingRun(string serialNumber) => m_trans_action.ContainsKey(serialNumber);
    }

    private sealed class ScriptFlow : IDisposable
    {
        private readonly CVNodeContainer graph = new();
        private int downstreamTransfers;
        public FlowGraphTestStartNode Start { get; } = new();
        public int DownstreamTransfers => Volatile.Read(ref downstreamTransfers);
        public TaskCompletionSource<FlowEngineNodeEndEventArgs> ScriptFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ScriptFlow(CommandLineScriptNode script)
        {
            var end = new CVEndNode();
            foreach (STNode node in new STNode[] { Start, script, end })
            {
                node.Create();
                graph.Nodes.Add(node);
            }
            Assert.Equal(ConnectionStatus.Connected, Start.m_op_start.ConnectOption(script.GetAllInputOptions()[0], isOwnerOfOwner: false));
            Assert.Equal(ConnectionStatus.Connected, script.GetAllOutputOptions()[0].ConnectOption(end.m_in_start, isOwnerOfOwner: false));
            end.m_in_start.DataTransfer += (_, args) =>
            {
                if (args.TargetOption.Data is CVStartCFC)
                    Interlocked.Increment(ref downstreamTransfers);
            };
            script.nodeEndEvent += (_, args) => ScriptFinished.TrySetResult(args);
        }

        public CVStartCFC StartRun() => Assert.IsType<CVStartCFC>(Start.TryStartRun(SerialNumber));

        public void Dispose() => graph.Dispose();
    }
}
