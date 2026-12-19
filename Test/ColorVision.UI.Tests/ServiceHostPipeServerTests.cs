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
    public async Task AdmissionCheckAndCommandRegistrationAreAtomicWithStop()
    {
        TaskCompletionSource acceptCheckPassed = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseRegistration = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource commandStarted = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseCommand = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource closeReachedGateLock = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ServiceHostCommandAdmissionGate gate = new(
            _ => { },
            () =>
            {
                acceptCheckPassed.TrySetResult();
                releaseRegistration.Task.GetAwaiter().GetResult();
            },
            () => closeReachedGateLock.TrySetResult());
        Task<(bool Admitted, Task<int>? CommandTask)> admissionCall = Task.Factory.StartNew(
            () =>
            {
                bool admitted = gate.TryRun(
                    () =>
                    {
                        commandStarted.TrySetResult();
                        releaseCommand.Task.GetAwaiter().GetResult();
                        return 1;
                    },
                    out Task<int>? commandTask);
                return (admitted, commandTask);
            },
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach | TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        await acceptCheckPassed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task<Task> stopCall = Task.Factory.StartNew(
            gate.CloseAndDrainAsync,
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach | TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        await closeReachedGateLock.Task.WaitAsync(TimeSpan.FromSeconds(2));
        bool stopReturnedBeforeRegistration = stopCall.IsCompleted;
        releaseRegistration.TrySetResult();
        (bool Admitted, Task<int>? CommandTask) admission = default;
        Task? drainTask = null;
        try
        {
            admission = await admissionCall.WaitAsync(TimeSpan.FromSeconds(2));
            drainTask = await stopCall.WaitAsync(TimeSpan.FromSeconds(2));
            await commandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.False(stopReturnedBeforeRegistration);
            Assert.True(admission.Admitted);
            Assert.NotNull(admission.CommandTask);
            Assert.False(drainTask.IsCompleted);
        }
        finally
        {
            releaseRegistration.TrySetResult();
            releaseCommand.TrySetResult();
            if (admission.CommandTask != null)
                await admission.CommandTask.WaitAsync(TimeSpan.FromSeconds(2));
            if (drainTask != null)
                await drainTask.WaitAsync(TimeSpan.FromSeconds(2));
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
        Func<ServiceHostRequest, ServiceHostRequestContext, ServiceHostResponse> handler,
        Func<Task>? beforeCommandAdmission = null,
        Action<Exception>? reportCommandFailure = null)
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
                PipeOptions.Asynchronous),
            beforeCommandAdmission,
            reportCommandFailure);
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
