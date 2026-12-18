using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.CfwPort.Local;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.UI;
using cvColorVision;
using Newtonsoft.Json;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ColorVision.UI.Tests;

public sealed class LocalCameraWheelBindingTests
{
    private sealed class MemoryWheel : ILocalCfwPortTransport
    {
        public int Current = 9;
        public List<int> Moves { get; } = [];
        public bool Timeout;
        public Action? OnOpen;
        public void Open(LocalCfwPortConnection config) => OnOpen?.Invoke();
        public void Close() { }
        public void SetPort(int port) { Moves.Add(port); Current = port; }
        public int ReadPort(int timeout) => Timeout ? throw new TimeoutException() : Current;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NativeCallbacksDriveTheBoundWheelWithoutOpeningACameraOrSerialPort(bool restore)
    {
        var transport = new MemoryWheel();
        await using var wheelSession = new LocalCfwPortSession(transport);
        var services = typeof(ServiceManager).GetField("_instance", BindingFlags.NonPublic | BindingFlags.Static)!;
        var physical = typeof(PhyCameraManager).GetField("_instance", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previousServices = services.GetValue(null);
        var previousPhysical = physical.GetValue(null);
        var previousConfig = ConfigService.Instance;
        var camera = (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));
        camera.SysResourceModel = new SysResourceModel { Id = -3, Code = "CV.Direct" };
        camera.Config = new ConfigCamera { CameraMode = CameraMode.CV_MODE, CameraModel = CameraModel.QHY_USB };
        var settings = camera.Config.CFW;
        settings.IsUseCFW = true;
        settings.ControlMode = CfwControlMode.LocalDevice;
        settings.RestorePositionAfterCapture = restore;
        var native = new LocalCameraNative(camera);
        using var session = new LocalCameraSession(native, new CameraBackendState(true), camera.Config);
        typeof(DeviceCamera).GetField("<LocalCameraSession>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(camera, session);
        DeviceCfwPort? wheel = null;
        try
        {
            WpfTestHost.Invoke(() =>
            {
                TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
                var manager = (ServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(ServiceManager));
                manager.DeviceServices = [camera];
                services.SetValue(null, manager);
                var cameras = (PhyCameraManager)RuntimeHelpers.GetUninitializedObject(typeof(PhyCameraManager));
                cameras.PhyCameras = [];
                physical.SetValue(null, cameras);
                string wheelCode = $"CFW.Direct.{Guid.NewGuid():N}";
                DisplayConfigManager.Instance.Object[wheelCode] = Newtonsoft.Json.Linq.JObject.Parse("""
                    {"UseLocalCfwPort":true,"EnableCameraCompatibility":true,"CameraCompatibilityPort":"COM8951",
                     "WheelCount":2,"SecondWheelStart":5}
                    """);
                wheel = new DeviceCfwPort(new SysResourceModel
                {
                    Id = -4, Code = wheelCode,
                    Value = JsonConvert.SerializeObject(new ConfigCfwPort { SzComName = "COM8951", Ports = 12, Delay = 0 })
                }, wheelSession);
                manager.DeviceServices.Add(wheel);
                Assert.True(wheel.DisplayConfig.UseLocalCfwPort);
                Assert.Equal(2, wheel.DisplayConfig.WheelCount);
                settings.NDBindDeviceCode = wheel.Code;
            });
            Assert.Same(wheel, LocalCameraWheelBinding.Resolve(camera, settings.NDBindDeviceCode));
            Assert.Throws<InvalidOperationException>(() => LocalCameraWheelBinding.Resolve(camera, "unknown"));
            Assert.Throws<InvalidOperationException>(() => LocalCameraWheelBinding.Resolve(camera, ""));
            Assert.Throws<InvalidOperationException>(() => LocalCameraWheelRestore.Run(camera, IntPtr.Zero, null, () => Assert.Fail("unprepared")));
            var connection = wheel!.LocalConnection;

            // Only allocate the SDK manager. Never enumerate, open or acquire from a physical camera.
            IntPtr handle = native.Initialize();
            try
            {
                Assert.Null(wheelSession.Endpoint);
                native.PrepareMeasurement(handle);
                Assert.Equal(connection.PortName, wheelSession.Endpoint);
                Assert.Equal(DeviceStatusType.Opened, wheel.DService.DeviceStatus);
                Assert.Equal(9, wheelSession.LastConfirmedInRange(5, 12));
                Assert.Empty(transport.Moves);
                await wheelSession.ExecuteAsync("SetPort", connection, 2);

                transport.Timeout = true;
                Assert.Throws<InvalidOperationException>(() => native.PrepareMeasurement(handle));
                Assert.Null(native.BoundWheel);
                transport.Timeout = false;
                native.PrepareMeasurement(handle);
                Assert.NotNull(native.BoundWheel);
                Assert.Null(native.PreparedSerialWheel);
                Assert.Equal(new[] { 2 }, transport.Moves);
                Assert.NotEqual(1, cvCameraCSLib.CM_GetPort(handle, out _)); // outside a reservation
                var channels = new[] { (ImageChannelType.Gray_Y, 5), (ImageChannelType.Gray_X, 6), (ImageChannelType.Gray_Z, 7) };
                LocalCameraWheelRestore.Run(camera, handle, channels, () =>
                {
                    Assert.Throws<InvalidOperationException>(() => wheel.DService.ReserveForCalibration());
                    Assert.Equal(1, cvCameraCSLib.CM_GetPort(handle, out int idle));
                    Assert.Equal(2, idle);
                    foreach (int port in new[] { 5, 6, 7, 5 })
                        Assert.Equal(1, cvCameraCSLib.CM_SetPort(handle, port));
                });
                Assert.Equal(restore ? new[] { 2, 5, 6, 7, 5, 9 } : new[] { 2, 5, 6, 7, 5 }, transport.Moves);
                Assert.Equal(2, wheelSession.LastConfirmedInRange(0, 5));
                Assert.Equal(restore ? 9 : 5, wheelSession.LastConfirmedInRange(5, 12));

                Assert.Throws<OperationCanceledException>(() => LocalCameraWheelRestore.Run(camera, handle, channels, () =>
                {
                    Assert.Equal(1, cvCameraCSLib.CM_SetPort(handle, 7));
                    throw new OperationCanceledException();
                }));
                Assert.Equal(restore ? 9 : 7, transport.Current);
                using (wheel.DService.ReserveForCalibration())
                    Assert.Throws<InvalidOperationException>(() => LocalCameraWheelRestore.Run(camera, handle, channels, () => Assert.Fail("busy")));
                await wheelSession.ExecuteAsync("Close", connection);
                transport.OnOpen = () => settings.NDBindDeviceCode = "changed";
                int moves = transport.Moves.Count;
                Assert.Throws<InvalidOperationException>(() => LocalCameraWheelRestore.Run(camera, handle, channels, () => Assert.Fail("rebound during open")));
                Assert.Equal("changed", settings.NDBindDeviceCode);
                Assert.Equal(moves, transport.Moves.Count);
                Assert.Throws<InvalidOperationException>(() => LocalCameraWheelRestore.Run(camera, handle, channels, () => Assert.Fail("stale")));
                native.Close(handle);
                Assert.Null(native.BoundWheel);
                using var released = wheel.ReserveLocalCameraCapture();
            }
            finally { native.Release(handle); }
        }
        finally
        {
            WpfTestHost.Invoke(() =>
            {
                wheel?.Dispose();
                services.SetValue(null, previousServices);
                physical.SetValue(null, previousPhysical);
                TestEnvironment.SetConfig(previousConfig);
            });
        }
    }
}
