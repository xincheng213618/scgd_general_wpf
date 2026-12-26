using ColorVision.Engine.Messages;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Templates.CameraRunParam;
using ColorVision.Engine.Services.Devices.Camera.Views;
using ColorVision.Engine.Services.PhyCameras.Group;
using ColorVision.UI;
using cvColorVision;
using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace ColorVision.Engine.Services.Devices.Camera
{
    public partial class DeviceCamera : ILocalAutoConnect
    {
        MsgRecord? ILocalAutoConnect.TryConnectAtStartup()
        {
            if (IsDisposed || !DisplayConfig.UseLocalCamera || !DisplayConfig.LocalAutoConnect) return null;
            lock (CameraBackendState.OwnershipSync)
            {
                if (!CameraBackend.OpensLocally || CameraBackend.LocalOwned || CameraBackend.VideoOwned || CameraBackend.IsCommandRunning)
                    return null;
                return OpenLocalCamera(Config.CameraID, Config.TakeImageMode, (int)Config.ImageBpp);
            }
        }

        private void PhysicalCameraIdentityChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (!IsDisposed && ReferenceEquals(sender, _subscribedPhyCamera?.Config) && e.PropertyName == nameof(Configs.ConfigCamera.CameraID))
                Config.CameraID = _subscribedPhyCamera.Config.CameraID?.Trim() ?? string.Empty;
        }

        internal string ResolveCameraId(string? requestedId = null)
        {
            if (string.IsNullOrWhiteSpace(Config.CameraCode)) return (requestedId ?? Config.CameraID)?.Trim() ?? string.Empty;
            if (PhyCamera == null || !string.Equals(PhyCamera.Code, Config.CameraCode, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(EngineLocalization.Get("Camera_LocalBindingUnavailable"));
            string physicalId = PhyCamera.Config.CameraID?.Trim() ?? string.Empty;
            return physicalId.Length > 0 && string.Equals(ColorVision.Common.Utilities.Tool.GetMD5(physicalId), Config.CameraCode, StringComparison.OrdinalIgnoreCase)
                ? physicalId : string.Empty;
        }

        internal void SaveResolvedCameraId(string cameraId)
        {
            if (!string.IsNullOrWhiteSpace(Config.CameraCode))
            {
                if (PhyCamera == null || !string.Equals(PhyCamera.Code, Config.CameraCode, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(EngineLocalization.Get("Camera_LocalBindingUnavailable"));
                if (!PhyCameras.PhysicalCameraIdentity.SynchronizeResolvedIdentity(PhyCamera, cameraId, SysResourceDao.Instance.GetAll(),
                    ServiceManager.Current?.DeviceServices.AsEnumerable() ?? Enumerable.Empty<DeviceService>(), row => SysResourceDao.Instance.Save(row)))
                    throw new InvalidOperationException(EngineLocalization.Get("Camera_LocalBindingUnavailable"));
                Config.CameraID = PhyCamera.Config.CameraID;
                return;
            }
            Config.CameraID = cameraId;
            SaveConfig();
        }

        internal CameraBackendState CameraBackend { get; }
        private readonly object previewSync = new();
        private readonly record struct PendingLocalPreview(ViewCamera View, MeasureResultImgModel? Model,
            LocalCameraPreview Preview, bool Force, bool FocusFrame, Func<bool>? IsCurrent, Guid? FocusRoiSession);
        private PendingLocalPreview? pendingPreview;
        private bool previewQueued;
        private long previewVersion;

        internal void PublishLocalPreview(LocalFlowFrame frame, MeasureResultImgModel? model, bool forceDisplay, bool focusFrame = false)
            => PublishLocalPreview(frame, LocalCameraPreview.Create, model, forceDisplay, focusFrame);

        private void PublishLocalPreview<T>(T source, Func<T, LocalCameraPreview> createPreview, MeasureResultImgModel? model,
            bool forceDisplay, bool focusFrame, Func<bool>? isCurrent = null, Guid? focusRoiSession = null)
        {
            ViewCamera? view = ExistingView;
            if (IsDisposed || !_view.IsVisible || Application.Current == null || view == null) return;
            if (isCurrent?.Invoke() == false) return;
            // Skip the full RAW/CIE snapshot for automatic captures while refresh is disabled.
            if (!forceDisplay && !ViewCameraConfig.Instance.AutoRefreshView) return;
            long version = Interlocked.Increment(ref previewVersion);
            try
            {
                // Consume borrowed camera pixels here, before returning to the native callback. Queue only the detached preview.
                LocalCameraPreview preview = createPreview(source);
                lock (previewSync)
                {
                    if (IsDisposed || !_view.IsVisible || !ReferenceEquals(ExistingView, view) || version != Volatile.Read(ref previewVersion)) return;
                    if (isCurrent?.Invoke() == false) return;
                    pendingPreview = new(view, model, preview, forceDisplay, focusFrame, isCurrent, focusRoiSession);
                    if (previewQueued) return;
                    previewQueued = true;
                }
                Application.Current.Dispatcher.BeginInvoke(async () =>
                {
                    PendingLocalPreview? pending;
                    lock (previewSync)
                    {
                        pending = pendingPreview;
                        pendingPreview = null;
                        previewQueued = false;
                    }
                    if (IsDisposed || !_view.IsVisible || pending is not { } update || !ReferenceEquals(ExistingView, update.View)) return;
                    if (update.IsCurrent?.Invoke() == false) return;
                    try { await update.View.ShowLocalResultAsync(update.Model, update.Preview, update.Force, update.FocusFrame, update.FocusRoiSession); }
                    catch (Exception ex) { MQTTServiceBase.log.Error("本地相机预览显示失败。", ex); }
                });
            }
            catch (Exception ex) { MQTTServiceBase.log.Error("本地相机预览转换失败；采集与持久化结果不受影响。", ex); }
        }

        private bool applyingAcquisitionSettings;

        internal void SaveAcquisitionSettings(CameraAcquisitionSettingsDraft draft)
        {
            var audit = new DeviceConfigurationAudit(DisplayConfig, CameraAcquisitionSettingsDraft.EditableProperties);
            applyingAcquisitionSettings = true;
            try
            {
                if (draft.Apply(DisplayConfig, () =>
                {
                    if (!ConfigHandler.GetInstance().TrySave(DisplayConfigManager.Instance, out string error))
                        throw new InvalidOperationException(error);
                })) audit.LogDisplayChanges(Code);
            }
            finally { applyingAcquisitionSettings = false; }
        }

        private void DisplayConfig_BackendPreferenceChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (IsDisposed) return;
            if (e.PropertyName == nameof(DisplayCameraConfig.UseLocalCamera))
                CameraBackend.SetPreference(DisplayConfig.UseLocalCamera);
            else if (e.PropertyName != nameof(DisplayCameraConfig.UseHikMvs) && e.PropertyName != nameof(DisplayCameraConfig.HikCaptureBayerMode) && e.PropertyName != nameof(DisplayCameraConfig.HikOutputBgr)) return;
            if (!applyingAcquisitionSettings) ConfigHandler.GetInstance().Save<DisplayConfigManager>();
        }

        [Browsable(false)]
        public bool RoutesLocally => CameraBackend.RoutesLocally;
        [Browsable(false)]
        public bool ServiceControlsEnabled => !RoutesLocally && !CameraBackend.VideoOwned;

        [Browsable(false)]
        public bool MotorReadoutAvailable => CameraBackend.LocalOwned
            && CameraBackend.Status is DeviceStatusType.Opened or DeviceStatusType.LiveOpened or DeviceStatusType.Free or DeviceStatusType.Busy;

        private void CameraBackend_Changed(object? sender, EventArgs e)
        {
            // Never synchronously enter the dispatcher from a native/session lock.
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (IsDisposed) return;
                DService.RefreshBackendStatus();
                OnPropertyChanged(nameof(RoutesLocally));
                OnPropertyChanged(nameof(ServiceControlsEnabled));
                OnPropertyChanged(nameof(MotorReadoutAvailable));
                PhyCameras.PhyCameraManager.Current?.RefreshOpenedCameraStatus();
            });
        }

        internal void EnsureLocalCameraAvailable(string? cameraId = null)
        {
            CameraBackend.EnsureLocalAvailable();
            if (CameraBackend.LocalOwned) return;
            foreach (var other in ServiceManager.GetInstance().DeviceServices.OfType<DeviceCamera>())
            {
                if (ReferenceEquals(other, this)) continue;
                bool samePhysical = (!string.IsNullOrEmpty(Config.CameraCode) && Config.CameraCode == other.Config.CameraCode)
                    || (!string.IsNullOrEmpty(cameraId ?? Config.CameraID) && string.Equals(cameraId ?? Config.CameraID, other.Config.CameraID, StringComparison.OrdinalIgnoreCase));
                if (samePhysical && (other.CameraBackend.LocalOwned || other.CameraBackend.VideoOwned || other.CameraBackend.ServiceMayOwnCamera))
                    throw new InvalidOperationException($"同一物理相机已由设备 {other.Code} 占用，请先关闭该设备。");
            }
        }

        internal void EnsureServiceCameraAvailable()
        {
            foreach (var other in ServiceManager.GetInstance().DeviceServices.OfType<DeviceCamera>())
            {
                if (ReferenceEquals(other, this)) continue;
                bool samePhysical = (!string.IsNullOrEmpty(Config.CameraCode) && Config.CameraCode == other.Config.CameraCode)
                    || (!string.IsNullOrEmpty(Config.CameraID) && Config.CameraID == other.Config.CameraID);
                if (samePhysical && (other.CameraBackend.LocalOwned || other.CameraBackend.VideoOwned))
                    throw new InvalidOperationException($"同一物理相机已由设备 {other.Code} 的本地会话占用。");
            }
        }

        internal void EnsureLocalMeasurementConnected(bool autoConnect)
        {
            EnsureLocalCameraAvailable();
            try { LocalCameraSession.EnsureMeasurement(autoConnect); }
            catch (LocalCameraLicenseException ex) when (autoConnect)
            {
                if (ex.Expiry is { } expiry)
                {
                    Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                        CameraLicenseExpiredWindowCoordinator.Show(this, expiry));
                }
                else
                    Application.Current?.Dispatcher.BeginInvoke(() => MessageBox.Show(WindowHelpers.GetActiveWindow(), ex.Message, "ColorVision"));
                throw;
            }
        }

        internal void EnsureLocalCameraLicense()
        {
            var camera = PhyCamera;
            string? name = Config?.Name;
            LocalCameraLicense.EnsureAvailable(camera?.CameraLicenseModel?.ExpiryDate, ExperimentalFeaturesConfig.Instance.IsEnabled,
                DateTime.Now, camera, string.IsNullOrWhiteSpace(name) ? Config?.Code : name);
        }

        internal CameraRunParam BuildLocalCameraParameters(double[]? exposure = null, CalibrationParam? calibration = null)
        {
            CameraRunParam parameters = new()
            {
                Gain = DisplayConfig.Gain,
                AvgCount = DisplayConfig.AvgCount,
                ExpTime = (float)(exposure?[0] ?? DisplayConfig.ExpTime),
                ExpTimeR = (float)(exposure?[0] ?? DisplayConfig.ExpTimeR),
                ExpTimeG = (float)(exposure is { Length: > 1 } ? exposure[1] : DisplayConfig.ExpTimeG),
                ExpTimeB = (float)(exposure is { Length: > 2 } ? exposure[2] : DisplayConfig.ExpTimeB)
            };
            if (CalibrationGroupGainResolver.TryResolve(calibration, PhyCamera?.VisualChildren.OfType<GroupResource>() ?? Enumerable.Empty<GroupResource>(), out float gain, out _))
                parameters.Gain = gain;
            return parameters;
        }
    }
}
