using ColorVision.Engine.Backup;
using ColorVision.Settings.Maintenance;
using Newtonsoft.Json.Linq;
using System.IO;
using System.IO.Compression;

namespace ColorVision.UI.Tests;

public sealed partial class WorkstationBackupTests
{
    [Fact]
    public void AutomaticScheduleDefaultsToWeeklyAndUsesElapsedTimeSinceTheLastSuccessfulFile()
    {
        var owner = Settings("first-run.json", "{}");
        owner.LoadConfigs();
        var config = owner.GetRequiredService<AutomaticBackupConfig>();
        Assert.True(config.Enabled);
        Assert.Null(config.NextDueUtc(null));
        var last = new DateTime(2026, 12, 27, 13, 30, 0, DateTimeKind.Utc);
        Assert.Equal(last.AddDays(7), config.NextDueUtc(last));
        config.IntervalDays = 3;
        Assert.Equal(last.AddDays(3), config.NextDueUtc(last));
        config.IntervalDays = 0;
        Assert.Equal(last.AddDays(7), config.NextDueUtc(last));
    }

    [Fact]
    public void DisabledScheduleAndCustomIntervalSurviveRestart()
    {
        var owner = Settings("local.json", "{}");
        owner.LoadConfigs();
        var config = owner.GetRequiredService<AutomaticBackupConfig>();
        config.Enabled = false;
        config.IntervalDays = 30;
        owner.SaveConfigs();

        var reopened = new ConfigHandler { ConfigFilePath = owner.ConfigFilePath, BackupFolderPath = owner.BackupFolderPath };
        reopened.LoadConfigs();
        var saved = reopened.GetRequiredService<AutomaticBackupConfig>();
        Assert.False(saved.Enabled);
        Assert.Equal(30, saved.IntervalDays);
    }

    [Fact]
    public void LegacyFullBackupPreferenceKeepsOnlyTheSchedule()
    {
        var owner = Settings("legacy.json", """
            {"ColorVision.Engine.Backup.AutomaticBackupConfig":{"Enabled":true,"IntervalDays":14,"FullDatabase":true}}
            """);
        owner.LoadConfigs();
        var settings = owner.GetRequiredService<AutomaticBackupConfig>();
        Assert.True(settings.Enabled);
        Assert.Equal(14, settings.IntervalDays);
        owner.SaveConfigs();
        var saved = JObject.Parse(File.ReadAllText(owner.ConfigFilePath));
        Assert.Null(saved["ColorVision.Engine.Backup.AutomaticBackupConfig"]!["FullDatabase"]);
    }

    [Fact]
    public async Task AutomaticBackupKeepsOneVerifiedFileAndLeavesManualBackupsAlone()
    {
        var owner = Settings("settings.json", """{"SearchConfig":{"EnableMenuIndex":true}}""");
        var sql = new FixtureProvider("mysql", "original database");
        var app = new ApplicationSettingsBackupProvider();
        var manual = FileInTest("manual.xbak");
        await WorkstationBackup.CreateAsync(manual, [sql, app], owner, _ => { });
        var manualBytes = File.ReadAllBytes(manual);

        var path = AutomaticBackupService.FilePath(folder.FullName);
        Assert.Equal(Path.Combine(folder.FullName, "Auto", "ColorVision_Auto.xbak"), path);
        await AutomaticBackupService.SaveAsync(folder.FullName, [sql, app], owner, _ => { });
        byte[] good = File.ReadAllBytes(path);
        var changed = new FixtureProvider("mysql", "new database");
        // A disconnected source or unloaded provider must not silently overwrite a more complete backup.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AutomaticBackupService.SaveAsync(folder.FullName, [changed], owner, _ => { }));
        Assert.Equal(good, File.ReadAllBytes(path));
        var empty = Settings("empty.json", "{}");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AutomaticBackupService.SaveAsync(folder.FullName, [changed, app], empty, _ => { }));
        Assert.Equal(good, File.ReadAllBytes(path));
        using (var opened = new WorkstationArchive(path))
        {
            Assert.Equal("migration", opened.Manifest.DatabaseScope);
            var error = await Record.ExceptionAsync(() =>
                AutomaticBackupService.SaveAsync(folder.FullName, [changed, app], owner, _ => { }));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        }
        Assert.Equal(good, File.ReadAllBytes(path));
        await AutomaticBackupService.SaveAsync(folder.FullName, [changed, app], owner, _ => { });
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
        Assert.Equal(manualBytes, File.ReadAllBytes(manual));
        using var latest = new WorkstationArchive(path);
        Assert.Equal("migration", latest.Manifest.DatabaseScope);
        var result = Settings("target.json", "{}");
        await WorkstationBackup.RestoreAsync(latest, [changed, app], result, _ => { });
        Assert.True(changed.Applied);
        Assert.True(result.GetRequiredService<Search.SearchConfig>().EnableMenuIndex);
    }

    [Fact]
    public async Task OnlySuccessfulAutomaticBackupsCleanUpInterruptedTemporaryWrites()
    {
        var config = Settings("settings.json", "{}");
        var path = AutomaticBackupService.FilePath(folder.FullName);
        string directory = Directory.CreateDirectory(Path.GetDirectoryName(path)!).FullName;
        string pending = $"{path}.{Guid.NewGuid():N}.pending";
        string interrupted = $"{path}.{Guid.NewGuid():N}.pending.{Guid.NewGuid():N}.part";
        string unrelated = $"{path}.notes.pending";
        string other = $"{pending}.copy";
        foreach (var file in new[] { pending, interrupted, unrelated, other })
        {
            File.WriteAllText(file, "preserved until success");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));
        }

        var sql = new FixtureProvider("mysql", "-- recovery");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AutomaticBackupService.SaveAsync(folder.FullName, [sql, new ApplicationSettingsBackupProvider()], config, _ => { }));
        Assert.Equal(4, Directory.GetFiles(directory).Length);
        await AutomaticBackupService.SaveAsync(folder.FullName, [sql], config, _ => { });
        Assert.False(File.Exists(interrupted));
        Assert.False(File.Exists(pending));
        Assert.True(File.Exists(path));
        Assert.Equal("preserved until success", File.ReadAllText(unrelated));
        Assert.Equal("preserved until success", File.ReadAllText(other));
    }

    [Fact]
    public async Task VerificationRejectsCorruptAutomaticBackupPayloadBeforeReplacement()
    {
        var file = FileInTest("next.pending");
        await WorkstationBackup.CreateAsync(file, [new FixtureProvider("mysql", "-- A")], Settings("b.json", "{}"), _ => { });
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update))
        {
            using var script = zip.GetEntry("mysql/database.sql")!.Open();
            script.Write("-- B"u8);
        }
        Assert.Throws<InvalidDataException>(() => WorkstationArchive.VerifyPending(file));
    }

    [Fact]
    public async Task BackupRestoresSourceVisibilityAndLayoutWithoutKeepingTargetHiddenControls()
    {
        var source = Settings("layout.json", """
            {"DisPlayManagerConfig":{"StoreIndex":{"Camera-A":4,"Flow":0},"HiddenControls":["Sensor"],"PinnedControls":["Camera-A"],
            "Groups":[{"Id":"group-a","Name":"相机组","IsExpanded":true}],"ControlGroups":{"Camera-A":"group-a"},
            "ControlExpandedStates":{"Camera-A":false},"LastSelectedControlKey":"Flow"},
            "ColorVision.Engine.Backup.AutomaticBackupConfig":{"Enabled":true,"IntervalDays":1}}
            """);
        var provider = new ApplicationSettingsBackupProvider();
        string path = FileInTest("source.xbak");
        await WorkstationBackup.CreateAsync(path, [provider], source, _ => { });
        using var backup = new WorkstationArchive(path);
        Assert.Equal(2, Assert.Single(backup.Manifest.Parts).Schema);
        var target = Settings("target.json", """
            {"DisPlayManagerConfig":{"HiddenControls":["Flow","Camera-A"]},
             "ColorVision.UI.DisPlayManagerConfig":{"HiddenControls":["Flow","Camera-A"],"StoreIndex":{"Old":1}},
             "ColorVision.Engine.Backup.AutomaticBackupConfig":{"Enabled":false,"IntervalDays":14}}
            """);
        target.LoadConfigs();
        target.Configs[typeof(DisPlayManagerConfig)] = new DisPlayManagerConfig { HiddenControls = ["Flow","Camera-A"] };
        var before = File.ReadAllText(target.ConfigFilePath);
        await WorkstationBackup.RestoreAsync(backup, [provider], target, _ => { }, previewOnly: true);
        Assert.Equal(before, File.ReadAllText(target.ConfigFilePath));
        await WorkstationBackup.RestoreAsync(backup, [provider], target, _ => { });
        target.SaveConfigs();
        var current = JObject.Parse(File.ReadAllText(target.ConfigFilePath));
        Assert.Null(current["DisPlayManagerConfig"]);
        var layout = target.GetRequiredService<DisPlayManagerConfig>();
        Assert.Equal(["Sensor"], layout.HiddenControls);
        Assert.Equal(["Camera-A"], layout.PinnedControls);
        Assert.False(layout.ControlExpandedStates["Camera-A"]);
        Assert.Equal("相机组", Assert.Single(layout.Groups).Name);
        Assert.Equal("group-a", layout.ControlGroups["Camera-A"]);
        Assert.Equal(4, layout.StoreIndex["Camera-A"]);
        Assert.False(layout.StoreIndex.ContainsKey("Old"));
        Assert.Equal("Flow", layout.LastSelectedControlKey);
        Assert.False(target.GetRequiredService<AutomaticBackupConfig>().Enabled);
        Assert.Equal(14, target.GetRequiredService<AutomaticBackupConfig>().IntervalDays);
    }

    [Theory]
    [InlineData("""[{"Id":"g1","Name":"first"},{"Id":"g1","Name":"second"}]""")]
    [InlineData("""[{"Name":"missing ID"}]""")]
    public async Task InvalidDeviceLayoutIsRejectedBeforeDatabaseRestore(string groups)
    {
        var owner = Settings("layout.json", """{"DisPlayManagerConfig":{"HiddenControls":["camera"]}}""");
        var layout = new JObject { ["Groups"] = JArray.Parse(groups) };
        var settings = new JObject { ["ColorVision.UI.DisPlayManagerConfig"] = layout };
        var payload = new FixtureProvider("application", new JObject { ["settings"] = settings }.ToString(), schema: 2);
        var sql = new FixtureProvider("mysql", "-- migration");
        string path = FileInTest("invalid-layout.xbak");
        await WorkstationBackup.CreateAsync(path, [sql, payload], owner, _ => { });
        using var backup = new WorkstationArchive(path);
        var before = File.ReadAllBytes(owner.ConfigFilePath);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            WorkstationBackup.RestoreAsync(backup, [sql, new ApplicationSettingsBackupProvider()], owner, _ => { }));
        Assert.False(sql.Applied);
        Assert.Equal(before, File.ReadAllBytes(owner.ConfigFilePath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OldPackagesWithoutLayoutShowDevicesWhenMigratingDatabaseAndKeepLayoutForSettingsOnly(bool withDatabase)
    {
        var config = Settings("target.json", """{"DisPlayManagerConfig":{"HiddenControls":["Flow","Camera-A"]}}""");
        config.LoadConfigs();
        var oldApp = new FixtureProvider("application", """{"settings":{"ColorVision.UI.Search.SearchConfig":{"EnableMenuIndex":true}}}""");
        var sql = new FixtureProvider("mysql", "-- backup");
        string path = FileInTest("legacy.xbak");
        await WorkstationBackup.CreateAsync(path, withDatabase ? [sql, oldApp] : [oldApp], config, _ => { });
        using var backup = new WorkstationArchive(path);
        await WorkstationBackup.RestoreAsync(backup, [sql, new ApplicationSettingsBackupProvider()], config, _ => { });
        var layout = config.GetRequiredService<DisPlayManagerConfig>();
        Assert.Equal(withDatabase, sql.Applied);
        Assert.Equal(withDatabase ? 0 : 2, layout.HiddenControls.Count);
    }
}
