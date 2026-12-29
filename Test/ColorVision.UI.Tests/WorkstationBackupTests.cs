using ColorVision.Database;
using ColorVision.Engine.Backup;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.Templates;
using ColorVision.Settings.Maintenance;
using ColorVision.SocketProtocol;
using ColorVision.Themes;
using ColorVision.UI.HotKey;
using ColorVision.UI.Languages;
using ColorVision.UI.Search;
using ColorVision.Update;
using Newtonsoft.Json.Linq;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed partial class WorkstationBackupTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("xbak-tests-");
    private string FileInTest(string name) => Path.Combine(folder.FullName, name);
    private ConfigHandler Settings(string name, string json)
    {
        string path = FileInTest(name);
        File.WriteAllText(path, json);
        return new ConfigHandler { ConfigFilePath = path, BackupFolderPath = FileInTest("recovery") };
    }

    [Fact]
    public async Task PackageRestoresSqlAndPortableSettingsTogetherAndSurvivesAnotherSave()
    {
        var source = Settings("source.json", """
            {"SearchConfig":{"EnableMenuIndex":false,"EverythingPath":"do-not-export"},
             "ColorVision.SocketProtocol.SocketConfig":{"SocketBufferSize":65536,"ServerPort":1212,"IPAddress":"local-only"},
             "ProjectKB.ProjectKBConfig":{"KBLVSacle":55},"Unknown":{"Private":"never"}}
            """);
        var app = new ApplicationSettingsBackupProvider();
        var sql = new FixtureProvider("mysql", "-- test\r\nSELECT '色彩';\r\n");
        string path = FileInTest("工位 A.XBAK");
        await WorkstationBackup.CreateAsync(path, [sql, app], source, _ => { });
        using var package = new WorkstationArchive(path);
        Assert.False(package.IsLegacy);
        Assert.NotEqual(Guid.Empty, package.Manifest.BackupId);
        Assert.Equal("migration", package.Manifest.DatabaseScope);
        Assert.Equal(["mysql", "application"], package.Manifest.Parts.Select(p => p.Id));
        Assert.All(package.Manifest.Parts, part => Assert.Equal(64, part.Sha256.Length));
        string extracted = FileInTest("export.sql");
        package.Extract(package.Manifest.Parts[0], extracted);
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(sql.Text), File.ReadAllBytes(extracted));
        File.WriteAllText(extracted, "existing SQL");
        Assert.Throws<IOException>(() => package.Extract(package.Manifest.Parts[0], extracted));
        Assert.Equal("existing SQL", File.ReadAllText(extracted));
        Assert.Empty(folder.GetFiles("*.part"));
        package.Extract(package.Manifest.Parts[1], FileInTest("app.json"));
        var captured = JObject.Parse(File.ReadAllText(FileInTest("app.json")));
        Assert.Equal(2, captured["settings"]!.Count());
        Assert.Equal(["EnableMenuIndex", "SocketBufferSize"], captured["settings"]!.Children<JProperty>()
            .SelectMany(p => ((JObject)p.Value).Properties()).Select(p => p.Name).OrderBy(name => name));

        var target = Settings("B.json", """
            {"ColorVision.UI.Search.SearchConfig":{"EnableMenuIndex":true,"EverythingPath":"local-B"},
             "ColorVision.SocketProtocol.SocketConfig":{"ServerPort":555,"IPAddress":"B"},
             "ProjectKB.ProjectKBConfig":{"KBLVSacle":42},"Unknown":{"Private":"preserved"}}
            """);
        target.Configs[typeof(SearchConfig)] = new SearchConfig { EnableMenuIndex = true, EverythingPath = "unsaved-B" };
        string original = File.ReadAllText(target.ConfigFilePath);
        await WorkstationBackup.RestoreAsync(package, [app, sql], target, _ => { });
        Assert.True(sql.Applied);
        Assert.Equal(original, File.ReadAllText(Directory.GetFiles(target.BackupFolderPath, "B.json", SearchOption.AllDirectories).Single()));
        var search = Assert.IsType<SearchConfig>(target.GetRequiredService(typeof(SearchConfig)));
        Assert.False(search.EnableMenuIndex);
        Assert.Equal("unsaved-B", search.EverythingPath);
        target.SaveConfigs();
        var restored = JObject.Parse(File.ReadAllText(target.ConfigFilePath));
        Assert.False(restored["ColorVision.UI.Search.SearchConfig"]!["EnableMenuIndex"]!.Value<bool>());
        Assert.Equal(555, (int)restored["ColorVision.SocketProtocol.SocketConfig"]!["ServerPort"]!);
        Assert.Equal(65536, (int)restored["ColorVision.SocketProtocol.SocketConfig"]!["SocketBufferSize"]!);
        Assert.Equal(42, (int)restored["ProjectKB.ProjectKBConfig"]!["KBLVSacle"]!);
        Assert.Equal("preserved", restored["Unknown"]!["Private"]!.Value<string>());
    }

    [Fact]
    public async Task LegacySqlRestoresOnlyTheDatabaseAndOpeningDoesNotRunIt()
    {
        var config = Settings("B.json", "{}");
        var sql = new FixtureProvider("mysql", "-- old backup\n");
        string path = FileInTest("old.SQL");
        File.WriteAllText(path, sql.Text);
        using var package = new WorkstationArchive(path);
        var part = Assert.Single(package.Manifest.Parts);
        Assert.True(package.IsLegacy);
        Assert.Equal(sql.Id, part.Id);
        Assert.True(new BackupItem(sql, part).Available);
        var absent = new FixtureProvider("settings", "{}");
        Assert.False(sql.Applied);
        await WorkstationBackup.RestoreAsync(package, [absent, sql], config, _ => { });
        Assert.False(absent.Applied);
        Assert.True(sql.Applied);
        Assert.Equal("{}", File.ReadAllText(config.ConfigFilePath));
        Assert.False(Directory.Exists(config.BackupFolderPath));
    }

    [Fact]
    public async Task CorruptionInSecondPartIsDetectedBeforeFirstWrite()
    {
        var config = Settings("B.json", "{}");
        var sql = new FixtureProvider("mysql", "-- no real SQL");
        var plugin = new FixtureProvider("example", """{"a":1}""");
        string path = FileInTest("sample.xbak");
        await WorkstationBackup.CreateAsync(path, [sql, plugin], config, _ => { });
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            using var entry = archive.GetEntry("settings/example.json")!.Open();
            entry.Write("""{"a":2}"""u8);
        }

        using var package = new WorkstationArchive(path);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            WorkstationBackup.RestoreAsync(package, [sql, plugin], config, _ => { }));
        Assert.False(sql.Applied);
        Assert.False(plugin.Applied);
        Assert.Equal("{}", File.ReadAllText(config.ConfigFilePath));
    }

    [Fact]
    public async Task KnownModuleCannotReplaceMachineFieldsOrInjectAnotherSection()
    {
        var config = Settings("B.json", """{"Other":{"keep":true}}""");
        var app = new ApplicationSettingsBackupProvider();
        var sql = new FixtureProvider("mysql", "-- test");
        var bad = new FixtureProvider(app.Id, """{"settings":{"ColorVision.UI.Search.SearchConfig":{"EverythingPath":"A"}}}""");
        string path = FileInTest("bad.xbak");
        await WorkstationBackup.CreateAsync(path, [sql, bad], config, _ => { });
        using var package = new WorkstationArchive(path);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            WorkstationBackup.RestoreAsync(package, [app, sql], config, _ => { }));
        Assert.False(sql.Applied);
        Assert.Equal("""{"Other":{"keep":true}}""", File.ReadAllText(config.ConfigFilePath));
    }

    [Theory]
    [InlineData("../outside.sql")]
    [InlineData("backup.json")]
    [InlineData("MYSQL/database.sql")]
    public async Task RejectsUndeclaredAndDuplicateEntries(string extraName)
    {
        var config = Settings("B.json", "{}");
        var sql = new FixtureProvider("mysql", "-- test");
        string path = FileInTest("sample.xbak");
        await WorkstationBackup.CreateAsync(path, [sql], config, _ => { });
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Update))
            archive.CreateEntry(extraName);
        Assert.Throws<InvalidDataException>(() => new WorkstationArchive(path));
        Assert.False(File.Exists(FileInTest("outside.sql")));
    }

    [Fact]
    public Task LiveApplicationSectionsRoundTripIncludingHotkeysAndTheme() =>
        WpfTestHost.Invoke(async () =>
        {
            var source = Settings("A.json", "{}");
            IConfig[] sections = [
                new ThemeConfig(), new LanguageConfig(), new MainWindowConfig { IsOpenStatusBar = false },
                new HotKeyConfig { Hotkeys = [new HotkeySetting { Id = "example", Hotkey = new Hotkey(Key.C, ModifierKeys.Control | ModifierKeys.Shift) }] },
                new SearchConfig(), new SocketConfig { ServerPort = 2222, SocketBufferSize = 12345 },
                new FlowEditorSettings(), new TemplateSetting()
            ];
            foreach (var section in sections) source.Configs[section.GetType()] = section;
            string path = FileInTest("application.xbak");
            var provider = new ApplicationSettingsBackupProvider();
            await WorkstationBackup.CreateAsync(path, [provider], source, _ => { });
            using var backup = new WorkstationArchive(path);
            Assert.Equal("none", backup.Manifest.DatabaseScope);
            var target = Settings("B.json", """{"ColorVision.SocketProtocol.SocketConfig":{"ServerPort":3333}}""");
            await WorkstationBackup.RestoreAsync(backup, [provider], target, _ => { });
            var json = JObject.Parse(File.ReadAllText(target.ConfigFilePath));
            Assert.Equal(sections.Length, json.Count);
            Assert.False(target.GetRequiredService<MainWindowConfig>().IsOpenStatusBar);
            var hotkey = Assert.Single(target.GetRequiredService<HotKeyConfig>().Hotkeys);
            Assert.Equal("example", hotkey.Id);
            Assert.Equal(Key.C, hotkey.Hotkey.Key);
            Assert.Equal(ModifierKeys.Control | ModifierKeys.Shift, hotkey.Hotkey.Modifiers);
            Assert.Equal(3333, target.GetRequiredService<SocketConfig>().ServerPort);
            Assert.Equal(12345, target.GetRequiredService<SocketConfig>().SocketBufferSize);
        });

    [Fact]
    public async Task LegacyEndDelayDoesNotBlockOtherSettingsOrAllowUnknownFlowSettings()
    {
        var target = Settings("B.json", "{}");
        var provider = new ApplicationSettingsBackupProvider();
        var plan = new WorkstationRestorePlan(target, false, false, _ => { });
        string file = FileInTest("application.json");
        File.WriteAllText(file, """
            {"settings":{"ColorVision.Engine.FlowProcessing.FlowEngineConfig":{"FlowEndDelayMilliseconds":300},
                         "ColorVision.SocketProtocol.SocketConfig":{"SocketBufferSize":65536}}}
            """);
        provider.PrepareRestore(file, plan);
        await plan.CompleteAsync(previewOnly: false);
        var json = JObject.Parse(File.ReadAllText(target.ConfigFilePath));
        Assert.Equal(65536, (int)json["ColorVision.SocketProtocol.SocketConfig"]!["SocketBufferSize"]!);
        Assert.Null(json["ColorVision.Engine.FlowProcessing.FlowEngineConfig"]);

        File.WriteAllText(file, """
            {"settings":{"ColorVision.Engine.FlowProcessing.FlowEngineConfig":{"FlowEndDelayMilliseconds":0,"LastSelectFlow":42}}}
            """);
        Assert.Throws<InvalidDataException>(() => provider.PrepareRestore(file, new WorkstationRestorePlan(target, false, false, _ => { })));
    }

    [Fact]
    public async Task OldNestedSettingsAreWrittenOnlyThroughKnownPropertyTypes()
    {
        string theme = ConfigSectionNames.GetSectionName(typeof(ThemeConfig));
        var source = Settings("A.json", new JObject
        {
            [theme] = new JObject { ["LightAppearance"] = new JObject { ["UnregisteredValue"] = "do-not-transfer" } }
        }.ToString());
        var app = new ApplicationSettingsBackupProvider();
        string path = FileInTest("theme.xbak");
        await WorkstationBackup.CreateAsync(path, [app], source, _ => { });
        using var backup = new WorkstationArchive(path);
        string file = FileInTest("settings.json");
        backup.Extract(Assert.Single(backup.Manifest.Parts), file);
        Assert.DoesNotContain("do-not-transfer", File.ReadAllText(file));
        Assert.Contains("LightAppearance", File.ReadAllText(file));
    }

    [Fact]
    public async Task InactiveAmbiguousLegacySectionsAreNotAssignedToTheHost()
    {
        var source = Settings("A.json", """
            {"SocketConfig":{"SocketBufferSize":456},"MainWindowConfig":{"IsOpenStatusBar":false},
             "SearchConfig":{"EnableMenuIndex":true}}
            """);
        var app = new ApplicationSettingsBackupProvider();
        string path = FileInTest("legacy.xbak");
        await WorkstationBackup.CreateAsync(path, [app], source, _ => { });
        using var backup = new WorkstationArchive(path);
        var part = Assert.Single(backup.Manifest.Parts);
        Assert.Contains("SocketConfig", part.Summary);
        Assert.Contains("MainWindowConfig", part.Summary);
        var target = Settings("B.json", "{}");
        await WorkstationBackup.RestoreAsync(backup, [app], target, _ => { });
        var section = Assert.Single(JObject.Parse(File.ReadAllText(target.ConfigFilePath)).Properties());
        Assert.Equal(ConfigSectionNames.GetSectionName(typeof(SearchConfig)), section.Name);
    }

    [Fact]
    public async Task InvalidExistingTargetBlocksSqlAndDoesNotReplaceTheBrokenFile()
    {
        var source = Settings("A.json", """{"SearchConfig":{"EnableMenuIndex":true}}""");
        var target = Settings("B.json", "{incomplete");
        var sql = new FixtureProvider("mysql", "-- example dump");
        var app = new ApplicationSettingsBackupProvider();
        string path = FileInTest("backup.xbak");
        await WorkstationBackup.CreateAsync(path, [sql, app], source, _ => { });
        using var backup = new WorkstationArchive(path);
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkstationBackup.RestoreAsync(backup, [sql, app], target, _ => { }));
        Assert.False(sql.Applied);
        Assert.Equal("{incomplete", File.ReadAllText(target.ConfigFilePath));
        Assert.False(Directory.Exists(target.BackupFolderPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EveryPackagedModuleMustBeInstalledAndCompatibleBeforeAnyWrite(bool previewOnly)
    {
        var target = Settings("B.json", "{}");
        var sql = new FixtureProvider("mysql", "-- test");
        var plugin = new FixtureProvider("example", "{}");
        string path = FileInTest("a.xbak");
        await WorkstationBackup.CreateAsync(path, [sql, plugin], target, _ => { });
        using var backup = new WorkstationArchive(path);
        var incompatible = new FixtureProvider(plugin.Id, "{}", schema: 2);
        var part = backup.Manifest.Parts[1];
        Assert.False(new BackupItem(null, part).Available);
        Assert.False(new BackupItem(incompatible, part).Available);
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkstationBackup.RestoreAsync(backup, [sql], target, _ => { }, previewOnly));
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkstationBackup.RestoreAsync(backup, [sql, incompatible], target, _ => { }, previewOnly));
        Assert.False(sql.Applied);
        Assert.False(incompatible.Applied);
        Assert.False(Directory.Exists(target.BackupFolderPath));
        await WorkstationBackup.RestoreAsync(backup, [plugin, sql], target, _ => { }, previewOnly);
        Assert.Equal(!previewOnly, sql.Applied);
        Assert.Equal(!previewOnly, plugin.Applied);
    }

    [Fact]
    public async Task RetryingFailedServicesFinishesRemainingSettingsWithoutImportingSqlAgain()
    {
        var target = Settings("B.json", "{}");
        var plugin = new FixtureProvider("example", "{}");
        var actions = new List<string>();
        bool maintenanceBusy = true;
        var sql = new FixtureProvider("mysql", "-- test", onApply: () =>
        {
            actions.Add("SQL");
            throw new MySqlLocalServicesManager.ServiceRecoveryException("service failed", new IOException(), _ =>
            {
                if (maintenanceBusy) throw new InvalidOperationException("maintenance busy");
                actions.Add("services");
                Assert.False(plugin.Applied);
                return Task.CompletedTask;
            });
        });
        string path = FileInTest("retry.xbak");
        await WorkstationBackup.CreateAsync(path, [plugin, sql], target, _ => { });
        using var backup = new WorkstationArchive(path);
        var retry = await Assert.ThrowsAsync<MySqlLocalServicesManager.ServiceRecoveryException>(() =>
            WorkstationBackup.RestoreAsync(backup, [plugin, sql], target, _ => { }));
        Assert.False(plugin.Applied);
        var retryAfterBusy = await Assert.ThrowsAsync<MySqlLocalServicesManager.ServiceRecoveryException>(() =>
            WorkstationBackup.RestoreAsync(backup, [plugin, sql], target, _ => { }, retry: retry));
        Assert.False(plugin.Applied);
        maintenanceBusy = false;
        await WorkstationBackup.RestoreAsync(backup, [plugin, sql], target, _ => { }, retry: retryAfterBusy);
        Assert.Equal(["SQL", "services"], actions);
        Assert.True(plugin.Applied);
    }

    [Fact]
    public async Task FullPackagesFromOlderVersionsCanStillBeRestored()
    {
        var settings = Settings("B.json", "{}");
        var sql = new FixtureProvider("mysql", "-- previously exported database");
        string path = FileInTest("ColorVision_All_legacy.xbak");
        await WorkstationBackup.CreateAsync(path, [sql], settings, _ => { });
        RewriteManifest(path, manifest => manifest["databaseScope"] = "full");
        using var archive = new WorkstationArchive(path);
        Assert.Equal("full", archive.Manifest.DatabaseScope);
        await WorkstationBackup.RestoreAsync(archive, [sql], settings, _ => { }, previewOnly: true);
        Assert.False(sql.Applied);
        await WorkstationBackup.RestoreAsync(archive, [sql], settings, _ => { });
        Assert.True(sql.Applied);
    }

    [Fact]
    public async Task ArchiveRejectsRewrittenManifestPathsVersionsAndScopes()
    {
        var settings = Settings("B.json", "{}");
        var sql = new FixtureProvider("mysql", "-- test");
        Action<JObject>[] changes =
        [
            m => m["parts"]![0]!["entryName"] = "../database.sql",
            m => m["version"] = 2,
            m => m["databaseScope"] = "none",
            m => m["parts"]![0]!["size"] = int.MaxValue,
            m => m["parts"]![0]!["id"] = "../mysql"
        ];
        foreach (var change in changes)
        {
            string path = FileInTest(Guid.NewGuid() + ".xbak");
            await WorkstationBackup.CreateAsync(path, [sql], settings, _ => { });
            RewriteManifest(path, change);
            Assert.Throws<InvalidDataException>(() => new WorkstationArchive(path));
        }
    }

    private static void RewriteManifest(string path, Action<JObject> change)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
        var entry = zip.GetEntry("backup.json")!;
        JObject manifest;
        using (var reader = new StreamReader(entry.Open())) manifest = JObject.Parse(reader.ReadToEnd());
        change(manifest);
        entry.Delete();
        using var writer = new StreamWriter(zip.CreateEntry("backup.json").Open());
        writer.Write(manifest.ToString());
    }

    [Fact]
    public async Task AnEmptySettingsProviderIsUnavailableAndFailedCreationLeavesNoPartialFile()
    {
        var settings = Settings("B.json", "{}");
        var app = new ApplicationSettingsBackupProvider();
        var item = BackupItem.ForExport(app, new ConfigHandler.SectionTransfer(settings));
        Assert.False(item.Available);
        var sql = new FixtureProvider("mysql", "-- test");
        string path = FileInTest("empty.xbak");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WorkstationBackup.CreateAsync(path, [sql, app], settings, _ => { }));
        Assert.False(File.Exists(path));
        Assert.Empty(folder.GetFiles("*.part"));
    }

    [Fact]
    public void RunningWindowMustAcknowledgeTheExactBackupPathBeforeSenderExits()
    {
        WpfTestHost.Invoke(() =>
        {
            using var receiver = new HwndSource(new HwndSourceParameters("ColorVision xbak test")
            {
                ParentWindow = new IntPtr(-3), // HWND_MESSAGE, isolated from the desktop.
                WindowStyle = 0
            });
            string[]? received = null;
            bool update = false, accept = false;
            receiver.AddHook((IntPtr hwnd, int message, IntPtr wParam, IntPtr data, ref bool handled) =>
            {
                if (message != SingleInstanceCommandLineTransport.MessageId) return IntPtr.Zero;
                handled = true;
                if (!SingleInstanceCommandLineTransport.TryReceive(data, out received, out update))
                    return IntPtr.Zero;
                return accept ? new IntPtr(1) : IntPtr.Zero;
            });
            string[] input = ["-i", FileInTest("已有项目 工位 2.XBAK")];
            Assert.False(SingleInstanceCommandLineTransport.TrySend(receiver.Handle, input, requireAcknowledgement: true));
            accept = true;
            Assert.True(SingleInstanceCommandLineTransport.TrySend(receiver.Handle, input, requireAcknowledgement: true));
            Assert.Equal(input, received);
            Assert.False(update);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShellOpensReadOnlyOverviewAndRequiresAllModulesBeforeRestore(bool missingModule)
    {
        var source = Settings("A.json", """{"SearchConfig":{"EnableMenuIndex":true}}""");
        string path = FileInTest("工作站 1.XBAK");
        var app = new ApplicationSettingsBackupProvider();
        var missing = new FixtureProvider("uninstalled", "{}");
        await WorkstationBackup.CreateAsync(path, missingModule ? [app, missing] : [app], source, _ => { });
        byte[] original = File.ReadAllBytes(path);
        Assert.False(StartupFileOpenPolicy.ShouldOpenBeforeMainWindow(path));
        Assert.Equal(StartupUpdateOutcome.NotHandled,
            StartupUpdatePackageHandler.DispatchPackage(path, (_, _) => throw new InvalidOperationException()));
        WpfTestHost.Invoke(() =>
        {
            AssemblyHandler.GetInstance().RegisterAssembly(typeof(ApplicationSettingsBackupProvider).Assembly);
            var catalog = new AssemblyHandler(registeredAssembliesOnly: true);
            catalog.RegisterAssembly(typeof(WorkstationBackupFileProcessor).Assembly);
            var factory = new FileProcessorFactory(catalog);
            Assert.False(factory.TryOpenFileAction(FileInTest("archive.sql")).Handled);
            string? title = null;
            bool? hasToggle = null, canStart = null, canPreview = null;
            BackupItem[] rows = [];
            var pending = Dispatcher.CurrentDispatcher.InvokeAsync(() =>
            {
                var view = Application.Current.Windows.OfType<WorkstationBackupWindow>().FirstOrDefault(w => w.IsVisible);
                if (view == null) return;
                try
                {
                    title = view.Title;
                    var items = (ItemsControl)view.FindName("BackupItems");
                    rows = items.Items.OfType<BackupItem>().ToArray();
                    hasToggle = FindToggle(items) != null;
                    canStart = ((Button)view.FindName("StartButton")).IsEnabled;
                    canPreview = ((Button)view.FindName("PreviewButton")).IsEnabled;
                }
                finally { view.Close(); }
            }, DispatcherPriority.Loaded);
            var route = factory.TryOpenFileAction(path);
            pending.Abort();
            Assert.True(route.Handled);
            Assert.True(route.Succeeded, route.ErrorMessage);
            Assert.Equal(Engine.EngineLocalization.Get("恢复工位备份"), title);
            Assert.False(hasToggle);
            Assert.Equal(missingModule ? 2 : 1, rows.Length);
            Assert.True(rows[0].Available);
            if (missingModule) Assert.False(rows[1].Available);
            Assert.Equal(!missingModule, canStart);
            Assert.Equal(!missingModule, canPreview);
        });
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.False(Directory.Exists(source.BackupFolderPath));

        static CheckBox? FindToggle(DependencyObject root)
        {
            if (root is CheckBox box) return box;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                if (FindToggle(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
            return null;
        }
    }

    private sealed class FixtureProvider(string id, string text, int schema = 1, Action? onApply = null) : IWorkstationBackupProvider
    {
        public bool Applied { get; private set; }
        public string Id => id;
        public int SchemaVersion => schema;
        public string Text => text;
        public string Title => Id;
        public string Description => Id;
        public async Task<string> ExportAsync(WorkstationBackupRequest request)
        {
            await File.WriteAllTextAsync(request.Destination, Text);
            return "示例";
        }
        public void PrepareRestore(string payloadPath, WorkstationRestorePlan plan)
        {
            plan.AddOperation(Id, _ =>
            {
                Assert.Equal(Text, File.ReadAllText(payloadPath));
                Applied = true;
                onApply?.Invoke();
                return Task.CompletedTask;
            });
        }
    }

    public void Dispose() => folder.Delete(recursive: true);
}
