using ColorVision.Database;
using ColorVision.Engine;
using System.IO;
using System.Windows;

namespace ColorVision.UI.Tests;

public sealed class MySqlConnectedEndpointTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(8);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OlderValidationCannotPublishSuccessOrFailureAfterANewerConnection(bool oldFails)
    {
        _ = WpfTestHost.Invoke(() => Application.Current.Dispatcher);
        using var control = new MySqlControl();
        List<bool> published = [];
        control.MySqlConnectChanged += (_, _) =>
        {
            Assert.True(Application.Current.Dispatcher.CheckAccess());
            published.Add(control.IsConnect);
        };

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var config = new MySqlConfig { Host = "localhost", Database = "synthetic" };
        Task<MySqlConnectionAttempt> older = control.ConnectCoreAsync(config, (_, _) =>
        {
            started.SetResult();
            if (!release.Wait(TestTimeout)) throw new TimeoutException();
            if (oldFails) throw new IOException("Synthetic connection failure.");
        });

        try
        {
            await started.Task.WaitAsync(TestTimeout);
            MySqlConnectionAttempt newer = await control.ConnectCoreAsync(config, (_, _) => { }).WaitAsync(TestTimeout);
            MySqlConnectedEndpoint current = Assert.IsType<MySqlConnectedEndpoint>(control.ConnectedEndpoint);
            release.Set();
            MySqlConnectionAttempt obsolete = await older.WaitAsync(TestTimeout);

            Assert.Equal(MySqlConnectOutcome.Connected, newer.Outcome);
            Assert.True(newer.IsCurrent);
            Assert.Equal(MySqlConnectOutcome.Superseded, obsolete.Outcome);
            Assert.False(obsolete.IsCurrent);
            Assert.False(MySqlInitializer.ShouldRepairLocalConnection(obsolete));
            Assert.Same(current, control.ConnectedEndpoint);
            Assert.Equal(new[] { false, false, true }, published);
        }
        finally
        {
            release.Set();
            await older.WaitAsync(TestTimeout);
        }
    }
}
