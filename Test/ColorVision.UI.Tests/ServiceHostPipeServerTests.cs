using ColorVisionServiceHost;
using System.IO.Pipes;

namespace ColorVision.UI.Tests;

public class ServiceHostPipeServerTests
{
    [Fact]
    public void ProcessIdentityResolutionReadsTokenWithoutPipeImpersonation()
    {
        using System.Security.Principal.WindowsIdentity current = System.Security.Principal.WindowsIdentity.GetCurrent();

        bool resolved = ServiceHostCallerIdentity.TryResolveProcessIdentity(
            Environment.ProcessId,
            out string sid,
            out string userName,
            out string processPath,
            out string error);

        Assert.True(resolved, error);
        Assert.Equal(current.User?.Value, sid);
        Assert.Equal(current.Name, userName);
        Assert.Equal(Environment.ProcessPath, processPath, ignoreCase: true);
    }

    [Fact]
    public async Task StopRejectsNewCommandsAndDrainsCommandsAlreadyAdmitted()
    {
        var gate = new ServiceHostCommandAdmissionGate(_ => { });
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(gate.TryRun(() => release.Task.GetAwaiter().GetResult(), out var admitted));
        Task drain = gate.CloseAndDrainAsync();
        try
        {
            Assert.False(drain.IsCompleted);
            Assert.False(gate.TryRun(() => 2, out var rejected));
            Assert.Null(rejected);
        }
        finally
        {
            release.TrySetResult(1);
        }
        await drain.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, await admitted!);
    }

    [Fact]
    public async Task CommandRacingWithStopIsEitherRejectedOrIncludedInTheDrain()
    {
        var gate = new ServiceHostCommandAdmissionGate(_ => { });
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<Task<int>?> SubmitAsync()
        {
            await start.Task;
            return gate.TryRun(() => release.Task.GetAwaiter().GetResult(), out var command) ? command : null;
        }
        async Task<Task> StopAsync()
        {
            await start.Task;
            return gate.CloseAndDrainAsync();
        }

        var admission = SubmitAsync();
        var stopping = StopAsync();
        start.SetResult();
        try
        {
            var command = await admission.WaitAsync(TimeSpan.FromSeconds(2));
            var drain = await stopping.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(command == null, drain.IsCompleted);
            release.TrySetResult(1);
            await drain.WaitAsync(TimeSpan.FromSeconds(2));
            if (command != null) Assert.True(command.IsCompletedSuccessfully);
        }
        finally
        {
            release.TrySetResult(1);
        }
    }

    [Fact]
    public async Task StopCancelsClientStalledBeforeRequest()
    {
        string pipeName = $"ColorVisionServiceHostTest-{Guid.NewGuid():N}";
        using ServiceHostPipeServer server = CreateServer(
            pipeName,
            (_, _) => throw new InvalidOperationException("No command expected."));
        Task runTask = server.RunAsync(CancellationToken.None);
        await using NamedPipeClientStream client = new(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);
        await client.ConnectAsync(2000);

        Task stopTask = server.StopAsync();

        Assert.Same(runTask, stopTask);
        await stopTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(stopTask, server.RunAsync(CancellationToken.None));
    }

    private static ServiceHostPipeServer CreateServer(
        string pipeName,
        Func<ServiceHostRequest, ServiceHostRequestContext, ServiceHostResponse> handler)
    {
        return new ServiceHostPipeServer(
            handler,
            ResolveTestCaller,
            pipeName,
            () => new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous));
    }

    private static bool ResolveTestCaller(
        NamedPipeServerStream pipe,
        out ServiceHostRequestContext context,
        out string error)
    {
        context = new ServiceHostRequestContext();
        error = string.Empty;
        return true;
    }
}
