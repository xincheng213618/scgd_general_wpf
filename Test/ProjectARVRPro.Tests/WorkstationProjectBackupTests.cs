using ColorVision.Engine.Backup;
using ColorVision.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Calibration;
using ProjectARVRPro.Process.Chessboard;
using System.IO;
using System.Reflection;

namespace ProjectARVRPro.Tests;

[Collection(ProcessManagerPersistenceTestGroup.Name)]
public sealed class WorkstationProjectBackupTests
{
    [Fact]
    public Task LegacyGroupFilterIsIgnoredWithoutLosingOtherProjectSettings() =>
        InClosedProject(async folder =>
        {
            var config = new ConfigHandler { ConfigFilePath = Path.Combine(folder.FullName, "config.json") };
            var plan = new WorkstationRestorePlan(config, false, false, _ => { });
            string file = Path.Combine(folder.FullName, "project.json");
            File.WriteAllText(file, """
                {"settings":{"ProjectARVRPro.ProjectARVRProConfig":{"ShowOnlyActiveGroupFlowTemplates":true,"TryCountMax":5}}}
                """);
            new ProjectARVRProBackupProvider().PrepareRestore(file, plan);
            await plan.CompleteAsync(previewOnly: false);
            var restored = JObject.Parse(File.ReadAllText(config.ConfigFilePath))["ProjectARVRPro.ProjectARVRProConfig"]!;
            Assert.Equal(5, (int)restored["TryCountMax"]!);
            Assert.Null(restored["ShowOnlyActiveGroupFlowTemplates"]);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SavedProjectRoundTripsAndRetainsTargetBindings(bool projectAlreadyOpen) =>
        InClosedProject(async folder =>
        {
            string path = Path.Combine(folder.FullName, "工位 A.xbak");
            ViewResultManager.DirectoryPath = folder.CreateSubdirectory("A").FullName;
            var project = new ProjectARVRProBackupProvider();
            var config = new ConfigHandler
            {
                ConfigFilePath = Path.Combine(ViewResultManager.DirectoryPath, "ColorVisionConfig.json"),
                BackupFolderPath = Path.Combine(ViewResultManager.DirectoryPath, "Backup")
            };
            File.WriteAllText(config.ConfigFilePath, """
                {"ProjectARVRPro.ProjectARVRProConfig":{"TryCountMax":5,"LuxMachineNo":"machine-A","LuxVidCameraCode":"camera-A"},
                 "ProjectARVRPro.ViewResultManagerConfig":{"IsSaveCsv":true,"UseLegacyARVROutput":true,"CsvSavePath":"results-A"}}
                """);
            var calibration = new OpticalCalibration { Name = "Reference", FluxLumens = 2 };
            var root = new ProcessGroupsRoot
            {
                Groups = [
                    new() { Name = "Idle" },
                    new() { Name = "Test", OpticalCalibrationEnabled = true, OpticalCalibrationId = calibration.Id, Metas = [
                        new() { Name = "Left", FlowTemplate = "White", SocketCode = "11", IsEnabled = false,
                            ProcessTypeFullName = typeof(ChessboardProcess).FullName!,
                            ConfigJson = """{"RowCount":4,"ColumnCount":6,"RecipeConfig":{"ChessboardContrast":{"Min":100}}}""" },
                        new() { Name = "Right", FlowTemplate = "White", SocketCode = "12",
                            ProcessTypeFullName = typeof(ChessboardProcess).FullName!,
                            ConfigJson = """{"RecipeConfig":{"ChessboardContrast":{"Min":110}}}""",
                            FlowCameraParameterOverrideConfig = new() { IsEnabled = true, ExposureTimeMs = 41, CalibrationTemplateName = "Lens" } }
                    ] }
                ],
                ActiveGroupIndex = 1,
                OpticalCalibrations = [calibration],
                ResultParsers = [new() { Name = "Manual", FlowTemplate = "Near", ProcessTypeFullName = typeof(ChessboardProcess).FullName!, ConfigJson = "{}" }]
            };
            root.RecipeConfig.GetRequiredService<ChessboardRecipeConfig>().ChessboardContrast.Min = 88;
            var persisted = new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.All };
            string initial = JsonConvert.SerializeObject(root, persisted);
            File.WriteAllText(ProcessManager.GroupPersistFilePath, initial);
            await WorkstationBackup.CreateAsync(path, [project], config, _ => { });
            Assert.Equal(initial, File.ReadAllText(ProcessManager.GroupPersistFilePath));

            ViewResultManager.DirectoryPath = folder.CreateSubdirectory("B").FullName;
            var target = new ConfigHandler
            {
                ConfigFilePath = Path.Combine(ViewResultManager.DirectoryPath, "ColorVisionConfig.json"),
                BackupFolderPath = Path.Combine(ViewResultManager.DirectoryPath, "Backup")
            };
            File.WriteAllText(target.ConfigFilePath, """
                {"ProjectARVRPro.ProjectARVRProConfig":{"LuxMachineNo":"machine-B","LuxVidCameraCode":"camera-B"},
                 "ProjectARVRPro.ViewResultManagerConfig":{"CsvSavePath":"results-B"},
                 "ProjectKB.ViewResultManagerConfig":{"SaveText":true}}
                """);
            File.WriteAllText(ProcessManager.GroupPersistFilePath, """{"Version":3,"Groups":[{"Name":"old"}]}""");
            var opened = projectAlreadyOpen ? ProcessManager.GetInstance() : null;
            using var package = new WorkstationArchive(path);
            string extracted = Path.Combine(folder.FullName, "project.json");
            package.Extract(Assert.Single(package.Manifest.Parts), extracted);
            string saved = File.ReadAllText(extracted);
            Assert.DoesNotContain("machine-A", saved);
            Assert.DoesNotContain("results-A", saved);
            Assert.DoesNotContain("camera-A", saved);
            var review = new List<string>();
            string unchanged = File.ReadAllText(target.ConfigFilePath);
            await WorkstationBackup.RestoreAsync(package, [project], target, review.Add, previewOnly: true);
            Assert.Contains(review, line => line.Contains("White") && line.Contains("Near"));
            Assert.Contains(review, line => line.Contains("Lens"));
            Assert.Contains(review, line => line.Contains("ARVRPro") && line.Contains("Test"));
            Assert.Equal(unchanged, File.ReadAllText(target.ConfigFilePath));
            Assert.Contains("old", File.ReadAllText(ProcessManager.GroupPersistFilePath));
            Assert.False(Directory.Exists(target.BackupFolderPath));
            await WorkstationBackup.RestoreAsync(package, [project], target, _ => { });
            if (opened != null)
            {
                Assert.Equal("Test", opened.ActiveGroup!.Name);
                Assert.Equal(["11", "12"], opened.ProcessMetas.Select(m => m.SocketCode));
            }

            var merged = JObject.Parse(File.ReadAllText(target.ConfigFilePath));
            Assert.Equal(5, merged["ProjectARVRPro.ProjectARVRProConfig"]!["TryCountMax"]!.Value<int>());
            Assert.Equal("machine-B", (string?)merged["ProjectARVRPro.ProjectARVRProConfig"]!["LuxMachineNo"]);
            Assert.Equal("camera-B", (string?)merged["ProjectARVRPro.ProjectARVRProConfig"]!["LuxVidCameraCode"]);
            Assert.Equal("results-B", (string?)merged["ProjectARVRPro.ViewResultManagerConfig"]!["CsvSavePath"]);
            Assert.True(merged["ProjectARVRPro.ViewResultManagerConfig"]!["UseLegacyARVROutput"]!.Value<bool>());
            Assert.True(merged["ProjectKB.ViewResultManagerConfig"]!["SaveText"]!.Value<bool>());

            var copy = JsonConvert.DeserializeObject<ProcessGroupsRoot>(File.ReadAllText(ProcessManager.GroupPersistFilePath), persisted)!;
            Assert.Equal(1, copy.ActiveGroupIndex);
            Assert.Equal(["Idle", "Test"], copy.Groups.Select(g => g.Name));
            var steps = copy.Groups[1].Metas;
            Assert.Equal(["11", "12"], steps.Select(m => m.SocketCode));
            Assert.False(steps[0].IsEnabled);
            Assert.Equal(41, steps[1].FlowCameraParameterOverrideConfig.ExposureTimeMs);
            Assert.Equal("Lens", steps[1].FlowCameraParameterOverrideConfig.CalibrationTemplateName);
            Assert.Equal([100, 110], steps.Select(m => (int)JObject.Parse(m.ConfigJson)["RecipeConfig"]!["ChessboardContrast"]!["Min"]!));
            Assert.Equal(88, copy.RecipeConfig.GetRequiredService<ChessboardRecipeConfig>().ChessboardContrast.Min);
            Assert.Equal("Manual", Assert.Single(copy.ResultParsers).Name);
            Assert.Equal(calibration.Id, Assert.Single(copy.OpticalCalibrations).Id);
            Assert.Equal(calibration.Id, copy.Groups[1].OpticalCalibrationId);
            string preRestore = Directory.GetFiles(target.BackupFolderPath, "ProjectARVRProProcessGroups.json", SearchOption.AllDirectories).Single();
            Assert.Contains("old", File.ReadAllText(preRestore));
        });

    [Theory]
    [InlineData("ProcessGroups.json", """{"Groups":[{"Metas":[{"SocketCode":"21","ProcessTypeFullName":"ProjectLUX.Process.White"}]}]}""", false)]
    [InlineData("ProcessGroups.json", """{"RecipeConfig":{},"Groups":[{"Name":"ARVR"}]}""", true)]
    [InlineData("ProcessMetas.json", """[{"ProcessTypeFullName":"ProjectARVRPro.Process.Chessboard.ChessboardProcess"}]""", true)]
    public Task OnlyAnOwnedLegacyFileRequiresMigrationBeforeBackup(string name, string content, bool isArvr) =>
        InClosedProject(async folder =>
        {
            var project = new ProjectARVRProBackupProvider();
            var config = new ConfigHandler { ConfigFilePath = Path.Combine(folder.FullName, "config.json") };
            File.WriteAllText(config.ConfigFilePath, """{"ProjectARVRPro.ProjectARVRProConfig":{"TryCountMax":4}}""");
            string legacy = Path.Combine(folder.FullName, name);
            File.WriteAllText(legacy, content);
            string? issue = project.GetExportIssue(new ConfigHandler.SectionTransfer(config));
            if (isArvr)
                Assert.Contains("ARVRPro", issue);
            else
            {
                Assert.Null(issue);
                string file = Path.Combine(folder.FullName, "settings.json");
                await project.ExportAsync(new WorkstationBackupRequest(file, false, new ConfigHandler.SectionTransfer(config)));
                var exported = JObject.Parse(File.ReadAllText(file));
                Assert.False(exported.ContainsKey("processGroups"));
                Assert.Equal(4, (int)exported["settings"]!["ProjectARVRPro.ProjectARVRProConfig"]!["TryCountMax"]!);
            }
            Assert.Equal(content, File.ReadAllText(legacy));
            Assert.False(File.Exists(ProcessManager.GroupPersistFilePath));
        });

    private static Task InClosedProject(Func<DirectoryInfo, Task> run) =>
        ArvrDrawingOverlayCompatibilityTests.RunAsyncOnStaThread(async () =>
        {
            // Other UI tests can leave a manager open. Simulate two different application
            // lifetimes without letting either one touch a manager owned by another fixture.
            var singleton = typeof(ProcessManager).GetField("_instance", BindingFlags.NonPublic | BindingFlags.Static)!;
            object? priorManager = singleton.GetValue(null);
            string originalDirectory = ViewResultManager.DirectoryPath;
            DirectoryInfo folder = Directory.CreateTempSubdirectory("arvrpro-xbak-");
            try
            {
                singleton.SetValue(null, null);
                ViewResultManager.DirectoryPath = folder.FullName;
                await run(folder);
            }
            finally
            {
                singleton.SetValue(null, priorManager);
                ViewResultManager.DirectoryPath = originalDirectory;
                folder.Delete(recursive: true);
            }
        });

    [Theory]
    [InlineData("""{"Version":4,"Groups":[{"Name":"G"}]}""")]
    [InlineData("""{"Version":3,"Groups":[{"Name":"G","Metas":[{"ProcessTypeFullName":"Unknown.Provider"}]}]}""")]
    [InlineData("""{"Version":3,"Groups":[{"Name":"G","OpticalCalibrationId":"missing"}]}""")]
    [InlineData("""{"Version":3,"Groups":[{"Name":"G"}],"RecipeConfig":{"Configs":{"Unknown.Config":{}}}}""")]
    [InlineData("""{"Version":3,"Groups":[{"Name":"G"}],"RecipeConfig":{"Configs":[]}}""")]
    [InlineData("""{"Version":3,"Groups":[{"Name":"G"}],"ResultParsers":null}""")]
    [InlineData("""{"Version":3,"Groups":[{"Name":"G"},{"Name":"g"}]}""")]
    public void IncompatibleProjectFailsDuringPreflight(string json)
    {
        Assert.Throws<InvalidDataException>(() => ProcessManager.ReadWorkstationGroups(JObject.Parse(json)));
    }
}
