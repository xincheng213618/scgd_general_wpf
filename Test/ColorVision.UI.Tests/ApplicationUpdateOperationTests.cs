using ColorVision.Update;

namespace ColorVision.UI.Tests;

public sealed class ApplicationUpdateOperationTests
{
    private sealed class Host(List<string> events) : IUpdateShutdownHost
    {
        public Action? OnPrepare { get; set; }
        public Action? OnValidate { get; set; }

        public void PrepareForUpdate(bool restoringSnapshot)
        {
            events.Add(restoringSnapshot ? "snapshot" : "prepare");
            OnPrepare?.Invoke();
        }

        public void ValidateUpdateShutdown()
        {
            events.Add("validate");
            OnValidate?.Invoke();
        }

        public void CancelUpdateShutdown() => events.Add("release");
    }

    [Fact]
    public void CancelOrSaveFailureReleasesTheOperationAndAllowsRetry()
    {
        var gate = new ApplicationUpdateOperation.Gate();
        List<string> events = [];
        var host = new Host(events) { OnPrepare = () => throw new OperationCanceledException() };
        Assert.Throws<OperationCanceledException>(() => gate.Begin(host, () => events.Add("peers")));
        Assert.False(gate.Preparing);
        Assert.False(gate.Committed);
        Assert.Equal(["peers", "prepare", "release"], events);

        host.OnPrepare = () => throw new System.IO.IOException("save");
        Assert.Throws<System.IO.IOException>(() => gate.Begin(host, () => { }));
        host.OnPrepare = null;
        using (gate.Begin(host, () => { }, restoringSnapshot: true)) Assert.True(gate.Preparing);
        Assert.False(gate.Preparing);
        Assert.Equal(["peers", "prepare", "release", "prepare", "release", "snapshot", "release"], events);
    }
}
