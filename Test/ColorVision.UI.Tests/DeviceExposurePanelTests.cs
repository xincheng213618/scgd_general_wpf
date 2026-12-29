using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Spectrum;
using Newtonsoft.Json.Linq;

namespace ColorVision.UI.Tests;

public sealed class DeviceExposurePanelTests
{
    [Fact]
    public void AveragingCountsStartAtOneAndCannotRestoreANonpositiveValue()
    {
        Assert.Equal(1, new DisplayCameraConfig().AvgCount);
        Assert.Equal(1, new DisplaySpectrumConfig().AveNum);
        var camera = JObject.Parse("""{"AvgCount":0}""").ToObject<DisplayCameraConfig>()!;
        var spectrum = JObject.Parse("""{"AveNum":-2,"MaxAveNum":0}""").ToObject<DisplaySpectrumConfig>()!;
        Assert.Equal((1, 1, 1), (camera.AvgCount, spectrum.AveNum, spectrum.MaxAveNum));
        camera.AvgCount = spectrum.AveNum = 4;
        Assert.Equal((4, 4), (camera.AvgCount, spectrum.AveNum));
    }

    [Fact]
    public void CalculatedIntegrationTimeCanExceedTheLimitButManualEditsCannot()
    {
        var settings = new DisplaySpectrumConfig { MaxIntTime = 6000, IntTime = 12500.25 };
        Assert.Equal(12500.25, settings.PanelIntTime);

        settings.PanelIntTime = 9001;
        Assert.Equal(settings.MaxIntTime, settings.IntTime);
    }

    [Fact]
    public void ServiceConnectionDoesNotEnableLocalIntegrationOrResetAutomaticExposure() => WpfTestHost.Invoke(() =>
    {
        var previous = ConfigService.Instance;
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            using var device = new DeviceSpectrum(new() { Id = -3, Code = "panel-spectrum", Value = "{}" });
            device.SpectrumBackend.SetLocalStatus(DeviceStatusType.Opened);
            Assert.True(device.CalculateIntegrationTimeCommand.CanExecute(null));
            device.DisplayConfig.IsAutoIntTime = true;
            device.SpectrumBackend.SetLocalStatus(DeviceStatusType.Closed);
            device.DisplayConfig.UseLocalSpectrum = false;
            device.DService.DeviceStatus = DeviceStatusType.Opened;

            Assert.Equal(DeviceStatusType.Closed, device.LocalConnectionStatus);
            Assert.False(device.CalculateIntegrationTimeCommand.CanExecute(null));
            Assert.True(device.DisplayConfig.IsAutoIntTime);
        }
        finally { TestEnvironment.SetConfig(previous); }
    });
}
