using ColorVision.Engine.Messages;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Templates.AutoFocus;
using ColorVision.UI;
using ProjectARVRPro.Services;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ProjectARVRPro.Tests;

[Collection(nameof(SocketControlTestGroup))]
public sealed class LuxVidMeasurementTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData("REMOVED", LuxVidMeasurementMode.GetPosition, "找不到 VID 相机")]
    [InlineData(CameraScope.VidCode, LuxVidMeasurementMode.FineFocus, "仅支持本地相机")]
    public async Task InvalidVidCameraSettingsAreRejected(string code, LuxVidMeasurementMode mode, string expectedError)
    {
        using var camera = new CameraScope(DeviceStatusType.Closed, mode);
        Task<double?> measurement = null!;
        ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            ProjectARVRProConfig.Instance.LuxVidCameraCode = code;
            camera.Device.DisplayConfig.UseLocalCamera = false;
            measurement = LuxDeviceMeasurements.MeasureVidAsync(CancellationToken.None);
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => measurement.WaitAsync(Timeout));
        Assert.Contains(expectedError, error.Message);
    }

    [Fact]
    public async Task FineFocusBindsToTheHostLocalCommandWithoutSendingMqtt()
    {
        using var camera = new CameraScope(DeviceStatusType.Opened, LuxVidMeasurementMode.FineFocus);
        Task<MsgReturn?> completion = null!;
        MsgRecord command = null!;
        ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            // Invalid range stops the real host command before it reaches a native camera.
            var template = new AutoFocusParam { MinPosition = 10, MaxPosition = 10 };
            command = LocalVidFocus.ForCamera(camera.Device).Measure(camera.Device, template, CancellationToken.None, fineOnly: true);
            completion = LuxDeviceMeasurements.WaitForResultAsync(command, CancellationToken.None);
        });
        Assert.Null(await completion.WaitAsync(Timeout));
        Assert.Equal("AutoFocus", command.MsgSend.EventName);
        Assert.Equal(CameraScope.VidCode, command.MsgSend.DeviceCode);
        Assert.Contains("范围下限", command.MsgReturn.Message);
    }

    internal sealed class CameraScope : IDisposable
    {
        internal const string VidCode = "VID.TEST.DEVICE";
        internal const string OtherCode = "MAIN.TEST.DEVICE";
        private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo ManagerField = typeof(ServiceManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly ServiceManager? previousManager = ServiceManager.Current;
        private readonly IConfigService previousConfig = ConfigService.Instance;
        private ServiceManager manager = null!;
        internal DeviceCamera Device { get; private set; } = null!;

        internal CameraScope(DeviceStatusType status, LuxVidMeasurementMode mode = LuxVidMeasurementMode.AutoFocus)
        {
            ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
            {
                ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
                var config = ProjectARVRProConfig.Instance;
                config.LuxVidMode = mode;
                config.LuxVidCameraCode = VidCode;
                Device = CreateCamera(VidCode, "VID100", status);
                manager = (ServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(ServiceManager));
                manager.DeviceServices = [CreateCamera(OtherCode, "SV6100_Camera", status), Device];
                ManagerField.SetValue(null, manager);
            });
        }

        private static DeviceCamera CreateCamera(string code, string name, DeviceStatusType status)
        {
            var device = (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));
            device.SysResourceModel = new SysResourceModel { Code = code, Name = name };
            device.Config = new ConfigCamera { Code = code };
            var backend = new CameraBackendState(false);
            backend.SetLocalStatus(status);
            typeof(DeviceCamera).GetField("<CameraBackend>k__BackingField", PrivateInstance)!.SetValue(device, backend);
            return device;
        }

        public void Dispose() => ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            (typeof(ServiceManager).GetField("_copilotAgentExtensionRegistration", PrivateInstance)!.GetValue(manager) as IDisposable)?.Dispose();
            ManagerField.SetValue(null, previousManager);
            DisplayConfigManager.Instance.Configs.TryRemove(VidCode, out _);
            ConfigService.SetInstance(previousConfig);
        });
    }
}
