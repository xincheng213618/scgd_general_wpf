using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.PhyCameras.Configs;
using cvColorVision;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

/// <summary>Routes the SDK's synchronous wheel operations to the selected local controller.</summary>
internal sealed class LocalCameraWheelBinding
{
    // Keep the unmanaged thunk alive independently of WPF device lifetime. A callback outside an
    // active operation fails closed, even during native teardown or after a failed disconnect.
    private static readonly cvCameraCSLib.FilterWheelCallbackV1 Callback = Dispatch;
    private static readonly ConcurrentDictionary<IntPtr, LocalCameraWheelLease> Active = new();
    private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(typeof(LocalCameraWheelBinding));
    private readonly IntPtr handle;
    private readonly Func<bool> isCurrent;
    private readonly string code;
    internal DeviceCfwPort Wheel { get; }

    internal LocalCameraWheelBinding(IntPtr handle, DeviceCfwPort wheel)
    {
        this.handle = handle;
        Wheel = wheel;
        code = wheel.Code;
        isCurrent = wheel.CapturePortCommandOwnership(wheel.DService);
    }

    internal static DeviceCfwPort Resolve(DeviceCamera camera, string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new InvalidOperationException(EngineLocalization.Get("请选择本地滤轮设备。"));
        var devices = ServiceManager.Current?.DeviceServices.OfType<DeviceCfwPort>() ?? [];
        var matches = devices.Where(wheel => string.Equals(wheel.Code, code, StringComparison.Ordinal)
            && SameConfigurationSource(camera, wheel)).Take(2).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException($"当前相机配置中{(matches.Length == 0 ? "找不到" : "存在多个")}编码为 {code} 的滤轮，请重新选择滤轮设备。");
        return matches[0];
    }

    private static bool SameConfigurationSource(DeviceCamera camera, DeviceCfwPort wheel)
    {
        if (camera.SysResourceModel.Id > 0)
            return wheel.SysResourceModel.Id > 0 && camera.ResultDatabaseEndpoint != null
                && ReferenceEquals(camera.ResultDatabaseEndpoint, wheel.ResultDatabaseEndpoint);
        return SysResourceDao.IsLocalId(camera.SysResourceModel.Id) && SysResourceDao.IsLocalId(wheel.SysResourceModel.Id)
            && ReferenceEquals(camera.LocalConfigurationResourceDao ?? SysResourceDao.Instance,
                wheel.LocalConfigurationResourceDao ?? SysResourceDao.Instance);
    }

    internal void Register()
    {
        int result;
        try { result = cvCameraCSLib.CM_SetFilterWheelCallbackV1(handle, Callback, handle); }
        catch (EntryPointNotFoundException error)
        {
            throw new InvalidOperationException("当前相机 SDK 不支持直连本地滤轮，请更新配套的 cvCamera.dll，或切回串口兼容模式。", error);
        }
        if (result != cvErrorDefine.CV_ERR_SUCCESS)
            throw LocalCameraCaptureService.CreateNativeException("注册本地滤轮回调失败", result);
    }

    internal void Unregister()
    {
        int result = cvCameraCSLib.CM_SetFilterWheelCallbackV1(handle, null, IntPtr.Zero);
        if (result != cvErrorDefine.CV_ERR_SUCCESS)
            throw LocalCameraCaptureService.CreateNativeException("注销本地滤轮回调失败", result);
    }

    internal IDisposable Reserve(CFWPORT settings)
    {
        void EnsureBinding()
        {
            if (!settings.IsLocalWheelEnabled || settings.NDBindDeviceCode != code || !isCurrent())
                throw new InvalidOperationException("本地滤轮绑定或配置已更改，请关闭相机后重新连接。");
        }
        var lease = Wheel.ReserveLocalCameraCapture(EnsureBinding);
        if (Active.TryAdd(handle, lease)) return new Operation(handle);
        lease.Dispose();
        throw new InvalidOperationException("当前相机正在使用本地滤轮。");
    }

    private sealed class Operation(IntPtr handle) : IDisposable
    {
        private IntPtr key = handle;
        public void Dispose()
        {
            IntPtr current = Interlocked.Exchange(ref key, IntPtr.Zero);
            if (current != IntPtr.Zero && Active.TryRemove(current, out var lease)) lease.Dispose();
        }
    }

    private static int Dispatch(IntPtr context, int target, out int actual)
    {
        actual = -1;
        try
        {
            if (target < -1 || !Active.TryGetValue(context, out var lease)) return 0;
            actual = lease.Execute(target == -1 ? null : target);
            return cvErrorDefine.CV_ERR_SUCCESS;
        }
        catch (Exception error)
        {
            // Never let managed exceptions cross the SDK callback boundary.
            Log.Error($"本地相机滤轮指令失败，目标孔位 {target}（-1 为读位）。", error);
            return 0;
        }
    }
}
