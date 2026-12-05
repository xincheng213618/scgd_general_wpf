using ColorVision.Engine;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Services.PhyCameras.Group;
using ColorVision.Engine.Services.Types;
using cvColorVision;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;

namespace ColorVision.UI.Tests;

public sealed class CalibrationExportArchiveTests : IDisposable
{
    private readonly string _tempDirectory = Directory.CreateTempSubdirectory("ColorVision-CalibrationExport-").FullName;

    [Fact]
    public void SuccessfulExportReplacesDestinationAndReportsEveryEntry()
    {
        string sourcePath = Path.Combine(_tempDirectory, "source.dat");
        File.WriteAllText(sourcePath, "calibration-data");
        string destinationPath = Path.Combine(_tempDirectory, "camera.zip");
        File.WriteAllText(destinationPath, "old-export");
        List<CalibrationExportProgress> progress = new();
        CalibrationExportPlan plan = new(
            [new CalibrationExportFile(sourcePath, "Calibration/Uniformity/source.dat")],
            [new CalibrationExportText("Camera.cfg", "camera-config")]);

        CalibrationExportArchive.CreateOrReplace(destinationPath, plan, new InlineProgress<CalibrationExportProgress>(progress.Add));

        using ZipArchive archive = ZipFile.OpenRead(destinationPath);
        Assert.Equal(2, archive.Entries.Count);
        Assert.Equal("calibration-data", ReadEntry(archive, "Calibration/Uniformity/source.dat"));
        Assert.Equal("camera-config", ReadEntry(archive, "Camera.cfg"));
        Assert.NotEmpty(progress);
        Assert.Equal(0, progress.First().Percent);
        Assert.Equal(100, progress.Last().Percent);
        Assert.Empty(Directory.GetFiles(_tempDirectory, ".camera.zip.*.tmp"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void MissingRegisteredCalibrationDoesNotPublishAnArchive(bool existingDestination, bool managedGroupResource)
    {
        var camera = CreateCamera();
        string fileName = "missing-calibration.dat";
        string sourcePath = managedGroupResource
            ? Path.Combine(_tempDirectory, "managed", fileName)
            : Path.Combine(_tempDirectory, camera.Code, "cfg", fileName);
        var resource = CreateCalibrationResource(70, "Missing calibration", managedGroupResource ? sourcePath : fileName);
        camera.VisualChildren = managedGroupResource ? [CreateGroup("Managed", resource)] : [resource];
        string destinationPath = Path.Combine(_tempDirectory, "camera.zip");
        byte[] existingExport = [1, 2, 3, 4, 5];
        if (existingDestination)
            File.WriteAllBytes(destinationPath, existingExport);

        FileNotFoundException exception = Assert.Throws<FileNotFoundException>(() =>
            CalibrationExportArchive.CreateOrReplace(destinationPath, CalibrationArchivePlanBuilder.Create(camera)));

        Assert.Equal(sourcePath, exception.FileName);
        Assert.Contains(sourcePath, exception.Message);
        Assert.Contains($"Calibration/LumFourColor/{fileName}", exception.Message);
        if (existingDestination)
            Assert.Equal(existingExport, File.ReadAllBytes(destinationPath));
        else
            Assert.False(File.Exists(destinationPath));
        Assert.Empty(Directory.GetFiles(_tempDirectory, ".camera.zip.*.tmp"));
    }

    [Fact]
    public void CalibrationRemovedAfterPlanningPreservesExistingArchive()
    {
        var camera = CreateCamera();
        string sourcePath = Path.Combine(_tempDirectory, "managed-calibration.dat");
        camera.VisualChildren = [CreateCalibrationResource(70, "Four Color", sourcePath)];
        File.WriteAllText(sourcePath, "coefficients");
        string destinationPath = Path.Combine(_tempDirectory, "camera.zip");
        using (ZipArchive existingArchive = ZipFile.Open(destinationPath, ZipArchiveMode.Create))
            existingArchive.CreateEntry("Camera.cfg");
        byte[] existingExport = File.ReadAllBytes(destinationPath);
        CalibrationExportPlan plan = CalibrationArchivePlanBuilder.Create(camera);

        File.Delete(sourcePath);

        FileNotFoundException exception = Assert.Throws<FileNotFoundException>(() =>
            CalibrationExportArchive.CreateOrReplace(destinationPath, plan));
        Assert.Equal(sourcePath, exception.FileName);
        Assert.Equal(existingExport, File.ReadAllBytes(destinationPath));
        Assert.Empty(Directory.GetFiles(_tempDirectory, ".camera.zip.*.tmp"));
    }

    [Fact]
    public void GroupOnlyCalibrationIsExportedAndUnconfiguredSlotsStayEmpty()
    {
        var camera = CreateCamera();
        string sourcePath = Path.Combine(_tempDirectory, "group-calibration.dat");
        File.WriteAllText(sourcePath, "coefficients");
        var resource = CreateCalibrationResource(70, "Four Color", sourcePath);
        GroupResource emptyGroup = CreateGroup("Empty");
        GroupResource configuredGroup = CreateGroup("Configured", resource);
        configuredGroup.Config.Gain = 7;
        camera.VisualChildren = [configuredGroup, emptyGroup];
        string destinationPath = Path.Combine(_tempDirectory, "camera.zip");

        CalibrationExportArchive.CreateOrReplace(destinationPath, CalibrationArchivePlanBuilder.Create(camera));

        using ZipArchive archive = ZipFile.OpenRead(destinationPath);
        Assert.Equal("coefficients", ReadEntry(archive, "Calibration/LumFourColor/group-calibration.dat"));
        var index = JsonConvert.DeserializeObject<Dictionary<string, List<ZipCalibrationItem>>>(ReadEntry(archive, "Calibration.cfg"))!;
        string groupText = ReadEntry(archive, "Calibration/Configured.cfg");
        Assert.Null(JObject.Parse(groupText)[nameof(ConfigGroup.Gain)]);
        var groupManifest = JsonConvert.DeserializeObject<ZipCalibrationGroup>(groupText)!;
        Assert.Equal(7, groupManifest.Config!.Gain);
        var configured = Assert.Single(groupManifest.List);
        var item = Assert.Single(index["Calibration"]);
        Assert.Same(item, new CalibrationPackageManifest(index["Calibration"]).ResolveGroupItem(configured));
        Assert.Empty(JsonConvert.DeserializeObject<ZipCalibrationGroup>(ReadEntry(archive, "Calibration/Empty.cfg"))!.List);
        Assert.Null(archive.GetEntry($"{camera.Code}.lic"));
    }

    [Fact]
    public void RegisteredRelativeCalibrationWithoutLegacyRootIdentifiesTheResource()
    {
        var camera = CreateCamera();
        camera.Config.FileServerCfg.FileBasePath = string.Empty;
        camera.VisualChildren = [CreateCalibrationResource(70, "Four Color", "relative.dat")];
        string destinationPath = Path.Combine(_tempDirectory, "camera.zip");

        InvalidDataException exception = Assert.Throws<InvalidDataException>(() =>
            CalibrationExportArchive.CreateOrReplace(destinationPath, CalibrationArchivePlanBuilder.Create(camera)));

        Assert.Contains("Four Color", exception.Message);
        Assert.Contains("relative.dat", exception.Message);
        Assert.False(File.Exists(destinationPath));
    }

    [Fact]
    public void RetiredPackageCannotBeExtractedOrOverwritten()
    {
        string archivePath = Path.Combine(_tempDirectory, "original.cvcal");
        using (ZipArchive archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            archive.CreateEntry("Camera.cfg");
        }
        byte[] original = File.ReadAllBytes(archivePath);
        string extractionPath = Path.Combine(_tempDirectory, "extracted");

        Assert.Throws<InvalidDataException>(() => CalibrationExportArchive.ExtractToDirectory(archivePath, extractionPath));
        Assert.False(Directory.Exists(extractionPath));
        Assert.Throws<InvalidDataException>(() => CalibrationExportArchive.CreateOrReplace(archivePath, new CalibrationExportPlan([], [])));
        Assert.Equal(original, File.ReadAllBytes(archivePath));
    }

    [Fact]
    public void ExportedZipExtractsConfigurationFilesAndReportsProgress()
    {
        string archivePath = Path.Combine(_tempDirectory, "camera.ZIP");
        string extractionPath = Path.Combine(_tempDirectory, "extracted");
        List<CalibrationExportProgress> progress = new();
        CalibrationExportPlan plan = new(
            [],
            [
                new CalibrationExportText("Camera.cfg", "camera-config"),
                new CalibrationExportText("Calibration/group.cfg", "group-config")
            ]);

        CalibrationExportArchive.CreateOrReplace(archivePath, plan);
        CalibrationExportArchive.ExtractToDirectory(
            archivePath,
            extractionPath,
            new InlineProgress<CalibrationExportProgress>(progress.Add));

        Assert.Equal("camera-config", File.ReadAllText(Path.Combine(extractionPath, "Camera.cfg")));
        Assert.Equal("group-config", File.ReadAllText(Path.Combine(extractionPath, "Calibration", "group.cfg")));
        Assert.Equal(0, progress.First().Percent);
        Assert.Equal(100, progress.Last().Percent);
    }

    [Fact]
    public void SameTitleResourcesKeepBothFilesAndTheirGroupReferences()
    {
        const string sharedTitle = "four-color.dat";
        const string revisedFileName = "four-color_20250715171119.dat";
        var camera = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
        camera.SysResourceModel = new SysResourceModel { Code = "TEST-CAMERA" };
        camera.Config = new ConfigPhyCamera();
        camera.Config.FileServerCfg.FileBasePath = _tempDirectory;

        var original = CreateCalibrationResource(70, sharedTitle, sharedTitle);
        var revised = CreateCalibrationResource(90, sharedTitle, revisedFileName);
        camera.VisualChildren = [original, revised, CreateGroup("Original", original), CreateGroup("F8", revised)];

        string cameraDirectory = Path.Combine(_tempDirectory, camera.Code, "cfg");
        Directory.CreateDirectory(cameraDirectory);
        File.WriteAllText(Path.Combine(cameraDirectory, sharedTitle), "original coefficients");
        File.WriteAllText(Path.Combine(cameraDirectory, revisedFileName), "revised coefficients");
        string archivePath = Path.Combine(_tempDirectory, "same-title.zip");

        CalibrationExportArchive.CreateOrReplace(archivePath, CalibrationArchivePlanBuilder.Create(camera));

        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        Assert.Equal("original coefficients", ReadEntry(archive, $"Calibration/LumFourColor/{sharedTitle}"));
        Assert.Equal("revised coefficients", ReadEntry(archive, $"Calibration/LumFourColor/{revisedFileName}"));
        var index = JsonConvert.DeserializeObject<Dictionary<string, List<ZipCalibrationItem>>>(ReadEntry(archive, "Calibration.cfg"))!;
        CalibrationPackageManifest manifest = new(index.Values.SelectMany(items => items));
        var originalRef = Assert.Single(JsonConvert.DeserializeObject<ZipCalibrationGroup>(ReadEntry(archive, "Calibration/Original.cfg"))!.List);
        var revisedRef = Assert.Single(JsonConvert.DeserializeObject<ZipCalibrationGroup>(ReadEntry(archive, "Calibration/F8.cfg"))!.List);
        Assert.Equal(2, manifest.Items.Count);
        Assert.Equal(sharedTitle, manifest.ResolveGroupItem(originalRef)!.FileName);
        Assert.Equal(revisedFileName, manifest.ResolveGroupItem(revisedRef)!.FileName);
        Assert.Null(manifest.ResolveGroupItem(new ZipCalibrationItem { Title = sharedTitle, CalibrationType = CalibrationType.LumFourColor }));
        Assert.Same(revised.SysResourceModel, manifest.FindExistingResource(revisedRef, [original.SysResourceModel, revised.SysResourceModel], revisedFileName));
        Assert.Null(manifest.FindExistingResource(revisedRef, [original.SysResourceModel], revisedFileName));
    }

    [Fact]
    public void SameBasenameInTwoRootsKeepsBothFilesAndReusesEntriesForAliases()
    {
        const string fileName = "four-color.dat";
        const string title = "Four Color";
        var camera = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
        camera.SysResourceModel = new SysResourceModel { Code = "TEST-CAMERA" };
        camera.Config = new ConfigPhyCamera();
        camera.Config.FileServerCfg.FileBasePath = _tempDirectory;
        string legacyDirectory = Path.Combine(_tempDirectory, camera.Code, "cfg");
        string managedDirectory = Path.Combine(_tempDirectory, "managed", camera.Code, "cfg");
        Directory.CreateDirectory(legacyDirectory);
        Directory.CreateDirectory(managedDirectory);
        string legacyPath = Path.Combine(legacyDirectory, fileName);
        string managedPath = Path.Combine(managedDirectory, fileName);
        File.WriteAllText(legacyPath, "legacy coefficients");
        File.WriteAllText(managedPath, "managed coefficients");

        var legacy = CreateCalibrationResource(70, title, fileName);
        var managed = CreateCalibrationResource(80, title, managedPath);
        var legacyAlias = CreateCalibrationResource(90, title, legacyPath);
        var managedAlias = CreateCalibrationResource(100, title, managedPath);
        camera.VisualChildren = [CreateGroup("Managed", managed), legacy, managed, legacyAlias, managedAlias,
            CreateGroup("LegacyAlias", legacyAlias), CreateGroup("ManagedAlias", managedAlias)];
        string archivePath = Path.Combine(_tempDirectory, "mixed-roots.zip");

        CalibrationExportArchive.CreateOrReplace(archivePath, CalibrationArchivePlanBuilder.Create(camera));

        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        var index = JsonConvert.DeserializeObject<Dictionary<string, List<ZipCalibrationItem>>>(ReadEntry(archive, "Calibration.cfg"))!;
        CalibrationPackageManifest manifest = new(index.Values.SelectMany(items => items));
        Assert.Equal(2, manifest.Items.Count);
        Assert.Equal(2, archive.Entries.Count(entry => entry.FullName.StartsWith("Calibration/LumFourColor/", StringComparison.Ordinal)));
        var legacyReference = Assert.Single(JsonConvert.DeserializeObject<ZipCalibrationGroup>(ReadEntry(archive, "Calibration/LegacyAlias.cfg"))!.List);
        var managedReference = Assert.Single(JsonConvert.DeserializeObject<ZipCalibrationGroup>(ReadEntry(archive, "Calibration/Managed.cfg"))!.List);
        var managedAliasReference = Assert.Single(JsonConvert.DeserializeObject<ZipCalibrationGroup>(ReadEntry(archive, "Calibration/ManagedAlias.cfg"))!.List);
        Assert.Equal(fileName, legacyReference.FileName);
        Assert.NotEqual(fileName, managedReference.FileName);
        Assert.Equal(Path.GetFileName(managedReference.FileName), managedReference.FileName);
        Assert.Equal(managedReference.FileName, managedAliasReference.FileName);
        Assert.Equal(legacyReference.FileName, manifest.ResolveGroupItem(legacyReference)!.FileName);
        Assert.Equal(managedReference.FileName, manifest.ResolveGroupItem(managedReference)!.FileName);
        Assert.Equal("legacy coefficients", ReadEntry(archive, $"Calibration/LumFourColor/{legacyReference.FileName}"));
        Assert.Equal("managed coefficients", ReadEntry(archive, $"Calibration/LumFourColor/{managedReference.FileName}"));
    }

    [Fact]
    public void AbsoluteResourceExportsWhenTheLegacyRootIsMissing()
    {
        const string fileName = "calibration.dat";
        var camera = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
        camera.SysResourceModel = new SysResourceModel { Code = "TEST-CAMERA" };
        camera.Config = new ConfigPhyCamera();
        camera.Config.FileServerCfg.FileBasePath = Path.Combine(_tempDirectory, "missing-legacy");
        string absolutePath = Path.Combine(_tempDirectory, fileName);
        File.WriteAllText(absolutePath, "coefficients");
        camera.VisualChildren = [CreateCalibrationResource(70, "Four Color", absolutePath)];

        CalibrationExportFile file = Assert.Single(CalibrationArchivePlanBuilder.Create(camera).Files);

        Assert.Equal(absolutePath, file.SourcePath);
        Assert.Equal($"Calibration/LumFourColor/{fileName}", file.EntryPath);
    }

    [Fact]
    public void LegacyTitleOnlyGroupAndSingleResourceReplacementRemainSupported()
    {
        ZipCalibrationItem item = new() { Title = "four-color", FileName = "four-color.dat", CalibrationType = CalibrationType.LumFourColor };
        CalibrationPackageManifest manifest = new([item]);
        SysResourceModel existing = new() { Value = "old-storage-name.dat" };

        Assert.Same(item, manifest.ResolveGroupItem(new ZipCalibrationItem { Title = item.Title }));
        Assert.Same(existing, manifest.FindExistingResource(item, [existing], item.FileName));
    }

    [Fact]
    public void ExtractionRejectsEntriesOutsideWorkspace()
    {
        string archivePath = Path.Combine(_tempDirectory, "unsafe.zip");
        using (ZipArchive archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = archive.CreateEntry("../outside.txt");
            using StreamWriter writer = new(entry.Open());
            writer.Write("unsafe");
        }

        string extractionPath = Path.Combine(_tempDirectory, "unsafe-extracted");
        Assert.Throws<IOException>(() => CalibrationExportArchive.ExtractToDirectory(archivePath, extractionPath));
        Assert.False(File.Exists(Path.Combine(_tempDirectory, "outside.txt")));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, true);
        }
    }

    private static string ReadEntry(ZipArchive archive, string entryPath)
    {
        using StreamReader reader = new(archive.GetEntry(entryPath)!.Open());
        return reader.ReadToEnd();
    }

    private static CalibrationResource CreateCalibrationResource(int id, string title, string storageName)
    {
        var resource = (CalibrationResource)RuntimeHelpers.GetUninitializedObject(typeof(CalibrationResource));
        resource.SysResourceModel = new SysResourceModel { Id = id, Type = (int)ServiceTypes.LumFourColor, Name = title, Value = storageName };
        resource.Config = new CalibrationFileConfig { FileName = title, Title = title };
        return resource;
    }

    private PhyCamera CreateCamera()
    {
        var camera = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
        camera.SysResourceModel = new SysResourceModel { Code = "TEST-CAMERA" };
        camera.Config = new ConfigPhyCamera();
        camera.Config.FileServerCfg.FileBasePath = _tempDirectory;
        return camera;
    }

    private static GroupResource CreateGroup(string name, params CalibrationResource[] resources)
    {
        var group = (GroupResource)RuntimeHelpers.GetUninitializedObject(typeof(GroupResource));
        group.Name = name;
        group.Config = new ConfigGroup();
        group.VisualChildren = [.. resources];
        return group;
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
