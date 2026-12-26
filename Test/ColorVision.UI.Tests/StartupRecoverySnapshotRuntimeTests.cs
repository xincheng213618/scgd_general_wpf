using ColorVision.Update;

namespace ColorVision.UI.Tests;

public sealed class StartupRecoverySnapshotRuntimeTests
{
    [Fact]
    public void ConfirmedRestorePreparesBeforeBusyAndUsesTheSameSelectedSnapshot()
    {
        WpfTestHost.Invoke(() =>
        {
            List<string> calls = [];
            var window = new ApplicationSnapshotsWindow { IsRunningApplication = true };
            window.ValidateRuntimeOperation = () => calls.Add("validate");
            window.PrepareRuntimeOperation = dialog =>
            {
                Assert.Same(window, dialog);
                Assert.False(window.IsBusy);
                calls.Add("prepare");
            };
            ApplicationSnapshotInfo selected = CreateSnapshot();
            try
            {
                Task operation = window.RestoreConfirmedSnapshotAsync(selected, snapshot =>
                {
                    Assert.Same(selected, snapshot);
                    Assert.True(window.IsBusy);
                    calls.Add("restore");
                    return Task.CompletedTask;
                });
                Assert.True(operation.IsCompletedSuccessfully);
                Assert.Equal(new[] { "validate", "prepare", "validate", "restore" }, calls);
                Assert.False(window.IsBusy);
            }
            finally { window.Close(); }
        });
    }

    private static ApplicationSnapshotInfo CreateSnapshot() => new()
    {
        FilePath = @"C:\Snapshots\test.cvbackup", FileName = "test.cvbackup", Version = "1.0.0", VersionTarget = "",
        CreatedAt = DateTime.MinValue, SizeBytes = 0, IsDefault = false, IsUpdate = false, IsAutomatic = false,
    };
}
