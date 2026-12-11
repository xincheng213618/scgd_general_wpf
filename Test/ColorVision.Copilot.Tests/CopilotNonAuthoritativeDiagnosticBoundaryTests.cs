namespace ColorVision.Copilot.Tests;

public sealed class CopilotNonAuthoritativeDiagnosticBoundaryTests
{
    [Fact]
    public void DiagnosticSinkFailureIsContainedAndLaterWritesSucceed()
    {
        var written = CopilotNonAuthoritativeDiagnosticBoundary.TryWrite(
            () => throw new InvalidOperationException("sink failed"));

        Assert.False(written);
        var laterWriteRan = false;
        Assert.True(CopilotNonAuthoritativeDiagnosticBoundary.TryWrite(() => laterWriteRan = true));
        Assert.True(laterWriteRan);
    }

    [Fact]
    public void FatalRuntimeFailuresAreNotReclassifiedAsDiagnostics()
    {
        Assert.Throws<OutOfMemoryException>(() =>
            CopilotNonAuthoritativeDiagnosticBoundary.TryWrite(
                () => throw new OutOfMemoryException()));
    }
}
