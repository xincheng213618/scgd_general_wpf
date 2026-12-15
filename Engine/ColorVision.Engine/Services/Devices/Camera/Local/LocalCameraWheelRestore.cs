using ColorVision.Engine.Services.Devices.CfwPort;
using cvColorVision;
using FlowEngineLib.Algorithm;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

internal static class LocalCameraWheelRestore
{
    private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(typeof(LocalCameraWheelRestore));

    // Called under the camera session lock. Direct control owns the wheel for the entire operation.
    // A serial bridge instead acquires its own reservation on the reader thread for each command.
    internal static void Run(DeviceCamera device, IntPtr handle,
        IReadOnlyList<(ImageChannelType ChannelType, int CfwPort)>? captureChannels, Action capture)
    {
        var wheel = device.PhyCamera?.Config.CFW ?? device.Config.CFW;
        var session = device.LocalCameraSession;
        if (device.Config.CameraMode != CameraMode.CV_MODE || session?.OpenedMode == TakeImageMode.Live)
        {
            capture();
            return;
        }
        var direct = session?.BoundWheel;
        if (wheel.IsLocalWheelEnabled && direct == null)
            throw new InvalidOperationException("尚未连接绑定的本地滤轮，请关闭相机后重新连接。");
        using var operation = direct?.Reserve(wheel);
        if (direct != null && captureChannels?.Any(channel => channel.CfwPort < 0 || channel.CfwPort >= direct.Wheel.Config.Ports) == true)
            throw new InvalidOperationException("相机通道孔位超出绑定滤轮的范围，请检查 CFW 通道配置。");
        if (!wheel.RestorePositionAfterCapture || (!wheel.IsLocalWheelEnabled && (!wheel.IsUseCFW || !wheel.IsCOM)))
        {
            capture();
            return;
        }
        if (direct == null && session?.HasPreparedSerialWheel(wheel) != true)
            throw new InvalidOperationException("相机当前连接与滤轮串口配置不一致，请关闭相机后重新连接。");

        int Read()
        {
            int result = cvCameraCSLib.CM_GetPort(handle, out int port);
            if (result != cvErrorDefine.CV_ERR_SUCCESS)
                throw LocalCameraCaptureService.CreateNativeException("读取相机滤轮孔位失败", result);
            return port;
        }

        void Move(int port)
        {
            int result = cvCameraCSLib.CM_SetPort(handle, port);
            if (result != cvErrorDefine.CV_ERR_SUCCESS)
                throw LocalCameraCaptureService.CreateNativeException($"相机滤轮切回孔位 {port} 失败", result);
        }

        DeviceCfwPort? FindBridge()
        {
            string? cameraCode = device.PhyCamera?.Code ?? device.Config.CameraCode;
            if (string.IsNullOrWhiteSpace(cameraCode) || ServiceManager.Current is not { } manager) return null;
            var bridges = manager.DeviceServices.OfType<DeviceCfwPort>()
                .Where(d => string.Equals(d.Config.SN, cameraCode, StringComparison.OrdinalIgnoreCase) && d.LocalSession.HasCameraBridge)
                .Take(2).ToArray();
            if (bridges.Length > 1) throw new InvalidOperationException("同一物理相机匹配了多个滤轮兼容串口，请检查滤轮设备的相机绑定。");
            return bridges.FirstOrDefault();
        }

        int Resolve(int observed)
        {
            var bridge = direct?.Wheel ?? FindBridge();
            if (bridge == null || bridge.DisplayConfig.WheelCount != 2) return observed;
            var channels = captureChannels ?? LocalCameraCaptureService.GetChannelConfigs(device, device.Config.IsExpThree ? 3 : 1);
            return SelectReturnPort(observed, bridge.Config.Ports, bridge.DisplayConfig.SecondWheelStart,
                channels.Select(channel => channel.CfwPort), bridge.LocalSession.LastConfirmedInRange);
        }

        Run(Read, Move, capture, Resolve);
    }

    // NOW returns only the last addressed wheel. Never use a drop-down target as evidence of where the optics are.
    internal static int SelectReturnPort(int observed, int total, int split, IEnumerable<int> cameraPorts,
        Func<int, int, int?> lastConfirmedInRange)
    {
        if (total is not (6 or 12) || split <= 0 || split >= total || observed < 0 || observed >= total)
            throw new InvalidOperationException("滤轮读位与双轮孔位配置不一致，请检查总孔位数和第二轮起始孔位。");
        int[] ports = cameraPorts.ToArray();
        if (ports.Length == 0 || ports.Any(port => port < 0 || port >= total || (port < split) != (ports[0] < split)))
            throw new InvalidOperationException("相机通道孔位越界或跨越两只滤轮，无法确定拍照后需要恢复的滤轮。");
        var (start, end) = ports[0] < split ? (0, split) : (split, total);
        if (observed >= start && observed < end) return observed;
        if (lastConfirmedInRange(start, end) is int last && last >= start && last < end) return last;
        throw new InvalidOperationException("本次连接尚未确认相机光路轮的位置，请先在滤色轮面板切到所需光路孔位，再拍照。");
    }

    internal static void Run(Func<int> read, Action<int> move, Action capture, Func<int, int>? resolve = null)
    {
        int observed = read();
        if (observed is < 0 or >= 12) throw new InvalidOperationException($"拍照前滤轮读位无效（{observed}）。");
        int original = resolve?.Invoke(observed) ?? observed;
        if (original is < 0 or >= 12) throw new InvalidOperationException($"滤轮恢复孔位无效（{original}）。");

        Exception? captureError = null;
        try { capture(); }
        catch (Exception error) { captureError = error; }

        // Even cancellation must finish the return trip before the next spectrometer measurement.
        try
        {
            move(original);
            int actual = read();
            if (actual != original) throw new InvalidOperationException($"实际读回孔位 {actual}。");
            Log.Info($"相机滤轮拍前读位 {observed}，拍后恢复孔位 {original}，已读回确认。");
        }
        catch (Exception error)
        {
            var failure = new InvalidOperationException($"拍照后未能确认滤轮已恢复到孔位 {original}，请先检查光路再测量。{error.Message}", error);
            if (captureError != null) throw new AggregateException("取图和恢复滤轮均失败。", captureError, failure);
            throw failure;
        }
        if (captureError != null) ExceptionDispatchInfo.Capture(captureError).Throw();
    }
}
