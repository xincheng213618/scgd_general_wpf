using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera.Local;

namespace ColorVision.UI.Tests;

public class CameraBackendRoutingTests
{
    [Fact]
    public void PreferenceAppliesAfterServiceClosesAndLocalPreferenceChangeKeepsCurrentOwner()
    {
        var state = new CameraBackendState(false);
        state.ObserveService(DeviceStatusType.Opened);
        state.SetPreference(true);
        Assert.False(state.RoutesLocally);
        Assert.False(state.OpensLocally);
        Assert.Equal(DeviceStatusType.Opened, state.Status);
        foreach (string command in new[] { "GetData", "GetAutoExpTime", "Close" })
        {
            state.BeginServiceCommand(command);
            state.EndServiceCommand();
        }
        state.ObserveService(DeviceStatusType.Closed);
        Assert.True(state.OpensLocally);
        Assert.False(state.RoutesLocally);
        state.BeginLocalOpen();
        state.SetLocalStatus(DeviceStatusType.Opened);
        state.SetPreference(false);
        Assert.True(state.RoutesLocally);
        Assert.True(state.OpensLocally);
        Assert.Equal(DeviceStatusType.Opened, state.Status);
        state.BeginLocalCommand();
        state.EndLocalCommand();
        state.SetLocalStatus(DeviceStatusType.Closed);
        Assert.False(state.OpensLocally);
        Assert.False(state.RoutesLocally);
        Assert.Equal(DeviceStatusType.Closed, state.Status);
    }

    [Fact]
    public void ServiceLossDoesNotReleaseObservedOwnership()
    {
        var state = new CameraBackendState(false);
        state.ObserveService(DeviceStatusType.Opened);
        state.ObserveService(DeviceStatusType.OffLine);
        Assert.Throws<InvalidOperationException>(() => state.BeginLocalOpen());
        state.SetPreference(true);
        Assert.False(state.OpensLocally);
        state.ObserveService(DeviceStatusType.Closed);
        state.SetPreference(true);
        state.BeginLocalOpen();
        Assert.True(state.LocalOwned);
    }
}
