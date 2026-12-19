using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.Devices.Camera.Video;
using cvColorVision;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Controls;
using ColorVision.Engine.Services;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using System.Runtime.InteropServices;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Engine;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using Newtonsoft.Json;

namespace ColorVision.UI.Tests;

public class LocalCameraSessionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CalibrationWarmupTracksMeasurementSessionsAndSkipsReadyCaptures(bool legacyReopen)
    {
        var native = new FakeNative { SwitchResult = legacyReopen ? cvErrorDefine.CV_ERR_CAM_TYPE_NOT : cvErrorDefine.CV_ERR_SUCCESS };
        var changes = new List<bool>();
        var config = new ConfigCamera { CameraID = "camera-1", ImageBpp = ImageBpp.bpp16 };
        using var session = new LocalCameraSession(native, new CameraBackendState(true), config, measurementAvailabilityChanged: changes.Add);
        session.Open("camera-1", TakeImageMode.Live, 8);
        Assert.Empty(changes);
        session.EnsureMeasurement(false);
        session.EnsureMeasurement(false);
        session.SwitchMode(TakeImageMode.Measure_Normal, 16);
        Assert.Equal(new[] { true }, changes);
        session.SwitchMode(TakeImageMode.Live, 8);
        session.Close(true);
        session.EnsureMeasurement(true);
        session.Open("camera-1", TakeImageMode.Measure_Normal, 16);
        session.Dispose();
        Assert.Equal(new[] { true, false, true, false }, changes);
    }

    [Fact]
    public void FailedMeasurementOpenAndFailedCloseFollowActualCameraState()
    {
        var native = new FakeNative { OpenResult = -1 };
        var changes = new List<bool>();
        using var session = new LocalCameraSession(native, new CameraBackendState(true), measurementAvailabilityChanged: changes.Add);
        Assert.Equal(-1, session.Open("camera-1", TakeImageMode.Measure_Normal, 16));
        Assert.Empty(changes);
        native.OpenResult = cvErrorDefine.CV_ERR_SUCCESS;
        session.Open("camera-1", TakeImageMode.Measure_Normal, 16);
        native.IgnoreClose = true;
        Assert.Throws<InvalidOperationException>(() => session.Close(true));
        Assert.Equal(new[] { true }, changes);
        native.IgnoreClose = false;
        session.Close(true);
        Assert.Equal(new[] { true, false }, changes);
    }

    [Fact]
    public void PreviewUsesTheColorOrderOfTheOpenedMvsSession()
    {
        var config = new ConfigCamera { CameraModel = CameraModel.HK_USB, CameraMode = CameraMode.BV_MODE };
        bool useMvs = true, outputBgr = true;
        var native = new FakeNative { SwitchResult = cvErrorDefine.CV_ERR_SUCCESS };
        using var session = new LocalCameraSession(native, new CameraBackendState(true), config,
            getUseHikMvs: () => useMvs, getHikOutputBgr: () => outputBgr);

        session.Open("camera-1", TakeImageMode.Live, 16);
        Assert.Equal(CameraPreviewColorOrder.Bgr, session.OpenedPreviewColorOrder);
        outputBgr = false;
        session.SwitchMode(TakeImageMode.Measure_Normal, 16);
        session.SwitchMode(TakeImageMode.Live, 16);
        Assert.Equal(CameraPreviewColorOrder.Bgr, session.OpenedPreviewColorOrder);

        session.Close(unregisterCallback: true);
        session.Open("camera-1", TakeImageMode.Live, 16);
        Assert.Equal(CameraPreviewColorOrder.Rgb, session.OpenedPreviewColorOrder);
        session.Close(unregisterCallback: true);
        useMvs = false;
        session.Open("camera-1", TakeImageMode.Live, 16);
        Assert.Equal(CameraPreviewColorOrder.Unspecified, session.OpenedPreviewColorOrder);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CvVideoStartsWithoutPreparingTheWheelAndFailedMeasurementPreservesPreview(bool cleanupFails)
    {
        var native = new FakeNative { SwitchResult = cvErrorDefine.CV_ERR_SUCCESS };
        var backend = new CameraBackendState(true);
        var config = new ConfigCamera { CameraMode = CameraMode.CV_MODE, ImageBpp = ImageBpp.bpp16 };
        using var session = new LocalCameraSession(native, backend, config);
        Exception preparationError = new InvalidOperationException("CFW unavailable");
        if (cleanupFails) preparationError = new LocalCameraStartupCleanupException(preparationError, new InvalidOperationException("CFW release failure"));
        native.OnPrepareMeasurement = () => throw preparationError;

        session.Open("cv-camera", TakeImageMode.Live, 8);
        int stopped = 0;
        session.RegisterPreview(_ => 1, () => stopped++);
        native.Events.Clear();
        Assert.Equal(0, native.MeasurementPreparations);
        Assert.Equal(TakeImageMode.Live, config.TakeImageMode);
        Assert.False(config.IsExpThree);

        Assert.Same(preparationError, Record.Exception(() => session.EnsureMeasurement(false)));
        Assert.True(session.IsOpen);
        Assert.True(backend.LocalOwned);
        Assert.Equal(TakeImageMode.Live, session.OpenedMode);
        Assert.Equal(0, stopped);
        Assert.Empty(native.Events);
        Assert.Equal(0, native.Closes);

        native.OnPrepareMeasurement = null;
        session.EnsureMeasurement(false);
        Assert.Equal(2, native.MeasurementPreparations);
        Assert.Equal(1, stopped);
        Assert.Equal(new[] { "detach", "switch" }, native.Events);
        Assert.Equal(TakeImageMode.Measure_Normal, session.OpenedMode);
        Assert.True(config.IsExpThree);
    }

    [Theory]
    [InlineData(TakeImageMode.Live)]
    [InlineData(TakeImageMode.Measure_Normal)]
    public void CvRoundTripsReuseWheelPreparationUntilTheRealClose(TakeImageMode firstMode)
    {
        var native = new FakeNative { SwitchResult = cvErrorDefine.CV_ERR_SUCCESS };
        var config = new ConfigCamera { CameraMode = CameraMode.CV_MODE, ImageBpp = ImageBpp.bpp16 };
        using var session = new LocalCameraSession(native, new CameraBackendState(true), config);
        session.Open("cv-camera", firstMode, firstMode == TakeImageMode.Live ? 8 : 16);
        session.SwitchMode(TakeImageMode.Measure_Normal, 16);
        session.SwitchMode(TakeImageMode.Live, 8);
        session.SwitchMode(TakeImageMode.Measure_Normal, 16);
        Assert.Equal(1, native.MeasurementPreparations);
        Assert.Equal(0, native.Closes);
        Assert.Equal(1, native.Opens);

        session.Close(true);
        session.Open("cv-camera", TakeImageMode.Live, 8);
        Assert.Equal(1, native.MeasurementPreparations);
        session.EnsureMeasurement(false);
        Assert.Equal(2, native.MeasurementPreparations);
        Assert.Equal(1, native.Closes);
    }

    [Fact]
    public void WheelRestorationRequiresTheSerialConnectionPreparedForThisSession()
    {
        var native = new FakeNative { PreparedSerialWheel = ("COM32", 9600) };
        var config = new ConfigCamera { CameraMode = CameraMode.CV_MODE, ImageBpp = ImageBpp.bpp16 };
        var wheel = new CFWPORT { SzComName = " com32 ", BaudRate = 9600 };
        using var session = new LocalCameraSession(native, new CameraBackendState(true), config);
        Assert.False(session.HasPreparedSerialWheel(wheel));
        session.Open("cv-camera", TakeImageMode.Measure_Normal, 16);
        Assert.True(session.HasPreparedSerialWheel(wheel));
        wheel.SzComName = "COM31";
        Assert.False(session.HasPreparedSerialWheel(wheel));
        wheel.SzComName = "COM32";
        wheel.BaudRate = 19200;
        Assert.False(session.HasPreparedSerialWheel(wheel));
        wheel.BaudRate = 9600;
        session.Close(true);
        Assert.False(session.HasPreparedSerialWheel(wheel));
    }

    [Fact]
    public void FailedCvPhotoOpenDoesNotPreventVideoAndPreparationIsRetriedForPhoto()
    {
        var native = new FakeNative { OpenResult = -10009, SwitchResult = 1 };
        var config = new ConfigCamera { CameraMode = CameraMode.CV_MODE, ImageBpp = ImageBpp.bpp16 };
        var backend = new CameraBackendState(true);
        using var session = new LocalCameraSession(native, backend, config);
        Assert.Equal(-10009, session.Open("cv-camera", TakeImageMode.Measure_Normal, 16));
        Assert.False(backend.LocalOwned);
        Assert.Equal(1, native.MeasurementPreparations);
        native.OpenResult = 1;
        session.Open("cv-camera", TakeImageMode.Live, 8);
        Assert.Equal(1, native.MeasurementPreparations);
        session.EnsureMeasurement(false);
        Assert.Equal(2, native.MeasurementPreparations);
    }

    [Theory]
    [InlineData(CameraModel.HK_USB, CameraMode.BV_MODE)]
    [InlineData(CameraModel.HK_CARD, CameraMode.LV_MODE)]
    [InlineData(CameraModel.HK_USB, CameraMode.LVTOBV_MODE)]
    public void HkModesDoNotPrepareAFilterWheel(CameraModel model, CameraMode mode)
    {
        var native = new FakeNative { SwitchResult = 1, OnPrepareMeasurement = () => throw new InvalidOperationException("No CFW") };
        var config = new ConfigCamera { CameraModel = model, CameraMode = mode, ImageBpp = ImageBpp.bpp16 };
        using var session = new LocalCameraSession(native, new CameraBackendState(true), config);
        session.Open("hk-camera", TakeImageMode.Measure_Normal, 16);
        session.SwitchMode(TakeImageMode.Live, 8);
        session.EnsureMeasurement(false);
        Assert.Equal(0, native.MeasurementPreparations);
        Assert.Equal(0, native.Closes);
        Assert.True(native.OpenedUseHikMvs);
        Assert.Equal(16, native.LastBpp);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SerialFilterWheelUsesPhysicalSettingsAndFallsBackToLogicalSettings(bool physical)
    {
        var device = (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));
        device.Config = new ConfigCamera { CameraMode = CameraMode.CV_MODE };
        CFWPORT settings = new() { IsUseCFW = true, IsCOM = true, SzComName = " com7 ", BaudRate = 9600 };
        if (physical)
        {
            var camera = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
            camera.Config = new ConfigPhyCamera { CFW = settings };
            device.PhyCamera = camera;
        }
        else device.Config.CFW = settings;
        var calls = new List<(bool Enabled, string Port, uint BaudRate)>();

        LocalCameraNative.ConfigureFilterWheel(device, (enabled, port, baudRate) => { calls.Add((enabled, port, baudRate)); return 1; });
        settings.SzComName = "COM8";
        settings.BaudRate = 115200;
        LocalCameraNative.ConfigureFilterWheel(device, (enabled, port, baudRate) => { calls.Add((enabled, port, baudRate)); return 1; });

        Assert.Equal(new[] { (true, "COM7", 9600u), (true, "COM8", 115200u) }, calls);
    }

    [Theory]
    [InlineData(CameraMode.CV_MODE, false, true)]
    [InlineData(CameraMode.CV_MODE, true, false)]
    [InlineData(CameraMode.BV_MODE, true, true)]
    public void NonSerialConnectionsClearRetainedSerialControl(CameraMode mode, bool useFilterWheel, bool serial)
    {
        var device = (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));
        device.Config = new ConfigCamera { CameraMode = mode, CFW = new CFWPORT { IsUseCFW = useFilterWheel, IsCOM = serial, SzComName = "invalid", BaudRate = -1 } };
        int calls = 0;
        LocalCameraNative.ConfigureFilterWheel(device, (enabled, port, baudRate) =>
        {
            Assert.False(enabled);
            Assert.Equal(string.Empty, port);
            Assert.Equal(9600u, baudRate);
            calls++;
            return 1;
        });
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10000)]
    public void FilterWheelConfigurationFailureDoesNotContinueAsSuccess(int result)
    {
        var device = (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));
        device.Config = new ConfigCamera { CameraMode = CameraMode.CV_MODE, CFW = new CFWPORT { IsUseCFW = true, IsCOM = true, SzComName = "COM7" } };
        var error = Assert.Throws<InvalidOperationException>(() => LocalCameraNative.ConfigureFilterWheel(device, (_, _, _) => result));
        Assert.Contains("COM7", error.Message);
        Assert.Contains($"CM_SetPortComParam 返回 {result}", error.Message);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void FailedCameraCloseReleasesTheFilterWheelIfTheCameraConnectionIsGone(bool cameraStaysOpen, bool filterWheelReleaseFails)
    {
        var handle = new IntPtr(42);
        var cleanupError = new InvalidOperationException("simulated filter wheel release failure");
        bool isOpen = true;
        var events = new List<string>();
        Exception? error = Record.Exception(() => LocalCameraNative.CloseCamera(handle, _ => isOpen, closingHandle =>
        {
            Assert.Equal(handle, closingHandle);
            events.Add("close camera");
            isOpen = cameraStaysOpen;
            return -10009;
        }, managerHandle =>
        {
            Assert.Equal(handle, managerHandle);
            events.Add("release filter wheel");
            if (filterWheelReleaseFails) throw cleanupError;
        }));

        Assert.Equal(cameraStaysOpen ? new[] { "close camera" } : new[] { "close camera", "release filter wheel" }, events);
        if (filterWheelReleaseFails)
        {
            var combined = Assert.IsType<AggregateException>(error);
            Assert.Contains("关闭本地相机失败", combined.InnerExceptions[0].Message);
            Assert.Same(cleanupError, combined.InnerExceptions[1]);
        }
        else Assert.Contains("关闭本地相机失败", Assert.IsType<InvalidOperationException>(error).Message);
    }

    [Theory]
    [InlineData("COM0", 9600)]
    [InlineData("COM7", 0)]
    public void InvalidSerialFilterWheelSettingsAreRejectedBeforeCallingNativeCode(string port, int baudRate)
    {
        var device = (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));
        device.Config = new ConfigCamera { CameraMode = CameraMode.CV_MODE, CFW = new CFWPORT { IsUseCFW = true, IsCOM = true, SzComName = port, BaudRate = baudRate } };
        Assert.Throws<InvalidOperationException>(() => LocalCameraNative.ConfigureFilterWheel(device, (_, _, _) => throw new Xunit.Sdk.XunitException("Native code must not be called.")));
    }

    [Theory]
    [InlineData("bound-id", null, 0)]
    [InlineData("bound-id", "", 0)]
    [InlineData("stale-physical-id", "bound-id", 0)]
    [InlineData("", null, 1)]
    [InlineData("stale-physical-id", null, 1)]
    public void OldConfigurationsOpenTheBoundPhysicalCameraWithoutOpeningTheManagementWindow(string physicalId, string? legacyName, int scans)
    {
        string code = ColorVision.Common.Utilities.Tool.GetMD5("bound-id");
        var physical = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
        physical.SysResourceModel = new SysResourceModel { Code = code, Name = legacyName, Value = new JObject { ["CameraID"] = physicalId }.ToString() };
        physical.Config = new ConfigPhyCamera { CameraID = PhysicalCameraIdentity.ReadCameraId(physical.SysResourceModel) };
        var device = (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));
        device.Config = new ConfigCamera { CameraCode = code, CameraID = "stale-logical-id" };
        device.PhyCamera = physical;
        var native = new FakeNative { CameraIds = ["unrelated-id", "bound-id"] };
        using var session = new LocalCameraSession(native, new CameraBackendState(true), device.Config, resolveCameraId: id => device.ResolveCameraId(id));

        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("stale-explicit-id", TakeImageMode.Measure_Normal, 16));

        Assert.Equal("bound-id", native.OpenedId);
        Assert.Equal("bound-id", device.Config.CameraID);
        Assert.Equal(scans, native.Scans);
        Assert.Equal(code, device.Config.CameraCode);
        Assert.Equal(code, physical.Code);
    }

    [Fact]
    public void PhysicalIdentityOverridesStaleExplicitIdAndBlocksReusingAnOldConnection()
    {
        string physicalId = "physical-id";
        var config = new ConfigCamera { CameraID = "old-logical-id" };
        var native = new FakeNative();
        using var session = new LocalCameraSession(native, new CameraBackendState(true), config, resolveCameraId: _ => physicalId);

        session.Open("old-explicit-id", TakeImageMode.Measure_Normal, 16);
        Assert.Equal("physical-id", native.OpenedId);
        Assert.Equal("physical-id", config.CameraID);
        Assert.Equal(0, native.Scans);

        physicalId = "new-physical-id";
        Assert.Throws<InvalidOperationException>(() => session.UseOpened(_ => true));
        Assert.Throws<InvalidOperationException>(() => session.EnsureMeasurement(true));
        Assert.Throws<InvalidOperationException>(() => session.SwitchMode(TakeImageMode.Live, 8));
        Assert.Equal(0, native.Switches);
        Assert.Equal(1, native.Opens);
        session.Close(true);
        session.Open("old-explicit-id", TakeImageMode.Measure_Normal, 16);
        Assert.Equal("new-physical-id", native.OpenedId);
    }

    [Fact]
    public void EmptyPhysicalIdentityDoesNotFallBackToOldLogicalIdOrAnotherCamera()
    {
        var config = new ConfigCamera { CameraID = "old-logical-id", CameraCode = ColorVision.Common.Utilities.Tool.GetMD5("missing") };
        var native = new FakeNative { CameraIds = ["unrelated"] };
        using var session = new LocalCameraSession(native, new CameraBackendState(true), config, resolveCameraId: _ => string.Empty);

        Assert.Throws<InvalidOperationException>(() => session.Open("old-explicit-id", TakeImageMode.Measure_Normal, 16));
        Assert.Equal(0, native.Opens);
        Assert.Equal("old-logical-id", config.CameraID);
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(-1, false, false)]
    [InlineData(0, false, false)]
    [InlineData(1, false, true)]
    [InlineData(null, true, true)]
    [InlineData(-1, true, true)]
    public void LocalOpenChecksStoredExpiryUnlessValidationIsSkipped(int? expirySeconds, bool skipValidation, bool allowed)
    {
        DateTime now = new(2026, 10, 7, 12, 0, 0);
        LicenseModel license = new() { ExpiryDate = expirySeconds.HasValue ? now.AddSeconds(expirySeconds.Value) : null, LicenseValue = "not a license payload" };
        var native = new FakeNative();
        var backend = new CameraBackendState(true);
        ConfigCamera config = new();
        int saves = 0;
        using var session = new LocalCameraSession(native, backend, config, () => saves++,
            ensureLicenseAvailable: () => LocalCameraLicense.EnsureAvailable(license.ExpiryDate, skipValidation, now));

        if (allowed)
        {
            Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("camera-1", TakeImageMode.Measure_Normal, 16));
            Assert.True(session.IsOpen);
            Assert.True(backend.LocalOwned);
            Assert.Equal(0, native.Closes);
            Assert.Equal(1, saves);
        }
        else
        {
            var error = Assert.Throws<LocalCameraLicenseException>(() => session.Open("camera-1", TakeImageMode.Measure_Normal, 16));
            Assert.Equal(license.ExpiryDate, error.Expiry?.ExpiryDate);
            Assert.Null(error.Expiry?.CameraCode);
            Assert.False(session.IsOpen);
            Assert.False(backend.LocalOwned);
            Assert.Equal(1, native.Closes);
            Assert.Null(config.CameraID);
            Assert.Equal(0, saves);
        }
        Assert.Equal(1, native.Opens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PhysicalCameraManagementSelectsTheExpiredSnAfterReload(bool fallbackToLicenseCode)
    {
        var previous = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
        previous.SysResourceModel = new SysResourceModel { Code = "previous" };
        previous.IsSelected = true;
        var target = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
        target.SysResourceModel = new SysResourceModel { Code = fallbackToLicenseCode ? "" : "CAM-001" };
        target.CameraLicenseModel = new LicenseModel { MacAddress = fallbackToLicenseCode ? "CAM-001" : "other" };
        PhyCamera[] cameras = [previous, target];

        Assert.Same(previous, PhyCameraManagerWindow.SelectInitialCamera(cameras, null));
        Assert.Same(target, PhyCameraManagerWindow.SelectInitialCamera(cameras, "cam-001"));
        Assert.True(target.IsSelected);
        Assert.False(previous.IsSelected);
        Assert.Null(PhyCameraManagerWindow.SelectInitialCamera(cameras, string.Empty));
        Assert.Null(PhyCameraManagerWindow.SelectInitialCamera(cameras, "missing"));
        Assert.DoesNotContain(cameras, camera => camera.IsSelected);
        previous.SysResourceModel.Code = "CAM-001";
        Assert.Null(PhyCameraManagerWindow.SelectInitialCamera(cameras, "CAM-001"));
        Assert.DoesNotContain(cameras, camera => camera.IsSelected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RepeatedAutoConnectCapturesTheExpiredCameraWithoutChangingTheFlowMessage(bool hasPhysicalCode)
    {
        const string cameraCode = "00112233445566778899aabbccddeeff";
        var physical = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
        physical.SysResourceModel = new SysResourceModel { Code = hasPhysicalCode ? cameraCode : string.Empty };
        physical.Config = new ConfigPhyCamera { CameraID = "camera-1" };
        physical.CameraLicenseModel = new LicenseModel
        {
            ExpiryDate = DateTime.UnixEpoch, MacAddress = hasPhysicalCode ? null : cameraCode,
            Model = hasPhysicalCode ? "SV6100" : null, LicenseValue = "not a payload"
        };
        var device = (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));
        device.Config = new ConfigCamera { Name = hasPhysicalCode ? "Left camera" : "", Code = "logical-camera", CameraCode = physical.Code };
        device.PhyCamera = physical;
        var native = new FakeNative();
        using var session = new LocalCameraSession(native, new CameraBackendState(true), device.Config,
            ensureLicenseAvailable: device.EnsureLocalCameraLicense);

        for (int attempt = 1; attempt <= 2; attempt++)
        {
            var error = Assert.Throws<LocalCameraLicenseException>(() => session.EnsureMeasurement(autoConnect: true));
            Assert.Equal(Engine.Properties.Resources.LicenseListTagExpired, error.Message);
            var expiry = Assert.IsType<CameraLicenseExpiry>(error.Expiry);
            Assert.Equal(cameraCode, expiry.CameraCode);
            Assert.Equal(hasPhysicalCode ? "Left camera" : "logical-camera", expiry.DeviceName);
            Assert.Equal(hasPhysicalCode ? "SV6100" : physical.Config.CameraModel.ToString(), expiry.CameraModel);
            Assert.Equal(physical.CameraLicenseModel.CreateDate, expiry.CreateDate);
            Assert.Equal(DateTime.UnixEpoch, expiry.ExpiryDate);
            Assert.False(session.IsOpen);
            Assert.Equal(attempt, native.Opens);
            Assert.Equal(attempt, native.Closes);
        }
    }

    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(-10030, 2, 1)]
    public void ExpiryIsCheckedOnlyOnOpenAndDoesNotInterruptReuseOrModeSwitch(int switchResult, int opens, int closes)
    {
        DateTime now = new(2026, 10, 7, 12, 0, 0);
        DateTime expiry = now.AddSeconds(1);
        var native = new FakeNative { SwitchResult = switchResult };
        var backend = new CameraBackendState(true);
        using var session = new LocalCameraSession(native, backend,
            ensureLicenseAvailable: () => LocalCameraLicense.EnsureAvailable(expiry, skipValidation: false, now));
        session.Open("camera-1", TakeImageMode.Live, 8);
        session.RegisterPreview(_ => cvErrorDefine.CV_ERR_SUCCESS, () => native.Events.Add("stop"));
        native.Events.Clear();
        now = now.AddSeconds(2);

        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("camera-1", TakeImageMode.Live, 8));
        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.SwitchMode(TakeImageMode.Measure_Normal, 16));
        Assert.Equal(new[] { "stop", "detach", "switch" }, native.Events);
        Assert.True(session.UseOpened(_ => true));
        Assert.True(session.IsOpen);
        Assert.True(backend.LocalOwned);
        Assert.Equal(opens, native.Opens);
        Assert.Equal(closes, native.Closes);

        session.Close(unregisterCallback: true);
        Assert.Throws<LocalCameraLicenseException>(() => session.Open("camera-1", TakeImageMode.Measure_Normal, 16));
        Assert.Equal(opens + 1, native.Opens);
        Assert.Equal(closes + 2, native.Closes);
        Assert.False(session.IsOpen);
        Assert.False(backend.LocalOwned);
    }

    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(-10030, 2, 1)]
    public void LiveMeasurementRetainsIdentityOwnershipAndUsesConfiguredDepth(int switchResult, int opens, int closes)
    {
        var native = new FakeNative { SwitchResult = switchResult };
        var backend = new CameraBackendState(true);
        var config = new ConfigCamera { CameraID = "camera-1", ImageBpp = ImageBpp.bpp16, TakeImageMode = TakeImageMode.Live };
        using var session = new LocalCameraSession(native, backend, config);
        session.Open("camera-1", TakeImageMode.Live, 8);
        var oldPool = session.RawBufferPool;
        session.RegisterPreview(_ => 1, () => native.Events.Add("stop"));
        native.Events.Clear();
        backend.SetPreference(false);
        native.OnSwitch = () =>
        {
            Assert.True(backend.RoutesLocally);
            Assert.Throws<InvalidOperationException>(backend.EnsureServiceAvailable);
        };

        session.EnsureMeasurement(autoConnect: false);
        session.EnsureMeasurement(autoConnect: false);

        Assert.Equal(new[] { "stop", "detach", "switch" }, native.Events);
        Assert.Equal(opens, native.Opens);
        Assert.Equal(closes, native.Closes);
        Assert.Equal(1, native.Switches);
        Assert.Equal(1, native.Initializations);
        Assert.Equal(0, native.Scans);
        Assert.Equal("camera-1", native.OpenedId);
        Assert.Equal(TakeImageMode.Measure_Normal, native.LastMode);
        Assert.Equal(16, native.LastBpp);
        Assert.Equal(TakeImageMode.Measure_Normal, config.TakeImageMode);
        Assert.True(backend.RoutesLocally);
        Assert.NotSame(oldPool, session.RawBufferPool);
        Assert.Throws<ObjectDisposedException>(() => oldPool.Rent(16));
    }

    [Fact]
    public void FastSwitchFailurePreservesTheOldModeAndNeverReopensOrUsesTheService()
    {
        var native = new FakeNative { SwitchResult = -10048 };
        var backend = new CameraBackendState(true);
        var config = new ConfigCamera { ImageBpp = ImageBpp.bpp16, TakeImageMode = TakeImageMode.Live };
        using var session = new LocalCameraSession(native, backend, config);
        session.Open("camera-1", TakeImageMode.Live, 8);
        var pool = session.RawBufferPool;

        Assert.Throws<InvalidOperationException>(() => session.EnsureMeasurement(false));
        Assert.Equal(1, native.Opens);
        Assert.Equal(0, native.Closes);
        Assert.Equal(TakeImageMode.Live, session.OpenedMode);
        Assert.Equal(TakeImageMode.Live, config.TakeImageMode);
        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("camera-1", TakeImageMode.Live, 8));
        Assert.Equal(1, native.Opens);
        Assert.Same(pool, session.RawBufferPool);
        Assert.True(backend.LocalOwned);
        Assert.Throws<InvalidOperationException>(backend.EnsureServiceAvailable);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void MvsFailedSwitchRestoresThePreviousPreviewOnlyWhenItCanResume(bool rollbackKeepsCameraOpen, bool previewCanResume)
    {
        const int switchFailure = -10048;
        var native = new FakeNative { SwitchResult = switchFailure };
        var config = new ConfigCamera { CameraModel = CameraModel.HK_USB, CameraMode = CameraMode.BV_MODE };
        using var session = new LocalCameraSession(native, new CameraBackendState(true), config);
        session.Open("camera-1", TakeImageMode.Live, 8);
        if (!rollbackKeepsCameraOpen) native.OnSwitch = () => native.Close(session.Handle);
        int registrations = 0, stops = 0;
        Action owner = () => stops++;
        session.RegisterPreview(_ => ++registrations == 1 || previewCanResume ? cvErrorDefine.CV_ERR_SUCCESS : -10009, owner);
        native.Events.Clear();

        Assert.Equal(switchFailure, session.SwitchMode(TakeImageMode.Measure_Normal, 16));

        Assert.Equal(rollbackKeepsCameraOpen ? 2 : 1, registrations);
        Assert.Equal(previewCanResume ? 0 : 1, stops);
        Assert.Equal(rollbackKeepsCameraOpen, session.IsOpen);
        Assert.Equal(TakeImageMode.Live, session.OpenedMode);
        Assert.Equal(TakeImageMode.Live, config.TakeImageMode);
        Assert.Equal(8, native.LastBpp);
        if (rollbackKeepsCameraOpen)
            Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("camera-1", TakeImageMode.Live, 8));
        Assert.Equal(1, native.Opens);
        Assert.Equal(previewCanResume, session.TryRestartPreview(owner, _ => cvErrorDefine.CV_ERR_SUCCESS));
        if (previewCanResume)
        {
            session.StopPreview(owner, closeCamera: false);
            Assert.Equal(1, stops);
        }
    }

    [Fact]
    public void LegacySwitchKeepsThePreferencesOfTheActualOpenSession()
    {
        bool useMvs = false, bgr = true;
        int quality = 1;
        var native = new FakeNative();
        using var session = new LocalCameraSession(native, new CameraBackendState(true),
            getUseHikMvs: () => useMvs, getHikBayerQuality: () => quality, getHikOutputBgr: () => bgr);
        session.Open("camera-1", TakeImageMode.Live, 8);
        useMvs = true; bgr = false; quality = 3;

        Assert.Equal(1, session.SwitchMode(TakeImageMode.Measure_Normal, 16));
        Assert.False(native.OpenedUseHikMvs);
        Assert.True(native.OpenedHikOutputBgr);
        Assert.Equal(1, native.OpenedHikBayerQuality);
    }

    [Fact]
    public void ReplacedPreviewCannotDetachOrCloseTheCurrentOwner()
    {
        var native = new FakeNative();
        using var session = new LocalCameraSession(native, new CameraBackendState(true));
        session.Open("camera-1", TakeImageMode.Live, 8);
        int firstStops = 0, secondStops = 0;
        Action first = () => firstStops++;
        Action second = () => secondStops++;
        session.RegisterPreview(_ => 1, first);
        session.RegisterPreview(_ => 1, second);
        native.Events.Clear();

        session.StopPreview(first, closeCamera: true);
        Assert.False(session.TryRestartPreview(first, _ => throw new Xunit.Sdk.XunitException("Previous owner must not restart preview.")));
        Assert.Equal(1, firstStops);
        Assert.Equal(0, secondStops);
        Assert.Empty(native.Events);
        Assert.True(session.IsOpen);
        Assert.True(session.TryRestartPreview(second, handle =>
        {
            Assert.Equal(session.Handle, handle);
            native.Events.Add("restart");
            return cvErrorDefine.CV_ERR_SUCCESS;
        }));
        Assert.Equal(new[] { "restart" }, native.Events);
        Assert.Equal(0, secondStops);
        native.Events.Clear();
        session.StopPreview(second, closeCamera: false);
        Assert.Equal(1, secondStops);
        Assert.Equal(new[] { "detach" }, native.Events);
        Assert.True(session.IsOpen);
        Assert.Equal(1, native.Opens);
        Assert.Equal(0, native.Closes);
        session.RegisterPreview(_ => 1, second);
        session.StopPreview(second, closeCamera: true);
        Assert.Equal(2, secondStops);
        Assert.Equal(1, native.Closes);
        Assert.False(session.IsOpen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedPreviewStartupRetainsItsOwnerUntilNativeDetachCanBeRetried(bool registrationThrows)
    {
        var native = new FakeNative();
        using var session = new LocalCameraSession(native, new CameraBackendState(true));
        session.Open("camera-1", TakeImageMode.Live, 8);
        int previousStops = 0, failedStops = 0;
        Action previousOwner = () => previousStops++;
        Action failedOwner = () => failedStops++;
        session.RegisterPreview(_ => cvErrorDefine.CV_ERR_SUCCESS, previousOwner);
        native.Events.Clear();

        var startError = new InvalidOperationException("simulated preview registration failure");
        InvalidOperationException failure;
        try
        {
            failure = Assert.Throws<InvalidOperationException>(() => session.RegisterPreview(_ =>
            {
                native.Events.Add("register");
                native.DetachError = new InvalidOperationException("simulated native cleanup failure");
                if (registrationThrows) throw startError;
                return -10009;
            }, failedOwner));
        }
        finally { native.DetachError = null; }

        if (registrationThrows) Assert.Same(startError, failure);
        else Assert.Contains("启动本地相机视频失败", failure.Message);
        Assert.Equal(1, previousStops);
        Assert.Equal(1, failedStops);
        Assert.Equal(new[] { "detach", "register", "detach" }, native.Events);
        Assert.False(session.TryRestartPreview(failedOwner, _ => throw new Xunit.Sdk.XunitException("Failed startup must not restart preview.")));

        native.Events.Clear();
        session.StopPreview(previousOwner, closeCamera: true);
        Assert.Empty(native.Events);
        Assert.True(session.IsOpen);

        session.StopPreview(failedOwner, closeCamera: false);
        Assert.Equal(new[] { "detach" }, native.Events);
        Assert.Equal(1, failedStops);
        Assert.True(session.IsOpen);

        native.Events.Clear();
        session.StopPreview(failedOwner, closeCamera: true);
        Assert.Empty(native.Events);
        Assert.True(session.IsOpen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreviewOwnerCanRetryFailedNativeDetachWithoutStoppingTheReplacement(bool closeCamera)
    {
        var native = new FakeNative();
        using var session = new LocalCameraSession(native, new CameraBackendState(true));
        session.Open("camera-1", TakeImageMode.Live, 8);
        int stops = 0, replacementStops = 0;
        Action owner = () => stops++;
        Action replacement = () => replacementStops++;
        session.RegisterPreview(_ => cvErrorDefine.CV_ERR_SUCCESS, owner);
        native.Events.Clear();

        var failure = new InvalidOperationException("simulated detach failure");
        native.DetachError = failure;
        try { Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => session.StopPreview(owner, closeCamera: false))); }
        finally { native.DetachError = null; }
        Assert.Equal(1, stops);
        Assert.True(session.IsOpen);
        Assert.False(session.TryRestartPreview(owner, _ => throw new Xunit.Sdk.XunitException("A retired owner must not restart preview.")));

        session.StopPreview(owner, closeCamera);
        Assert.Equal(1, stops);
        Assert.Equal(new[] { "detach", "detach" }, native.Events);
        Assert.Equal(closeCamera ? 1 : 0, native.Closes);
        Assert.Equal(!closeCamera, session.IsOpen);

        if (closeCamera) session.Open("camera-1", TakeImageMode.Live, 8);
        session.RegisterPreview(_ => cvErrorDefine.CV_ERR_SUCCESS, replacement);
        native.Events.Clear();
        session.StopPreview(owner, closeCamera: true);
        Assert.Empty(native.Events);
        Assert.Equal(0, replacementStops);
        Assert.True(session.IsOpen);
    }

    [Fact]
    public void PreviewOwnerCanRetryFailedNativeCloseWithoutRepeatingSuccessfulDetach()
    {
        var native = new FakeNative();
        using var session = new LocalCameraSession(native, new CameraBackendState(true));
        session.Open("camera-1", TakeImageMode.Live, 8);
        int stops = 0;
        Action owner = () => stops++;
        session.RegisterPreview(_ => cvErrorDefine.CV_ERR_SUCCESS, owner);
        native.Events.Clear();

        var failure = new InvalidOperationException("simulated close failure");
        native.CloseError = failure;
        try { Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => session.StopPreview(owner, closeCamera: true))); }
        finally { native.CloseError = null; }
        Assert.Equal(1, stops);
        Assert.True(session.IsOpen);
        Assert.False(session.TryRestartPreview(owner, _ => throw new Xunit.Sdk.XunitException("A detached owner must not restart preview.")));

        session.StopPreview(owner, closeCamera: true);
        Assert.Equal(1, stops);
        Assert.Equal(new[] { "detach" }, native.Events);
        Assert.Equal(2, native.Closes);
        Assert.False(session.IsOpen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosedSessionHonorsAutoConnectAndNormalizesLivePreference(bool autoConnect)
    {
        var native = new FakeNative();
        var config = new ConfigCamera { CameraID = "camera-1", ImageBpp = ImageBpp.bpp16, TakeImageMode = TakeImageMode.Live };
        using var session = new LocalCameraSession(native, new CameraBackendState(true), config);
        if (autoConnect)
        {
            session.EnsureMeasurement(true);
            Assert.Equal(TakeImageMode.Measure_Normal, session.OpenedMode);
            Assert.Equal(16, native.LastBpp);
            Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("camera-1", TakeImageMode.Measure_Normal, 16));
            Assert.Equal(1, native.Opens);
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => session.EnsureMeasurement(false));
            Assert.Equal(0, native.Initializations);
            Assert.Equal(0, native.Opens);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void HikCapturePreferencesOnlyApplyOnTheNextOpen(int quality)
    {
        var preferences = Newtonsoft.Json.JsonConvert.DeserializeObject<ColorVision.Engine.Services.Devices.Camera.DisplayCameraConfig>("{}")!;
        var native = new FakeNative();
        using var session = new LocalCameraSession(native, new CameraBackendState(true), getUseHikMvs: () => preferences.UseHikMvs, getHikBayerQuality: () => (int)preferences.HikCaptureBayerMode, getHikOutputBgr: () => preferences.HikOutputBgr);

        Assert.True(preferences.UseHikMvs);
        Assert.True(preferences.HikOutputBgr);
        Assert.Equal(4, (int)preferences.HikCaptureBayerMode);
        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("camera-1", TakeImageMode.Measure_Normal, 16));
        Assert.True(native.OpenedUseHikMvs);
        Assert.Equal(4, native.OpenedHikBayerQuality);
        Assert.True(native.OpenedHikOutputBgr);
        preferences.UseHikMvs = false;
        preferences.HikOutputBgr = false;
        preferences.HikCaptureBayerMode = (ColorVision.Engine.Services.Devices.Camera.HikBayerQuality)quality;
        Assert.True(session.IsOpen);
        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("camera-1", TakeImageMode.Measure_Normal, 16));
        Assert.Equal(1, native.Opens);
        Assert.True(session.OpenedUseHikMvs);
        Assert.True(session.OpenedHikOutputBgr);
        Assert.True(native.OpenedHikOutputBgr);
        Assert.Equal(4, session.OpenedHikBayerQuality);
        Assert.Equal(4, native.OpenedHikBayerQuality);

        session.Close(true);
        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("camera-1", TakeImageMode.Measure_Normal, 16));
        Assert.Equal(2, native.Opens);
        Assert.False(native.OpenedUseHikMvs);
        Assert.False(session.OpenedUseHikMvs);
        Assert.False(session.OpenedHikOutputBgr);
        Assert.False(native.OpenedHikOutputBgr);
        Assert.Equal(quality, session.OpenedHikBayerQuality);
        Assert.Equal(quality, native.OpenedHikBayerQuality);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void EmptyIdDiscoversOneCameraAndSavesItForReuse(string? configuredId)
    {
        ConfigCamera config = new() { CameraID = configuredId! };
        var native = new FakeNative { CameraIds = ["camera-1"] };
        int saves = 0;
        using var session = new LocalCameraSession(native, new CameraBackendState(true), config, () => saves++);

        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open(configuredId!, TakeImageMode.Measure_Normal, 16));
        Assert.Equal("camera-1", native.OpenedId);
        Assert.Equal("camera-1", config.CameraID);
        Assert.Equal(1, saves);
        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("", TakeImageMode.Measure_Normal, 16));
        Assert.Equal(1, native.Scans);
        Assert.Equal(1, native.Opens);

        session.Close(true);
        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open(config.CameraID, TakeImageMode.Measure_Normal, 16));
        Assert.Equal(1, native.Scans);
        Assert.Equal(2, native.Opens);
        Assert.Equal(1, saves);
    }

    [Fact]
    public void EmptyIdUsesCameraCodeToChooseAmongMultipleCameras()
    {
        string cameraCode = ColorVision.Common.Utilities.Tool.GetMD5("camera-2").ToLowerInvariant();
        ConfigCamera config = new() { CameraCode = cameraCode };
        var native = new FakeNative { CameraIds = ["camera-1", "camera-2"] };
        using var session = new LocalCameraSession(native, new CameraBackendState(true), config);

        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("", TakeImageMode.Measure_Normal, 16));
        Assert.Equal("camera-2", native.OpenedId);
        Assert.Equal(cameraCode, config.CameraCode);
    }

    [Fact]
    public void MultipleUnboundCamerasRequireAnExplicitSelectionAndAllowRetry()
    {
        ConfigCamera config = new();
        var native = new FakeNative { CameraIds = ["camera-1", "camera-2"] };
        var backend = new CameraBackendState(true);
        int saves = 0;
        using var session = new LocalCameraSession(native, backend, config, () => saves++);

        Assert.Throws<InvalidOperationException>(() => session.Open("", TakeImageMode.Measure_Normal, 16));
        Assert.Equal(0, native.Initializations);
        Assert.Equal(0, native.Opens);
        Assert.False(backend.LocalOwned);
        Assert.Null(config.CameraID);
        Assert.Equal(0, saves);

        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("camera-2", TakeImageMode.Measure_Normal, 16));
        Assert.Equal("camera-2", config.CameraID);
        Assert.Equal(1, native.Scans);
        Assert.Equal(1, saves);
    }

    [Fact]
    public void MissingBoundCameraDoesNotOpenAnotherCamera()
    {
        ConfigCamera config = new() { CameraCode = ColorVision.Common.Utilities.Tool.GetMD5("missing") };
        var native = new FakeNative { CameraIds = ["camera-1"] };
        using var session = new LocalCameraSession(native, new CameraBackendState(true), config);

        Assert.Throws<InvalidOperationException>(() => session.Open("", TakeImageMode.Measure_Normal, 16));
        Assert.Equal(0, native.Opens);
        Assert.Null(config.CameraID);
    }

    [Fact]
    public void ExistingConfiguredIdDoesNotScanOrReplaceTheBinding()
    {
        ConfigCamera config = new() { CameraID = "configured", CameraCode = "existing-code" };
        var native = new FakeNative { CameraIds = ["other"] };
        using var session = new LocalCameraSession(native, new CameraBackendState(true), config);

        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("", TakeImageMode.Measure_Normal, 16));
        Assert.Equal("configured", native.OpenedId);
        Assert.Equal(0, native.Scans);
        Assert.Equal("existing-code", config.CameraCode);
    }

    [Theory]
    [InlineData(CameraModel.HK_USB, CameraMode.LV_MODE)]
    [InlineData(CameraModel.HK_CARD, CameraMode.BV_MODE)]
    public void ChangedCameraTypeRequiresReconnectBeforeUsingTheOpenManager(CameraModel model, CameraMode mode)
    {
        var config = new ConfigCamera { CameraModel = CameraModel.HK_USB, CameraMode = CameraMode.BV_MODE };
        var native = new FakeNative { SwitchResult = cvErrorDefine.CV_ERR_SUCCESS };
        using var session = new LocalCameraSession(native, new CameraBackendState(true), config);
        session.Open("camera-1", TakeImageMode.Measure_Normal, 16);
        config.CameraModel = model;
        config.CameraMode = mode;

        Assert.Throws<InvalidOperationException>(() => session.UseOpened(_ => 42));
        Assert.Throws<InvalidOperationException>(() => session.Open("camera-1", TakeImageMode.Measure_Normal, 16));
        Assert.Throws<InvalidOperationException>(() => session.EnsureMeasurement(autoConnect: true));
        Assert.Throws<InvalidOperationException>(() => session.SwitchMode(TakeImageMode.Live, 8));
        Assert.Equal(1, native.Opens);
        Assert.Equal(0, native.Switches);

        session.Close(unregisterCallback: true);
        session.Open("camera-1", TakeImageMode.Measure_Normal, 16);
        Assert.Equal((model, mode), native.OpenedCameraType);
        Assert.Equal(42, session.UseOpened(_ => 42));
        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.SwitchMode(TakeImageMode.Live, 8));
        Assert.Equal(2, native.Opens);
        Assert.Equal(1, native.Switches);
    }

    [Fact]
    public void FailedNativeOpenRestoresEmptyIdAndDoesNotSaveIt()
    {
        ConfigCamera config = new();
        var native = new FakeNative { CameraIds = ["camera-1"], OpenResult = -1 };
        var backend = new CameraBackendState(true);
        int saves = 0;
        using var session = new LocalCameraSession(native, backend, config, () => saves++);

        Assert.Equal(-1, session.Open("", TakeImageMode.Measure_Normal, 16));
        Assert.Null(config.CameraID);
        Assert.Equal(0, saves);
        Assert.False(backend.LocalOwned);

        native.OpenResult = cvErrorDefine.CV_ERR_SUCCESS;
        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("", TakeImageMode.Measure_Normal, 16));
        Assert.Equal("camera-1", config.CameraID);
        Assert.Equal(1, saves);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingCameraOrFailedDiscoveryDoesNotInitializeOrReserveOwnership(bool discoveryFails)
    {
        var native = new FakeNative { FailDiscovery = discoveryFails };
        var backend = new CameraBackendState(true);
        using var session = new LocalCameraSession(native, backend);

        Assert.Throws<InvalidOperationException>(() => session.Open("", TakeImageMode.Measure_Normal, 16));
        Assert.Equal(0, native.Initializations);
        Assert.Equal(0, native.Opens);
        Assert.False(backend.LocalOwned);
    }

    [Fact]
    public void ServiceOwnerBlocksBeforeAutomaticDiscovery()
    {
        var native = new FakeNative { CameraIds = ["camera-1"] };
        var backend = new CameraBackendState(true);
        backend.ObserveService(ColorVision.Engine.Services.DeviceStatusType.Opened);
        using var session = new LocalCameraSession(native, backend);

        Assert.Throws<InvalidOperationException>(() => session.Open("", TakeImageMode.Measure_Normal, 16));
        Assert.Equal(0, native.Scans);
        Assert.Equal(0, native.Opens);
    }

    [Fact]
    public void DiscoveredIdentityIsCheckedForOwnershipBeforeNativeOpen()
    {
        ConfigCamera config = new();
        var native = new FakeNative { CameraIds = ["camera-1"] };
        var backend = new CameraBackendState(true);
        using var session = new LocalCameraSession(native, backend, config, ensureAvailable: id =>
        {
            if (id == "camera-1") throw new InvalidOperationException("already owned");
        });

        Assert.Throws<InvalidOperationException>(() => session.Open("", TakeImageMode.Measure_Normal, 16));
        Assert.Null(config.CameraID);
        Assert.Equal(0, native.Initializations);
        Assert.False(backend.LocalOwned);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SaveFailureKeepsTheRealOpenedSessionUsable(bool bound)
    {
        ConfigCamera config = new();
        var device = (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));
        device.Config = config;
        if (bound)
        {
            var physical = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
            physical.SysResourceModel = new SysResourceModel { Code = ColorVision.Common.Utilities.Tool.GetMD5("camera-1") };
            physical.Config = new ConfigPhyCamera();
            config.CameraCode = physical.Code;
            device.PhyCamera = physical;
        }
        var native = new FakeNative { CameraIds = ["camera-1"] };
        using var session = new LocalCameraSession(native, new CameraBackendState(true), config,
            () => throw new InvalidOperationException("save failed"), resolveCameraId: id => device.ResolveCameraId(id));

        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("", TakeImageMode.Measure_Normal, 16));
        Assert.True(session.IsOpen);
        Assert.Equal("camera-1", config.CameraID);
        Assert.Equal(new IntPtr(42), session.UseOpened(handle => handle));
        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("", TakeImageMode.Measure_Normal, 16));
        session.EnsureMeasurement(false);
        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.SwitchMode(TakeImageMode.Measure_Normal, 16));
        Assert.Equal(1, native.Scans);
        Assert.Equal(1, native.Opens);
    }

    [Fact]
    public void UnboundSaveFailureRetriesAfterReconnectingAndStopsRetryingAfterSuccess()
    {
        var config = new ConfigCamera();
        var native = new FakeNative { CameraIds = ["camera-1"] };
        int attempts = 0;
        using var session = new LocalCameraSession(native, new CameraBackendState(true), config, () =>
        {
            if (++attempts == 1) throw new InvalidOperationException("temporary save failure");
        });

        session.Open("", TakeImageMode.Measure_Normal, 16);
        session.Close(true);
        session.Open("", TakeImageMode.Measure_Normal, 16);
        Assert.Equal(2, attempts);
        session.Close(true);
        session.Open("", TakeImageMode.Measure_Normal, 16);
        Assert.Equal(2, attempts);
        Assert.Equal(1, native.Scans);
        Assert.Equal("camera-1", config.CameraID);
    }

    [Fact]
    public void DiscoveryIgnoresBlankAndDuplicateIds()
    {
        var native = new FakeNative { CameraIds = [" ", " camera-1 ", "CAMERA-1"] };
        using var session = new LocalCameraSession(native, new CameraBackendState(true));

        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("", TakeImageMode.Measure_Normal, 16));
        Assert.Equal("camera-1", native.OpenedId);
    }

    [Fact]
    public void CameraConfigurationJson_MapsPhysicalCameraSettingsAndRoi()
    {
        PhyCameraCfg config = new()
        {
            Ob = 4,
            ObR = 5,
            ObT = 6,
            ObB = 7,
            TempCtlChecked = true,
            TargetTemp = 8.5f,
            TempSpanTime = 42,
            UsbTraffic = 9.5f,
            Offset = 10,
            Gain = 11,
            PointX = 12,
            PointY = 13,
            Width = 640,
            Height = 480,
            SensorWidth = 9568,
            SensorHeight = 6380
        };

        JObject root = JObject.Parse(LocalCameraSession.BuildCameraConfigurationJson(config));
        JObject cameraCfg = Assert.IsType<JObject>(root["cameraCfg"]);

        Assert.Equal(4, cameraCfg.Value<int>("ob"));
        Assert.Equal(5, cameraCfg.Value<int>("obR"));
        Assert.Equal(6, cameraCfg.Value<int>("obT"));
        Assert.Equal(7, cameraCfg.Value<int>("obB"));
        Assert.True(cameraCfg.Value<bool>("tempCtlChecked"));
        Assert.Equal(8.5f, cameraCfg.Value<float>("targetTemp"));
        Assert.Equal(42, cameraCfg.Value<int>("TempSpanTime"));
        Assert.Equal(9.5f, cameraCfg.Value<float>("usbTraffic"));
        Assert.Equal(10, cameraCfg.Value<int>("offset"));
        Assert.Equal(11, cameraCfg.Value<int>("gain"));
        Assert.Equal(12, cameraCfg.Value<int>("ex"));
        Assert.Equal(13, cameraCfg.Value<int>("ey"));
        Assert.Equal(640, cameraCfg.Value<int>("ew"));
        Assert.Equal(480, cameraCfg.Value<int>("eh"));
        Assert.Equal(14, cameraCfg.Properties().Count());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void PhysicalCameraTemperatureControlDefaultsOffAndPreservesSavedChoice(bool? savedChoice, bool expected)
    {
        Assert.False(new ConfigPhyCamera().CameraCfg.TempCtlChecked);
        var cameraCfg = new JObject();
        if (savedChoice.HasValue) cameraCfg["tempCtlChecked"] = savedChoice.Value;
        var config = new JObject { [nameof(ConfigPhyCamera.CameraCfg)] = cameraCfg }.ToObject<ConfigPhyCamera>()!;
        Assert.Equal(expected, config.CameraCfg.TempCtlChecked);

        var nativeConfig = JObject.Parse(LocalCameraSession.BuildCameraConfigurationJson(config.CameraCfg));
        Assert.Equal(expected, (bool?)nativeConfig["cameraCfg"]?["tempCtlChecked"]);
    }

    [Fact]
    public void CameraConfigurationJson_PreservesZeroRoiForFullFrame()
    {
        PhyCameraCfg config = new()
        {
            PointX = 0,
            PointY = 0,
            Width = 0,
            Height = 0
        };

        JObject root = JObject.Parse(LocalCameraSession.BuildCameraConfigurationJson(config));
        JObject cameraCfg = Assert.IsType<JObject>(root["cameraCfg"]);

        Assert.Equal(0, cameraCfg.Value<int>("ex"));
        Assert.Equal(0, cameraCfg.Value<int>("ey"));
        Assert.Equal(0, cameraCfg.Value<int>("ew"));
        Assert.Equal(0, cameraCfg.Value<int>("eh"));
    }

    [Fact]
    public void FlowFramesStayExclusiveUntilTheirLastLeaseIsReleased()
    {
        using var cache = new RawBufferCacheScope();
        using var session = new LocalCameraSession(new FakeNative(), new CameraBackendState(true));
        session.Open("camera-1", TakeImageMode.Measure_Normal, 16);
        using var resources = new FlowRuntimeResources();
        using var first = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 16, 0, session.RawBufferPool);
        using var second = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 16, 0, session.RawBufferPool);
        resources.Set("first", first);
        resources.Set("second", second);
        using var firstLease = first.Acquire();
        using var secondLease = second.Acquire();
        IntPtr firstPointer = firstLease.RawPointer;
        IntPtr secondPointer = secondLease.RawPointer;
        Assert.NotEqual(firstPointer, secondPointer);
        Marshal.WriteByte(firstPointer, 11);
        Marshal.WriteByte(secondPointer, 22);

        resources.Dispose();
        Assert.Throws<ObjectDisposedException>(() => first.Acquire());
        using var third = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 16, 0, session.RawBufferPool);
        using var thirdLease = third.Acquire();
        Assert.NotEqual(firstPointer, thirdLease.RawPointer);
        Assert.NotEqual(secondPointer, thirdLease.RawPointer);
        Assert.Equal(11, Marshal.ReadByte(firstPointer));
        Assert.Equal(22, Marshal.ReadByte(secondPointer));

        firstLease.Dispose();
        using var next = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 16, 0, session.RawBufferPool);
        using var nextLease = next.Acquire();
        Assert.Equal(firstPointer, nextLease.RawPointer);
        Marshal.WriteByte(nextLease.RawPointer, 33);
        first.Dispose();
        firstLease.Dispose();
        Assert.Equal(33, Marshal.ReadByte(nextLease.RawPointer));
        Assert.Equal(22, Marshal.ReadByte(secondLease.RawPointer));
    }

    [Fact]
    public void ReusingRawMemoryCreatesFreshImageIdentityAndCalibrationState()
    {
        using var cache = new RawBufferCacheScope();
        var timing = new FlowNodeTiming();
        using var activation = timing.Activate();
        using var session = new LocalCameraSession(new FakeNative(), new CameraBackendState(true));
        session.Open("camera-1", TakeImageMode.Measure_Normal, 16);
        using var first = LocalFlowFrame.Allocate(new LocalFrameMetadata
        {
            Width = 2, Height = 1, Channels = 1, SourceBpp = 16,
            PrimaryBufferKind = LocalFrameBufferKind.CvRaw, FlipMode = CVImageFlipMode.Y,
            Exposure = [10], CalibrationTemplate = "previous", IsMirrorReady = true
        }, 4, 8, session.RawBufferPool);
        first.MasterId = 42;
        first.CvRawFilePath = "previous.cvraw";
        first.MarkPrimaryBufferFlipApplied();
        IntPtr pointer;
        using (var lease = first.Acquire()) pointer = lease.RawPointer;
        first.Dispose();

        LocalFrameMetadata metadata = new()
        {
            Width = 2, Height = 1, Channels = 1, SourceBpp = 16,
            PrimaryBufferKind = LocalFrameBufferKind.CvRaw, FlipMode = CVImageFlipMode.Y,
            Exposure = [20], IsMirrorReady = true
        };
        using var next = LocalFlowFrame.Allocate(metadata, 4, 0, session.RawBufferPool);
        using var nextLease = next.Acquire();
        Assert.Equal(pointer, nextLease.RawPointer);
        Assert.NotEqual(first.FrameId, next.FrameId);
        Assert.Same(metadata, next.Metadata);
        Assert.Equal(-1, next.MasterId);
        Assert.Empty(next.CvRawFilePath);
        Assert.Null(next.ColorCalibration);
        Assert.False(next.IsRawFlipApplied);
        Assert.False(next.HasCie);
        Assert.Equal(IntPtr.Zero, nextLease.CiePointer);
        Assert.Equal(new[] { "AllocateRawBuffer", "ReuseRawBuffer" }, timing.Finish().Stages.Select(stage => stage.Name));
    }

    [Fact]
    public void SizeChangesPreserveTheNewBufferWhenAnOlderSizeReturnsLate()
    {
        using var cache = new RawBufferCacheScope();
        using var session = new LocalCameraSession(new FakeNative(), new CameraBackendState(true));
        session.Open("camera-1", TakeImageMode.Measure_Normal, 16);
        using var old = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 16, 0, session.RawBufferPool);
        using var oldLease = old.Acquire();
        Marshal.WriteByte(oldLease.RawPointer, 15, 17);
        IntPtr currentPointer;
        using (var current = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 64, 0, session.RawBufferPool))
        using (var currentLease = current.Acquire())
        {
            currentPointer = currentLease.RawPointer;
            Assert.NotEqual(oldLease.RawPointer, currentPointer);
            Marshal.WriteByte(currentPointer, 63, 29);
            Assert.Equal(17, Marshal.ReadByte(oldLease.RawPointer, 15));
        }
        old.Dispose();
        oldLease.Dispose();

        using var next = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 64, 0, session.RawBufferPool);
        using var nextLease = next.Acquire();
        Assert.Equal(currentPointer, nextLease.RawPointer);
        Assert.Equal(64, nextLease.RawLength);
        Assert.Equal(29, Marshal.ReadByte(nextLease.RawPointer, 63));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosingOrDisposingTheCameraRetiresItsPoolButKeepsOutstandingImagesValid(bool dispose)
    {
        using var cache = new RawBufferCacheScope();
        using var session = new LocalCameraSession(new FakeNative(), new CameraBackendState(true));
        session.Open("camera-1", TakeImageMode.Measure_Normal, 16);
        var oldPool = session.RawBufferPool;
        using var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 16, 0, oldPool);
        using var lease = frame.Acquire();
        Marshal.WriteByte(lease.RawPointer, 37);
        using (var idle = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 16, 0, oldPool)) { }

        if (dispose) session.Dispose();
        else session.Close(true);
        Assert.Throws<ObjectDisposedException>(() => oldPool.Rent(16));
        Assert.Equal(37, Marshal.ReadByte(lease.RawPointer));
        if (!dispose)
        {
            session.Open("camera-2", TakeImageMode.Measure_Normal, 16);
            Assert.NotSame(oldPool, session.RawBufferPool);
            using var next = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 16, 0, session.RawBufferPool);
            using var nextLease = next.Acquire();
            Assert.NotEqual(lease.RawPointer, nextLease.RawPointer);
            Marshal.WriteByte(nextLease.RawPointer, 41);
            frame.Dispose();
            lease.Dispose();
            Assert.Equal(41, Marshal.ReadByte(nextLease.RawPointer));
            Assert.Throws<ObjectDisposedException>(() => oldPool.Rent(16));
        }
    }

    [Fact]
    public void FailedCloseKeepsTheExistingPoolUsableUntilTheCameraActuallyCloses()
    {
        using var cache = new RawBufferCacheScope();
        var native = new FakeNative { IgnoreClose = true };
        using var session = new LocalCameraSession(native, new CameraBackendState(true));
        session.Open("camera-1", TakeImageMode.Measure_Normal, 16);
        var pool = session.RawBufferPool;
        IntPtr pointer;
        using (var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 16, 0, pool))
        using (var lease = frame.Acquire()) pointer = lease.RawPointer;
        Assert.Throws<InvalidOperationException>(() => session.Close(true));
        Assert.Same(pool, session.RawBufferPool);
        using (var next = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 16, 0, pool))
        using (var lease = next.Acquire()) Assert.Equal(pointer, lease.RawPointer);

        native.IgnoreClose = false;
        session.Close(true);
        Assert.Throws<ObjectDisposedException>(() => pool.Rent(16));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FailedStartupCleanupKeepsTheClosedCameraAvailableForCleanupRetry(bool switchingFromVideo, bool duringPreparation)
    {
        var native = new FakeNative();
        var backend = new CameraBackendState(true);
        var config = new ConfigCamera { CameraID = "camera-1", CameraMode = CameraMode.CV_MODE, ImageBpp = ImageBpp.bpp16 };
        using var session = new LocalCameraSession(native, backend, config);
        if (switchingFromVideo) session.Open(config.CameraID, TakeImageMode.Live, 8);

        var failure = new InvalidOperationException("simulated startup failure");
        var cleanup = new InvalidOperationException("simulated filter wheel release failure");
        var combined = new LocalCameraStartupCleanupException(failure, cleanup);
        if (duringPreparation) native.OnPrepareMeasurement = () =>
        {
            if (!session.IsOpen) throw combined;
        };
        else native.OnOpen = () => throw combined;

        void Start()
        {
            if (switchingFromVideo) session.SwitchMode(TakeImageMode.Measure_Normal, 16);
            else session.EnsureMeasurement(autoConnect: true);
        }

        Assert.Same(combined, Assert.Throws<LocalCameraStartupCleanupException>(Start));
        Assert.False(session.IsOpen);
        Assert.True(backend.LocalOwned);
        Assert.Equal(DeviceStatusType.Unknown, backend.Status);
        var panel = CameraPanelState.Create(backend, previewing: false, operating: false);
        Assert.True(panel.Connected);
        Assert.False(panel.CanCapture);

        native.OnPrepareMeasurement = null;
        native.OnOpen = null;
        int attemptedOpens = native.Opens;
        Assert.Throws<InvalidOperationException>(() => session.EnsureMeasurement(autoConnect: true));
        Assert.Equal(attemptedOpens, native.Opens);

        int attemptedCloses = native.Closes;
        session.Close(unregisterCallback: true);
        Assert.Equal(attemptedCloses + 1, native.Closes);
        Assert.False(backend.LocalOwned);
        session.EnsureMeasurement(autoConnect: true);
        Assert.True(session.IsOpen);
        Assert.Equal(TakeImageMode.Measure_Normal, session.OpenedMode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedFilterWheelReleaseKeepsTheClosedCameraAvailableForCleanupRetry(bool previewing)
    {
        var failure = new InvalidOperationException("simulated filter wheel release failure");
        var native = new FakeNative { CloseError = failure, DisconnectBeforeCloseError = true, SwitchResult = cvErrorDefine.CV_ERR_SUCCESS };
        var backend = new CameraBackendState(true);
        using var session = new LocalCameraSession(native, backend, new ConfigCamera { CameraMode = CameraMode.CV_MODE });
        session.Open("camera-1", TakeImageMode.Measure_Normal, 16);
        int previewStops = 0;
        Action owner = () => previewStops++;
        if (previewing)
        {
            session.SwitchMode(TakeImageMode.Live, 8);
            session.RegisterPreview(_ => cvErrorDefine.CV_ERR_SUCCESS, owner);
        }

        void Close()
        {
            if (previewing) session.StopPreview(owner, closeCamera: true);
            else session.Close(unregisterCallback: true);
        }

        try { Assert.Same(failure, Assert.Throws<InvalidOperationException>(Close)); }
        finally { native.CloseError = null; }
        Assert.False(session.IsOpen);
        Assert.True(backend.LocalOwned, "The filter wheel is still owned after the camera disconnects.");
        Assert.Equal(DeviceStatusType.Unknown, backend.Status);
        var panel = CameraPanelState.Create(backend, previewing: false, operating: false);
        Assert.True(panel.Connected);
        Assert.False(panel.Busy);
        Assert.False(panel.CanPreview);
        Assert.False(panel.CanCapture);
        Assert.Throws<InvalidOperationException>(() => session.Open("camera-1", TakeImageMode.Measure_Normal, 16));
        Assert.Equal(1, native.Opens);

        Close();
        Assert.Equal(2, native.Closes);
        Assert.Equal(previewing ? 1 : 0, previewStops);
        Assert.False(backend.LocalOwned);
        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("camera-1", TakeImageMode.Measure_Normal, 16));
    }

    [Fact]
    public void DisposeReleasesTheManagerWhenNativeCloseReportsAnError()
    {
        var error = new InvalidOperationException("close SDK error");
        var native = new FakeNative { CloseError = error };
        var session = new LocalCameraSession(native, new CameraBackendState(true));
        session.Open("camera-1", TakeImageMode.Measure_Normal, 16);

        Assert.Same(error, Assert.Throws<InvalidOperationException>(session.Dispose));
        Assert.Equal(1, native.Releases);
        Assert.Equal(IntPtr.Zero, session.Handle);
        session.Dispose();
        Assert.Equal(1, native.Releases);
    }

    private sealed class RawBufferCacheScope : IDisposable
    {
        private readonly bool previous = LocalCameraRawBufferPool.IsCacheEnabled;
        public RawBufferCacheScope() => LocalCameraRawBufferPool.IsCacheEnabled = true;
        public void Dispose() => LocalCameraRawBufferPool.IsCacheEnabled = previous;
    }

    internal sealed class FakeNative : ILocalCameraNative
    {
        public IReadOnlyList<string> CameraIds { get; init; } = [];
        public bool FailDiscovery { get; init; }
        public bool IgnoreClose { get; set; }
        public bool DisconnectBeforeCloseError { get; init; }
        public Exception? CloseError { get; set; }
        public Exception? DetachError { get; set; }
        public LocalCalibrationRoi OpenedCalibrationRoi { get; set; }
        public CameraSensorRoi SensorRoi { get; set; }
        public readonly List<CameraSensorRoi> RoiWrites = [];
        public Action<CameraSensorRoi>? OnSetCameraRoi;
        public int Releases;
        public int Scans, Initializations, Opens, Closes, Switches;
        public int MeasurementPreparations;
        public (string Port, uint BaudRate)? PreparedSerialWheel { get; init; }
        public Action? OnPrepareMeasurement;
        public int SwitchResult = cvErrorDefine.CV_ERR_CAM_TYPE_NOT;
        public Action? OnSwitch;
        public readonly List<string> Events = [];
        public TakeImageMode LastMode;
        public int LastBpp;
        public int OpenResult = cvErrorDefine.CV_ERR_SUCCESS;
        public Action? OnOpen;
        public string? OpenedId;
        public (CameraModel Model, CameraMode Mode) OpenedCameraType;
        private bool opened;

        public IReadOnlyList<string> GetCameraIds()
        {
            Scans++;
            if (FailDiscovery) throw new InvalidOperationException("scan failed");
            return CameraIds;
        }
        public IntPtr Initialize() { Initializations++; return new IntPtr(42); }
        public bool IsOpen(IntPtr handle) => opened;
        public CameraSensorRoi ReadCameraRoi(IntPtr handle) => SensorRoi;
        public void SetCameraRoi(IntPtr handle, CameraSensorRoi roi)
        {
            RoiWrites.Add(roi);
            SensorRoi = roi;
            OnSetCameraRoi?.Invoke(roi);
        }
        public void PrepareMeasurement(IntPtr handle) { MeasurementPreparations++; OnPrepareMeasurement?.Invoke(); }
        public int SwitchMode(IntPtr handle, TakeImageMode mode, int bpp)
        {
            Switches++;
            Events.Add("switch");
            OnSwitch?.Invoke();
            if (SwitchResult == cvErrorDefine.CV_ERR_SUCCESS) { LastMode = mode; LastBpp = bpp; }
            return SwitchResult;
        }
        public bool OpenedUseHikMvs;
        public int OpenedHikBayerQuality;
        public bool OpenedHikOutputBgr;
        public int Open(IntPtr handle, string cameraId, (CameraModel Model, CameraMode Mode) cameraType, TakeImageMode mode, int bpp,
            bool useHikMvs, int hikBayerQuality, bool hikOutputBgr, HikIpChange? approvedIp = null)
        {
            Opens++;
            OnOpen?.Invoke();
            OpenedCameraType = cameraType;
            LastMode = mode;
            LastBpp = bpp;
            OpenedId = cameraId;
            OpenedUseHikMvs = useHikMvs;
            OpenedHikBayerQuality = hikBayerQuality;
            OpenedHikOutputBgr = hikOutputBgr;
            opened = OpenResult == cvErrorDefine.CV_ERR_SUCCESS;
            return OpenResult;
        }
        public void Close(IntPtr handle)
        {
            Closes++;
            if (CloseError != null)
            {
                if (DisconnectBeforeCloseError) opened = false;
                throw CloseError;
            }
            if (!IgnoreClose) opened = false;
        }
        public void DetachCallback(IntPtr handle)
        {
            Events.Add("detach");
            if (DetachError != null) throw DetachError;
        }
        public void Release(IntPtr handle) { Releases++; }
    }
}
