using ColorVision.UI.Configs;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;

namespace ColorVision.UI.Tests;

public sealed class SystemMonitorProcessSampleTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly Action<SystemMonitors, object?> Tick =
        typeof(SystemMonitors).GetMethod("OnTimerTick", PrivateInstance)!
            .CreateDelegate<Action<SystemMonitors, object?>>();

    [Theory]
    [InlineData("active", true)]
    [InlineData("busy", false)]
    [InlineData("closed", false)]
    [InlineData("disposed", false)]
    public async Task ProcessCountsArePublishedOnlyForAnActiveDetailSample(string state, bool expectCounts)
    {
        var monitor = (SystemMonitors)RuntimeHelpers.GetUninitializedObject(typeof(SystemMonitors));
        monitor.Config = new SystemMonitorSetting();
        monitor.ThreadCount = -1;
        monitor.HandleCount = -1;
        SetField(monitor, "_activeDetailViewCount", 1);
        if (state == "busy")
            SetField(monitor, "_processSampleInProgress", 1);

        TaskCompletionSource<bool> uptime = new(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(SystemMonitors.OSUptime))
                uptime.TrySetResult(Application.Current.Dispatcher.CheckAccess());
        };

        WpfTestHost.Invoke(() =>
        {
            Exception? workerFailure = null;
            Thread worker = new(() =>
            {
                try { Tick(monitor, null); }
                catch (Exception ex) { workerFailure = ex; }
            }) { IsBackground = true };
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(10)));
            Assert.Null(workerFailure);

            // The UI callback is queued, but cannot run while this dispatcher action owns the thread.
            if (state == "closed")
                SetField(monitor, "_activeDetailViewCount", 0);
            else if (state == "disposed")
                SetField(monitor, "_isDisposed", true);
        });

        Assert.True(await uptime.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        WpfTestHost.Invoke(() =>
        {
            if (expectCounts)
            {
                Assert.True(monitor.ThreadCount > 0);
                Assert.True(monitor.HandleCount > 0);
            }
            else
            {
                Assert.Equal(-1, monitor.ThreadCount);
                Assert.Equal(-1, monitor.HandleCount);
            }
        });
    }

    private static void SetField(SystemMonitors monitor, string name, object value) =>
        typeof(SystemMonitors).GetField(name, PrivateInstance)!.SetValue(monitor, value);
}
