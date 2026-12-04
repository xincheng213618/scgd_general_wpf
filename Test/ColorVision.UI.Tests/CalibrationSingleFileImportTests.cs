using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Services.PhyCameras.Group;
using ColorVision.Engine.Services.Types;
using ColorVision.Themes.Controls.Uploads;
using ColorVision.UI.Authorizations;
using Newtonsoft.Json;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;

namespace ColorVision.UI.Tests;

[Collection(AuthorizationStateTestGroup.CollectionName)]
public sealed class CalibrationSingleFileImportTests
{
    [Theory]
    [InlineData("array", 10, 10, 4)]
    [InlineData("legacy", 12, 237, 2.8)]
    [InlineData("explicit", 7, 237, 2.8)]
    public Task PackageReadsLegacyGroupsAndKeepsExplicitSettingsAfterReload(string manifestFormat, int gain, int exposure, double aperture)
        => WpfTestHost.Invoke(async () =>
        {
            using var scope = new ImportScope();
            const string fileName = "10gain_ND8_F4.dat";
            string zipPath = Path.Combine(scope.Root, "group.zip");
            const string references = """[{"Title":"10gain_ND8_F4"}]""";
            string groupManifest = manifestFormat switch
            {
                "array" => references,
                "legacy" => $$"""{"List":{{references}},"Gain":12,"ExpTime":237,"Aperturein":2.8}""",
                _ => $$$"""{"List":{{{references}}},"Config":{"IsInit":false,"Gain":7,"ExpTime":237,"Aperture":2.8}}"""
            };
            string source = scope.CreateSource("legacy-data", 15);
            CalibrationExportPlan plan = new([new CalibrationExportFile(source, $"Calibration/Uniformity/{fileName}")],
            [
                new CalibrationExportText("Calibration.cfg", JsonConvert.SerializeObject(new Dictionary<string, ZipCalibrationItem[]>
                {
                    ["Calibration"] = [new ZipCalibrationItem { CalibrationType = ServiceTypes.Uniformity.ToCalibrationType(), Title = "10gain_ND8_F4", FileName = fileName }]
                })),
                new CalibrationExportText("Calibration/Test.cfg", groupManifest)
            ]);
            CalibrationExportArchive.CreateOrReplace(zipPath, plan);

            await scope.Camera.UploadDataCoreAsync(null, zipPath);
            Assert.All(scope.Camera.UploadList, entry => Assert.Equal(UploadStatus.Completed, entry.UploadStatus));
            SysResourceDao.Instance = new SysResourceDao(new LocalTemplateStore(Path.Combine(scope.Root, "resources.db")), () => false);
            var row = Assert.Single(SysResourceDao.Instance.GetAllByPid(scope.Camera.Id), row => row.Type == (int)ServiceTypes.Group);
            var reopened = new GroupResource(row);
            GroupResource.LoadgroupResource(reopened);
            Assert.NotNull(reopened.Uniformity);
            Assert.Equal(gain, reopened.Config.Gain);
            Assert.Equal(exposure, reopened.Config.ExpTime);
            Assert.Equal(aperture, reopened.Config.Aperture);
        });

    [Fact]
    public Task PackageRoundTripsConfigurationAndRetriesOnlyUnfinishedGroups() => WpfTestHost.Invoke(async () =>
    {
        using var scope = new ImportScope();
        GroupResource configured = scope.CreateGroup("Configured");
        GroupResource empty = scope.CreateGroup("Empty");
        configured.Config = new ConfigGroup { Gain = 7, ExpTime = 237, ND = 8, FocusDistance = 2.5, Aperture = 4 };
        empty.Config = new ConfigGroup { Gain = 11, ExpTime = 765 };
        string sourcePath = scope.CreateSource("export", 1);
        var resource = Assert.IsType<CalibrationResource>(configured.ImportCalibrationFile("ColorShift", sourcePath, isImport: true));
        resource.Config.Gain = 9;
        resource.Config.ExpTime = 147;
        resource.Config.ND = 2;
        resource.Config.Focallength = 38;
        configured.Save();
        empty.Save();

        string completeZip = Path.Combine(scope.Root, "complete.zip");
        CalibrationExportArchive.CreateOrReplace(completeZip, CalibrationArchivePlanBuilder.Create(scope.Camera));
        string partialZip = Path.Combine(scope.Root, "partial.zip");
        File.Copy(completeZip, partialZip);
        using (ZipArchive archive = ZipFile.Open(partialZip, ZipArchiveMode.Update))
            archive.GetEntry("Calibration/ColorShift/shift.json")!.Delete();

        PhyCamera destination = scope.CreateCamera("DESTINATION");
        string destinationDirectory = Directory.CreateDirectory(CalibrationFilePaths.GetLegacyDirectory(destination)).FullName;
        string occupiedPath = Path.Combine(destinationDirectory, "shift.json");
        File.WriteAllText(occupiedPath, "existing file");
        await destination.UploadDataCoreAsync(null, partialZip);
        Assert.Contains(destination.UploadList, entry => entry.FileName == "Configured" && entry.UploadStatus == UploadStatus.Failed);
        Assert.Contains(destination.UploadList, entry => entry.FileName == "Empty" && entry.UploadStatus == UploadStatus.Completed);
        var reopened = new SysResourceDao(new LocalTemplateStore(Path.Combine(scope.Root, "resources.db")), () => false);
        SysResourceModel emptyRow = Assert.Single(reopened.GetAllByPid(destination.Id));
        Assert.Equal("Empty", emptyRow.Name);
        Assert.Empty(reopened.GetGroupResourceItems(emptyRow.Id));
        Assert.Equal(765, JsonConvert.DeserializeObject<ConfigGroup>(emptyRow.Value!)!.ExpTime);
        var emptyGroup = Assert.IsType<GroupResource>(Assert.Single(destination.VisualChildren));
        emptyGroup.Config.ExpTime = 432;
        emptyGroup.Save();

        destination.UploadList.Clear();
        await destination.UploadDataCoreAsync(null, completeZip);
        destination.UploadList.Clear();
        await destination.UploadDataCoreAsync(null, completeZip);
        Assert.All(destination.UploadList, entry => Assert.Equal(UploadStatus.Completed, entry.UploadStatus));
        var rows = reopened.GetAllByPid(destination.Id);
        Assert.Equal(3, rows.Count);
        var groupRow = Assert.Single(rows, row => row.Name == "Configured");
        var linkedRow = Assert.Single(reopened.GetGroupResourceItems(groupRow.Id));
        Assert.Equal(linkedRow.Id, Assert.Single(rows, row => row.Type == (int)ServiceTypes.ColorShift).Id);
        var groupConfig = JsonConvert.DeserializeObject<ConfigGroup>(groupRow.Value!)!;
        Assert.Equal(7, groupConfig.Gain);
        Assert.Equal(237, groupConfig.ExpTime);
        Assert.Equal(8, groupConfig.ND);
        Assert.Equal(2.5, groupConfig.FocusDistance);
        Assert.Equal(4, groupConfig.Aperture);
        Assert.Equal(432, JsonConvert.DeserializeObject<ConfigGroup>(reopened.GetById(emptyRow.Id)!.Value!)!.ExpTime);
        var resourceConfig = JsonConvert.DeserializeObject<CalibrationFileConfig>(linkedRow.Remark!)!;
        Assert.Equal(9, resourceConfig.Gain);
        Assert.Equal(147, resourceConfig.ExpTime);
        Assert.Equal(2, resourceConfig.ND);
        Assert.Equal(38, resourceConfig.Focallength);
        Assert.Equal(linkedRow.Value, resourceConfig.FileName);
        Assert.NotEqual("shift.json", linkedRow.Value);
        Assert.Equal(File.ReadAllText(sourcePath), File.ReadAllText(Path.Combine(destinationDirectory, linkedRow.Value!)));
        Assert.Equal("existing file", File.ReadAllText(occupiedPath));
        Assert.Equal(2, Directory.GetFiles(destinationDirectory).Length);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameNameDifferentContentsKeepSeparateFilesAndDuplicateImportsReuseResources(bool existingUsesAbsolutePath)
        => WpfTestHost.Invoke(() =>
        {
            using var scope = new ImportScope();
            var firstGroup = scope.CreateGroup("g1");
            var secondGroup = scope.CreateGroup("g2");
            string firstSource = scope.CreateSource("first", 1);
            string secondSource = scope.CreateSource("second", 2);
            var first = Assert.IsType<CalibrationResource>(firstGroup.ImportCalibrationFile("ColorShift", firstSource, isImport: true));
            Assert.True(first.TryGetFilePath(out string firstPath));
            if (existingUsesAbsolutePath)
            {
                string history = Directory.CreateDirectory(Path.Combine(scope.Root, "history")).FullName;
                string historicalPath = Path.Combine(history, Path.GetFileName(firstPath));
                File.Move(firstPath, historicalPath);
                firstPath = historicalPath;
                first.SysResourceModel.Value = historicalPath;
                SysResourceDao.Instance.Save(first.SysResourceModel);
            }

            var second = Assert.IsType<CalibrationResource>(secondGroup.ImportCalibrationFile("ColorShift", secondSource, isImport: true));
            Assert.True(second.TryGetFilePath(out string secondPath));
            Assert.NotEqual(first.Id, second.Id);
            Assert.NotEqual(first.Name, second.Name);
            Assert.NotEqual(firstPath, secondPath);
            Assert.Equal(".json", Path.GetExtension(secondPath));
            Assert.Equal(Path.GetFileName(secondPath), second.SysResourceModel.Value);
            Assert.Equal(Path.GetFileName(secondPath), second.Config.FileName);
            Assert.Same(first, firstGroup.ImportCalibrationFile("ColorShift", firstSource, isImport: true));
            Assert.Same(second, secondGroup.ImportCalibrationFile("ColorShift", secondSource, isImport: true));
            Assert.Equal(File.ReadAllBytes(firstSource), File.ReadAllBytes(firstPath));
            Assert.Equal(File.ReadAllBytes(secondSource), File.ReadAllBytes(secondPath));
            Assert.Equal(first.Id, Assert.Single(SysResourceDao.Instance.GetGroupResourceItems(firstGroup.Id)).Id);
            Assert.Equal(second.Id, Assert.Single(SysResourceDao.Instance.GetGroupResourceItems(secondGroup.Id)).Id);
            Assert.Equal(2, SysResourceDao.Instance.GetAllByPid(scope.Camera.Id).Count(row => row.Type == (int)ServiceTypes.ColorShift));
        });

    [Fact]
    public void MissingOrInaccessibleImportLeavesAnExistingGroupAndUnregisteredFileIntact()
        => WpfTestHost.Invoke(() =>
        {
            using var scope = new ImportScope();
            var firstGroup = scope.CreateGroup("g1");
            var secondGroup = scope.CreateGroup("g2");
            string firstSource = scope.CreateSource("first", 1);
            string secondSource = scope.CreateSource("second", 2);
            string occupiedPath = Path.Combine(Directory.CreateDirectory(CalibrationFilePaths.GetLegacyDirectory(scope.Camera)).FullName, "shift.json");
            File.WriteAllBytes(occupiedPath, File.ReadAllBytes(firstSource));
            var first = Assert.IsType<CalibrationResource>(firstGroup.ImportCalibrationFile("ColorShift", firstSource, isImport: true));
            Assert.True(first.TryGetFilePath(out string firstPath));
            Assert.NotEqual(occupiedPath, firstPath);

            using (File.Open(secondSource, FileMode.Open, FileAccess.Write, FileShare.None))
                Assert.ThrowsAny<IOException>(() => secondGroup.ImportCalibrationFile("ColorShift", secondSource, isImport: true));
            Assert.Throws<FileNotFoundException>(() =>
                secondGroup.ImportCalibrationFile("ColorShift", Path.Combine(scope.Root, "missing", "shift.json"), isImport: true));
            Assert.Equal(File.ReadAllBytes(firstSource), File.ReadAllBytes(occupiedPath));
            Assert.Equal(File.ReadAllBytes(firstSource), File.ReadAllBytes(firstPath));
            Assert.Equal(first.Id, Assert.Single(SysResourceDao.Instance.GetGroupResourceItems(firstGroup.Id)).Id);
            Assert.Empty(SysResourceDao.Instance.GetGroupResourceItems(secondGroup.Id));
            Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(occupiedPath)!).Length);
        });

    [Fact]
    public void ImportReservesMissingHistoricalPathsAndKeepsGeneratedFilesInTheConfiguredDirectory()
        => WpfTestHost.Invoke(() =>
        {
            using var scope = new ImportScope();
            var oldGroup = scope.CreateGroup("old");
            var generatedGroup = scope.CreateGroup("generated");
            var newGroup = scope.CreateGroup("new");
            string firstSource = scope.CreateSource("first", 1);
            string secondSource = scope.CreateSource("second", 2);
            var old = Assert.IsType<CalibrationResource>(oldGroup.ImportCalibrationFile("ColorShift", firstSource, isImport: true));
            Assert.True(old.TryGetFilePath(out string oldPath));
            var generated = Assert.IsType<CalibrationResource>(generatedGroup.ImportCalibrationFile("ColorShift", secondSource));
            Assert.True(generated.TryGetFilePath(out string generatedPath));
            Assert.Equal(CalibrationFilePaths.GetLegacyDirectory(scope.Camera), Path.GetDirectoryName(generatedPath));
            Assert.NotEqual(oldPath, generatedPath);
            Assert.Equal(File.ReadAllBytes(firstSource), File.ReadAllBytes(oldPath));
            Assert.Equal(File.ReadAllBytes(secondSource), File.ReadAllBytes(generatedPath));

            File.Delete(oldPath);
            var replacement = Assert.IsType<CalibrationResource>(newGroup.ImportCalibrationFile("ColorShift", firstSource, isImport: true));
            Assert.NotEqual(old.Id, replacement.Id);
            Assert.False(File.Exists(oldPath));
            Assert.True(replacement.TryGetFilePath(out string replacementPath));
            Assert.Equal(File.ReadAllBytes(firstSource), File.ReadAllBytes(replacementPath));
            Assert.Equal(old.Id, Assert.Single(SysResourceDao.Instance.GetGroupResourceItems(oldGroup.Id)).Id);
        });

    private sealed class ImportScope : IDisposable
    {
        private readonly Authorization previousAuthorization = Authorization.Instance;
        private readonly SysResourceDao previousDao = SysResourceDao.Instance;
        private readonly List<CalibrationResource> previousResources = CalibrationResource.CalibrationResources;
        public string Root { get; } = Directory.CreateTempSubdirectory("cv-calibration-import-").FullName;
        public PhyCamera Camera { get; }

        public ImportScope()
        {
            Authorization.Instance = new Authorization { PermissionMode = PermissionMode.Administrator };
            SysResourceDao.Instance = new SysResourceDao(new LocalTemplateStore(Path.Combine(Root, "resources.db")), () => false);
            CalibrationResource.CalibrationResources = [];
            Camera = CreateCamera("SIM-CAM");
        }

        public PhyCamera CreateCamera(string name)
        {
            var camera = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
            camera.SysResourceModel = SaveResource(name, ServiceTypes.PhyCamera);
            camera.Config = new ConfigPhyCamera();
            camera.Config.FileServerCfg.FileBasePath = Root;
            camera.VisualChildren = [];
            camera.UploadList = [];
            return camera;
        }

        public GroupResource CreateGroup(string name)
        {
            var group = new GroupResource(SaveResource(name, ServiceTypes.Group, Camera.Id));
            Camera.AddChild(group);
            return group;
        }

        public string CreateSource(string directory, int offset)
        {
            string path = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, directory)).FullName, "shift.json");
            File.WriteAllText(path, $$"""{"fillOffset":false,"offset":[{"X":{{offset}},"Y":0},{"X":0,"Y":0},{"X":0,"Y":0}]}""");
            return path;
        }

        private static SysResourceModel SaveResource(string name, ServiceTypes type, int? parent = null)
        {
            var row = new SysResourceModel { Name = name, Code = name, Type = (int)type, Pid = parent };
            Assert.Equal(1, SysResourceDao.Instance.Save(row));
            return row;
        }

        public void Dispose()
        {
            Authorization.Instance = previousAuthorization;
            SysResourceDao.Instance = previousDao;
            CalibrationResource.CalibrationResources = previousResources;
            Directory.Delete(Root, recursive: true);
        }
    }
}
