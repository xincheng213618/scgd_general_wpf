using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using ColorVision.Engine.Services.Types;
using ColorVision.Engine.Services.PhyCameras.Group;
using cvColorVision;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class CalibrationFilePathsTests
{
    [Theory]
    [InlineData("CAMERA-01", @"D:\CVTest", "127.0.0.1", @"D:\CVCalibration\CAMERA-01")]
    [InlineData("CAMERA-02", @"d:\cvtest\", "127.0.0.1", @"D:\CVCalibration\CAMERA-02")]
    [InlineData("CAMERA-01", @"E:\SiteCalibration", "127.0.0.1", null)]
    [InlineData("CAMERA-01", @"D:\CVTest", "192.0.2.4", null)]
    public void OnlyDefaultLocalImportsUseTheNewCameraDirectory(string code, string configuredRoot, string endpoint, string? expected)
    {
        using var workspace = new CalibrationTestWorkspace();
        PhyCamera camera = workspace.CreateCamera(code, configuredRoot);
        camera.Config.FileServerCfg.Endpoint = endpoint;

        Assert.Equal(expected, CalibrationFilePaths.GetDefaultImportDirectory(camera));
        Assert.Equal(configuredRoot, camera.Config.FileServerCfg.FileBasePath);
    }

    [Theory]
    [InlineData("legacy.dat", @"D:\CVTest\CAMERA-01\cfg\legacy.dat")]
    [InlineData(@"D:\CVCalibration\CAMERA-01\new.dat", @"D:\CVCalibration\CAMERA-01\new.dat")]
    public void ResolvesOldAndNewResourcesOnTheSameCamera(string storedPath, string expected)
    {
        using var workspace = new CalibrationTestWorkspace();
        PhyCamera camera = workspace.CreateCamera("CAMERA-01", @"D:\CVTest");

        Assert.True(CalibrationFilePaths.TryResolve(camera, storedPath, out string actual));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ReimportMatchesAnExistingAbsolutePathAmongSameTitleResources()
    {
        ZipCalibrationItem first = new() { Title = "map", FileName = "first.dat", CalibrationType = CalibrationType.Uniformity };
        ZipCalibrationItem second = new() { Title = "map", FileName = "second.dat", CalibrationType = CalibrationType.Uniformity };
        CalibrationPackageManifest manifest = new([first, second]);
        SysResourceModel oldResource = new() { Value = "first.dat" };
        SysResourceModel importedResource = new() { Value = @"D:\CVCalibration\CAMERA-01\second.dat" };

        Assert.Same(oldResource, manifest.FindExistingResource(first, [oldResource, importedResource], first.FileName));
        Assert.Same(importedResource, manifest.FindExistingResource(second, [oldResource, importedResource], second.FileName));
    }
}

internal sealed class CalibrationTestWorkspace : IDisposable
{
    private readonly SysResourceDao previousDao = SysResourceDao.Instance;
    private readonly PhyLicenseDao previousLicenses = PhyLicenseDao.Instance;
    private readonly List<CalibrationResource> previousResources = CalibrationResource.CalibrationResources;

    internal string Root { get; } = Directory.CreateTempSubdirectory("cv-calibration-").FullName;

    internal CalibrationTestWorkspace()
    {
        var store = new LocalTemplateStore(Path.Combine(Root, "resources.db"));
        SysResourceDao.Instance = new SysResourceDao(store, () => false);
        PhyLicenseDao.Instance = new PhyLicenseDao(store, () => false);
        CalibrationResource.CalibrationResources = [];
    }

    internal PhyCamera CreateCamera(string code, string? configuredRoot = null) => WpfTestHost.Invoke(() =>
    {
        var row = new SysResourceModel { Name = code, Code = code, Type = (int)ServiceTypes.PhyCamera };
        Assert.Equal(1, SysResourceDao.Instance.Save(row));
        Assert.True(SysResourceDao.IsLocalId(row.Id));
        var camera = new PhyCamera(row);
        camera.Config.FileServerCfg.FileBasePath = configuredRoot ?? Root;
        return camera;
    });

    public void Dispose()
    {
        SysResourceDao.Instance = previousDao;
        PhyLicenseDao.Instance = previousLicenses;
        CalibrationResource.CalibrationResources = previousResources;
        Directory.Delete(Root, recursive: true);
    }
}
