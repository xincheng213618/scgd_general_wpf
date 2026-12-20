using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Types;
using ColorVision.UI.Authorizations;
using log4net;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System.ComponentModel;
using System.IO;

namespace ColorVision.UI.Tests;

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
        using var device = new DeviceCfwPort(fixture.ReadRow("original")) { ResultDatabaseEndpoint = fixture.Original };
        var audit = new DeviceConfigurationAudit(device.DisplayConfig, [nameof(DisplayCfwPortConfig.UseLocalCfwPort)]);
        device.DisplayConfig.UseLocalCfwPort = true;
        device.CommitConfiguration(() => device.Config.SzComName = "COM19");
        audit.SaveDisplaySettings(device.Code, handler);

        Assert.Equal("COM19", JObject.Parse(fixture.ReadRow("original").Value!).Value<string>("SzComName"));
        Assert.Contains(nameof(DisplayCfwPortConfig.UseLocalCfwPort), File.ReadAllText(handler.ConfigFilePath));
        Assert.Empty(appender.GetEvents());
    });

    [Fact]
    public void RestartRouteBelongsToTheCurrentDeviceAndDatabase() => WpfTestHost.Invoke(() =>
    {
        using var fixture = new Fixture();
        using var device = new DeviceService<OfflineConfiguration>(fixture.ReadRow("original")) { ResultDatabaseEndpoint = fixture.Original };
        var target = device.CaptureConfigurationTarget();
        Assert.True(target.TryResolveRestart(device, out var route));
        Assert.Equal(("type-original", "parent-original", OriginalCode), route);

        device.ResultDatabaseEndpoint = null;
        Assert.False(target.TryResolveRestart(device, out _));
    });

    [Fact]
    public void LocalDeviceEditsSaveWithoutRestartingTheService() => AsAdministrator(() =>
    {
        using var fixture = new Fixture();
        var local = new SysResourceDao(new LocalTemplateStore(fixture.PathFor("local")), () => false);
        SysResourceModel first = Resource("local");
        local.Save(first);
        Assert.True(first.Id <= -2);
        SysResourceDao previous = SysResourceDao.Instance;
        try
        {
            SysResourceDao.Instance = local;
            using var device = new DeviceService<OfflineConfiguration>(first);
            device.Config.Name = "local edited name";
            device.Config.Code = "local-edited-code";

            device.Save();

            var stored = local.GetById(first.Id)!;
            Assert.Equal(("local-edited-code", "local edited name"), (stored.Code, stored.Name));
            Assert.Equal((stored.Code, stored.Name), (device.Code, device.Name));
            Assert.False(device.CaptureConfigurationTarget().TryResolveRestart(device, out _));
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
        private readonly SysResourceModel first;

        internal Fixture(ServiceTypes serviceType = ServiceTypes.Calibration)
        {
            this.serviceType = serviceType;
            Original = new MySqlConnectedEndpoint(_ => true, () => Open("original"));
            try
            {
                first = Seed("original");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal MySqlConnectedEndpoint Original { get; }

        internal SysResourceModel ReadRow(string store)
        {
            using var db = Open(store);
            return db.Queryable<SysResourceModel>().InSingle(first.Id);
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
