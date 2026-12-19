using ColorVision.Engine;
using ColorVision.Database;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Services.Devices.Calibration;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using ColorVision.Engine.Services.Types;
using cvColorVision;
using Newtonsoft.Json;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class PhyCameraLicenseImportPolicyTests : IDisposable
{
    private readonly string _tempDirectory = Directory.CreateTempSubdirectory("ColorVision-PhysicalCamera-").FullName;

    [Theory]
    [InlineData(false, "scanned-id")]
    [InlineData(true, "scanned-id")]
    [InlineData(false, "")]
    [InlineData(true, "")]
    public void FirstPhysicalCameraBindsPreinstalledDevicesWithOrWithoutLicense(bool hasLicense, string cameraId)
    {
        var store = new LocalTemplateStore(Path.Combine(_tempDirectory, "bindings.db"));
        var resources = new SysResourceDao(store, () => false);
        var physical = new SysResourceModel { Code = "CAMERA-01", Type = (int)ServiceTypes.PhyCamera };
        resources.Save(physical);
        if (hasLicense)
        {
            new PhyLicenseDao(store, () => false).Save(new LicenseModel { MacAddress = physical.Code, LicenseValue = "not-needed-for-binding" });
        }
        var physicalConfig = new ConfigPhyCamera { Code = physical.Code, CameraID = cameraId, CameraModel = CameraModel.HK_USB };
        var camera = new BindingDevice(ServiceTypes.Camera, new ConfigCamera());
        var algorithm = new BindingDevice(ServiceTypes.Algorithm, new ConfigAlgorithm());
        var calibration = new BindingDevice(ServiceTypes.Calibration, new ConfigCalibration());
        BindingDevice[] devices = [camera, algorithm, calibration];
        foreach (var device in devices)
        {
            // Database initialization creates these devices before any physical camera exists.
            resources.Save(device.SysResourceModel);
            device.Persist = row => Assert.Equal(1, resources.Save(row));
        }

        PhysicalCameraInitialBinding.BindDevices(true, 1, physical, physicalConfig, devices);

        var reopened = new SysResourceDao(new LocalTemplateStore(store.DatabasePath), () => false);
        foreach (var device in devices)
        {
            Assert.Equal(1, device.SaveCount);
            var saved = JsonConvert.DeserializeObject<DeviceServiceConfig>(reopened.GetById(device.SysResourceModel.Id)!.Value!)!;
            Assert.Equal("CAMERA-01", saved.SN);
        }
        var savedCamera = JsonConvert.DeserializeObject<ConfigCamera>(reopened.GetById(camera.SysResourceModel.Id)!.Value!)!;
        Assert.Equal("CAMERA-01", savedCamera.CameraCode);
        Assert.Equal(CameraModel.HK_USB, savedCamera.CameraModel);
        Assert.Equal(cameraId, savedCamera.CameraID);
        Assert.Equal("CAMERA-01", JsonConvert.DeserializeObject<ConfigCalibration>(reopened.GetById(calibration.SysResourceModel.Id)!.Value!)!.CameraCode);

        PhysicalCameraInitialBinding.BindDevices(true, 1, physical, physicalConfig, devices);
        Assert.All(devices, device => Assert.Equal(1, device.SaveCount));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public void ExistingOrAdditionalPhysicalCameraDoesNotRebindDevices(bool requiresCreation, int cameraCount)
    {
        var device = new BindingDevice(ServiceTypes.Algorithm, new ConfigAlgorithm());
        PhysicalCameraInitialBinding.BindDevices(requiresCreation, cameraCount,
            new SysResourceModel { Id = 1, Code = "CAMERA-01" }, new ConfigPhyCamera(), [device]);
        Assert.Null(device.Config.SN);
        Assert.Equal(0, device.SaveCount);
    }

    private sealed class BindingDevice : DeviceService
    {
        internal DeviceServiceConfig Config { get; }
        internal int SaveCount { get; private set; }
        internal Action<SysResourceModel>? Persist { get; set; }

        internal BindingDevice(ServiceTypes type, DeviceServiceConfig config)
        {
            Config = config;
            SysResourceModel = new SysResourceModel { Id = 0, Code = $"DEV.{type}.Default", Type = (int)type, Pid = 1 };
        }

        public override object GetConfig() => Config;
        public override void Save()
        {
            SysResourceModel.Value = JsonConvert.SerializeObject(Config);
            Persist?.Invoke(SysResourceModel);
            SaveCount++;
        }
        public override ColorVision.UI.CopilotBusinessContextBundle CaptureCopilotContext() => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../other-camera")]
    [InlineData("D:\\other-camera")]
    public void CameraCodeMustBeASingleDirectoryName(string cameraCode)
    {
        Assert.Throws<ArgumentException>(() => PhyCameraManager.EnsurePhysicalCameraDirectory(_tempDirectory, cameraCode));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_tempDirectory));
    }

    [Fact]
    public void RepeatedLicenseInOneImportReusesExistingModelIgnoringCase()
    {
        LicenseModel existing = new() { MacAddress = "CAMERA-01" };
        List<LicenseModel> licenses = [existing];

        LicenseModel match = PhyCameraManager.GetOrCreateLicenseModel("camera-01", licenses);

        Assert.Same(existing, match);
        Assert.Single(licenses);
    }

    public void Dispose()
    {
        string fullPath = Path.GetFullPath(_tempDirectory);
        if (!string.Equals(Path.GetDirectoryName(fullPath), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(fullPath).StartsWith("ColorVision-PhysicalCamera-", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Refusing to remove a directory outside the test workspace.");
        }
        Directory.Delete(fullPath, true);
    }
}
