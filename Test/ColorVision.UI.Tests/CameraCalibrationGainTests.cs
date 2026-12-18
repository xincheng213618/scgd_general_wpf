using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.PhyCameras.Group;

namespace ColorVision.UI.Tests;

public sealed class CameraCalibrationGainTests
{
    [Fact]
    public void SelectedCalibrationAppliesMatchingGroupGain()
    {
        StaTest.Run(() =>
        {
            CalibrationParam calibration = new() { Id = 42, CalibrationMode = "calibration1" };
            GroupResource other = CreateGroup("other", 12);
            GroupResource selected = CreateGroup("calibration1", 53);
            DisplayCameraConfig displayConfig = new() { Gain = 17 };

            CalibrationGroupGainResolver.Synchronize(displayConfig, calibration, [other, selected]);

            Assert.Equal(53f, displayConfig.Gain);
            Assert.True(displayConfig.IsGainControlledByCalibrationGroup);
        });
    }

    [Fact]
    public void EmptyCalibrationPreservesManualGain()
    {
        StaTest.Run(() =>
        {
            CalibrationParam calibration = new() { Id = -1, CalibrationMode = "calibration1" };
            DisplayCameraConfig displayConfig = new()
            {
                Gain = 17,
                IsGainControlledByCalibrationGroup = true
            };

            CalibrationGroupGainResolver.Synchronize(displayConfig, calibration, [CreateGroup("calibration1", 53)]);

            Assert.Equal(17f, displayConfig.Gain);
            Assert.False(displayConfig.IsGainControlledByCalibrationGroup);
        });
    }

    private static GroupResource CreateGroup(string name, int gain) => new(new SysResourceModel
    {
        Name = name,
        Value = $"{{\"Gain\":{gain}}}"
    });
}
