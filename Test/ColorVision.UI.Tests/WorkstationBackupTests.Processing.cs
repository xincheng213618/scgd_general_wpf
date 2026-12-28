using ColorVision.Engine.Backup;
using ColorVision.Engine.FlowProcessing.PostProcess;
using ColorVision.Engine.FlowProcessing.PostProcess.Poi;
using ColorVision.Engine.FlowProcessing.PreProcess;
using ColorVision.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Reflection;

namespace ColorVision.UI.Tests;

public sealed partial class WorkstationBackupTests
{
    private sealed class ProcessingFiles : IDisposable
    {
        private static readonly FieldInfo Pre = typeof(PreProcessManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        private static readonly FieldInfo Post = typeof(PostProcessManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly object? originalPre = Pre.GetValue(null);
        private readonly object? originalPost = Post.GetValue(null);

        public ProcessingFiles() => AssemblyHandler.GetInstance().RegisterAssembly(typeof(PreProcessManager).Assembly);

        public static (string Before, string After) Open(string directory, string pre, string post)
        {
            Directory.CreateDirectory(directory);
            string before = Path.Combine(directory, "PreProcessConfig.json");
            string after = Path.Combine(directory, "PostProcessConfig.json");
            File.WriteAllText(before, pre);
            File.WriteAllText(after, post);
            Pre.SetValue(null, new PreProcessManager(before));
            Post.SetValue(null, new PostProcessManager(after));
            return (before, after);
        }

        public void Dispose()
        {
            Pre.SetValue(null, originalPre);
            Post.SetValue(null, originalPost);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task FlowRulesPreserveOrderBindingsAndFailurePolicyIndependently(bool usePre, bool usePost) =>
        WpfTestHost.Invoke(async () =>
        {
            using var isolated = new ProcessingFiles();
            var before = new[]
            {
                new PreProcessPersist { ActionName = "Check", ProcessTypeFullName = typeof(ScriptPreProcessor).FullName, IsEnabled = false,
                    ConfigJson = JsonConvert.SerializeObject(new ScriptPreProcessorConfig { ScriptFile = "example.py", Arguments = "private-args", StopFlowOnFailure = true }) },
                new PreProcessPersist { ActionName = "Cache", ProcessTypeFullName = typeof(FolderSizePreProcessor).FullName, IsEnabled = true,
                    ConfigJson = JsonConvert.SerializeObject(new FolderSizePreProcessorConfig { FolderPaths = [FileInTest("images")] }) }
            };
            var after = new[]
            {
                new PostProcessPersist { Name = "Save POI", TemplateName = "Original", FlowKey = "flow:0123456789abcdef0123456789abcdef",
                    ProcessTypeFullName = typeof(PoiPostProcessor).FullName!, ConfigJson = "", Tag = "example", FailurePolicy = PostProcessFailurePolicy.Required },
                new PostProcessPersist { Name = "Retain", TemplateName = "Legacy", ProcessTypeFullName = typeof(FileCleanupPostProcessor).FullName!,
                    ConfigJson = JsonConvert.SerializeObject(new FileCleanupPostProcessorConfig { FolderPath = FileInTest("images"), KeepRecentFiles = 12 }) }
            };
            var legacy = JArray.FromObject(before);
            legacy[0]["TemplateNames"] = new JArray("Legacy");
            var cleanup = JObject.Parse(before[1].ConfigJson!);
            cleanup["TemplateNames"] = new JArray("Another");
            legacy[1]["ConfigJson"] = cleanup.ToString(Formatting.None);
            ProcessingFiles.Open(FileInTest("A"), legacy.ToString(), JsonConvert.SerializeObject(after));
            var config = Settings("settings.json", "{}");
            string path = FileInTest("processing.xbak");
            var providers = WorkstationBackup.Providers().Where(p => p is ProcessingBackupProvider).ToArray();
            Assert.Equal(["preprocess", "postprocess"], providers.Select(p => p.Id));
            foreach (var provider in providers)
                Assert.True(BackupItem.ForExport(provider, new ConfigHandler.SectionTransfer(config)).Available);
            var included = providers.Where(p => p.Id == "preprocess" ? usePre : usePost).ToArray();
            await WorkstationBackup.CreateAsync(path, included, config, _ => { });
            using var backup = new WorkstationArchive(path);
            var target = ProcessingFiles.Open(FileInTest("B"), "[]", "[]");
            var restore = WorkstationBackup.Providers().Where(p => p is ProcessingBackupProvider).ToArray();
            var review = new List<string>();
            await WorkstationBackup.RestoreAsync(backup, restore, config, review.Add, previewOnly: true);
            Assert.Equal("[]", File.ReadAllText(target.Before));
            Assert.Equal("[]", File.ReadAllText(target.After));
            Assert.False(Directory.Exists(config.BackupFolderPath));
            Assert.Equal(usePre, review.Exists(line => line.Contains("Check") && line.Contains("ScriptPreProcessor")));
            Assert.Equal(usePost, review.Exists(line => line.Contains("Original") && line.Contains("Save POI")));
            Assert.Equal(usePre, review.Exists(line => line.Contains("example.py")));
            Assert.Contains(review, line => line.Contains(FileInTest("images")));
            Assert.DoesNotContain(review, line => line.Contains("private-args"));
            await WorkstationBackup.RestoreAsync(backup, restore, config, _ => { });
            Assert.Equal(included.Length, Directory.GetFiles(config.BackupFolderPath, "*.json", SearchOption.AllDirectories).Length);
            Assert.Equal("{}", File.ReadAllText(config.ConfigFilePath));
            if (usePre)
            {
                var loaded = new PreProcessManager(target.Before);
                Assert.Equal(["Check", "Cache"], loaded.Processes.Select(a => a.ActionName));
                Assert.False(loaded.Processes[0].IsEnabled);
                var script = Assert.IsType<ScriptPreProcessor>(loaded.Processes[0].Process).Config;
                Assert.Equal("example.py", script.ScriptFile);
                Assert.Equal("private-args", script.Arguments);
                Assert.IsType<FolderSizePreProcessor>(Assert.Single(loaded.GetEnabledProcesses("X")));
            }
            else Assert.Equal("[]", File.ReadAllText(target.Before));
            if (usePost)
            {
                var loaded = new PostProcessManager(target.After);
                Assert.Equal(["Save POI", "Retain"], loaded.ProcessMetas.Select(item => item.Name));
                var first = loaded.ProcessMetas[0];
                Assert.Equal(after[0].FlowKey, first.FlowKey);
                Assert.Equal("example", first.Tag);
                Assert.Equal(PostProcessFailurePolicy.Required, first.FailurePolicy);
                Assert.Equal(PostProcessFailurePolicy.Warning, loaded.ProcessMetas[1].FailurePolicy);
                Assert.Equal(12, Assert.IsType<FileCleanupPostProcessor>(loaded.ProcessMetas[1].PostProcessor).Config.KeepRecentFiles);
            }
            else Assert.Equal("[]", File.ReadAllText(target.After));
        });

    [Fact]
    public Task ExplicitlyEmptyRulesClearOnlyThePackagedFileAndPreserveTheOriginal() =>
        WpfTestHost.Invoke(async () =>
        {
            using var isolated = new ProcessingFiles();
            var source = ProcessingFiles.Open(FileInTest("A"), "[]", "[]");
            var config = Settings("app.json", "{}");
            string archive = FileInTest("empty.xbak");
            File.Delete(source.After);
            var unavailable = BackupItem.ForExport(new PostProcessBackupProvider(), new ConfigHandler.SectionTransfer(config));
            Assert.False(unavailable.Available);
            Assert.Contains("PostProcessConfig.json", unavailable.Description);
            await WorkstationBackup.CreateAsync(archive, [new PreProcessBackupProvider()], config, _ => { });
            Assert.False(File.Exists(source.After));
            var original = JsonConvert.SerializeObject(new[] { new PreProcessPersist { ActionName = "Keep copy", ProcessTypeFullName = typeof(FolderSizePreProcessor).FullName, IsEnabled = true } });
            var target = ProcessingFiles.Open(FileInTest("B"), original, "[]");
            using var package = new WorkstationArchive(archive);
            await WorkstationBackup.RestoreAsync(package, [new PreProcessBackupProvider()], config, _ => { });
            Assert.Empty(new PreProcessManager(target.Before).Processes);
            Assert.Equal(original, File.ReadAllText(Assert.Single(Directory.GetFiles(config.BackupFolderPath, "*.json", SearchOption.AllDirectories))));
        });

    [Theory]
    [InlineData("preprocess", """[{"ProcessTypeFullName":"Missing.Plugin"}]""")]
    [InlineData("preprocess", """[{"ProcessTypeFullName":"ColorVision.Engine.FlowProcessing.PreProcess.ScriptPreProcessor","ConfigJson":"{\"$type\":\"External\"}"}]""")]
    [InlineData("postprocess", """[{"Name":"Test","TemplateName":"Flow","ProcessTypeFullName":"ColorVision.Engine.FlowProcessing.PostProcess.FileCleanupPostProcessor","FailurePolicy":99}]""")]
    [InlineData("postprocess", """[{"Name":"Test","TemplateName":"Flow","ProcessTypeFullName":"Missing.Plugin"}]""")]
    public Task InvalidProcessingRulesNeverReachTheDatabaseOrReplaceLocalFiles(string id, string text) =>
        WpfTestHost.Invoke(async () =>
        {
            using var isolated = new ProcessingFiles();
            var target = ProcessingFiles.Open(FileInTest("B"), "[]", "[]");
            var settings = Settings("B.json", "{}");
            var sql = new FixtureProvider("mysql", "SELECT 1;");
            string file = FileInTest("bad.xbak");
            await WorkstationBackup.CreateAsync(file, [sql, new FixtureProvider(id, text)], settings, _ => { });
            using var archive = new WorkstationArchive(file);
            var rules = WorkstationBackup.Providers().Single(p => p.Id == id);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                WorkstationBackup.RestoreAsync(archive, [sql, rules], settings, _ => { }));
            Assert.False(sql.Applied);
            Assert.False(Directory.Exists(settings.BackupFolderPath));
            Assert.Equal("[]", File.ReadAllText(target.Before));
            Assert.Equal("[]", File.ReadAllText(target.After));
        });
}
