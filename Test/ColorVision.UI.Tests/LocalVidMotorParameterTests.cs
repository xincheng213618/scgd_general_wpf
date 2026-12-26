using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras.Configs;
using cvColorVision;

namespace ColorVision.UI.Tests;

public sealed class LocalVidMotorParameterTests
{
    private static readonly VidMotorSpeedParameters DriveValues = new(180000, 155000, 165000, 310000, 8300, 390);
    private static readonly VidMotorSpeedParameters ConfiguredValues = new(250000, 200000, 210000, 409600, 10000, 500);

    [Fact]
    public void OpeningAndReusingTheCameraDoesNotReadOrWriteSpeedRegisters()
    {
        var native = new LocalCameraMotorTests.FakeMotor { ActiveVidSpeedParameters = DriveValues };
        using var session = CreateCamera(native);

        session.Open("camera", TakeImageMode.Live, 8);
        session.Open("camera", TakeImageMode.Live, 8);

        Assert.True(session.CanEditVidMotorSpeedParameters);
        Assert.Equal(new[] { "open", "configure" }, native.Events);
        Assert.Empty(native.VidOperations);
        Assert.Equal(DriveValues, native.ActiveVidSpeedParameters);
    }

    private static LocalCameraSession CreateCamera(LocalCameraMotorTests.FakeMotor native, MotorConfig? motorConfig = null)
    {
        var config = LocalCameraMotorTests.Configuration();
        config.MotorConfig = motorConfig ?? CreateConfig();
        return new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: native);
    }

    private static MotorConfig CreateConfig() => new()
    {
        IsUseMotor = true,
        IsCameraLinkage = true,
        SzComName = "COM792",
        RunSpeed = ConfiguredValues.RunSpeed,
        RunAcceleration = ConfiguredValues.RunAcceleration,
        Deceleration = ConfiguredValues.Deceleration,
        HomeAcceleration = ConfiguredValues.HomeAcceleration,
        HomeHightSpeed = ConfiguredValues.HomeHighSpeed,
        HomeLowSpeed = ConfiguredValues.HomeLowSpeed,
    };
}
