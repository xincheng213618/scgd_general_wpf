using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Services.Devices.Calibration;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using ColorVision.Engine.Services.Types;
using ColorVision.Themes;
using ColorVision.UI;
using ColorVision.UI.Authorizations;
using log4net;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

[Collection(AuthorizationStateTestGroup.CollectionName)]
public sealed class DeviceConfigurationOwnershipTests
{
    private const string OriginalCode = "offline-config-owner";

    private static void WithAudit(Action<MemoryAppender, ConfigHandler> verify) => AsAdministrator(() =>
    {
        var previousMode = DeviceConfigurationAudit.Mode;
        var previousConfig = ConfigService.Instance;
        var handler = new ConfigHandler { IsAutoSave = false };
        TestEnvironment.SetConfig(handler);
        var logger = (Logger)LogManager.GetLogger(typeof(DeviceConfigurationAudit)).Logger;
        var hierarchy = Assert.IsType<Hierarchy>(logger.Repository);
        bool wasConfigured = hierarchy.Configured;
        var previousLevel = logger.Level;
        var appender = new MemoryAppender();
        hierarchy.Configured = true;
        logger.Level = Level.Info;
        logger.AddAppender(appender);
        try { verify(appender, handler); }
        finally
        {
            DeviceConfigurationAudit.Mode = previousMode;
            logger.RemoveAppender(appender);
            appender.Close();
            logger.Level = previousLevel;
            hierarchy.Configured = wasConfigured;
            TestEnvironment.SetConfig(previousConfig);
        }
    });

    [Fact]
    public void DeviceAuditIsOffByDefaultAndDoesNotPreventEitherSave() => WithAudit((appender, handler) =>
    {
        Assert.Equal(DeviceConfigurationAuditMode.Disabled, DeviceConfigurationAudit.Mode);
        using var fixture = new Fixture(ServiceTypes.FilterWheel);
        using var device = new DeviceCfwPort(fixture.ReadRow("original"))
        {
            ResultDatabaseEndpoint = fixture.Original, RestartRequest = fixture.RecordRestart
        };
        device.CommitConfiguration(() => device.Config.SzComName = "COM19");
        var audit = new DeviceConfigurationAudit(device.DisplayConfig, [nameof(DisplayCfwPortConfig.UseLocalCfwPort)]);
        device.DisplayConfig.UseLocalCfwPort = true;
        audit.SaveDisplaySettings(device.Code, handler);

        Assert.Equal("COM19", JObject.Parse(fixture.ReadRow("original").Value!).Value<string>("SzComName"));
        Assert.Contains(nameof(DisplayCfwPortConfig.UseLocalCfwPort), File.ReadAllText(handler.ConfigFilePath));
        Assert.Empty(appender.GetEvents());
    });

    [Fact]
    public void DeviceAuditShowsStoredShutterFieldsEvenWhenTheEditorWasStale() => WithAudit((appender, _) =>
    {
        DeviceConfigurationAudit.Mode = DeviceConfigurationAuditMode.Plaintext;
        using var fixture = new Fixture(ServiceTypes.Spectrum);
        using var device = new DeviceService<ConfigSpectrum>(fixture.ReadRow("original"))
        {
            ResultDatabaseEndpoint = fixture.Original, RestartRequest = fixture.RecordRestart
        };
        device.Config.ShutterCfg.Addr = "COM10";
        device.Config.ServiceToken = "test-new-token";
        device.Config.SN = "test-new-license";
        var stored = JObject.FromObject(device.Config);
        stored["ShutterCfg"]!["OpenCmd"] = "b";
        stored["ShutterCfg"]!["CloseCmd"] = "a";
        stored["ShutterCfg"]!["DelayTime"] = 5000;
        stored["ServiceToken"] = "test-old-token";
        stored["SN"] = "test-old-license";
        fixture.WriteConfiguration(stored.ToString(Formatting.None));

        device.CommitConfiguration();
        device.SaveConfig();

        var entry = JObject.Parse(Assert.Single(appender.GetEvents()).RenderedMessage!);
        Assert.Equal(device.SysResourceModel.Id, entry.Value<int>("ResourceId"));
        Assert.Equal("TrySaveConfiguration", entry.Value<string>("Source"));
        Assert.False(entry.Value<bool?>("CachedJsonMatched"));
        var changes = ((JArray)entry["Changes"]!).ToDictionary(c => c.Value<string>("Setting")!);
        Assert.Equal(5, changes.Count);
        void Check(string key, string oldValue, string newValue)
        {
            var change = changes["ConfigSpectrum." + key];
            Assert.Equal("Modified", change.Value<string>("Operation"));
            Assert.Equal(oldValue, change.Value<string>("PreviousValue"));
            Assert.Equal(newValue, change.Value<string>("Value"));
        }
        Check("ShutterCfg.OpenCmd", "b", "a");
        Check("ShutterCfg.CloseCmd", "a", "b");
        Check("ServiceToken", "test-old-token", "test-new-token");
        Check("SN", "test-old-license", "test-new-license");
        var delay = changes["ConfigSpectrum.ShutterCfg.DelayTime"];
        Assert.Equal(5000, delay.Value<int>("PreviousValue"));
        Assert.Equal(1000, delay.Value<int>("Value"));
    });

    [Fact]
    public void DeviceAuditDistinguishesMissingNullAndIndexedValuesAndSkipsConflicts() => WithAudit((appender, _) =>
    {
        DeviceConfigurationAudit.Mode = DeviceConfigurationAuditMode.Plaintext;
        using var fixture = new Fixture();
        using var device = fixture.CreateDevice();
        var target = device.CaptureConfigurationTarget();
        fixture.WriteConfiguration("""{"Old":null,"Groups":[{"File":"old.dat"}],"List":[1]}""");
        Assert.True(target.TrySave(device, _ => """{"New":null,"Groups":[{"File":"new.dat"}],"List":[1,2]}"""));
        Assert.False(target.TrySave(device, _ =>
        {
            fixture.WriteConfiguration("""{"AnotherWriter":true}""");
            return """{"NotCommitted":true}""";
        }));

        var entry = JObject.Parse(Assert.Single(appender.GetEvents()).RenderedMessage!);
        Assert.Equal(nameof(DeviceAuditDistinguishesMissingNullAndIndexedValuesAndSkipsConflicts), entry.Value<string>("Source"));
        var changes = ((JArray)entry["Changes"]!).ToDictionary(c => c.Value<string>("Setting")!);
        Assert.Equal("Removed", changes["OfflineConfiguration.Old"].Value<string>("Operation"));
        Assert.Equal("Added", changes["OfflineConfiguration.New"].Value<string>("Operation"));
        Assert.Equal("old.dat", changes["OfflineConfiguration.Groups[0].File"].Value<string>("PreviousValue"));
        Assert.Equal("new.dat", changes["OfflineConfiguration.Groups[0].File"].Value<string>("Value"));
        Assert.True(JToken.DeepEquals(new JArray(1, 2), changes["OfflineConfiguration.List"]["Value"]));
    });

    [Fact]
    public void LocalAuditRecordsRenameAndCommittedBatchOnly() => WithAudit((appender, _) =>
    {
        DeviceConfigurationAudit.Mode = DeviceConfigurationAuditMode.Plaintext;
        using var fixture = new Fixture();
        var store = new SysResourceDao(new LocalTemplateStore(fixture.PathFor("local-audit")), () => false);
        var row = Resource("original");
        store.Save(row);
        using var device = new DeviceService<OfflineConfiguration>(row) { LocalConfigurationResourceDao = store };
        var target = device.CaptureConfigurationTarget();
        device.RenameDevice("renamed", target);
        Assert.True(DeviceConfigurationTarget.TrySaveBatch([(device, target)], (_, _) =>
            """{"Name":"renamed","Note":"2026-12-10T12:00:00.000Z"}""", out var changed));
        Assert.Same(device, Assert.Single(changed));
        Assert.True(DeviceConfigurationTarget.TrySaveBatch([(device, target)], (_, json) => json!, out var noChanges));
        Assert.Empty(noChanges);

        var events = appender.GetEvents().Select(entry => JObject.Parse(entry.RenderedMessage!)).ToArray();
        Assert.Equal(2, events.Length);
        Assert.Equal("RenameDevice", events[0].Value<string>("Source"));
        var rename = Assert.Single((JArray)events[0]["Changes"]!);
        Assert.Equal("original name", rename.Value<string>("PreviousValue"));
        Assert.Equal("renamed", rename.Value<string>("Value"));
        Assert.True(events[1].Value<bool?>("CachedJsonMatched"));
        Assert.Equal("TrySaveBatch", events[1].Value<string>("Source"));
        var note = Assert.Single((JArray)events[1]["Changes"]!);
        Assert.Equal("OfflineConfiguration.Note", note.Value<string>("Setting"));
        Assert.Contains("2026-12-10T12:00:00.000Z", appender.GetEvents()[1].RenderedMessage);
    });

    [Fact]
    public void DeviceConfigurationAuditRecordsPersistedChangesAndRedactsLicenseValues() => WithAudit((appender, handler) =>
    {
        DeviceConfigurationAudit.Mode = DeviceConfigurationAuditMode.Redacted;
        using var fixture = new Fixture(ServiceTypes.FilterWheel);
        fixture.WriteConfiguration(JsonConvert.SerializeObject(new ConfigCfwPort { IsAutoOpen = true }));
        using var device = new DeviceCfwPort(fixture.ReadRow("original"))
        {
            ResultDatabaseEndpoint = fixture.Original, RestartRequest = fixture.RecordRestart
        };
        device.CommitConfiguration(() =>
        {
            device.Config.IsAutoOpen = false;
            device.Config.SN = "license-value-must-not-appear";
        });
        var audit = new DeviceConfigurationAudit(device.DisplayConfig, [nameof(DisplayCfwPortConfig.UseLocalCfwPort)]);
        device.DisplayConfig.UseLocalCfwPort = true;
        audit.SaveDisplaySettings(device.Code, handler);
        new DeviceConfigurationAudit(device.DisplayConfig, [nameof(DisplayCfwPortConfig.UseLocalCfwPort)])
            .SaveDisplaySettings(device.Code, handler);
        var failedSave = new DeviceConfigurationAudit(device.DisplayConfig, [nameof(DisplayCfwPortConfig.UseLocalCfwPort)]);
        File.WriteAllText(handler.ConfigFilePath, string.Empty);
        device.DisplayConfig.UseLocalCfwPort = false;
        failedSave.SaveDisplaySettings(device.Code, handler);

        var events = appender.GetEvents().Select(entry => JObject.Parse(entry.RenderedMessage!)).ToArray();
        Assert.Equal(2, events.Length);
        Assert.All(events, entry =>
        {
            Assert.Equal("SettingsChanged", entry.Value<string>("Event"));
            Assert.Equal(OriginalCode, entry.Value<string>("DeviceCode"));
        });
        var serviceChanges = Assert.IsType<JArray>(events[0]["Changes"]).ToDictionary(change => change.Value<string>("Setting")!);
        Assert.Equal(2, serviceChanges.Count);
        Assert.True(serviceChanges["ConfigCfwPort.IsAutoOpen"].Value<bool>("PreviousValue"));
        Assert.False(serviceChanges["ConfigCfwPort.IsAutoOpen"].Value<bool>("Value"));
        Assert.Equal("[REDACTED]", serviceChanges["ConfigCfwPort.SN"].Value<string>("Value"));
        var displayChange = Assert.Single(Assert.IsType<JArray>(events[1]["Changes"]));
        Assert.Equal("DisplayCfwPortConfig.UseLocalCfwPort", displayChange.Value<string>("Setting"));
        Assert.False(displayChange.Value<bool>("PreviousValue"));
        Assert.True(displayChange.Value<bool>("Value"));
    });

    [Theory]
    [InlineData("current")]
    [InlineData("before-confirm")]
    [InlineData("during-copy")]
    public void GenericEditorCommitsOnlyToItsOpeningDatabase(string retirement) => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        using var device = fixture.CreateDevice();
        var dictionaries = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Add(dictionary);
        PropertyEditorWindow? editor = null;
        try
        {
            bool retiredBeforeConfirm = retirement == "before-confirm";
            bool retiredDuringCopy = retirement == "during-copy";
            int submitted = 0;
            Exception? saveError = null;
            editor = new PropertyEditorWindow(device.Config, PropertyEditorEditMode.Transactional);
            DeviceConfigurationTarget openingTarget = device.ProtectConfigurationEditor(editor);
            editor.Submitted += (_, _) =>
            {
                submitted++;
                saveError = Record.Exception(() => device.CommitConfiguration(expectedTarget: openingTarget));
            };
            ((DeviceServiceConfig)editor.EditConfig).Name = "edited name";
            if (retiredDuringCopy)
            {
                device.Config.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(DeviceServiceConfig.Name)) SwitchDatabase();
                };
            }
            if (retiredBeforeConfirm) SwitchDatabase();

            Assert.IsType<Button>(editor.FindName("ConfirmButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.Equal(retiredBeforeConfirm ? 0 : 1, submitted);
            Assert.Equal(retiredBeforeConfirm ? "original name" : "edited name", device.Config.Name);
            Assert.Equal(retirement == "current" ? "edited name" : "original name", device.Name);
            Assert.Equal(device.Name, fixture.ReadRow("original").Name);
            Assert.Equal("replacement name", fixture.ReadRow("replacement").Name);
            Assert.Equal(0, fixture.ReplacementOpens);
            if (retirement == "current")
                Assert.Equal(("type-original", "parent-original", OriginalCode), Assert.Single(fixture.Restarts));
            else
                Assert.Empty(fixture.Restarts);
            if (retiredBeforeConfirm)
                Assert.Equal(Visibility.Visible, Assert.IsType<TextBlock>(editor.FindName("SubmissionError")).Visibility);
            if (retiredDuringCopy)
                Assert.IsAssignableFrom<InvalidOperationException>(saveError);
            else
                Assert.Null(saveError);

            void SwitchDatabase()
            {
                fixture.RetireOriginal();
                device.ResultDatabaseEndpoint = fixture.Replacement;
            }
        }
        finally
        {
            editor?.Close();
            foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Remove(dictionary);
        }
    });

    [Fact]
    public void CalibrationDisplayEditSavesLocallyAndPreservesTheOtherSettings() => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        var previousConfig = ConfigService.Instance;
        var handler = new ConfigHandler { IsAutoSave = false };
        var dictionaries = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Add(dictionary);
        TestEnvironment.SetConfig(handler);
        CameraBoundDeviceConfigurationWindow? editor = null;
        try
        {
            using var device = fixture.CreateCalibrationDevice();
            Assert.False(device.DisplayConfig.IsAdvancedExposure);
            device.DisplayConfig.ExpTimeR = 42;
            device.DisplayConfig.IsAdvancedExposure = true;
            editor = device.CreateConfigurationEditor(owner: null);
            var fields = Assert.IsType<StackPanel>(editor.FindName("ConfigurationFields")).Children.OfType<DockPanel>();
            Assert.Equal(new[] { "Name", "CameraCode", "UseLocalCalibration" }, fields.Select(field => Assert.IsAssignableFrom<PropertyInfo>(field.Tag).Name));

            var localBackend = TypeDescriptor.GetProperties(editor.Draft)[nameof(DisplayCalibrationConfig.UseLocalCalibration)]!;
            localBackend.SetValue(editor.Draft, false);
            Assert.True(device.DisplayConfig.UseLocalCalibration);

            Assert.IsType<Button>(editor.FindName("ConfirmButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.False(device.DisplayConfig.UseLocalCalibration);
            Assert.True(device.DisplayConfig.IsAdvancedExposure);
            Assert.Equal(42d, device.DisplayConfig.ExpTimeR);
            var file = JObject.Parse(File.ReadAllText(handler.ConfigFilePath));
            var saved = file[ConfigSectionNames.GetSectionName(typeof(DisplayConfigManager))]!.ToObject<DisplayConfigManager>()!
                .GetDisplayConfig<DisplayCalibrationConfig>(OriginalCode);
            Assert.False(saved.UseLocalCalibration);
            Assert.True(saved.IsAdvancedExposure);
            Assert.Equal(0, fixture.OriginalOpens);
            Assert.Empty(fixture.Restarts);
        }
        finally
        {
            editor?.Close();
            TestEnvironment.SetConfig(previousConfig);
            foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Remove(dictionary);
        }
    });

    [Fact]
    public void AlgorithmEditorPersistsNameAndPhysicalCameraToItsOpeningDatabase() => AsAdministrator(() =>
    {
        using var fixture = new Fixture(ServiceTypes.Algorithm);
        using var device = fixture.CreateAlgorithmDevice();
        var dictionaries = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Add(dictionary);
        CameraBoundDeviceConfigurationWindow? editor = null;
        try
        {
            editor = device.CreateConfigurationEditor(owner: null);
            editor.Draft.Name = "renamed algorithm";
            editor.Draft.CameraCode = "physical-camera-code";
            Assert.Equal("original name", device.Config.Name);

            Assert.IsType<Button>(editor.FindName("ConfirmButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            var saved = fixture.ReadRow("original");
            Assert.Equal("renamed algorithm", saved.Name);
            Assert.Equal("physical-camera-code", JsonConvert.DeserializeObject<ConfigAlgorithm>(saved.Value)!.SN);
            Assert.Equal("replacement name", fixture.ReadRow("replacement").Name);
            Assert.Equal(("type-original", "parent-original", OriginalCode), Assert.Single(fixture.Restarts));
        }
        finally
        {
            editor?.Close();
            foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Remove(dictionary);
        }
    });

    [Fact]
    public void ChangingCodeUpdatesTheOriginalRowAndRestartsThroughItsParentAndDictionary() => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        using var device = fixture.CreateDevice();
        DeviceConfigurationTarget openingTarget = device.CaptureConfigurationTarget();
        Assert.True(device.TryAdmitConfigurationEdit(openingTarget, owner: null));
        int notifications = 0;
        device.ConfigChanged += (_, _) => notifications++;

        device.CommitConfiguration(() =>
        {
            device.Config.Name = "renamed";
            device.Config.Code = "offline-new-code";
        }, expectedTarget: openingTarget);

        var stored = fixture.ReadRow("original");
        Assert.Equal(("offline-new-code", "renamed"), (stored.Code, stored.Name));
        Assert.Equal((stored.Code, stored.Name), (device.Code, device.Name));
        var savedConfig = JsonConvert.DeserializeObject<DeviceServiceConfig>(stored.Value!)!;
        Assert.Equal((stored.Code, stored.Name), (savedConfig.Code, savedConfig.Name));
        Assert.Equal("original-remark", stored.Remark);
        Assert.Equal(1, notifications);
        Assert.Equal(("type-original", "parent-original", "offline-new-code"), Assert.Single(fixture.Restarts));

        fixture.Restarts.Clear();
        device.RestartRCService();
        Assert.Equal(("type-original", "parent-original", "offline-new-code"), Assert.Single(fixture.Restarts));
        Assert.Equal(OriginalCode, fixture.ReadRow("replacement").Code);
        Assert.Equal(0, fixture.ReplacementOpens);
    });

    [Fact]
    public void RenamingDeviceChangesOnlyTheStoredAndLiveNamesWithoutRestarting() => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        using var device = fixture.CreateDevice();
        DeviceConfigurationTarget target = device.CaptureConfigurationTarget();
        device.Config.SN = "in-memory SN";
        var latest = JObject.Parse("""
            {"Name":"original name","Code":"offline-config-owner","SN":"latest stored SN","FutureSetting":{"Port":5,"Values":[1,null,3]}}
            """);
        fixture.WriteConfiguration(latest.ToString(Formatting.None));
        var liveChanges = new List<string?>();
        device.PropertyChanged += (_, args) => liveChanges.Add(args.PropertyName);

        device.RenameDevice("new device name", target);

        SysResourceModel saved = fixture.ReadRow("original");
        Assert.Equal((OriginalCode, "new device name", "original-remark"), (saved.Code, saved.Name, saved.Remark));
        latest[nameof(DeviceServiceConfig.Name)] = "new device name";
        Assert.True(JToken.DeepEquals(latest, JObject.Parse(saved.Value!)));
        Assert.Equal((OriginalCode, saved.Name), (device.Code, device.Name));
        Assert.Equal((OriginalCode, saved.Name, "in-memory SN"), (device.Config.Code, device.Config.Name, device.Config.SN));
        Assert.Contains(nameof(DeviceService.Name), liveChanges);
        Assert.Equal("replacement name", fixture.ReadRow("replacement").Name);
        Assert.Equal(0, fixture.ReplacementOpens);
        Assert.Empty(fixture.Restarts);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RenamingDeviceRequiresCurrentPermissionAndConfigurationTarget(bool retireTarget) => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        using var device = fixture.CreateDevice();
        DeviceConfigurationTarget target = device.CaptureConfigurationTarget();
        if (retireTarget)
        {
            fixture.RetireOriginal();
            device.ResultDatabaseEndpoint = fixture.Replacement;
            Assert.ThrowsAny<InvalidOperationException>(() => device.RenameDevice("rejected name", target));
        }
        else
        {
            Authorization.Instance.PermissionMode = PermissionMode.User;
            Assert.Throws<AccessDeniedException>(() => device.RenameDevice("rejected name", target));
        }

        Assert.Equal(("original name", "original name"), (device.Name, device.Config.Name));
        SysResourceModel saved = fixture.ReadRow("original"), replacement = fixture.ReadRow("replacement");
        Assert.Equal((OriginalCode, "original name", "{}"), (saved.Code, saved.Name, saved.Value));
        Assert.Equal((OriginalCode, "replacement name", "{}"), (replacement.Code, replacement.Name, replacement.Value));
        Assert.Equal(0, fixture.OriginalOpens);
        Assert.Equal(0, fixture.ReplacementOpens);
        Assert.Empty(fixture.Restarts);
    });

    [Fact]
    public void RenamingLocalDeviceUsesItsCapturedStoreAfterTheGlobalStoreChanges() => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        var original = new SysResourceDao(new LocalTemplateStore(fixture.PathFor("local-original")), () => false);
        var replacement = new SysResourceDao(new LocalTemplateStore(fixture.PathFor("local-replacement")), () => false);
        SysResourceModel first = Resource("original"), other = Resource("replacement");
        original.Save(first);
        replacement.Save(other);
        Assert.True(first.Id <= -2);
        Assert.Equal(first.Id, other.Id);
        SysResourceDao previous = SysResourceDao.Instance;
        try
        {
            SysResourceDao.Instance = original;
            using var device = new DeviceService<OfflineConfiguration>(first) { RestartRequest = fixture.RecordRestart };
            DeviceConfigurationTarget target = device.CaptureConfigurationTarget();
            SysResourceDao.Instance = replacement;
            var latest = original.GetById(first.Id)!;
            latest.Value = """{"SN":"latest local SN","DriverData":{"Mode":2}}""";
            original.Save(latest);

            device.RenameDevice("local renamed device", target);

            SysResourceModel saved = original.GetById(first.Id)!;
            Assert.Equal((OriginalCode, "local renamed device"), (saved.Code, saved.Name));
            var expected = JObject.Parse(latest.Value!);
            expected[nameof(DeviceServiceConfig.Name)] = saved.Name;
            Assert.True(JToken.DeepEquals(expected, JObject.Parse(saved.Value!)));
            Assert.Equal((saved.Name, saved.Name), (device.Name, device.Config.Name));
            SysResourceModel untouched = replacement.GetById(other.Id)!;
            Assert.Equal((OriginalCode, "replacement name", "{}"), (untouched.Code, untouched.Name, untouched.Value));
            Assert.Empty(fixture.Restarts);
        }
        finally { SysResourceDao.Instance = previous; }
    });

    [Fact]
    public void RetiredDeviceCannotSaveOrRestartUsingACollidingResourceFromTheNewDatabase() => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        using var device = fixture.CreateDevice();
        DeviceConfigurationTarget openingTarget = device.CaptureConfigurationTarget();
        fixture.RetireOriginal();
        int notifications = 0;
        device.ConfigChanged += (_, _) => notifications++;
        device.Config.Name = "late edit";
        device.Config.Code = "late-code";

        Assert.False(device.TryAdmitConfigurationEdit(openingTarget, owner: null));
        Assert.ThrowsAny<InvalidOperationException>(device.SaveConfig);
        Assert.ThrowsAny<InvalidOperationException>(device.Save);
        device.RestartRCService();

        Assert.Equal((OriginalCode, "original name"), (device.Code, device.Name));
        SysResourceModel original = fixture.ReadRow("original"), replacement = fixture.ReadRow("replacement");
        Assert.Equal((OriginalCode, "original name", "{}"), (original.Code, original.Name, original.Value));
        Assert.Equal((OriginalCode, "replacement name", "{}"), (replacement.Code, replacement.Name, replacement.Value));
        Assert.Equal(0, notifications);
        Assert.Equal(0, fixture.OriginalOpens);
        Assert.Equal(0, fixture.ReplacementOpens);
        Assert.Empty(fixture.Restarts);
    });

    [Fact]
    public void ReloadRetiresTheDeviceEvenWhenTheDatabaseIsStillCurrent() => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        using var device = fixture.CreateDevice();
        var openingTarget = device.CaptureConfigurationTarget();
        device.RetireConfiguration();
        device.Config.Name = "old editor";

        Assert.True(fixture.Original.IsCurrent);
        Assert.False(device.TryAdmitConfigurationEdit(openingTarget, owner: null));
        Assert.ThrowsAny<InvalidOperationException>(device.Save);
        device.RestartRCService();

        Assert.Equal("original name", fixture.ReadRow("original").Name);
        Assert.Equal(0, fixture.OriginalOpens);
        Assert.Empty(fixture.Restarts);
    });

    [Fact]
    public void NegativeIdSavesToItsCapturedLocalStoreAfterTheGlobalStoreChanges() => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        bool connected = false;
        var original = new SysResourceDao(new LocalTemplateStore(fixture.PathFor("local-original")), () => connected);
        var replacement = new SysResourceDao(new LocalTemplateStore(fixture.PathFor("local-replacement")), () => false);
        SysResourceModel first = Resource("original"), other = Resource("replacement");
        original.Save(first);
        replacement.Save(other);
        Assert.True(first.Id <= -2);
        Assert.Equal(first.Id, other.Id);
        SysResourceDao previous = SysResourceDao.Instance;
        try
        {
            SysResourceDao.Instance = original;
            using var device = new DeviceService<OfflineConfiguration>(first) { RestartRequest = fixture.RecordRestart };
            SysResourceDao.Instance = replacement;
            connected = true;
            fixture.RetireOriginal();
            device.ResultDatabaseEndpoint = fixture.Replacement;
            device.Config.Name = "local edited name";
            device.Config.Code = "local-edited-code";

            device.Save();

            var stored = original.GetById(first.Id)!;
            Assert.Equal(("local-edited-code", "local edited name"), (stored.Code, stored.Name));
            Assert.Equal((stored.Code, stored.Name), (device.Code, device.Name));
            var untouched = replacement.GetById(other.Id)!;
            Assert.Equal((OriginalCode, "replacement name", "{}"), (untouched.Code, untouched.Name, untouched.Value));
            Assert.Equal(0, fixture.ReplacementOpens);
            Assert.Empty(fixture.Restarts);
        }
        finally { SysResourceDao.Instance = previous; }
    });

    private static void AsAdministrator(Action action) => WpfTestHost.Invoke(() =>
    {
        Authorization previous = Authorization.Instance;
        try
        {
            Authorization.Instance = new Authorization { PermissionMode = PermissionMode.Administrator };
            action();
        }
        finally { Authorization.Instance = previous; }
    });

    private static SysResourceModel Resource(string store) => new()
    {
        Code = OriginalCode, Name = $"{store} name", Remark = $"{store}-remark", TenantId = 7,
        Type = (int)ServiceTypes.Calibration, Value = "{}"
    };

    private sealed class OfflineConfiguration : DeviceServiceConfig
    {
        public OfflineConfiguration() { }

        // Avoid opening the real physical-camera selector while building the generic editor.
        [Browsable(false)]
        public override string SN { get => base.SN; set => base.SN = value; }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-device-configuration-");
        private readonly ServiceTypes serviceType;
        private MySqlConnectedEndpoint active;
        private readonly SysResourceModel first;

        internal Fixture(ServiceTypes serviceType = ServiceTypes.Calibration)
        {
            this.serviceType = serviceType;
            Original = new MySqlConnectedEndpoint(IsCurrent, () => { OriginalOpens++; return Open("original"); });
            Replacement = new MySqlConnectedEndpoint(IsCurrent, () => { ReplacementOpens++; return Open("replacement"); });
            active = Original;
            try
            {
                first = Seed("original");
                Assert.Equal(first.Id, Seed("replacement").Id);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal MySqlConnectedEndpoint Original { get; }
        internal MySqlConnectedEndpoint Replacement { get; }
        internal int OriginalOpens { get; private set; }
        internal int ReplacementOpens { get; private set; }
        internal List<(string Type, string Parent, string Device)> Restarts { get; } = [];

        internal DeviceService<OfflineConfiguration> CreateDevice() => new(first)
        {
            ResultDatabaseEndpoint = Original, RestartRequest = RecordRestart
        };

        internal DeviceCalibration CreateCalibrationDevice() => new(first)
        {
            ResultDatabaseEndpoint = Original, RestartRequest = RecordRestart
        };

        internal DeviceAlgorithm CreateAlgorithmDevice() => new(first)
        {
            ResultDatabaseEndpoint = Original, RestartRequest = RecordRestart
        };

        internal void RetireOriginal() => active = Replacement;
        internal void RecordRestart(string type, string parent, string device) => Restarts.Add((type, parent, device));
        private bool IsCurrent(MySqlConnectedEndpoint endpoint) => ReferenceEquals(endpoint, active);

        internal SysResourceModel ReadRow(string store)
        {
            using var db = Open(store);
            return db.Queryable<SysResourceModel>().InSingle(first.Id);
        }

        internal void WriteConfiguration(string value)
        {
            using var db = Open("original");
            Assert.Equal(1, db.Updateable<SysResourceModel>().SetColumns(row => row.Value == value)
                .Where(row => row.Id == first.Id).ExecuteCommand());
        }

        private SysResourceModel Seed(string store)
        {
            using var db = Open(store);
            db.CodeFirst.InitTables<SysResourceModel>();
            db.Ado.ExecuteCommand("CREATE TABLE t_scgd_sys_dictionary (id INTEGER PRIMARY KEY, [key] TEXT, pid INTEGER, val INTEGER)");
            db.Ado.ExecuteCommand("INSERT INTO t_scgd_sys_dictionary ([key], pid, val) VALUES (@route, 1, @type)",
                new { route = $"type-{store}", type = (int)serviceType });
            var row = Resource(store);
            row.Type = (int)serviceType;
            row.Pid = db.Insertable(new SysResourceModel { Code = $"parent-{store}", Name = "Parent" }).ExecuteReturnIdentity();
            row.Id = db.Insertable(row).ExecuteReturnIdentity();
            return row;
        }

        internal string PathFor(string store) => Path.Combine(directory.FullName, store + ".db");

        private SqlSugarClient Open(string store) => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={PathFor(store)};Pooling=False", DbType = DbType.Sqlite,
            IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute
        });

        public void Dispose()
        {
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }
}
