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

    [Theory]
    [InlineData("peer")]
    [InlineData("late peer")]
    [InlineData("late flow")]
    [InlineData("installer")]
    public void RejectionBeforeLaunchNeverRequestsShutdownAndCanRetry(string failure)
    {
        var gate = new ApplicationUpdateOperation.Gate();
        List<string> events = [];
        var host = new Host(events) { OnValidate = () => Reject("late flow") };
        int checks = 0;
        void Reject(string stage) { if (stage == failure) throw new InvalidOperationException(stage); }
        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            using var operation = gate.Begin(host, () => Reject(++checks == 1 ? "peer" : "late peer"));
            operation.StartCore(() => Reject("installer"), null, () => events.Add("shutdown"));
        });
        Assert.Equal(failure, error.Message);
        Assert.DoesNotContain("shutdown", events);
        Assert.False(gate.Committed);
        Assert.False(gate.Preparing);
        if (failure == "peer") Assert.Empty(events);
        else Assert.Equal("release", events.Last());
        using var retry = gate.Begin(null, () => { });
        Assert.True(gate.Preparing);
    }

    [Fact]
    public void OwnershipStartsBeforePromptsAndSurvivesPostLaunchExceptions()
    {
        var gate = new ApplicationUpdateOperation.Gate();
        List<string> events = [];
        var host = new Host(events)
        {
            OnPrepare = () => Assert.Throws<InvalidOperationException>(() => gate.Begin(null, () => { }))
        };
        using (var operation = gate.Begin(host, () => events.Add("peers")))
        {
            operation.StartCore(() => events.Add("start"), () =>
            {
                events.Add("after");
                throw new InvalidOperationException("registry");
            }, () =>
            {
                events.Add(gate.Committed ? "shutdown" : "early shutdown");
                throw new InvalidOperationException("dispatcher");
            });
            Assert.Throws<InvalidOperationException>(() => operation.StartCore(() => events.Add("again"), null, () => { }));
        }
        Assert.True(gate.Committed);
        Assert.False(gate.Preparing);
        Assert.Equal(["peers", "prepare", "validate", "peers", "start", "after", "shutdown"], events);
        Assert.Throws<InvalidOperationException>(() => gate.Begin(host, () => { }, onExit: true));
    }

    [Fact]
    public void PrefetchedExitDoesNotPromptOrRecursivelyShutDown()
    {
        var gate = new ApplicationUpdateOperation.Gate();
        List<string> events = [];
        using var operation = gate.Begin(new Host(events), () => events.Add("peers"), onExit: true);
        operation.StartCore(() => events.Add("start"), null, () => events.Add("shutdown"));
        Assert.Equal(["peers", "peers", "start"], events);
        Assert.True(gate.Committed);
    }
}
