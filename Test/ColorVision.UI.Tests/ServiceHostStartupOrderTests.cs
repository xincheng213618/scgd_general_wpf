using ColorVision.ServiceHost;
using ColorVision.Startup;
using ColorVision.UI.ServiceHost;

namespace ColorVision.UI.Tests;

public sealed class ServiceHostStartupOrderTests
{
    private static ServiceRecoveryInitializer[] ConnectionSteps() =>
        [new Engine.MySqlInitializer(), new Engine.MQTT.MqttInitializer(), new Engine.Services.RC.RCInitializer()];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingRegistrationRequiresInstallationEvenWithMatchingFiles(bool filesRemain)
    {
        Version version = new(1, 4, 18, 125);
        ServiceHostStatus missing = new()
        {
            State = ServiceHostInstallState.NotInstalled,
            PackageExecutablePath = typeof(ServiceHostStartupOrderTests).Assembly.Location,
            PackageVersion = version,
            InstalledVersion = filesRemain ? version : null,
        };
        Assert.Equal(ServiceHostStartupAction.InstallOrRepair, ServiceHostStartupUpdateChecker.ResolveAction(missing));
    }

    [Fact]
    public async Task RecoveryWaitsForOneReadinessCheckAndResumesAfterInstallation()
    {
        var steps = ConnectionSteps();
        var ready = new TaskCompletionSource<ServiceHostEnsureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        Task<ServiceHostEnsureResult> EnsureReady(CancellationToken token)
        {
            calls++;
            return ready.Task;
        }

        var check = ServiceHostStartupUpdateChecker.CheckBeforeServiceRecoveryAsync(steps, EnsureReady, CancellationToken.None);
        Assert.False(check.IsCompleted);
        ready.SetResult(new ServiceHostEnsureResult { Success = true });
        var result = await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.Succeeded);
        Assert.Equal(ServiceHostProtocol.ServiceName, result.Name);
        Assert.Equal(1, calls);
        Assert.All(steps, step => Assert.True(step.ServiceHostAvailable));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedSetupDisablesOnlyThisStartupsRecoveryAndReportsDegraded(bool throws)
    {
        var steps = ConnectionSteps();
        var failed = await ServiceHostStartupUpdateChecker.CheckBeforeServiceRecoveryAsync(steps,
            _ => throws ? throw new InvalidOperationException("SCM unavailable")
                : Task.FromResult(new ServiceHostEnsureResult { Error = "Elevation declined" }), CancellationToken.None);

        Assert.False(failed.Succeeded);
        Assert.Equal(throws ? "SCM unavailable" : "Elevation declined", failed.Error?.Message);
        Assert.All(steps, step => Assert.False(step.ServiceHostAvailable));
        Assert.All(ConnectionSteps(), step => Assert.True(step.ServiceHostAvailable));
        var startup = new StartupSession();
        startup.AddResults([failed]);
        startup.MarkFirstFrame();
        startup.MarkInitializationCompleted();
        Assert.Equal(StartupReadiness.Degraded, startup.Readiness);

        var retry = await ServiceHostStartupUpdateChecker.CheckBeforeServiceRecoveryAsync(steps,
            _ => Task.FromResult(new ServiceHostEnsureResult { Success = true }), CancellationToken.None);
        Assert.True(retry.Succeeded);
        Assert.All(steps, step => Assert.True(step.ServiceHostAvailable));
    }

    [Fact]
    public async Task ClosingStartupBeforeSetupNeverRequestsElevation()
    {
        int calls = 0;
        Task<ServiceHostEnsureResult> EnsureReady(CancellationToken token)
        {
            calls++;
            return Task.FromResult(new ServiceHostEnsureResult { Success = true });
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ServiceHostStartupUpdateChecker.CheckBeforeServiceRecoveryAsync(ConnectionSteps(), EnsureReady, new CancellationToken(true)));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ClosingStartupDuringSetupAbortsEvenWhenTheInstallerReturnsAFailureResult()
    {
        using var cancellation = new CancellationTokenSource();
        Task<ServiceHostEnsureResult> Cancel(CancellationToken token)
        {
            cancellation.Cancel();
            return Task.FromResult(new ServiceHostEnsureResult { Error = "Cancelled" });
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ServiceHostStartupUpdateChecker.CheckBeforeServiceRecoveryAsync(ConnectionSteps(), Cancel, cancellation.Token));
    }
}
