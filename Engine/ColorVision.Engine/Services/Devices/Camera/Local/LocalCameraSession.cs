using cvColorVision;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.Devices.Camera.Diagnostics;
using ColorVision.Engine.Services.Devices.Camera.Video;
using ColorVision.Engine.Services.PhyCameras.Configs;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace ColorVision.Engine.Services.Devices.Camera.Local
{
    /// <summary>
    /// Owns the native local-camera manager for one logical camera device.
    /// The UI controls the normal open/close lifecycle; local flow nodes may also
    /// open the configured camera on demand and then reuse the same session.
    /// </summary>
    internal sealed class LocalCameraSession : IDisposable
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(LocalCameraSession));
        private static readonly CameraSensorRoi HardwareFocusFullFrame = new(0, 0, 9568, 6380);
        private static readonly CameraSensorRoi HardwareFocusTestRegion = new(3744, 2164, 2048, 2048);
        private readonly ILocalCameraNative native;
        private readonly CameraBackendState backend;
        private readonly Action<string?> ensureAvailable;
        private readonly Action ensureLicenseAvailable;
        private readonly Func<ConfigCamera> getConfig;
        private readonly Action saveConfig;
        private readonly Func<string, string> resolveCameraId;
        private readonly Func<bool> getUseHikMvs;
        private readonly Func<int> getHikBayerQuality;
        private readonly Func<bool> getHikOutputBgr;
        private readonly Action<bool>? measurementAvailabilityChanged;
        private bool measurementActive;
        private string? openedCameraId;
        private (CameraModel Model, CameraMode Mode) openedCameraType;
        private int openedBpp;
        public TakeImageMode OpenedMode { get; private set; }
        internal string? OpenedCameraId => openedCameraId;
        // Deferred UI updates must not cross a close/reopen of the same physical camera.
        internal int ConnectionVersion { get; private set; }
        internal LocalCalibrationRoi OpenedCalibrationRoi => native.OpenedCalibrationRoi;
        public bool OpenedUseHikMvs { get; private set; }
        public int OpenedHikBayerQuality { get; private set; }
        public bool OpenedHikOutputBgr { get; private set; }
        internal CameraPreviewColorOrder OpenedPreviewColorOrder { get; private set; }
        internal bool SupportsHardwareFocusRoiTest => backend.LocalOwned && (backend.Status is DeviceStatusType.Opened or DeviceStatusType.LiveOpened)
            && OpenedUseHikMvs && openedCameraType is (CameraModel.HK_USB or CameraModel.HK_CARD, not CameraMode.CV_MODE)
            && !requiresCloseAfterFailedOpen && !requiresCloseAfterFocusRoiRestoreFailure;
        private IntPtr handle;
        private sealed record PreviewRegistration(Func<IntPtr, int> Register, Action Stop)
        {
            public volatile bool MotorStopRequested;
        }
        private PreviewRegistration? preview;
        private PreviewRegistration? retiringPreview;
        private bool retiredPreviewDetached;
        private bool disposed;
        private bool identitySavePending;
        private bool filterWheelPrepared;
        internal LocalCameraWheelBinding? BoundWheel => native.BoundWheel;
        internal bool HasPreparedSerialWheel(CFWPORT wheel) => filterWheelPrepared
            && native.PreparedSerialWheel is { } active && active.BaudRate == wheel.BaudRate
            && string.Equals(active.Port, wheel.SzComName?.Trim(), StringComparison.OrdinalIgnoreCase);
        private bool requiresCloseAfterFailedOpen;
        private bool requiresCloseAfterFocusRoiRestoreFailure;
        private bool nativeClosePending;
        private readonly Func<MotorConfig> getMotorConfig;
        private readonly LocalCameraMotorSession motor;
        private readonly AutoFocusVidHistory vidHistory;
        private readonly Action<int?, double?> publishMotorPosition;
        private volatile string? motorOpenFailure;
        private readonly object focusSync = new();
        private CancellationTokenSource? focusCancellation;
        private (PreviewRegistration Preview, CancellationTokenSource Cancellation)? vidJog;
        private bool closingRequested;

        public LocalCameraSession(DeviceCamera device)
        {
            vidHistory = AutoFocusVidHistory.Local;
            native = new LocalCameraNative(device);
            backend = device.CameraBackend;
            ensureAvailable = device.EnsureLocalCameraAvailable;
            ensureLicenseAvailable = device.EnsureLocalCameraLicense;
            getConfig = () => device.Config;
            saveConfig = () => device.SaveResolvedCameraId(device.Config.CameraID);
            resolveCameraId = id => device.ResolveCameraId(id);
            getUseHikMvs = () => device.DisplayConfig.UseHikMvs;
            getHikBayerQuality = () => (int)device.DisplayConfig.HikCaptureBayerMode;
            getHikOutputBgr = () => device.DisplayConfig.HikOutputBgr;
            measurementAvailabilityChanged = active =>
            {
                if (active) device.LocalCalibrationCacheManager.OnMeasurementOpened();
                else device.LocalCalibrationCacheManager.OnMeasurementClosed();
            };
            getMotorConfig = () => device.PhyCamera?.Config.MotorConfig ?? device.Config.MotorConfig;
            publishMotorPosition = device.PublishLocalMotorPosition;
            motor = new LocalCameraMotorSession(new LocalCameraMotorNative(() => OpenedPreviewColorOrder == CameraPreviewColorOrder.Rgb));
        }

        internal LocalCameraSession(ILocalCameraNative native, CameraBackendState backend, ConfigCamera? config = null, Action? saveConfig = null, Action<string?>? ensureAvailable = null, Func<bool>? getUseHikMvs = null, Func<int>? getHikBayerQuality = null, Func<bool>? getHikOutputBgr = null, Action? ensureLicenseAvailable = null, Func<string, string>? resolveCameraId = null, ILocalCameraMotorNative? motorNative = null, Action<bool>? measurementAvailabilityChanged = null, AutoFocusVidHistory? vidHistory = null)
        {
            this.native = native;
            this.vidHistory = vidHistory ?? AutoFocusVidHistory.Local;
            this.backend = backend;
            this.ensureAvailable = ensureAvailable ?? (_ => backend.EnsureLocalAvailable());
            this.ensureLicenseAvailable = ensureLicenseAvailable ?? (() => { });
            ConfigCamera cameraConfig = config ?? new ConfigCamera();
            getConfig = () => cameraConfig;
            this.saveConfig = saveConfig ?? (() => { });
            this.resolveCameraId = resolveCameraId ?? (id => id);
            this.getUseHikMvs = getUseHikMvs ?? (() => true);
            this.getHikBayerQuality = getHikBayerQuality ?? (() => (int)HikBayerQuality.AcceleratedQ2);
            this.getHikOutputBgr = getHikOutputBgr ?? (() => true);
            this.measurementAvailabilityChanged = measurementAvailabilityChanged;
            getMotorConfig = () => cameraConfig.MotorConfig;
            publishMotorPosition = (position, vid) => cameraConfig.MotorConfig.SetReadout(position, vid);
            motor = new LocalCameraMotorSession(motorNative ?? new LocalCameraMotorNative(() => OpenedPreviewColorOrder == CameraPreviewColorOrder.Rgb));
        }

        internal object SyncRoot { get; } = new();
        internal LocalCameraRawBufferPool RawBufferPool { get; private set; } = new();
        internal bool RequiresCloseAfterFailedOpen
        {
            get { lock (SyncRoot) return requiresCloseAfterFailedOpen; }
        }

        public IntPtr Handle
        {
            get
            {
                lock (SyncRoot)
                {
                    return handle;
                }
            }
        }

        public bool IsOpen
        {
            get
            {
                lock (SyncRoot)
                {
                    return handle != IntPtr.Zero && native.IsOpen(handle);
                }
            }
        }

        public IntPtr EnsureInitialized()
        {
            lock (SyncRoot)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (handle != IntPtr.Zero) return handle;

                handle = native.Initialize();
                return handle;
            }
        }

        public int Open(string cameraId, TakeImageMode takeImageMode, int imageBpp) =>
            HikCameraIpRecovery.WithConfirmation(approved => OpenCore(cameraId, takeImageMode, imageBpp, approved));

        internal int OpenCore(string cameraId, TakeImageMode takeImageMode, int imageBpp, HikIpChange? approvedIp)
        {
            lock (SyncRoot)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                EnsureOpenRecoveryCompleted();
                ensureAvailable(null);
                ConfigCamera config = getConfig();
                string? configuredCameraId = config.CameraID;
                cameraId = resolveCameraId(string.IsNullOrWhiteSpace(cameraId) ? configuredCameraId ?? string.Empty : cameraId).Trim();
                if (IsOpen)
                {
                    EnsureOpenedCameraType(config);
                    if (cameraId.Length == 0 && !string.IsNullOrWhiteSpace(config.CameraCode))
                    {
                        EnsureOpenedCameraIdentity();
                        cameraId = openedCameraId!;
                    }
                    if (openedCameraId != cameraId || OpenedMode != takeImageMode || openedBpp != imageBpp)
                        throw new InvalidOperationException("本地会话已使用其它打开参数连接，请先关闭相机再修改 Camera ID、模式或位深。");
                    motor.EnsureConfiguration(getMotorConfig());
                    config.TakeImageMode = OpenedMode;
                    return cvErrorDefine.CV_ERR_SUCCESS;
                }
                SetMeasurementActive(false);
                motorOpenFailure = null;
                if (cameraId.Length == 0)
                {
                    IReadOnlyList<string> cameraIds = native.GetCameraIds();
                    cameraId = SelectCameraId(cameraIds, null, config.CameraCode);
                    if (cameraId.Length == 0)
                    {
                        string messageKey = cameraIds.Count == 0 ? "Camera_LocalNotFound"
                            : string.IsNullOrWhiteSpace(config.CameraCode) ? "Camera_LocalSelectionRequired" : "Camera_LocalBindingUnavailable";
                        throw new InvalidOperationException(EngineLocalization.Get(messageKey));
                    }
                }
                lock (CameraBackendState.OwnershipSync)
                {
                    ensureAvailable(cameraId);
                    // Reserve ownership and publish the resolved identity under the same lock.
                    backend.BeginLocalOpen();
                    ConnectionVersion++;
                    config.CameraID = cameraId;
                }
                bool openedSuccessfully = false;
                try
                {
                    var cameraType = (Model: config.CameraModel, Mode: config.CameraMode);
                    IntPtr manager = EnsureInitialized();
                    PrepareMeasurement(takeImageMode, cameraType.Mode);
                    bool useHikMvs = getUseHikMvs();
                    int hikBayerQuality = getHikBayerQuality();
                    bool hikOutputBgr = getHikOutputBgr();
                    CameraPreviewColorOrder previewColorOrder = CameraRealtimeFramePipeline.ResolveHikColorOrder(
                        cameraType.Model, cameraType.Mode, useHikMvs, hikOutputBgr);
                    int result = native.Open(manager, cameraId, cameraType, takeImageMode, imageBpp, useHikMvs, hikBayerQuality, hikOutputBgr, approvedIp);
                    if (result == cvErrorDefine.CV_ERR_SUCCESS && !native.IsOpen(manager))
                        throw new InvalidOperationException("本地相机返回打开成功，但未建立会话。");
                    if (native.IsOpen(manager))
                    {
                        RawBufferPool.Dispose();
                        RawBufferPool = new LocalCameraRawBufferPool();
                        openedCameraId = cameraId;
                        openedCameraType = cameraType;
                        OpenedMode = takeImageMode;
                        OpenedUseHikMvs = useHikMvs;
                        OpenedHikBayerQuality = hikBayerQuality;
                        OpenedHikOutputBgr = hikOutputBgr;
                        OpenedPreviewColorOrder = previewColorOrder;
                        openedBpp = imageBpp;
                        EnsureLicenseAvailable();
                        if (result == cvErrorDefine.CV_ERR_SUCCESS)
                        {
                            config.TakeImageMode = takeImageMode;
                            var motorConfig = getMotorConfig();
                            try { motor.Open(motorConfig); }
                            catch (Exception error)
                            {
                                motorOpenFailure = error.Message;
                                if (motorConfig.IsCameraLinkage)
                                {
                                    try { motor.Close(); CloseNativeCamera(); }
                                    catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                                    throw;
                                }
                                log.Warn("本地电机连接失败；相机联动未启用，相机仍可取图。", error);
                            }
                            if (motor.IsReady) ReadInitialMotorPosition(motorConfig);
                        }
                    }
                    if (result == cvErrorDefine.CV_ERR_SUCCESS && (identitySavePending || !string.IsNullOrWhiteSpace(config.CameraCode)
                        || !string.Equals(configuredCameraId, cameraId, StringComparison.Ordinal)))
                    {
                        // A logical mirror can already contain the right ID while the physical record is still unsaved.
                        identitySavePending = true;
                        try { saveConfig(); identitySavePending = false; }
                        catch (Exception ex) { log.Error("保存本地相机 CameraID 失败；当前已打开的会话仍可使用。", ex); }
                    }
                    openedSuccessfully = result == cvErrorDefine.CV_ERR_SUCCESS;
                    if (openedSuccessfully) SetMeasurementActive(takeImageMode != TakeImageMode.Live);
                    return result;
                }
                catch (LocalCameraStartupCleanupException) when (!IsOpen)
                {
                    nativeClosePending = true;
                    throw;
                }
                finally
                {
                    // A failed setup can leave native resources open for an explicit close retry.
                    requiresCloseAfterFailedOpen = !openedSuccessfully;
                    if (!IsOpen) config.CameraID = configuredCameraId!;
                    RefreshStatus();
                }
            }
        }

        // Read once per real connection, while this session owns the motor. A read or VID conversion
        // failure must not undo a successful open, change the drive target, or trigger a homing move.
        private void ReadInitialMotorPosition(MotorConfig config)
        {
            int position;
            try
            {
                position = motor.ReadPosition();
                string detail = $"[LocalMotor] Connected Camera={openedCameraId} Port={config.SzComName} Position={position} MotorRange=[{config.MinPosition},{config.MaxPosition}]";
                if (ShouldWarnAboutPosition(config, position)) log.Warn(detail + " OutsideConfiguredTravel=True");
                else log.Info(detail);
            }
            catch (Exception error)
            {
                log.Warn($"[LocalMotor] Camera={openedCameraId} Port={config.SzComName} Stage=InitialReadback", error);
                publishMotorPosition(null, null);
                return;
            }
            PublishReadback(position);
        }

        private void PublishReadback(int? position)
        {
            double? vid = null;
            if (position.HasValue)
            {
                try { vid = motor.ConvertVid(position.Value); }
                catch (InvalidOperationException error)
                {
                    log.Warn($"[LocalMotor] Camera={openedCameraId} Position={position} Stage=VidConversion", error);
                }
            }
            publishMotorPosition(position, vid);
        }

        private void EnsureLicenseAvailable()
        {
            try { ensureLicenseAvailable(); }
            catch (LocalCameraLicenseException)
            {
                Close(unregisterCallback: true);
                throw;
            }
        }

        internal static string SelectCameraId(IReadOnlyList<string> cameraIds, string? configuredCameraId, string? cameraCode)
        {
            string[] ids = cameraIds.Select(id => id.Trim()).Where(id => id.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (!string.IsNullOrWhiteSpace(cameraCode))
            {
                string[] matches = ids.Where(id => ColorVision.Common.Utilities.Tool.GetMD5(id).Equals(cameraCode.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
                return matches.Length == 1 ? matches[0] : string.Empty;
            }
            string? configured = ids.FirstOrDefault(id => id.Equals(configuredCameraId?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (configured != null) return configured;
            return ids.Length == 1 ? ids[0] : string.Empty;
        }

        internal void EnsureMeasurement(bool autoConnect)
        {
            lock (SyncRoot)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                EnsureOpenRecoveryCompleted();
                ConfigCamera config = getConfig();
                TakeImageMode mode = config.TakeImageMode == TakeImageMode.Live ? TakeImageMode.Measure_Normal : config.TakeImageMode;
                int result;
                if (IsOpen)
                {
                    EnsureOpenedCameraType(config);
                    EnsureOpenedCameraIdentity();
                    if (OpenedMode != TakeImageMode.Live) return;
                    result = SwitchMode(mode, (int)config.ImageBpp);
                }
                else
                {
                    if (!autoConnect) throw new InvalidOperationException("本地相机尚未打开，请先连接相机。");
                    // An unattended flow must not hold the session lock waiting for an IP confirmation.
                    result = OpenCore(config.CameraID?.Trim() ?? string.Empty, mode, (int)config.ImageBpp, null);
                    if (result == cvErrorDefine.CV_ERR_SUCCESS) config.TakeImageMode = mode;
                }
                if (result != cvErrorDefine.CV_ERR_SUCCESS)
                    throw LocalCameraCaptureService.CreateNativeException("本地相机进入拍照模式失败", result);
            }
        }

        private void PrepareMeasurement(TakeImageMode mode, CameraMode cameraMode)
        {
            if (mode == TakeImageMode.Live || cameraMode != CameraMode.CV_MODE || filterWheelPrepared) return;
            native.PrepareMeasurement(handle);
            filterWheelPrepared = true;
        }

        private void EnsureOpenRecoveryCompleted()
        {
            if (requiresCloseAfterFocusRoiRestoreFailure)
                throw new InvalidOperationException("自动聚焦后未能恢复相机硬件 ROI，请先关闭相机后重新连接。");
            if (nativeClosePending && !IsOpen)
                throw new InvalidOperationException("本地相机断开后仍有资源未释放，请重试关闭。");
            if (requiresCloseAfterFailedOpen)
                throw new InvalidOperationException("本地相机打开失败且资源尚未释放，请先关闭相机后重新连接。");
        }

        // Retain an MVS connection, or reopen the same legacy manager/identity.
        // Keep ownership reserved until the SDK reports the actual final state.
        internal int SwitchMode(TakeImageMode mode, int imageBpp)
        {
            lock (SyncRoot)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                EnsureOpenRecoveryCompleted();
                if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
                if (imageBpp is not (8 or 16)) throw new ArgumentOutOfRangeException(nameof(imageBpp));
                if (!IsOpen) throw new InvalidOperationException("本地相机尚未打开，请先连接相机。");
                ensureAvailable(openedCameraId);
                EnsureOpenedCameraType(getConfig());
                EnsureOpenedCameraIdentity();
                if (OpenedMode == mode && openedBpp == imageBpp)
                {
                    getConfig().TakeImageMode = OpenedMode;
                    return cvErrorDefine.CV_ERR_SUCCESS;
                }
                try
                {
                    // Keep the existing preview intact if first-time CFW preparation fails.
                    PrepareMeasurement(mode, openedCameraType.Mode);
                    int result;
                    // The opened session has a known preview color order only on the MVS backend.
                    if (preview is { } livePreview && OpenedPreviewColorOrder != CameraPreviewColorOrder.Unspecified)
                        result = SwitchMvsModeWithPreview(mode, imageBpp, livePreview);
                    else
                    {
                        DetachPreviewCore();
                        CompletePreviewRetirement();
                        result = native.SwitchMode(handle, mode, imageBpp);
                    }
                    if (result == cvErrorDefine.CV_ERR_CAM_TYPE_NOT)
                    {
                        CloseNativeCamera("本地相机关闭失败，无法切换采集模式。");
                        PrepareMeasurement(mode, openedCameraType.Mode);
                        result = native.Open(handle, openedCameraId!, openedCameraType, mode, imageBpp, OpenedUseHikMvs, OpenedHikBayerQuality, OpenedHikOutputBgr);
                    }
                    if (result == cvErrorDefine.CV_ERR_SUCCESS && !native.IsOpen(handle))
                        throw new InvalidOperationException("本地相机返回打开成功，但未建立会话。");
                    if (result == cvErrorDefine.CV_ERR_SUCCESS)
                    {
                        SetMeasurementActive(false);
                        OpenedMode = mode;
                        openedBpp = imageBpp;
                        RawBufferPool.Dispose();
                        RawBufferPool = new LocalCameraRawBufferPool();
                        getConfig().TakeImageMode = mode;
                        SetMeasurementActive(mode != TakeImageMode.Live);
                    }
                    return result;
                }
                catch (LocalCameraStartupCleanupException) when (!IsOpen)
                {
                    nativeClosePending = true;
                    throw;
                }
                finally { RefreshStatus(); }
            }
        }

        private int SwitchMvsModeWithPreview(TakeImageMode mode, int imageBpp, PreviewRegistration registration)
        {
            bool detached = false;
            bool resumed = false;
            try
            {
                // Join the native preview first. The old view can retain its queue until the SDK
                // commits a new mode or restores the old one. The session lock excludes other owners.
                native.DetachCallback(handle);
                detached = true;
                int result = native.SwitchMode(handle, mode, imageBpp);
                if (result != cvErrorDefine.CV_ERR_SUCCESS && result != cvErrorDefine.CV_ERR_CAM_TYPE_NOT && IsOpen)
                {
                    // Callback registration replaces the native thread's most recent MVS diagnostic.
                    log.Warn(LocalCameraCaptureService.CreateNativeException("切换本地相机模式失败", result).Message);
                    try
                    {
                        detached = false;
                        int restart = registration.Register(handle);
                        if (restart != cvErrorDefine.CV_ERR_SUCCESS)
                            throw LocalCameraCaptureService.CreateNativeException("恢复本地相机视频失败", restart);
                        resumed = true;
                    }
                    catch (Exception error)
                    {
                        log.Warn("恢复切换前的本地视频失败。", error);
                        try { native.DetachCallback(handle); detached = true; }
                        catch (Exception cleanup) { log.Warn("清理未能恢复的视频回调失败。", cleanup); }
                    }
                }
                return result;
            }
            finally
            {
                if (!resumed)
                {
                    preview = null;
                    if (!detached) retiringPreview = registration;
                    try { registration.Stop(); }
                    catch (Exception error) { log.Warn("停止切换前的本地视频失败。", error); }
                }
            }
        }

        // A session has one preview owner. Stop its managed queue before detaching
        // the native callback, so late video frames cannot overwrite a measurement.
        internal void RegisterPreview(Func<IntPtr, int> register, Action onStopped)
        {
            ArgumentNullException.ThrowIfNull(register);
            ArgumentNullException.ThrowIfNull(onStopped);
            UseOpened(manager =>
            {
                if (OpenedMode != TakeImageMode.Live) throw new InvalidOperationException("本地视频需要 Live 会话。");
                DetachPreviewCore();
                CompletePreviewRetirement();
                var registration = new PreviewRegistration(register, onStopped);
                try
                {
                    int result = register(manager);
                    if (result != cvErrorDefine.CV_ERR_SUCCESS)
                        throw LocalCameraCaptureService.CreateNativeException("启动本地相机视频失败", result);
                }
                catch
                {
                    // The SDK may install the callback before reporting a startup failure.
                    preview = registration;
                    try
                    {
                        DetachPreviewCore();
                        CompletePreviewRetirement();
                    }
                    catch (Exception ex) { log.Warn("清理失败的视频回调失败。", ex); }
                    throw;
                }
                preview = registration;
                return 0;
            });
        }

        private void DetachPreviewCore()
        {
            PreviewRegistration? registration = preview;
            preview = null;
            if (registration == null && (retiredPreviewDetached || (retiringPreview == null && OpenedMode != TakeImageMode.Live))) return;
            try { registration?.Stop(); }
            finally
            {
                // Retire the managed callback once, while keeping its owner eligible to retry
                // native detach or the subsequent camera close if either operation fails.
                if (registration != null) retiringPreview = registration;
                native.DetachCallback(handle);
                retiredPreviewDetached = retiringPreview != null;
            }
        }

        private void CompletePreviewRetirement()
        {
            retiringPreview = null;
            retiredPreviewDetached = false;
        }

        internal bool TryRestartPreview(Action owner, Func<IntPtr, int> register)
        {
            lock (SyncRoot)
            {
                if (preview?.Stop != owner || OpenedMode != TakeImageMode.Live) return false;
                UseOpened(manager =>
                {
                    // CM_SetCallBack replaces the native callback and restarts the worker.
                    int result = register(manager);
                    if (result != cvErrorDefine.CV_ERR_SUCCESS)
                        throw LocalCameraCaptureService.CreateNativeException("恢复本地相机视频失败", result);
                    preview = new PreviewRegistration(register, owner);
                    return result;
                });
                return true;
            }
        }

        internal static string BuildCameraConfigurationJson(PhyCameraCfg cameraConfig)
        {
            ArgumentNullException.ThrowIfNull(cameraConfig);
            return JsonConvert.SerializeObject(new
            {
                cameraCfg = new
                {
                    ob = cameraConfig.Ob,
                    obR = cameraConfig.ObR,
                    obT = cameraConfig.ObT,
                    obB = cameraConfig.ObB,
                    tempCtlChecked = cameraConfig.TempCtlChecked,
                    targetTemp = cameraConfig.TargetTemp,
                    cameraConfig.TempSpanTime,
                    usbTraffic = cameraConfig.UsbTraffic,
                    offset = cameraConfig.Offset,
                    gain = cameraConfig.Gain,
                    ex = cameraConfig.PointX,
                    ey = cameraConfig.PointY,
                    ew = cameraConfig.Width,
                    eh = cameraConfig.Height
                }
            });
        }

        public void Close(bool unregisterCallback)
        {
            RequestMotorStopForClose();
            lock (SyncRoot)
            {
                try
                {
                    motor.Close();
                    motorOpenFailure = null;
                    if (handle == IntPtr.Zero) return;
                    bool isOpen = native.IsOpen(handle);
                    if (!isOpen && !nativeClosePending && !requiresCloseAfterFocusRoiRestoreFailure) return;
                    if (isOpen && unregisterCallback) DetachPreviewCore();
                    CloseNativeCamera();
                }
                finally
                {
                    lock (focusSync) closingRequested = false;
                    RefreshStatus();
                }
            }
        }

        private void CloseNativeCamera(string failureMessage = "本地相机关闭失败，会话仍然打开。")
        {
            // The SDK can close the camera and still fail to release the filter wheel.
            nativeClosePending = true;
            native.Close(handle);
            if (native.IsOpen(handle)) throw new InvalidOperationException(failureMessage);
            nativeClosePending = false;
            requiresCloseAfterFocusRoiRestoreFailure = false;
            filterWheelPrepared = false;
            SetMeasurementActive(false);
        }

        private void SetMeasurementActive(bool active)
        {
            if (measurementActive == active) return;
            measurementActive = active;
            try { measurementAvailabilityChanged?.Invoke(active); }
            catch (Exception error) { log.Warn("更新本地校正预热状态失败。", error); }
        }

        private void RequestMotorStopForClose()
        {
            lock (focusSync)
            {
                closingRequested = true;
                focusCancellation?.Cancel();
                vidJog?.Cancellation.Cancel();
            }
        }

        internal bool HasRegisteredPreview
        {
            get { lock (SyncRoot) return preview != null || retiringPreview != null; }
        }

        // VID may stop outside the manual travel after a template search or near the encoder origin.
        private static bool ShouldWarnAboutPosition(MotorConfig config, int position) =>
            config.eFOCUSCOMMUN != FOCUS_COMMUN.VID_SERIAL && (position < config.MinPosition || position > config.MaxPosition);

        internal LocalMotorStatus MotorStatus
        {
            get
            {
                var config = getMotorConfig();
                if (config.IsUseMotor && backend.LocalOwned && backend.Status == DeviceStatusType.Opening)
                    return new(LocalMotorState.Connecting, config.SzComName);
                if (config.IsUseMotor && motorOpenFailure is { } failure)
                    return new(LocalMotorState.Failed, config.SzComName, failure);
                var status = motor.GetStatus(config);
                if (status.State == LocalMotorState.Connected && getConfig().MotorConfig.Readout.Position is int position
                    && ShouldWarnAboutPosition(config, position))
                    return status with { State = LocalMotorState.Outside, Detail = $"{position} ∉ [{config.MinPosition}, {config.MaxPosition}]" };
                return status;
            }
        }

        internal bool? MotorPowerEnabled => motor.PowerEnabled;

        internal bool CanEditVidMotorSpeedParameters => backend.LocalOwned && motor.CanEditVidMotorSpeedParameters;

        internal VidMotorSpeedSnapshot ReadVidMotorSpeedParameters() => UseMotor(motorSession => motorSession.ReadVidMotorSpeedParameters(), allowLive: true);

        internal void CompleteVidMotorSpeedChange(VidMotorSpeedSnapshot snapshot, VidMotorSpeedParameters requested, bool approved, TimeSpan confirmationElapsed) => UseMotor(motorSession =>
        {
            motorSession.CompleteVidMotorSpeedChange(snapshot, requested, approved, confirmationElapsed);
            return true;
        }, allowLive: true);

        internal void SetMotorPowerEnabled(bool enabled) => UseOpened(_ =>
        {
            motor.EnsureConfiguration(getMotorConfig());
            motor.SetPowerEnabled(enabled);
            return true;
        });

        internal T UseMotor<T>(Func<LocalCameraMotorSession, T> operation, bool allowLive = false) => UseOpened(_ =>
        {
            if (!allowLive && OpenedMode == TakeImageMode.Live) throw new InvalidOperationException("请先停止本地预览再操作电机。");
            motor.EnsureConfiguration(getMotorConfig());
            return operation(motor);
        });

        internal (int Position, double? VidPosition)? JogVidMotor(Action previewOwner, bool towardMaximum, int speed,
            CancellationToken stop, Action<int?> reportSpeed)
        {
            if (stop.IsCancellationRequested) return null;
            return UseMotor<(int, double?)?>(motorSession =>
            {
                if (OpenedMode != TakeImageMode.Live || preview is not { } registration || registration.Stop != previewOwner)
                    throw new InvalidOperationException("VID 连续移动需要当前相机的本地视频预览。");

                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stop);
                lock (focusSync)
                {
                    if (closingRequested || registration.MotorStopRequested || cancellation.IsCancellationRequested) return null;
                    vidJog = (registration, cancellation);
                }
                try
                {
                    int position = motorSession.JogVid(towardMaximum, speed, cancellation.Token, reportSpeed);
                    return (position, motorSession.ConvertVid(position));
                }
                finally { lock (focusSync) vidJog = null; }
            }, allowLive: true);
        }

        internal int? TryReadVidJogSpeed(Action previewOwner)
        {
            if (!Monitor.TryEnter(SyncRoot)) return null;
            try
            {
                if (disposed || !backend.LocalOwned || backend.IsCommandRunning || OpenedMode != TakeImageMode.Live
                    || preview is not { MotorStopRequested: false } registration || registration.Stop != previewOwner
                    || handle == IntPtr.Zero || !native.IsOpen(handle))
                    return null;
                return motor.TryReadVidActualVelocity();
            }
            finally { Monitor.Exit(SyncRoot); }
        }

        internal void StopVidMotorJogForPreview(Action? owner = null)
        {
            if (Volatile.Read(ref preview) is not { } registration || (owner != null && registration.Stop != owner)) return;
            lock (focusSync)
            {
                registration.MotorStopRequested = true;
                if (vidJog is { } jog && ReferenceEquals(jog.Preview, registration)) jog.Cancellation.Cancel();
            }
        }

        internal FocusAnalysis AnalyzeFocus(FocusScan scan, CancellationToken stop, Action<int, FocusSample> progress,
            Action<FocusScan>? fineStarting = null) => UseMotor(session =>
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stop);
            lock (focusSync)
            {
                if (closingRequested) throw new OperationCanceledException();
                focusCancellation = cancellation;
            }
            try { return session.AnalyzeFocus(handle, scan, cancellation.Token, progress, PublishReadback, fineStarting); }
            finally { lock (focusSync) focusCancellation = null; }
        });

        internal LocalAutoFocusResult AutoFocus(LocalFocusSettings settings, float exposure, float gain, CancellationToken stop = default,
            Action<LocalAutoFocusFrame>? preview = null, Action<int, double?, double?>? progress = null, bool includeVid = true,
            bool previewBestPosition = false) => UseOpened(manager =>
        {
            stop.ThrowIfCancellationRequested();
            motor.EnsureConfiguration(getMotorConfig(), useTemplateTravel: settings is LocalAutoFocusSettings);
            motor.EnsureMotionAllowed();
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stop);
            lock (focusSync)
            {
                if (closingRequested) throw new OperationCanceledException("本地相机正在关闭。");
                focusCancellation = cancellation;
            }
            try
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (settings.UseHardwareFocusRoiTest && !SupportsHardwareFocusRoiTest)
                    throw new InvalidOperationException("硬件 ROI 聚焦测试适用于使用 MVS 的本地海康相机。");
                if (OpenedMode == TakeImageMode.Live)
                {
                    log.Info($"[LocalAutoFocus] Switching from live preview to measurement Camera={OpenedCameraId}");
                    EnsureMeasurement(autoConnect: false);
                }
                cancellation.Token.ThrowIfCancellationRequested();
                string roiDetails = settings.UseHardwareFocusRoiTest ? $" HardwareRoi={HardwareFocusTestRegion}" : string.Empty;
                if (settings is LocalAutoFocusSettings legacy)
                {
                    string stepDetails = !legacy.FineOnly && legacy.Method == FindFuncModel.FindMaxDiff
                        ? FormattableString.Invariant($" MaxDiffStep={legacy.MaxDiffStep:R} FitScoreTolerancePercent={legacy.FitScoreTolerancePercent:R} FitMode={legacy.FitMode}") : string.Empty;
                    if (stepDetails.Length != 0 && legacy.FitMode == FocusFitMode.GaussianWeightedQuadratic)
                        stepDetails += FormattableString.Invariant($" FitSigmaSteps={legacy.FitSigmaSteps:R}");
                    log.Info(FormattableString.Invariant($"[LocalAutoFocus] Begin Camera={OpenedCameraId} Method={legacy.Method} FineOnly={legacy.FineOnly} Evaluation={legacy.Evaluation} Range=[{legacy.Minimum},{legacy.Maximum}] InitialStep={legacy.InitialStep} FineStep={legacy.FineStep} Reduction={legacy.Reduction} StopStep={legacy.StopStep} MinimumScore={legacy.MinimumScore} TimeoutMs={legacy.Timeout} ExposureMs={exposure} Gain={gain} Preview={preview != null}{roiDetails}{stepDetails} ScoreModel=FocusV1"));
                }
                else if (settings is VidRangeFocusPlan plan)
                    log.Info($"[VidRangeFocus] Begin Camera={OpenedCameraId} Range=[{plan.Minimum},{plan.Maximum}] ExposureMs={exposure} Gain={gain} {plan.Parameters}");
                JObject? mapping = null;
                var result = settings.UseHardwareFocusRoiTest ? RunHardwareFocusRoiTest(manager, RunFocus, cancellation.Token) : RunFocus();
                if (mapping != null && settings is LocalAutoFocusSettings historySettings)
                {
                    result = vidHistory.ResolveAndRecord(OpenedCameraId!, historySettings, result, mapping, cancellation.Token);
                    progress?.Invoke(result.ResultPosition, result.VidPosition, null);
                }
                string vidSource = result.VidPointOverride.HasValue ? "ResultPosition" : result.ActualPosition.HasValue ? "ActualPosition" : "TargetPosition";
                string vidDetails = result.ActualPosition is int actualPosition ? $" ActualPosition={actualPosition}" : string.Empty;
                if (result.VidPosition is double vid)
                    vidDetails += FormattableString.Invariant($" VidMm={vid:R} VidSource={vidSource}");
                if (result.Boundary != FocusBoundary.None)
                    log.Warn(FormattableString.Invariant($"[LocalAutoFocus] SearchBoundary Camera={OpenedCameraId} Boundary={result.Boundary} Position={result.Position} TemplateRange=[{settings.Minimum},{settings.Maximum}] FineOnly={settings is LocalAutoFocusSettings { FineOnly: true }} Score={result.Score}{vidDetails}"));
                log.Info(FormattableString.Invariant($"[LocalAutoFocus] Completed Camera={OpenedCameraId} Position={result.Position} Score={result.Score} Samples={result.Samples} TotalMs={result.TotalTime}{vidDetails}{roiDetails}"));
                return result;

                LocalAutoFocusResult RunFocus() => motor.AutoFocus(manager, settings, exposure, gain, cancellation.Token, out mapping, preview, progress,
                    includeVid, previewBestPosition);
            }
            catch (OperationCanceledException) { log.Info($"[LocalAutoFocus] Stopped Camera={OpenedCameraId}"); throw; }
            catch (Exception error) { log.Error($"[LocalAutoFocus] Failed Camera={OpenedCameraId}", error); throw; }
            finally { lock (focusSync) focusCancellation = null; }
        });

        private LocalAutoFocusResult RunHardwareFocusRoiTest(IntPtr manager, Func<LocalAutoFocusResult> focus, CancellationToken cancellation)
        {
            var watch = Stopwatch.StartNew();
            var original = native.ReadCameraRoi(manager);
            if (original != HardwareFocusFullFrame)
                throw new InvalidOperationException($"硬件 ROI 聚焦测试需要完整的 9568×6380 画面，相机当前 ROI 为 {original}。");

            log.Info($"[LocalAutoFocusRoi] Camera={OpenedCameraId} Original={original} Requested={HardwareFocusTestRegion}");
            cancellation.ThrowIfCancellationRequested();
            LocalAutoFocusResult? result = null;
            Exception? failure = null, restoreFailure = null;
            try
            {
                SetAndVerifyRoi(HardwareFocusTestRegion, "Apply");
                result = focus();
            }
            catch (Exception error) { failure = error; }
            finally
            {
                // Even a failed SDK write can alter the rectangle before reporting the error.
                try { SetAndVerifyRoi(original, "Restore"); }
                catch (Exception error)
                {
                    requiresCloseAfterFocusRoiRestoreFailure = true;
                    restoreFailure = error;
                }
            }

            if (restoreFailure != null)
            {
                var error = failure == null ? restoreFailure : new AggregateException(failure, restoreFailure);
                throw new InvalidOperationException("自动聚焦后未能恢复相机硬件 ROI，请先关闭相机后重新连接。", error);
            }
            if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
            Debug.Assert(result != null);
            log.Info(FormattableString.Invariant($"[LocalAutoFocusRoi] Camera={OpenedCameraId} FocusMs={result.TotalTime} EndToEndMs={watch.Elapsed.TotalMilliseconds:F3}"));
            return result;

            void SetAndVerifyRoi(CameraSensorRoi requested, string phase)
            {
                var timer = Stopwatch.StartNew();
                try
                {
                    native.SetCameraRoi(manager, requested);
                    var actual = native.ReadCameraRoi(manager);
                    if (actual != requested) throw new InvalidOperationException($"相机硬件 ROI 读回不一致，预期 {requested}，实际 {actual}。");
                    log.Info(FormattableString.Invariant($"[LocalAutoFocusRoi] Camera={OpenedCameraId} Phase={phase} Actual={actual} SwitchMs={timer.Elapsed.TotalMilliseconds:F3}"));
                }
                catch (Exception error)
                {
                    log.Warn(FormattableString.Invariant($"[LocalAutoFocusRoi] Camera={OpenedCameraId} Phase={phase} Requested={requested} SwitchMs={timer.Elapsed.TotalMilliseconds:F3}"), error);
                    throw;
                }
            }
        }

        public void DetachCallback()
        {
            lock (SyncRoot)
            {
                if (handle != IntPtr.Zero && native.IsOpen(handle))
                {
                    DetachPreviewCore();
                    CompletePreviewRetirement();
                }
            }
        }

        // A replaced/closed view must not detach another view's preview.
        internal void StopPreview(Action owner, bool closeCamera)
        {
            StopVidMotorJogForPreview(owner);
            lock (SyncRoot)
            {
                if (preview?.Stop != owner && retiringPreview?.Stop != owner) return;
                if (closeCamera) Close(unregisterCallback: true);
                else if (IsOpen)
                {
                    DetachPreviewCore();
                    CompletePreviewRetirement();
                }
                else
                {
                    Action? stopped = preview?.Stop;
                    preview = null;
                    CompletePreviewRetirement();
                    stopped?.Invoke();
                }
            }
        }

        public T UseOpened<T>(Func<IntPtr, T> operation)
        {
            ArgumentNullException.ThrowIfNull(operation);
            lock (SyncRoot)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                EnsureOpenRecoveryCompleted();
                if (handle == IntPtr.Zero || !native.IsOpen(handle))
                {
                    RefreshStatus();
                    throw new InvalidOperationException("本地相机尚未打开，请先连接相机。");
                }
                ensureAvailable(openedCameraId);
                EnsureOpenedCameraType(getConfig());
                EnsureOpenedCameraIdentity();
                try { return operation(handle); }
                finally { RefreshStatus(); }
            }
        }

        private void EnsureOpenedCameraType(ConfigCamera config)
        {
            if (openedCameraType != (config.CameraModel, config.CameraMode))
                throw new InvalidOperationException("相机型号或成像模式已更改，请关闭本地相机后重新连接。");
        }

        private void EnsureOpenedCameraIdentity()
        {
            string currentId = resolveCameraId(openedCameraId!);
            if (string.Equals(openedCameraId, currentId, StringComparison.OrdinalIgnoreCase)) return;
            // A failed identity save must not invalidate a connection already verified by the fixed physical Code.
            string? code = getConfig().CameraCode;
            if (currentId.Length == 0 && !string.IsNullOrWhiteSpace(code)
                && string.Equals(ColorVision.Common.Utilities.Tool.GetMD5(openedCameraId!), code, StringComparison.OrdinalIgnoreCase)) return;
            throw new InvalidOperationException("物理相机 ID 已更新，请先关闭当前相机后重新连接。");
        }

        private void RefreshStatus()
        {
            bool isOpen = IsOpen;
            if (backend.LocalOwned && (!isOpen || motor.PositionUnknown || (!motor.IsReady && getMotorConfig().IsUseMotor)))
                publishMotorPosition(null, null);
            if (!isOpen)
            {
                SetMeasurementActive(false);
                if (!nativeClosePending) CompletePreviewRetirement();
                filterWheelPrepared = false;
                RawBufferPool.Dispose();
                try { motor.Close(); }
                catch (Exception error)
                {
                    // The camera may have closed during a failed mode switch while its
                    // motor still owns a port. Keep Disconnect available for a retry.
                    log.Warn("本地相机已关闭，但电机句柄尚未释放，请重试关闭。", error);
                    backend.SetLocalStatus(nativeClosePending || requiresCloseAfterFocusRoiRestoreFailure ? DeviceStatusType.Unknown : DeviceStatusType.Opened);
                    return;
                }
                if (nativeClosePending)
                {
                    backend.SetLocalStatus(DeviceStatusType.Unknown);
                    return;
                }
                requiresCloseAfterFailedOpen = false;
            }
            backend.SetLocalStatus(requiresCloseAfterFocusRoiRestoreFailure ? DeviceStatusType.Unknown : isOpen
                ? (OpenedMode == TakeImageMode.Live ? DeviceStatusType.LiveOpened : DeviceStatusType.Opened)
                : DeviceStatusType.Closed);
        }

        public void Dispose()
        {
            RequestMotorStopForClose();
            lock (SyncRoot)
            {
                if (disposed) return;
                disposed = true;
                SetMeasurementActive(false);
                RawBufferPool.Dispose();
                if (handle == IntPtr.Zero) return;

                try
                {
                    motor.Close();
                    bool isOpen = native.IsOpen(handle);
                    if (isOpen) DetachPreviewCore();
                    if (isOpen || nativeClosePending || requiresCloseAfterFocusRoiRestoreFailure) CloseNativeCamera();
                }
                finally
                {
                    try { native.Release(handle); }
                    finally
                    {
                        handle = IntPtr.Zero;
                        CompletePreviewRetirement();
                        backend.SetLocalStatus(DeviceStatusType.Closed);
                    }
                }
            }
        }
    }
}
