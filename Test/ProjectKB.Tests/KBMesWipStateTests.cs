using Xunit;

namespace ProjectKB.Tests;

public sealed class KBMesWipStateTests
{
    [Fact]
    public void CompletingPriorRunKeepsTheNextScannedSerialsApproval()
    {
        var state = new KBMesWipState();
        var first = state.BeginCheck("KB-001", "F100");
        state.BeginRun("KB-001", "F100");

        state.InputChanged("KB-002");
        first.Complete("N");
        Assert.False(state.IsCurrentInputCheck(first, "F100"));
        var second = state.BeginCheck("KB-002", "F100");
        second.Complete("N");

        Assert.Equal(KBMesWipApprovalStatus.Approved, state.ConsumeRunApproval("KB-001", "F100").Status);
        Assert.True(state.IsCurrentInputCheck(second, "F100"));
        state.EndRun();
        state.BeginRun("KB-002", "F100");
        Assert.Equal(KBMesWipApprovalStatus.Approved, state.ConsumeRunApproval("KB-002", "F100").Status);
        Assert.Equal(KBMesWipApprovalStatus.Missing, state.ConsumeRunApproval("KB-002", "F100").Status);
    }

    [Theory]
    [InlineData("KB-002", "F100")]
    [InlineData("KB-001", "F200")]
    public void ApprovalCannotBeConsumedForAnotherSerialOrStage(string serialNumber, string stage)
    {
        var state = new KBMesWipState();
        state.BeginRun("KB-001", "F100");
        state.BeginCheck("KB-001", "F100").Complete("N");

        Assert.Equal(KBMesWipApprovalStatus.Missing, state.ConsumeRunApproval(serialNumber, stage).Status);
    }

    [Fact]
    public void PendingCheckReportsPendingOnceAndLateApprovalCannotUploadTheFinishedRun()
    {
        var state = new KBMesWipState();
        var check = state.BeginCheck("KB-001", "F100");
        state.BeginRun("KB-001", "F100");

        Assert.Equal(KBMesWipApprovalStatus.Pending, state.ConsumeRunApproval("KB-001", "F100").Status);

        check.Complete("N");
        Assert.False(state.IsCurrentInputCheck(check, "F100"));
        Assert.Equal(KBMesWipApprovalStatus.Missing, state.ConsumeRunApproval("KB-001", "F100").Status);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Station not permitted", true)]
    [InlineData("N ", true)]
    public void CheckResponsePreservesRejectionDetailsAndRequiresExactApproval(string? response, bool rejected)
    {
        var state = new KBMesWipState();
        state.BeginRun("KB-001", "F100");
        state.BeginCheck("KB-001", "F100").Complete(response);

        KBMesWipApproval approval = state.ConsumeRunApproval("KB-001", "F100");

        Assert.Equal(rejected ? KBMesWipApprovalStatus.Rejected : KBMesWipApprovalStatus.Unavailable, approval.Status);
        Assert.Equal(response, approval.Detail);
        Assert.Equal(KBMesWipApprovalStatus.Missing, state.ConsumeRunApproval("KB-001", "F100").Status);
    }

    [Fact]
    public void CheckThatWasNotRequestedOrFailedDoesNotReportPending()
    {
        var state = new KBMesWipState();
        state.BeginRun("KB-001", "F100");
        state.BeginCheck("KB-001", "F100").MarkNotRequested();
        Assert.Equal(KBMesWipApprovalStatus.Missing, state.ConsumeRunApproval("KB-001", "F100").Status);

        state.BeginCheck("KB-001", "F100").Fail("MES transport unavailable");
        Assert.Equal(new KBMesWipApproval(KBMesWipApprovalStatus.Unavailable, "MES transport unavailable"),
            state.ConsumeRunApproval("KB-001", "F100"));
    }
}
