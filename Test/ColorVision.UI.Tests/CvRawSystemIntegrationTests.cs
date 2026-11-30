using System.IO;
using ColorVisionServiceHost;

namespace ColorVision.UI.Tests;

public sealed class CvRawSystemIntegrationTests
{
    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public void CompletedComponentRevisionDoesNotRunAgain(uint installedRevision)
    {
        bool applied = CvRawSystemIntegration.ApplyRevision(installedRevision,
            () => throw new InvalidOperationException("Completed integration was invoked."),
            _ => throw new InvalidOperationException("Completion was rewritten."));

        Assert.False(applied);
    }

    [Fact]
    public void IncompleteOrFailedAttemptOnlyCommitsAfterSuccess()
    {
        uint receipt = 0;
        void Commit(int revision) => receipt = checked((uint)revision);

        Assert.False(CvRawSystemIntegration.ApplyRevision(receipt, () => false, Commit));
        Assert.Throws<IOException>(() => CvRawSystemIntegration.ApplyRevision(receipt,
            () => throw new IOException("Sharing violation"), Commit));
        Assert.Equal(0u, receipt);

        Assert.True(CvRawSystemIntegration.ApplyRevision(receipt, () => receipt == 0, Commit));
        Assert.Equal(1u, receipt);
        Assert.False(CvRawSystemIntegration.ApplyRevision(receipt, () => throw new InvalidOperationException(), Commit));
    }
}
