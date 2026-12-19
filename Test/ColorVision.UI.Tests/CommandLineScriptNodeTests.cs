using ColorVision.Engine.FlowProcessing.Nodes;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Runtime;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.IO;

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
