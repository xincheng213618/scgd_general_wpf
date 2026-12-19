using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Local;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using ColorVision.Engine.Services.PhySpectrums;
using ColorVision.Engine.Services.Types;
using SqlSugar;
using System.IO;
using System.Runtime.CompilerServices;

namespace ColorVision.UI.Tests;

public sealed class SpectrumLicenseImportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RuntimeLicensePreparationSelectsTheSpectrumRecordForASharedSerial(bool useLocalStore)
    {
        const string serial = "SHARED-SN";
        DirectoryInfo directory = Directory.CreateTempSubdirectory("spectrum-runtime-license-");
        string databasePath = Path.Combine(directory.FullName, "licenses.db");
        var spectrumExpiry = new DateTime(2030, 7, 9);
        LicenseModel[] licenses =
        [
            new() { MacAddress = serial, LiceType = 0, LicenseValue = "camera-license", ExpiryDate = new DateTime(2020, 7, 9) },
            new() { MacAddress = serial, LiceType = 1, LicenseValue = "spectrum-license", ExpiryDate = spectrumExpiry },
        ];

        try
        {
            var device = (DeviceSpectrum)RuntimeHelpers.GetUninitializedObject(typeof(DeviceSpectrum));
            device.SysResourceModel = new() { Id = useLocalStore ? -2 : 2, Code = "test-spectrum" };
            if (useLocalStore)
            {
                var store = new LocalTemplateStore(databasePath);
                var dao = new PhyLicenseDao(store, () => false);
                foreach (var license in licenses)
                    dao.Save(license, local: true);
                device.LocalConfigurationResourceDao = new SysResourceDao(store, () => false);
            }
            else
            {
                using var db = OpenBoundDatabase(databasePath);
                db.CodeFirst.InitTables<LicenseModel>();
                db.Insertable(licenses).ExecuteCommand();
                device.ResultDatabaseEndpoint = new MySqlConnectedEndpoint(_ => true, () => OpenBoundDatabase(databasePath));
            }

            var source = LocalSpectrumLicense.Capture(device, () => true, directory.FullName);

            Assert.Equal(spectrumExpiry, source.Prepare(serial));
            Assert.Equal("spectrum-license", File.ReadAllText(Path.Combine(directory.FullName, serial + ".lic")));
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    private static SqlSugarClient OpenBoundDatabase(string databasePath) => new(new ConnectionConfig
    {
        ConnectionString = $"Data Source={databasePath};Pooling=False", DbType = DbType.Sqlite, IsAutoCloseConnection = true,
        ConfigureExternalServices = new ConfigureExternalServices
        {
            EntityService = (_, column) => { if (!column.IsPrimarykey) column.IsNullable = true; }
        }
    });

    [Fact]
    public void DatabaseRemovalKeepsRenewedLicensesAndRollsBackWhenTheSourceChanges()
    {
        using var db = CreateLicenseDatabase();
        db.Insertable(RemovalTestLicenses()).ExecuteCommand();
        var selection = db.Queryable<LicenseModel>().First(row => row.LicenseValue == "selected");
        db.Updateable<LicenseModel>().SetColumns(row => row.LicenseValue == "renewed").Where(row => row.Id == selection.Id).ExecuteCommand();

        Assert.False(PhySpectrumStore.TryRemoveLicenseRecords(db, selection, () => true));
        Assert.Equal(4, db.Queryable<LicenseModel>().Count());

        selection = db.Queryable<LicenseModel>().InSingle(selection.Id);
        int sourceChecks = 0;
        Assert.False(PhySpectrumStore.TryRemoveLicenseRecords(db, selection, () => ++sourceChecks < 3));
        Assert.Equal(4, db.Queryable<LicenseModel>().Count());

        Assert.True(PhySpectrumStore.TryRemoveLicenseRecords(db, selection, () => true));
        Assert.Equal(new[] { "camera", "other" }, db.Queryable<LicenseModel>().OrderBy(row => row.Id).Select(row => row.LicenseValue).ToArray());
    }

    [Fact]
    public void LocalRemovalDeletesDuplicateLicensesForOnlyTheSelectedSpectrometer()
    {
        string file = Path.Combine(Path.GetTempPath(), $"spectrum-remove-{Guid.NewGuid():N}.db");
        try
        {
            var store = new LocalTemplateStore(file);
            var dao = new PhyLicenseDao(store, () => false);
            var resources = new SysResourceDao(store, () => false);
            var registered = new SysResourceModel { Code = "TEST-SN", Type = (int)ServiceTypes.PhySpectrums };
            resources.Save(registered, local: true);
            var licenses = RemovalTestLicenses();
            foreach (var license in licenses) dao.Save(license, local: true);
            var selection = dao.GetById(licenses[1].Id)!;
            licenses[1].LicenseValue = "renewed";
            dao.Save(licenses[1], local: true);

            Assert.False(dao.TryRemoveSpectrumLicense(selection));
            Assert.False(dao.TryRemoveSpectrumLicense(licenses[2]));
            Assert.Equal(4, dao.GetLocal().Count);

            Assert.True(dao.TryRemoveSpectrumLicense(licenses[1]));
            var remaining = dao.GetLocal();
            Assert.Equal(new[] { "camera", "other" }, remaining.Select(row => row.LicenseValue).OrderBy(value => value).ToArray());
            var selected = Assert.Single(PhySpectrumStore.Merge(resources.GetLocal(), remaining, []), item => item.SN == "TEST-SN");
            Assert.Equal(registered.Id, selected.ResourceId);
            Assert.Null(selected.License);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeletingPhysicalSpectrometersHidesTheirRowsAndPreservesConfigurationAndLicenses(bool useLocal)
    {
        string file = Path.Combine(Path.GetTempPath(), $"spectrum-delete-{Guid.NewGuid():N}.db");
        SysResourceDao previousResources = SysResourceDao.Instance;
        PhyLicenseDao previousLicenses = PhyLicenseDao.Instance;
        SysResourceModel[] resources =
        [
            new() { Type = (int)ServiceTypes.PhySpectrums, Code = "SHARED-SN" },
            new() { Type = (int)ServiceTypes.PhySpectrums, Code = " shared-sn " },
            new() { Type = (int)ServiceTypes.PhySpectrums, Code = "UNRELATED" },
            new() { Type = (int)ServiceTypes.Spectrum, Code = "shared-config", Value = """{"SN":"SHARED-SN"}""" },
            new() { Type = (int)ServiceTypes.Spectrum, Code = "config-only", Value = """{"sn":" config-only "}""" },
            new() { Type = (int)ServiceTypes.PhyCamera, Code = "SHARED-SN" }
        ];
        LicenseModel[] licenses =
        [
            new() { LiceType = 1, MacAddress = "SHARED-SN", LicenseValue = "spectrum" },
            new() { LiceType = 0, MacAddress = "SHARED-SN", LicenseValue = "camera" },
            new() { LiceType = 1, MacAddress = "LICENSE-ONLY", LicenseValue = "license-only" }
        ];

        try
        {
            using var db = useLocal ? null : OpenBoundDatabase(file);
            var endpoint = db == null ? null : new MySqlConnectedEndpoint(_ => true, () => OpenBoundDatabase(file));
            if (db == null)
            {
                var store = new LocalTemplateStore(file);
                SysResourceDao.Instance = new SysResourceDao(store, () => false);
                PhyLicenseDao.Instance = new PhyLicenseDao(store, () => false);
                foreach (var resource in resources) SysResourceDao.Instance.Save(resource, local: true);
                foreach (var license in licenses) PhyLicenseDao.Instance.Save(license, local: true);
            }
            else
            {
                db.CodeFirst.InitTables(typeof(SysResourceModel), typeof(LicenseModel));
                db.Insertable(resources).ExecuteCommand();
                db.Insertable(licenses).ExecuteCommand();
            }

            foreach (string serial in new[] { "SHARED-SN", "LICENSE-ONLY", "CONFIG-ONLY" })
            {
                var selection = Assert.Single(PhySpectrumStore.Load(useLocal, endpoint, hideDeleted: true), item =>
                    item.SN.Equals(serial, StringComparison.OrdinalIgnoreCase));
                Assert.True(PhySpectrumStore.TryDelete(selection, endpoint));
                Assert.DoesNotContain(PhySpectrumStore.Load(useLocal, endpoint, initialSerial: serial, hideDeleted: true), item =>
                    item.SN.Equals(serial, StringComparison.OrdinalIgnoreCase));
                Assert.Contains(PhySpectrumStore.Load(useLocal, endpoint), item => item.SN.Equals(serial, StringComparison.OrdinalIgnoreCase));
            }

            Assert.Equal("UNRELATED", Assert.Single(PhySpectrumStore.Load(useLocal, endpoint, hideDeleted: true)).SN);
            var storedResources = db == null ? SysResourceDao.Instance.GetLocal() : db.Queryable<SysResourceModel>().ToList();
            Assert.Equal(4, storedResources.Count(row => row.Type == (int)ServiceTypes.PhySpectrums && row.IsDelete));
            Assert.Equal(new[] { "config-only", "shared-config" }, storedResources
                .Where(row => row.Type == (int)ServiceTypes.Spectrum && !row.IsDelete).Select(row => row.Code).OrderBy(code => code).ToArray());
            Assert.Contains(storedResources, row => row.Type == (int)ServiceTypes.PhyCamera && row.Code == "SHARED-SN" && !row.IsDelete);
            var storedLicenses = db == null ? PhyLicenseDao.Instance.GetLocal() : db.Queryable<LicenseModel>().ToList();
            Assert.Equal(new[] { "camera", "license-only", "spectrum" }, storedLicenses.Select(row => row.LicenseValue).OrderBy(value => value).ToArray());

            PhySpectrumStore.Register("LICENSE-ONLY", useLocal, endpoint);
            var rediscovered = Assert.Single(PhySpectrumStore.Load(useLocal, endpoint, hideDeleted: true), item => item.SN == "LICENSE-ONLY");
            Assert.True(rediscovered.IsRegistered);
            Assert.Equal("license-only", rediscovered.License!.LicenseValue);
        }
        finally
        {
            SysResourceDao.Instance = previousResources;
            PhyLicenseDao.Instance = previousLicenses;
            File.Delete(file);
        }
    }

    private static LicenseModel[] RemovalTestLicenses() =>
    [
        new() { MacAddress = " test-sn ", LiceType = 1, LicenseValue = "duplicate" },
        new() { MacAddress = "TEST-SN", LiceType = 1, LicenseValue = "selected" },
        new() { MacAddress = "TEST-SN", LiceType = 0, LicenseValue = "camera" },
        new() { MacAddress = "ANY-OTHER-SN", LiceType = 1, LicenseValue = "other" }
    ];

    [Fact]
    public void DatabaseRenewalUpdatesDuplicateSpectraWithoutChangingAssociationsOrCameraRecords()
    {
        using var db = CreateLicenseDatabase();
        DateTime created = new(2026, 1, 1);
        db.Insertable(new[]
        {
            new LicenseModel { MacAddress = "TEST-SN", LiceType = 1, LicenseValue = "old-a", DevCameraId = 363, CreateDate = created },
            new LicenseModel { MacAddress = "TEST-SN", LiceType = 1, LicenseValue = "old-b", DevCaliId = 12, CreateDate = created },
            new LicenseModel { MacAddress = "TEST-SN", LiceType = 0, LicenseValue = "camera" },
            new LicenseModel { MacAddress = "OTHER", LiceType = 1, LicenseValue = "other" }
        }).ExecuteCommand();
        int[] originalIds = db.Queryable<LicenseModel>().OrderBy(item => item.Id).Select(item => item.Id).ToArray();
        DateTime expiry = DateTime.Today.AddYears(1);
        Assert.Equal(2, PhySpectrumStore.UpdateLicenseRecords(db, new LicenseModel
        {
            MacAddress = "TEST-SN", LiceType = 1, LicenseValue = "renewed", Model = "SP-NEW", ExpiryDate = expiry
        }));
        var rows = db.Queryable<LicenseModel>().OrderBy(item => item.Id).ToArray();
        Assert.Equal(originalIds, rows.Select(item => item.Id));
        Assert.All(rows.Take(2), item =>
        {
            Assert.Equal("renewed", item.LicenseValue);
            Assert.Equal("SP-NEW", item.Model);
            Assert.Equal(expiry, item.ExpiryDate);
            Assert.Equal(created, item.CreateDate);
        });
        Assert.Equal(363, rows[0].DevCameraId);
        Assert.Equal(12, rows[1].DevCaliId);
        Assert.Equal("camera", rows[2].LicenseValue);
        Assert.Equal("other", rows[3].LicenseValue);
    }

    private static SqlSugarClient CreateLicenseDatabase()
    {
        var db = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = "Data Source=:memory:", DbType = DbType.Sqlite, IsAutoCloseConnection = false,
            ConfigureExternalServices = new ConfigureExternalServices
            {
                EntityService = (_, column) => { if (!column.IsPrimarykey) column.IsNullable = true; }
            }
        });
        db.CodeFirst.InitTables<LicenseModel>();
        return db;
    }
}
