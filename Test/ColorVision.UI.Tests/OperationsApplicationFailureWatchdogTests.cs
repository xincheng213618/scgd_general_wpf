using ColorVision.UI.Desktop.Operations;

namespace ColorVision.UI.Tests
{
    public sealed class OperationsApplicationFailureWatchdogTests
    {
        [Fact]
        public void ProtocolAcceptsOnlyTheFixedProcessArgument()
        {
            Assert.True(OperationsFailureWatchdogProtocol.TryParseTargetProcessId(
                [OperationsFailureWatchdogProtocol.WatchProcessArgument, "123"], out int processId));
            Assert.Equal(123, processId);
            Assert.False(OperationsFailureWatchdogProtocol.TryParseTargetProcessId(
                [OperationsFailureWatchdogProtocol.WatchProcessArgument, "123", "extra"], out _));
            Assert.False(OperationsFailureWatchdogProtocol.TryParseTargetProcessId(
                ["--path", "C:\\Other.exe"], out _));
        }
    }
}
