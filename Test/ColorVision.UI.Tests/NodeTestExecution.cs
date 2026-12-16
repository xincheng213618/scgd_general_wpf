using FlowEngineLib;

namespace ColorVision.UI.Tests;

internal static class NodeTestExecution
{
    // Synchronous STA fixtures use a ready, in-memory start node and drive its replies after dispatch.
    internal static FlowEngineRun StartReadyRun(this FlowEngineControl control, string startName, string serialNumber)
    {
        var run = control.StartAsync(startName, serialNumber)
            .WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        Assert.True(run.Started);
        return run;
    }

    internal static FlowRunResult AssertStartRejected(this FlowEngineControl control, string startName, string serialNumber)
    {
        var run = control.StartAsync(startName, serialNumber)
            .WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        Assert.False(run.Started);
        var result = run.Completion.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Assert.Equal((serialNumber, FlowStatus.Failed), (result.SerialNumber, result.Status));
        return result;
    }
}
