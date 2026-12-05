using System.Reflection;
using WindowsServicePlugin.ServiceManager;

namespace ColorVision.UI.Tests;

public sealed class WindowsServiceRefreshTests
{
    private static readonly Action<ServiceEntry, IReadOnlySet<string>?> RefreshFromSnapshot =
        typeof(ServiceEntry).GetMethod("RefreshStatusFromSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action<ServiceEntry, IReadOnlySet<string>?>>();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingServiceUsesTheOrdinaryStatusAndKeepsItsExecutableHint(bool hasSnapshot)
    {
        string name = $"ColorVisionOfflineMissing_{Guid.NewGuid():N}";
        ServiceEntry CreateStaleEntry() => new()
        {
            ServiceName = name,
            IsInstalled = true,
            IsRunning = true,
            StatusText = "previous status",
            VersionText = "previous version",
            ExePath = "previous executable"
        };
        ServiceEntry ordinary = CreateStaleEntry();
        ordinary.RefreshStatus();
        ServiceEntry batched = CreateStaleEntry();

        RefreshFromSnapshot(batched, hasSnapshot ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null);

        Assert.False(batched.IsInstalled);
        Assert.False(batched.IsRunning);
        Assert.Equal(ordinary.StatusText, batched.StatusText);
        Assert.Empty(batched.VersionText);
        Assert.Equal("previous executable", batched.ExePath);
    }

    [Fact]
    public void NameSnapshotIsUsedEvenWhenServiceStatusIsUnavailable()
    {
        var entry = new ServiceEntry
        {
            ServiceName = $"ColorVisionOfflineMissing_{Guid.NewGuid():N}",
            IsRunning = true
        };
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase) { entry.ServiceName.ToUpperInvariant() };

        RefreshFromSnapshot(entry, names);

        Assert.True(entry.IsInstalled);
        Assert.False(entry.IsRunning);
    }
}
