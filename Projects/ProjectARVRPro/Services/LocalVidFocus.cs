using ColorVision.Engine.Messages;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Templates.AutoFocus;
using cvColorVision;
using ProjectARVRPro.ImageExport;
using System.Reflection;

namespace ProjectARVRPro.Services;

// Bind the local host commands used by this project's supported ColorVision versions.
internal sealed class LocalVidFocus(
    Func<DeviceCamera, string, TakeImageMode, int, MsgRecord> open,
    Func<DeviceCamera, AutoFocusParam, CancellationToken, bool, MsgRecord> focus,
    LocalVidFocus.PrepareFocus? prepareSelected)
{
    internal delegate Func<CancellationToken, MsgRecord> PrepareFocus(DeviceCamera camera, bool fineOnly, bool captureEvidence);
    private static readonly Lazy<LocalVidFocus?> HostCommands = new(BindHostCommands);
    private static readonly Func<DisplayCameraConfig, bool>? UsesDeviceFocus =
        typeof(DisplayCameraConfig).GetProperty("UseLocalAutoFocus")?.GetMethod?.CreateDelegate<Func<DisplayCameraConfig, bool>>();

    internal static LocalVidFocus ForCamera(DeviceCamera camera)
    {
        if (!camera.RoutesLocally && (!camera.DisplayConfig.UseLocalCamera || camera.DService.DeviceStatus > DeviceStatusType.Closed))
            throw new InvalidOperationException("VID 测量仅支持本地相机。请先关闭服务相机会话，再为所选相机启用本地取图。");
        return HostCommands.Value ?? throw new InvalidOperationException("当前 ColorVision 宿主缺少 VID 测量所需的本地相机命令，请更新宿主。");
    }

    internal MsgRecord Open(DeviceCamera camera) =>
        open(camera, camera.Config.CameraID, camera.Config.TakeImageMode, (int)camera.Config.ImageBpp);

    internal Func<CancellationToken, MsgRecord>? Prepare(DeviceCamera camera, LuxVidMeasurementMode mode, bool captureEvidence)
    {
        if (mode == LuxVidMeasurementMode.GetPosition) return null;
        bool fineOnly = mode == LuxVidMeasurementMode.FineFocus;
        if (prepareSelected != null) return prepareSelected(camera, fineOnly, captureEvidence);

        // Older hosts only expose explicit template commands. Never substitute a stale template for a local selection.
        DisplayCameraConfig display = camera.DisplayConfig;
        if (UsesDeviceFocus?.Invoke(display) == true)
            throw new InvalidOperationException("当前 ColorVision 宿主不支持 VID 使用本机聚焦参数，请更新宿主。");
        var template = TemplateAutoFocus.Params.ElementAtOrDefault(display.AutoFocusTemplateIndex)?.Value;
        if (template == null) throw new InvalidOperationException($"请先在 VID 相机“{camera.Name}”上选择自动对焦模板。");
        return stop => captureEvidence ? VidFocusImageExport.Measure(camera, template, stop, fineOnly)
            : focus(camera, template, stop, fineOnly);
    }

    private static LocalVidFocus? BindHostCommands()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var openMethod = typeof(DeviceCamera).GetMethod("OpenLocalCamera", flags, [typeof(string), typeof(TakeImageMode), typeof(int)]);
        var focusMethod = typeof(DeviceCamera).GetMethod("AutoFocusLocally", flags, [typeof(AutoFocusParam), typeof(CancellationToken), typeof(bool)]);
        var prepareMethod = typeof(DeviceCamera).GetMethod("PrepareSelectedAutoFocus", [typeof(bool), typeof(bool)]);
        if (openMethod?.ReturnType != typeof(MsgRecord) || focusMethod?.ReturnType != typeof(MsgRecord)) return null;
        return new(openMethod.CreateDelegate<Func<DeviceCamera, string, TakeImageMode, int, MsgRecord>>(),
            focusMethod.CreateDelegate<Func<DeviceCamera, AutoFocusParam, CancellationToken, bool, MsgRecord>>(),
            prepareMethod?.CreateDelegate<PrepareFocus>());
    }
}
