using ColorVision.UI.ServiceHost;
using Newtonsoft.Json.Linq;

namespace ColorVision.UI.Tests;

public sealed class ProcessTerminationBrokerTests
{
    [Fact]
    public async Task ForceCloseEarlierApplicationUsesPrivilegeBrokerCommand()
    {
        var broker = new ProcessTerminationBroker((command, data, timeout, token) =>
        {
            Assert.Equal("process-terminate-earlier-application", command);
            Assert.Null(data);
            Assert.True(timeout >= TimeSpan.FromSeconds(15));
            Assert.False(token.CanBeCanceled);
            return Task.FromResult(new ServiceHostResponse
            {
                Success = true,
                Data = JObject.FromObject(new { terminatedCount = 2 })
            });
        });

        int terminated = await broker.TerminateEarlierApplicationProcessesAsync(new Progress<string>(), CancellationToken.None);

        Assert.Equal(2, terminated);
    }

    [Fact]
    public async Task SendsGenericTargetIdentityAndWaitsForAnIssuedCommandAfterCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var reply = new TaskCompletionSource<ServiceHostResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var expectedStart = DateTime.UtcNow.AddMinutes(-5);
        var broker = new ProcessTerminationBroker((command, data, timeout, token) =>
        {
            Assert.Equal("process-terminate", command);
            var payload = JObject.FromObject(data!);
            Assert.Equal(123, payload.Value<int>("processId"));
            Assert.Equal(expectedStart.Ticks, payload.Value<long>("startTimeUtcTicks"));
            Assert.Equal(@"C:\Tools\AnyWorker.exe", payload.Value<string>("executablePath"));
            Assert.InRange(payload.Value<long>("notAfterUtcTicks"), DateTime.UtcNow.Ticks, DateTime.UtcNow.Add(timeout).Ticks);
            Assert.False(token.CanBeCanceled);
            return reply.Task;
        });
        Task operation = broker.TerminateAsync(123, expectedStart, @"C:\Tools\AnyWorker.exe", new Progress<string>(), cancellation.Token);
        cancellation.Cancel();
        Assert.False(operation.IsCompleted);
        reply.SetResult(new() { Success = true });
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
