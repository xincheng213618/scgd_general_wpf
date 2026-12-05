using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.Calibration;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.Devices.SMU.Configs;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using ColorVision.Engine.Services.Terminal;
using ColorVision.Engine.Services.Types;
using ColorVision.UI;
using ColorVision.UI.Authorizations;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

namespace ColorVision.UI.Tests;

[Collection(AuthorizationStateTestGroup.CollectionName)]
public sealed class TerminalConfigurationOwnershipTests
{
    private const string TerminalCode = "offline-terminal-owner";
    private const string ChildCode = "DEV.Calibration.Default";
    private const string FutureTimestamp = "2026-10-02T12:34:56.1234567+08:00";

    [Fact]
    public void RetiredEditorCannotRenameOrReloadACollidingTerminal() => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        var terminal = fixture.Terminal;
        TerminalConfigurationTarget openingTarget = terminal.CaptureConfigurationTarget();
        int reloadRequests = 0, notifications = 0;
        terminal.ReloadRequest = (_, _, _) => { reloadRequests++; return true; };
        terminal.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(TerminalService.Name)) notifications++; };
        fixture.SwitchDatabase();
        terminal.ResourceDatabaseEndpoint = fixture.Replacement;

        Assert.ThrowsAny<InvalidOperationException>(() => terminal.Rename("stale editor", openingTarget));
        Assert.False(terminal.TryReloadDevices(openingTarget));
        terminal.ResourceDatabaseEndpoint = fixture.Original;
        terminal.Config.Name = "stale explicit save";
        Assert.ThrowsAny<InvalidOperationException>(terminal.Save);

        Assert.Equal("original", terminal.Name);
        Assert.Equal("stale explicit save", terminal.Config.Name);
        Assert.Equal("original", fixture.ReadTerminal("original").Name);
        Assert.Equal("replacement", fixture.ReadTerminal("replacement").Name);
        Assert.Equal(0, notifications);
        Assert.Equal(0, reloadRequests);
        Assert.Equal(0, fixture.OriginalOpens);
        Assert.Equal(0, fixture.ReplacementOpens);
    });

    [Fact]
    public void ExplicitSaveWritesTheCompleteConfigToItsOwnerWithoutReloadingDevices() => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        var terminal = fixture.Terminal;
        var replacement = fixture.ReadTerminal("replacement");
        int reloads = 0;
        terminal.ReloadRequest = (_, _, _) => { reloads++; return true; };
        terminal.Config.Code = "offline-edited-code";
        terminal.Config.Name = "edited terminal name";
        terminal.Config.ServiceType = ServiceTypes.Calibration;
        terminal.Config.SendTopic = "updated/command";
        terminal.Config.SubscribeTopic = "updated/status";
        terminal.Config.ServiceToken = "synthetic-configuration-value";
        var expectedJson = JObject.FromObject(terminal.Config);

        terminal.Save();

        var saved = fixture.ReadTerminal("original");
        Assert.Equal(("offline-edited-code", "edited terminal name"), (saved.Code, saved.Name));
        Assert.Equal((saved.Code, saved.Name), (terminal.Code, terminal.Name));
        Assert.True(JToken.DeepEquals(expectedJson, ReadJson(saved.Value!)));
        Assert.Equal("original-metadata", saved.Remark);
        var unchanged = fixture.ReadTerminal("replacement");
        Assert.Equal((replacement.Code, replacement.Name, replacement.Value), (unchanged.Code, unchanged.Name, unchanged.Value));
        Assert.Equal(0, reloads);
        Assert.Equal(0, fixture.ReplacementOpens);
    });

    [Fact]
    public void RenamePreservesStoredJsonAndRefreshReloadsOnlyItsActiveDevicesWithoutSaving() => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        var terminal = fixture.Terminal;
        fixture.SeedReloadDevices();
        var target = terminal.CaptureConfigurationTarget();
        var original = fixture.ReadTerminal("original");
        var reloads = new List<((string TypeCode, string ServiceCode) Route, string[] Devices)>();
        Func<bool>? dispatchGuard = null;
        terminal.ReloadRequest = (route, devices, canDispatch) =>
        {
            reloads.Add((route, devices.ToArray()));
            dispatchGuard = canDispatch;
            return canDispatch();
        };

        terminal.Rename("renamed", target);

        var renamed = fixture.ReadTerminal("original");
        JObject expected = ReadJson(original.Value!);
        expected["Name"] = "renamed";
        Assert.True(JToken.DeepEquals(expected, ReadJson(renamed.Value!)));
        Assert.Contains(FutureTimestamp, renamed.Value);
        Assert.Equal((original.Id, original.Code, original.Type, original.TenantId, original.Remark),
            (renamed.Id, renamed.Code, renamed.Type, renamed.TenantId, renamed.Remark));
        Assert.Equal("renamed", terminal.Name);
        Assert.Equal("renamed", terminal.Config.Name);
        Assert.Empty(reloads);

        terminal.Config.Name = "unsaved draft";
        Assert.True(terminal.RefreshCommand.CanExecute(null));
        terminal.RefreshCommand.Execute(null);

        var reload = Assert.Single(reloads);
        Assert.Equal(("type-original", TerminalCode), reload.Route);
        Assert.Equal(new[] { "DEV.Calibration.Offline.A", "DEV.Calibration.Offline.B" },
            reload.Devices.OrderBy(code => code, StringComparer.Ordinal));
        Assert.NotNull(dispatchGuard);
        Assert.True(dispatchGuard());
        var afterRefresh = fixture.ReadTerminal("original");
        Assert.Equal((renamed.Name, renamed.Value), (afterRefresh.Name, afterRefresh.Value));
        terminal.Save();
        Assert.Equal("unsaved draft", fixture.ReadTerminal("original").Name);
        Assert.Single(reloads);
        Assert.Equal("replacement", fixture.ReadTerminal("replacement").Name);
        Assert.Equal(0, fixture.ReplacementOpens);

        Assert.True(dispatchGuard());
        fixture.SwitchDatabase();
        Assert.False(dispatchGuard());
    });

    [Fact]
    public void EmptyTerminalDoesNotSubmitADeviceReload() => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        int reloads = 0;
        fixture.Terminal.ReloadRequest = (_, _, _) => { reloads++; return true; };

        fixture.Terminal.TryReloadDevices();

        Assert.Equal(0, reloads);
        Assert.Equal(0, fixture.ReplacementOpens);
    });

    [Fact]
    public void ChildCreationRejectsARetiredConfigurationSource() => AsAdministrator(() =>
    {
        using var fixture = new Fixture(tenantId: 0);
        int configPreparations = 0;
        var factory = CreateChildFactory((_, _) => configPreparations++);
        fixture.SwitchDatabase();

        Assert.Equal(TerminalDeviceCreation.Status.SourceChanged, fixture.CreateRemote(factory, out var saved));

        Assert.Null(saved);
        Assert.Equal(0, configPreparations);
        Assert.Equal(0, fixture.OriginalOpens);
        Assert.Equal(0, fixture.ReplacementOpens);
        Assert.Empty(fixture.ReadChildren("original"));
        Assert.Empty(fixture.ReadChildren("replacement"));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RemoteCreationResolvesOneParentAndAllocatesSuccessiveCodes(bool hasParent) => AsAdministrator(() =>
    {
        using var fixture = new Fixture(tenantId: 0);
        if (!hasParent) fixture.RemoveOriginalTerminal();
        var factory = CreateChildFactory();

        Assert.Equal(TerminalDeviceCreation.Status.Saved,
            fixture.CreateRemote(factory, out var saved, _ => ("live/command", "live/status")));

        Assert.NotNull(saved);
        Assert.Equal(!hasParent, saved.NewParent);
        var rows = fixture.ReadResources("original");
        var parent = Assert.Single(rows, row => row.Pid == null);
        var child = Assert.Single(rows, row => row.Pid != null);
        Assert.Equal(hasParent ? TerminalCode : "SVR.Calibration.Default", parent.Code);
        Assert.Equal(((int?)parent.Id, (int)ServiceTypes.Calibration, ChildCode, "new child", parent.TenantId),
            (child.Pid, child.Type, child.Code, child.Name, child.TenantId));
        Assert.Equal(child.Id, saved.Device.Id);
        var config = JsonConvert.DeserializeObject<DeviceServiceConfig>(child.Value!)!;
        Assert.Equal((ChildCode, "new child"), (config.Code, config.Name));
        Assert.Equal(hasParent ? ("live/command", "live/status") :
            ("Calibration/SVR.Calibration.Default/CMD/RC_local", "Calibration/SVR.Calibration.Default/STATUS/RC_local"),
            (config.SendTopic, config.SubscribeTopic));
        Assert.Equal(TerminalDeviceCreation.Status.Saved, fixture.CreateRemote(factory, out var next));
        Assert.Equal("DEV.Calibration.Default1", next!.Device.Code);
        Assert.Equal(parent.Id, next.Device.Pid);
        Assert.False(next.NewParent);
        Assert.Equal(3, fixture.ReadResources("original").Count);
        Assert.Empty(fixture.ReadChildren("replacement"));
        Assert.Equal(0, fixture.ReplacementOpens);
    });

    [Theory]
    [InlineData(null, @"D:\CVTest")]
    [InlineData(@"E:\LocalPreference", @"E:\LocalPreference")]
    public void ChildCreationUsesTheLocalDataPath(string? configuredPath, string expectedPath) => AsAdministrator(() =>
    {
        using var fixture = new Fixture(tenantId: 0);
        fixture.SeedDataDevice("original", @"C:\offline-test\original");
        Assert.True(DeviceServiceFactoryRegistry.TryGetFactory(ServiceTypes.Calibration, out var factory));
        var configHandler = fixture.CreateLocalConfigHandler();
        if (configuredPath != null)
        {
            Assert.True(configHandler.TrySave(new DeviceDataPathSettings { DataBasePath = configuredPath }, out string error), error);
            configHandler.LoadConfigs();
        }

        var previous = ConfigService.Instance;
        TerminalDeviceCreation.CreatedDeviceResources? saved;
        try
        {
            ConfigService.SetInstance(configHandler);
            Assert.Equal(TerminalDeviceCreation.Status.Saved, fixture.CreateRemote(factory!, out saved));
        }
        finally { ConfigService.SetInstance(previous); }

        var children = fixture.ReadChildren("original");
        var child = Assert.Single(children, row => row.Code == ChildCode);
        Assert.Equal(saved!.Device.Id, child.Id);
        Assert.Equal(expectedPath, JsonConvert.DeserializeObject<ConfigCalibration>(child.Value!)!.FileServerCfg.DataBasePath);
        var existing = Assert.Single(children, row => row.Code == "offline-existing-data-device");
        Assert.Equal(@"C:\offline-test\original", JsonConvert.DeserializeObject<ConfigCalibration>(existing.Value!)!.FileServerCfg.DataBasePath);
        Assert.Empty(fixture.ReadChildren("replacement"));
        Assert.Equal(0, fixture.ReplacementOpens);
    });

    [Fact]
    public void FirstCreationRollsBackTheNewParentAndDeviceIfTheSourceRetires() => AsAdministrator(() =>
    {
        using var fixture = new Fixture(tenantId: 0);
        fixture.RemoveOriginalTerminal();
        int inserts = 0;
        fixture.AfterOriginalSql = sql =>
        {
            if (!sql.Contains("INSERT", StringComparison.OrdinalIgnoreCase)
                || !sql.Contains("t_scgd_sys_resource", StringComparison.OrdinalIgnoreCase)) return;
            if (++inserts == 2) fixture.SwitchDatabase();
        };

        Assert.Equal(TerminalDeviceCreation.Status.SourceChanged, fixture.CreateRemote(CreateChildFactory(), out var saved));

        Assert.Equal(2, inserts);
        Assert.Null(saved);
        Assert.Empty(fixture.ReadResources("original"));
        Assert.Empty(fixture.ReadChildren("replacement"));
        Assert.Equal(0, fixture.ReplacementOpens);
    });

    [Fact]
    public void ChildCreationUsesTheDefaultLicenseFromItsOwningDatabase() => AsAdministrator(() =>
    {
        using var fixture = new Fixture(ServiceTypes.SMU, tenantId: 0);
        fixture.SeedLicense("original", "offline-camera-a");
        fixture.SeedLicense("replacement", "offline-camera-b");
        var factory = CreateChildFactory(serviceType: ServiceTypes.SMU);

        Assert.Equal(TerminalDeviceCreation.Status.Saved, fixture.CreateRemote(factory, out var saved));

        var child = Assert.Single(fixture.ReadChildren("original"));
        Assert.Equal(child.Id, saved!.Device.Id);
        Assert.Equal("offline-camera-a", ReadJson(child.Value!).Value<string>(nameof(DeviceServiceConfig.SN)));
        Assert.Empty(fixture.ReadChildren("replacement"));
        Assert.Equal(0, fixture.ReplacementOpens);
    });

    [Fact]
    public void WizardKeepsAnExplicitValidLicenseAndRechecksItAtSave() => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        var resources = fixture.CreateLocalDao("wizard-licenses");
        var licenses = new PhyLicenseDao(resources.LocalResourceStore, () => false);
        var preferred = AddLicense("longest", 90);
        var alternative = AddLicense("selected", 30);
        Assert.True(DeviceServiceFactoryRegistry.TryGetFactory(ServiceTypes.Algorithm, out var factory));
        var draft = new DeviceCreationDraft(factory!);
        draft.InitializeCameraLicense(preferred.MacAddress!);
        Assert.False(draft.CaptureChanges().ContainsKey(nameof(DeviceServiceConfig.SN)));
        draft.Config.SN = alternative.MacAddress!;

        Assert.Equal(TerminalDeviceCreation.Status.Saved, Create(out var saved));
        Assert.Equal("selected", ReadJson(saved!.Device.Value!).Value<string>(nameof(DeviceServiceConfig.SN)));

        licenses.DeleteById(alternative.Id);
        Assert.Throws<DeviceCreationValidationException>(() => Create(out _));
        Assert.Single(resources.GetAllByPid(saved.Parent.Id));

        TerminalDeviceCreation.Status Create(out TerminalDeviceCreation.CreatedDeviceResources? result) =>
            TerminalDeviceCreation.Persist(resources, null, "service-type:7", factory!, "Algorithm", () => true, out result, draft: draft);

        LicenseModel AddLicense(string serial, int days)
        {
            string content = JsonConvert.SerializeObject(new ColorVisionLicense
            {
                DeviceMode = "Offline",
                ExpiryDate = DateTimeOffset.UtcNow.AddDays(days).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
            var license = new LicenseModel { MacAddress = serial, LicenseValue = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)) };
            licenses.Save(license);
            return license;
        }
    });

    [Fact]
    public void LocalRenameRetainsItsOwnerButDeviceCreationRejectsAChangedSource() => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        var original = fixture.CreateLocalDao("local-original");
        var replacement = fixture.CreateLocalDao("local-replacement");
        var first = CreateTerminalRow("local-original");
        var second = CreateTerminalRow("local-replacement");
        original.Save(first);
        replacement.Save(second);
        Assert.True(first.Id <= -2);
        Assert.Equal(first.Id, second.Id);
        var terminal = new TerminalService(first, CreateTransport()) { LocalConfigurationResourceDao = original };
        var target = terminal.CaptureConfigurationTarget();
        int reloadRequests = 0;
        terminal.ReloadRequest = (_, _, _) => { reloadRequests++; return true; };
        SysResourceDao previous = SysResourceDao.Instance;
        try
        {
            SysResourceDao.Instance = replacement;
            terminal.Rename("local renamed", target);
            Assert.False(terminal.TryReloadDevices(target));
            Assert.Equal(TerminalDeviceCreation.Status.SourceChanged,
                TerminalDeviceCreation.Persist(original, null, "service-type:9", CreateChildFactory(), "local child",
                    () => ReferenceEquals(SysResourceDao.Instance, original), out var saved));
            Assert.Null(saved);
            Assert.Empty(original.GetAllByPid(first.Id));
            Assert.Equal("local renamed", original.GetById(first.Id)?.Name);
            Assert.Equal("local-replacement", replacement.GetById(second.Id)?.Name);
            Assert.Empty(replacement.GetAllByPid(second.Id));
            Assert.Equal(0, reloadRequests);
        }
        finally { SysResourceDao.Instance = previous; }
    });

    [Fact]
    public void LocalFirstDeviceCreatesOneParentAndLaterDevicesReuseIt() => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        var local = fixture.CreateLocalDao("first-local-device");
        var factory = CreateChildFactory(serviceType: ServiceTypes.SMU);
        TerminalDeviceCreation.Status Create(string name, out TerminalDeviceCreation.CreatedDeviceResources? saved) =>
            TerminalDeviceCreation.Persist(local, null, "service-type:4", factory, name, () => true, out saved);

        Assert.Equal(TerminalDeviceCreation.Status.Saved, Create("first", out var first));
        Assert.True(first!.NewParent);
        Assert.True(SysResourceDao.IsLocalId(first.Parent.Id));
        Assert.Equal("SVR.SMU.Default", first.Parent.Code);
        Assert.Equal("DEV.SMU.Default", first.Device.Code);
        first.Device.IsDelete = true;
        local.Save(first.Device);
        Assert.Equal("SMU/SVR.SMU.Default/CMD/RC_local", ReadJson(first.Device.Value!).Value<string>(nameof(DeviceServiceConfig.SendTopic)));
        first.Parent.IsEnable = false;
        local.Save(first.Parent);
        var extraLegacyParent = CreateTerminalRow("legacy", ServiceTypes.SMU);
        extraLegacyParent.TenantId = 0;
        local.Save(extraLegacyParent);

        Assert.Equal(TerminalDeviceCreation.Status.Saved, Create("second", out var second));
        Assert.False(second!.NewParent);
        Assert.Equal(first.Parent.Id, second.Device.Pid);
        Assert.Equal("DEV.SMU.Default1", second.Device.Code);
        Assert.Equal(2, local.GetAllByPid(first.Parent.Id).Count);
        Assert.Empty(local.GetAllByPid(extraLegacyParent.Id));
        Assert.Equal(2, local.GetLocal().Count(row => row.Pid == null));
    });

    private static DeviceServiceFactory<DeviceServiceConfig> CreateChildFactory(Action<DeviceServiceConfig, DeviceServiceCreateContext>? configure = null,
        ServiceTypes serviceType = ServiceTypes.Calibration) =>
        new(serviceType, _ => throw new InvalidOperationException("Persistence must complete before device activation."), configure);

    [Fact]
    public void WizardPersistsEditedSmuAddressWithoutReplacingDeviceCodeOrTopics() => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        var local = fixture.CreateLocalDao("wizard-smu");
        Assert.True(DeviceServiceFactoryRegistry.TryGetFactory(ServiceTypes.SMU, out var factory));
        var draft = new DeviceCreationDraft(factory!);
        var smu = Assert.IsType<ConfigSMU>(draft.Config);
        smu.DevType = cvColorVision.Pss_Type.Keithley_2400;
        smu.SerialPort = "com8";

        Assert.Empty(local.GetLocal());
        Assert.Equal(TerminalDeviceCreation.Status.Saved,
            TerminalDeviceCreation.Persist(local, null, "service-type:4", factory!, "Right", () => true,
                out var created, draft: draft));

        var row = Assert.Single(local.GetAllByPid(created!.Parent.Id));
        var saved = JsonConvert.DeserializeObject<ConfigSMU>(row.Value!)!;
        Assert.Equal(("DEV.SMU.Default", "Right", "COM8", "SMU/SVR.SMU.Default/CMD/RC_local"),
            (saved.Code, saved.Name, saved.Id, saved.SendTopic));
        Assert.Equal("com8", smu.Id);
    });

    [Fact]
    public void WizardResolvesPhysicalCameraFromTheDestinationAndRejectsASecondBinding() => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        var local = fixture.CreateLocalDao("wizard-camera");
        const string physicalCode = "offline-physical-camera";
        var physical = new SysResourceModel { Code = physicalCode, Name = physicalCode, Type = (int)ServiceTypes.PhyCamera,
            Value = JsonConvert.SerializeObject(new ConfigPhyCamera { CameraID = "offline-serial" }) };
        local.Save(physical);
        Assert.True(DeviceServiceFactoryRegistry.TryGetFactory(ServiceTypes.Camera, out var factory));
        var draft = new DeviceCreationDraft(factory!);
        var camera = Assert.IsType<ConfigCamera>(draft.Config);
        camera.CameraCode = physicalCode;

        TerminalDeviceCreation.Status Create(string name, out TerminalDeviceCreation.CreatedDeviceResources? saved) =>
            TerminalDeviceCreation.Persist(local, null, "service-type:1", factory!, name, () => true, out saved, draft: draft);

        Assert.Equal(TerminalDeviceCreation.Status.Saved, Create(ChildCode, out var created));
        var config = JsonConvert.DeserializeObject<ConfigCamera>(created!.Device.Value!)!;
        Assert.Equal((physicalCode, "offline-serial"), (config.CameraCode, config.CameraID));

        Assert.Throws<DeviceCreationValidationException>(() => Create("different-code", out _));
        Assert.Single(local.GetAllByPid(created.Parent.Id));
    });

    private static MQTTServiceTerminalBase CreateTransport() =>
        (OfflineTransport)RuntimeHelpers.GetUninitializedObject(typeof(OfflineTransport));

    private static JObject ReadJson(string json) => JsonConvert.DeserializeObject<JObject>(json,
        new JsonSerializerSettings { DateParseHandling = DateParseHandling.None })!;

    private static SysResourceModel CreateTerminalRow(string store, ServiceTypes serviceType = ServiceTypes.Calibration) => new()
    {
        Name = store, Code = TerminalCode, Type = (int)serviceType, TenantId = 7, Remark = $"{store}-metadata",
        Value = new JObject
        {
            ["Name"] = store, ["Code"] = TerminalCode, ["ServiceType"] = (int)ServiceTypes.Camera,
            ["SendTopic"] = $"{store}/command", ["SubscribeTopic"] = $"{store}/status",
            ["Future"] = new JObject { ["Timestamp"] = FutureTimestamp, ["Store"] = store }
        }.ToString(Formatting.None)
    };

    private static void AsAdministrator(Action action) => WpfTestHost.Invoke(() =>
    {
        var previous = Authorization.Instance;
        try
        {
            Authorization.Instance = new Authorization { PermissionMode = PermissionMode.Administrator };
            action();
        }
        finally { Authorization.Instance = previous; }
    });

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-terminal-write-");
        private MySqlConnectedEndpoint active;

        internal Fixture(ServiceTypes serviceType = ServiceTypes.Calibration, int tenantId = 7)
        {
            Original = new MySqlConnectedEndpoint(IsCurrent, () =>
            {
                OriginalOpens++;
                var db = Open("original");
                db.Aop.OnLogExecuted = (sql, _) => AfterOriginalSql?.Invoke(sql);
                return db;
            });
            Replacement = new MySqlConnectedEndpoint(IsCurrent, () => { ReplacementOpens++; return Open("replacement"); });
            active = Original;
            try
            {
                var first = Seed("original", serviceType, tenantId);
                Assert.Equal(first.Id, Seed("replacement", serviceType, tenantId).Id);
                Terminal = new TerminalService(first, CreateTransport()) { ResourceDatabaseEndpoint = Original };
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal MySqlConnectedEndpoint Original { get; }
        internal MySqlConnectedEndpoint Replacement { get; }
        internal TerminalService Terminal { get; }
        internal int OriginalOpens { get; private set; }
        internal int ReplacementOpens { get; private set; }
        internal Action<string>? AfterOriginalSql { get; set; }
        internal void SwitchDatabase() => active = Replacement;
        private bool IsCurrent(MySqlConnectedEndpoint endpoint) => ReferenceEquals(active, endpoint);
        internal SysResourceDao CreateLocalDao(string store) => new(new LocalTemplateStore(PathFor(store)), () => false);
        internal ConfigHandler CreateLocalConfigHandler() => new() { ConfigFilePath = Path.Combine(directory.FullName, "app-config.json") };

        internal TerminalDeviceCreation.Status CreateRemote(IDeviceServiceFactory factory, out TerminalDeviceCreation.CreatedDeviceResources? saved,
            Func<SysResourceModel, (string Send, string Subscribe)?>? liveTopics = null) =>
            TerminalDeviceCreation.Persist(SysResourceDao.Instance, Original, "service-type:1", factory, "new child",
                () => true, out saved, liveTopics);

        internal void RemoveOriginalTerminal()
        {
            using var db = Open("original");
            db.Deleteable<SysResourceModel>().Where(row => row.Id == Terminal.SysResourceModel.Id).ExecuteCommand();
        }

        internal List<SysResourceModel> ReadResources(string store)
        {
            using var db = Open(store);
            return db.Queryable<SysResourceModel>().ToList();
        }

        internal SysResourceModel ReadTerminal(string store)
        {
            using var db = Open(store);
            return db.Queryable<SysResourceModel>().Where(row => row.Id == Terminal.SysResourceModel.Id).Single();
        }

        internal List<SysResourceModel> ReadChildren(string store)
        {
            using var db = Open(store);
            return db.Queryable<SysResourceModel>().Where(row => row.Pid == Terminal.SysResourceModel.Id).ToList();
        }

        internal void SeedDataDevice(string store, string dataPath)
        {
            using var db = Open(store);
            var owner = Terminal.SysResourceModel;
            var config = new ConfigCalibration();
            config.FileServerCfg.DataBasePath = dataPath;
            db.Insertable(new SysResourceModel
            {
                Code = "offline-existing-data-device", Name = "existing data device", Pid = owner.Id,
                Type = owner.Type, TenantId = owner.TenantId, Value = JsonConvert.SerializeObject(config)
            }).ExecuteCommand();
        }

        internal void SeedReloadDevices()
        {
            using var db = Open("original");
            var owner = Terminal.SysResourceModel;
            var unrelated = CreateTerminalRow("unrelated");
            unrelated.Code = "offline-other-terminal";
            int unrelatedId = db.Insertable(unrelated).ExecuteReturnIdentity();
            var activeA = Device("DEV.Calibration.Offline.A", owner.Id);
            var activeB = Device("DEV.Calibration.Offline.B", owner.Id);
            var disabled = Device("DEV.Calibration.Disabled", owner.Id);
            disabled.IsEnable = false;
            var removed = Device("DEV.Calibration.Removed", owner.Id);
            removed.IsDelete = true;
            db.Insertable(new[] { activeA, activeB, disabled, removed, Device("DEV.Calibration.Foreign", unrelatedId) }).ExecuteCommand();

            SysResourceModel Device(string code, int parentId) => new()
            {
                Code = code, Name = code, Pid = parentId, Type = owner.Type, TenantId = owner.TenantId, Value = "{}"
            };
        }

        internal void SeedLicense(string store, string serial)
        {
            using var db = Open(store);
            db.CodeFirst.InitTables<LicenseModel>();
            db.Insertable(new LicenseModel
            {
                MacAddress = serial, LiceType = 0, DevCameraId = 0, DevCaliId = 0, Model = "OFFLINE-TEST", CusTomerName = "Offline test",
                LicenseValue = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"device_mode":"OFFLINE-TEST","expiry_date":"2100000000"}"""))
            }).ExecuteCommand();
        }

        private SysResourceModel Seed(string store, ServiceTypes serviceType, int tenantId)
        {
            using var db = Open(store);
            db.CodeFirst.InitTables<SysResourceModel>();
            db.Ado.ExecuteCommand("CREATE TABLE t_scgd_sys_dictionary (id INTEGER PRIMARY KEY, [key] TEXT, pid INTEGER, val INTEGER)");
            db.Ado.ExecuteCommand("INSERT INTO t_scgd_sys_dictionary ([key], pid, val) VALUES (@route, 1, @type)",
                new { route = $"type-{store}", type = (int)serviceType });
            var row = CreateTerminalRow(store, serviceType);
            row.TenantId = tenantId;
            row.Id = db.Insertable(row).ExecuteReturnIdentity();
            return row;
        }

        private string PathFor(string store) => Path.Combine(directory.FullName, store + ".db");

        private SqlSugarClient Open(string store) => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={PathFor(store)};Pooling=False", DbType = DbType.Sqlite,
            IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute
        });

        public void Dispose()
        {
            Terminal?.RetireConfiguration();
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    private sealed class OfflineTransport : MQTTServiceTerminalBase
    {
        public override void Dispose() { }
    }
}
