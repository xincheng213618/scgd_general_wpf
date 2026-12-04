using ColorVision.Engine;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Services.PhyCameras.Group;
using cvColorVision;
using System.Runtime.CompilerServices;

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
        PhyCamera camera = CreateCamera(code, configuredRoot);
        camera.Config.FileServerCfg.Endpoint = endpoint;

        Assert.Equal(expected, CalibrationFilePaths.GetDefaultImportDirectory(camera));
        Assert.Equal(configuredRoot, camera.Config.FileServerCfg.FileBasePath);
    }

    [Theory]
    [InlineData("legacy.dat", @"D:\CVTest\CAMERA-01\cfg\legacy.dat")]
    [InlineData(@"D:\CVCalibration\CAMERA-01\new.dat", @"D:\CVCalibration\CAMERA-01\new.dat")]
    public void ResolvesOldAndNewResourcesOnTheSameCamera(string storedPath, string expected)
    {
        PhyCamera camera = CreateCamera("CAMERA-01", @"D:\CVTest");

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

    private static PhyCamera CreateCamera(string code, string configuredRoot)
    {
        var camera = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
        camera.SysResourceModel = new SysResourceModel { Code = code };
        camera.Config = new ConfigPhyCamera();
        camera.Config.FileServerCfg.FileBasePath = configuredRoot;
        return camera;
    }
}
