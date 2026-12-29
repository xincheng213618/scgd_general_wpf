using ColorVision.Common.MVVM;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;

namespace ColorVision.UI.Tests;

public sealed class DevicePropertyWindowTests
{
    [Fact]
    public void PropertiesOpensTheEditorDirectlyWhenItIsTheOnlyCard() => WpfTestHost.Invoke(() =>
    {
        using var device = new DeviceService<DeviceServiceConfig>(new() { Code = "edit-only", Name = "Sensor", Value = "{}" });
        bool opened = false;
        device.EditCommand = new RelayCommand(_ => opened = true);

        device.PropertyCommand.Execute(null);

        Assert.True(opened);
    });
}
