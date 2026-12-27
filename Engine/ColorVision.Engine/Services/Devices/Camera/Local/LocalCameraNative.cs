using cvColorVision;
using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using System.Text.RegularExpressions;

namespace ColorVision.Engine.Services.Devices.Camera.Local
{
    internal sealed class LocalCameraStartupCleanupException(Exception failure, Exception cleanup)
        : AggregateException("本地相机启动失败，滤光轮串口尚未释放。", failure, cleanup)
    {
    }

    internal readonly record struct CameraSensorRoi(uint X, uint Y, uint Width, uint Height)
    {
        public override string ToString() => FormattableString.Invariant($"({X},{Y},{Width},{Height})");
    }

    internal interface ILocalCameraNative
    {
        IReadOnlyList<string> GetCameraIds();
        IntPtr Initialize();
        bool IsOpen(IntPtr handle);
        LocalCalibrationRoi OpenedCalibrationRoi { get; }
        (string Port, uint BaudRate)? PreparedSerialWheel => null;
        LocalCameraWheelBinding? BoundWheel => null;
        void PrepareMeasurement(IntPtr handle);
        int Open(IntPtr handle, string cameraId, (CameraModel Model, CameraMode Mode) cameraType, TakeImageMode mode, int bpp,
            bool useHikMvs, int hikBayerQuality, bool hikOutputBgr, HikIpChange? approvedIp = null);
        int SwitchMode(IntPtr handle, TakeImageMode mode, int bpp);
        CameraSensorRoi ReadCameraRoi(IntPtr handle) => throw new NotSupportedException();
        void SetCameraRoi(IntPtr handle, CameraSensorRoi roi) => throw new NotSupportedException();
        void Close(IntPtr handle);
        void DetachCallback(IntPtr handle);
        void Release(IntPtr handle);
    }

    internal sealed class LocalCameraNative(DeviceCamera device) : ILocalCameraNative
    {
        public LocalCalibrationRoi OpenedCalibrationRoi { get; private set; }
        public (string Port, uint BaudRate)? PreparedSerialWheel { get; private set; }
        public LocalCameraWheelBinding? BoundWheel { get; private set; }

        public int SwitchMode(IntPtr handle, TakeImageMode mode, int bpp)
        {
            using var operation = ReserveWheelForOpen(mode);
            int result = cvCameraCSLib.CM_SwitchCaptureMode(handle, mode, bpp);
            if (BoundWheel != null && result != cvErrorDefine.CV_ERR_SUCCESS && !IsOpen(handle))
                ReleaseFilterWheel(handle);
            return result;
        }

        private IDisposable? ReserveWheelForOpen(TakeImageMode mode)
        {
            if (mode == TakeImageMode.Live || device.Config.CameraMode != CameraMode.CV_MODE) return null;
            var settings = device.PhyCamera?.Config.CFW ?? device.Config.CFW;
            if (settings.IsLocalWheelEnabled && BoundWheel == null)
                throw new InvalidOperationException("本地滤轮配置已更改，请关闭相机后重新连接。");
            return BoundWheel?.Reserve(settings);
        }

        public CameraSensorRoi ReadCameraRoi(IntPtr handle)
        {
            uint x = 0, y = 0, width = 0, height = 0;
            int result = cvCameraCSLib.CM_GetCameraROI(handle, ref x, ref y, ref width, ref height);
            if (result != cvErrorDefine.CV_ERR_SUCCESS) throw LocalCameraCaptureService.CreateNativeException("读取相机硬件 ROI 失败", result);
            if (width == 0 || height == 0) throw new InvalidOperationException("相机硬件 ROI 的宽度或高度无效。");
            return new(x, y, width, height);
        }

        public void SetCameraRoi(IntPtr handle, CameraSensorRoi roi)
        {
            int result = cvCameraCSLib.CM_SetCameraROI(handle, roi.X, roi.Y, roi.Width, roi.Height);
            if (result != cvErrorDefine.CV_ERR_SUCCESS) throw LocalCameraCaptureService.CreateNativeException("设置相机硬件 ROI 失败", result);
        }

        public IReadOnlyList<string> GetCameraIds()
        {
            var summary = cvCameraCSLib.SearchCameraIds(new[] { device.Config.CameraModel });
            var model = summary.Models.Single();
            if (summary.Cameras.Count == 0 && MissingHikDriver())
                throw new InvalidOperationException($"{EngineLocalization.Get("HikTest_SdkRequired")}{Environment.NewLine}{model.ErrorMessage}".TrimEnd());
            if (!model.Success)
                throw new InvalidOperationException($"{EngineLocalization.Get("Camera_LocalDiscoveryFailed")}{Environment.NewLine}{model.ErrorMessage}");
            return summary.Cameras.Select(camera => camera.CameraId).ToArray();
        }

        public IntPtr Initialize()
        {
            IntPtr manager = cvCameraCSLib.CM_CreatCameraManagerV1(device.Config.CameraModel, device.Config.CameraMode, null);
            if (manager == IntPtr.Zero)
            {
                string hint = MissingHikDriver() ? Environment.NewLine + EngineLocalization.Get("HikTest_SdkRequired") : string.Empty;
                throw new InvalidOperationException($"创建本地相机管理器失败：{device.Code}{hint}");
            }
            return manager;
        }

        // Advice only on failed native discovery. An installation check must never gate a working SDK.
        private bool MissingHikDriver()
        {
            var model = device.Config.CameraModel;
            if (model is not (CameraModel.HK_USB or CameraModel.HK_CARD)) return false;
            try
            {
                var status = HikMvsInstallationStatus.Query();
                return model == CameraModel.HK_CARD ? status.FrameGrabbers.Count == 0 : !status.GigE && !status.Usb3;
            }
            catch (Exception ex)
            {
                MQTTServiceBase.log.Warn("无法检查海康 MVS 安装状态。", ex);
                return false;
            }
        }

        public bool IsOpen(IntPtr handle) => cvCameraCSLib.CM_IsOpen(handle);
        public void PrepareMeasurement(IntPtr handle)
        {
            try
            {
                if (BoundWheel != null) ReleaseFilterWheel(handle);
                var settings = device.PhyCamera?.Config.CFW ?? device.Config.CFW;
                if (settings.IsLocalWheelEnabled)
                {
                    var wheel = LocalCameraWheelBinding.Resolve(device, settings.NDBindDeviceCode);
                    var binding = new LocalCameraWheelBinding(handle, wheel);
                    using var operation = binding.Reserve(settings);
                    // A retained SDK manager may still own the previous serial endpoint.
                    ReleaseFilterWheel(handle);
                    binding.Register();
                    BoundWheel = binding;
                    // Probe before detaching a live preview. A failed read must not cause a move.
                    int result = cvCameraCSLib.CM_GetPort(handle, out _);
                    if (result != cvErrorDefine.CV_ERR_SUCCESS)
                        throw LocalCameraCaptureService.CreateNativeException($"读取本地滤轮 {wheel.Name} 当前位置失败", result);
                    return;
                }
                ConfigureFilterWheel(device, (enabled, port, baudRate) =>
                {
                    int result = cvCameraCSLib.CM_SetPortComParam(handle, enabled, port, baudRate);
                    PreparedSerialWheel = enabled && result == cvErrorDefine.CV_ERR_SUCCESS ? (port, baudRate) : null;
                    return result;
                }, CameraMode.CV_MODE);
            }
            catch (Exception error)
            {
                // A failed first preparation must not leave a partial port or stop video.
                try { ReleaseFilterWheel(handle); }
                catch (Exception cleanup) { throw new LocalCameraStartupCleanupException(error, cleanup); }
                throw;
            }
        }

        public int Open(IntPtr handle, string cameraId, (CameraModel Model, CameraMode Mode) cameraType, TakeImageMode mode, int bpp,
            bool useHikMvs, int hikBayerQuality, bool hikOutputBgr, HikIpChange? approvedIp = null)
        {
            try
            {
                // The manager survives Close; reapply configuration changed since its creation.
                int result = cvCameraCSLib.CM_SetCameraModel(handle, cameraType.Model, cameraType.Mode);
                if (result != cvErrorDefine.CV_ERR_SUCCESS) throw CreateOpenException("CM_SetCameraModel", cameraId, result);
                result = cvCameraCSLib.CM_SetCameraID(handle, cameraId);
                if (result != cvErrorDefine.CV_ERR_SUCCESS) throw CreateOpenException("CM_SetCameraID", cameraId, result);
                result = cvCameraCSLib.CM_SetTakeImageMode(handle, mode);
                if (result != cvErrorDefine.CV_ERR_SUCCESS) throw CreateOpenException("CM_SetTakeImageMode", cameraId, result);
                result = cvCameraCSLib.CM_SetImageBpp(handle, bpp);
                if (result != cvErrorDefine.CV_ERR_SUCCESS) throw CreateOpenException("CM_SetImageBpp", cameraId, result);
                var config = device.PhyCamera?.Config.CameraCfg;
                JObject cameraConfig = config == null ? new JObject() : JObject.Parse(LocalCameraSession.BuildCameraConfigurationJson(config));
                cameraConfig["useHikMvs"] = useHikMvs;
                cameraConfig["hikBayerQuality"] = hikBayerQuality;
                cameraConfig["hikOutputBgr"] = hikOutputBgr;
                result = cvCameraCSLib.UpdateCfgJson(handle, ConfigType.Cfg_Camera, cameraConfig.ToString());
                if (result != cvErrorDefine.CV_ERR_SUCCESS) throw CreateOpenException("CM_UpdateCfgJson", cameraId, result);
                // CV serial control is prepared by the session only for measurement.
                // Preserve the existing disabled-serial configuration for other modes.
                if (cameraType.Mode != CameraMode.CV_MODE)
                    ConfigureFilterWheel(device, (enabled, port, baudRate) => cvCameraCSLib.CM_SetPortComParam(handle, enabled, port, baudRate), cameraType.Mode);
                using var operation = ReserveWheelForOpen(mode);
                result = HikCameraIpRecovery.Open(handle, cameraId, cameraType.Model, cameraType.Mode, useHikMvs, approvedIp);
                if (result != cvErrorDefine.CV_ERR_SUCCESS) throw CreateOpenException("CM_Open", cameraId, result, GetCameraIds);
                OpenedCalibrationRoi = ReadCalibrationRoi(cameraConfig);
                ReportUsbVersion(handle, cameraId, cameraType.Model, cameraType.Mode, useHikMvs);
                return result;
            }
            catch (Exception error)
            {
                if (!IsOpen(handle))
                {
                    try { ReleaseFilterWheel(handle); }
                    catch (Exception cleanup) { throw new LocalCameraStartupCleanupException(error, cleanup); }
                }
                throw;
            }
        }

        internal static void ReportUsbVersion(IntPtr handle, string cameraId, CameraModel model, CameraMode mode, bool useHikMvs)
        {
            if (model != CameraModel.QHY_USB && !(model == CameraModel.HK_USB && useHikMvs && mode != CameraMode.CV_MODE)) return;
            // Use the opened handle. A second SDK enumeration can interfere with acquisition.
            if (System.Windows.Application.Current?.Dispatcher is not { HasShutdownStarted: false } dispatcher) return;
            try
            {
                int? version = cvCameraCSLib.CM_GetComputerUsbType(handle, out int usb) == cvErrorDefine.CV_ERR_SUCCESS
                    && usb is 2 or 3 ? usb : null;
                dispatcher.InvokeAsync(() => PhyCameras.PhyCameraManager.Current?.ReportOpenedUsbVersion(model, cameraId, version));
            }
            catch (Exception error)
            {
                MQTTServiceBase.log.Warn("读取相机 USB 版本失败，保留已打开的相机会话。", error);
            }
        }

        internal static LocalCalibrationRoi ReadCalibrationRoi(JObject cameraConfig)
        {
            return cameraConfig["cameraCfg"] is JObject roi
                ? new LocalCalibrationRoi(roi.Value<int>("ex"), roi.Value<int>("ey"), roi.Value<int>("ew"), roi.Value<int>("eh"))
                : default;
        }

        internal static void ConfigureFilterWheel(DeviceCamera device, Func<bool, string, uint, int> configurePort, CameraMode? cameraMode = null)
        {
            var filterWheel = device.PhyCamera?.Config.CFW ?? device.Config.CFW;
            bool enabled = (cameraMode ?? device.Config.CameraMode) == CameraMode.CV_MODE && filterWheel.IsUseCFW && filterWheel.IsCOM;
            string port = enabled ? filterWheel.SzComName?.Trim().ToUpperInvariant() ?? string.Empty : string.Empty;
            uint baudRate = 9600;
            if (enabled)
            {
                if (!Regex.IsMatch(port, @"^COM[1-9][0-9]*$") || !int.TryParse(port.AsSpan(3), out _) || filterWheel.BaudRate <= 0)
                    throw new InvalidOperationException("本地相机滤光轮串口配置无效，请检查 COM 端口和波特率。");
                baudRate = (uint)filterWheel.BaudRate;
            }
            // A retained manager may still have serial control enabled from its previous connection.
            int result = configurePort(enabled, port, baudRate);
            if (result != 1)
                throw new InvalidOperationException($"配置本地相机滤光轮失败：{port}，{baudRate}（CM_SetPortComParam 返回 {result}）。");
        }

        private void ReleaseFilterWheel(IntPtr handle)
        {
            BoundWheel?.Unregister();
            BoundWheel = null;
            PreparedSerialWheel = null;
            int result = cvCameraCSLib.CM_SetPortComParam(handle, false, string.Empty, 9600);
            if (result != 1)
                throw new InvalidOperationException($"释放本地相机滤光轮串口失败（CM_SetPortComParam 返回 {result}）。");
        }

        internal static InvalidOperationException CreateOpenException(string operation, string cameraId, int errorCode, Func<IReadOnlyList<string>>? discover = null)
        {
            string prefix = string.Format(EngineLocalization.Get("Camera_LocalOpenFailure"), cameraId, operation);
            var failure = LocalCameraCaptureService.CreateNativeException(prefix, errorCode);
            if (discover == null) return failure;

            string detail;
            try
            {
                string[] ids = discover().Select(id => id.Trim()).Where(id => id.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                detail = ids.Length == 0
                    ? EngineLocalization.Get("Camera_LocalOpenNoDevices")
                    : !ids.Contains(cameraId.Trim(), StringComparer.OrdinalIgnoreCase)
                        ? string.Format(EngineLocalization.Get("Camera_LocalOpenIdMismatch"), cameraId, string.Join(", ", ids))
                        : string.Format(EngineLocalization.Get("Camera_LocalOpenDetected"), cameraId);
            }
            catch (Exception ex)
            {
                detail = string.Format(EngineLocalization.Get("Camera_LocalOpenDiscoveryFailed"), ex.Message);
            }
            return new InvalidOperationException($"{detail}{Environment.NewLine}{failure.Message}", failure);
        }
        public void Close(IntPtr handle) => CloseCamera(handle, cvCameraCSLib.CM_IsOpen, cvCameraCSLib.CM_Close, ReleaseFilterWheel);

        internal static void CloseCamera(IntPtr handle, Func<IntPtr, bool> isOpen, Func<IntPtr, int> closeCamera, Action<IntPtr> releaseFilterWheel)
        {
            int result = isOpen(handle) ? closeCamera(handle) : cvErrorDefine.CV_ERR_SUCCESS;
            if (result == cvErrorDefine.CV_ERR_SUCCESS)
            {
                releaseFilterWheel(handle);
                return;
            }

            var failure = LocalCameraCaptureService.CreateNativeException("关闭本地相机失败", result);
            // The SDK can invalidate the camera connection while still reporting a close error.
            // The filter wheel belongs to the surviving manager and needs its own release.
            if (!isOpen(handle))
            {
                try { releaseFilterWheel(handle); }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            }
            throw failure;
        }
        public void DetachCallback(IntPtr handle)
        {
            int result = cvCameraCSLib.CM_UnregisterCallBack(handle);
            if (result != cvErrorDefine.CV_ERR_SUCCESS) throw LocalCameraCaptureService.CreateNativeException("注销本地相机视频回调失败", result);
        }
        public void Release(IntPtr handle)
        {
            _ = cvCameraCSLib.ReleaseCameraManager(handle);
        }
    }
}
