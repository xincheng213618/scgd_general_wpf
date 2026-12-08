using ColorVision.Common.Utilities;
using ColorVision.Engine.Services.PhyCameras;
using cvColorVision;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class PhysicalCameraDiscoveryStoreTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("ColorVision-CameraDiscovery-").FullName;

    private string DatabasePath => Path.Combine(directory, "Camera", "Discovery.db");

    [Fact]
    public void MissingDatabaseAndInvalidObservationsDoNotCreateFiles()
    {
        var store = new PhysicalCameraDiscoveryStore(DatabasePath);
        var mismatched = Camera("DB-Mismatch", CameraModel.HK_USB);
        mismatched.MD5Id = Tool.GetMD5("some-other-device");
        var truncated = Camera("DB-Truncated", CameraModel.HK_USB);
        truncated.MD5Id = truncated.MD5Id[..16];

        Assert.Empty(store.GetModels(mismatched.MD5Id));
        store.Save([]);
        store.Save([mismatched, truncated, Camera("", CameraModel.HK_USB), Camera("valid-id", (CameraModel)1000)]);

        Assert.False(Directory.Exists(Path.GetDirectoryName(DatabasePath)));
        Assert.Empty(store.GetModels(null));
    }

    [Fact]
    public void SameIdentityAcrossBackendsPersistsExactIdAndLatestMetadata()
    {
        const string cameraId = "Db'相机-a1";
        var usb = Camera(cameraId, CameraModel.HK_USB, "USB", 2);
        var card = Camera(cameraId, CameraModel.HK_CARD);
        var other = Camera("DB-Other", CameraModel.QHY_USB, "USB", 3);
        var store = new PhysicalCameraDiscoveryStore(DatabasePath);
        store.Save([usb, card, other]);

        DateTime before = DateTime.UtcNow;
        usb.UsbVersion = 3;
        store.Save([usb]);
        store.Save([]);

        var reopened = new PhysicalCameraDiscoveryStore(DatabasePath);
        Assert.Equal([CameraModel.HK_USB], reopened.GetModels(usb.MD5Id));
        Assert.Equal([CameraModel.HK_USB], reopened.GetModels(usb.MD5Id.ToUpperInvariant()));
        Assert.Equal([CameraModel.QHY_USB], reopened.GetModels(other.MD5Id));
        Assert.Empty(reopened.GetModels(usb.MD5Id[..16]));
        Assert.Empty(reopened.GetModels(Tool.GetMD5(cameraId.ToUpperInvariant())));

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT md5_id, camera_id, transport, usb_version, observed_utc
            FROM physical_camera_discovery WHERE md5_id = $code AND camera_model = $model;
            """;
        command.Parameters.AddWithValue("$code", usb.MD5Id.ToUpperInvariant());
        command.Parameters.AddWithValue("$model", (int)CameraModel.HK_USB);
        using var row = command.ExecuteReader();
        Assert.True(row.Read());
        Assert.Equal(usb.MD5Id.ToUpperInvariant(), row.GetString(0));
        Assert.Equal(cameraId, row.GetString(1));
        Assert.Equal("USB", row.GetString(2));
        Assert.Equal(3, row.GetInt32(3));
        DateTime observed = DateTime.ParseExact(row.GetString(4), "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        Assert.Equal(DateTimeKind.Utc, observed.Kind);
        Assert.InRange(observed, before, DateTime.UtcNow);
        Assert.False(row.Read());
    }

    [Fact]
    public async Task ConcurrentInitialScansPersistBothObservations()
    {
        var usb = Camera("DB-Shared", CameraModel.HK_USB);
        var card = Camera(usb.CameraId, CameraModel.HK_CARD);

        await Task.WhenAll(
            Task.Run(() => new PhysicalCameraDiscoveryStore(DatabasePath).Save([usb])),
            Task.Run(() => new PhysicalCameraDiscoveryStore(DatabasePath).Save([card])));

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM physical_camera_discovery WHERE md5_id = $code;";
        command.Parameters.AddWithValue("$code", usb.MD5Id.ToUpperInvariant());
        Assert.Equal(2L, command.ExecuteScalar());
    }

    [Fact]
    public void MostRecentScanCanReplaceTheBackendForTheSameCode()
    {
        var qhy = Camera("DB-Rebind", CameraModel.QHY_USB);
        var hik = Camera(qhy.CameraId, CameraModel.HK_USB);
        var card = Camera(qhy.CameraId, CameraModel.HK_CARD);
        var store = new PhysicalCameraDiscoveryStore(DatabasePath);
        store.Save([qhy]);
        Assert.Equal(CameraModel.QHY_USB, PhysicalCameraModelSelection.SingleFamilyModel(store.GetModels(qhy.MD5Id)));

        store.Save([hik, card]);

        Assert.Equal([CameraModel.HK_USB, CameraModel.HK_CARD], store.GetModels(qhy.MD5Id));
        Assert.Equal(CameraModel.HK_USB, PhysicalCameraModelSelection.SingleFamilyModel(store.GetModels(qhy.MD5Id)));

        store.Save([qhy, hik]);

        Assert.Null(PhysicalCameraModelSelection.SingleFamilyModel(store.GetModels(qhy.MD5Id)));
    }

    private static cvCameraCSLib.CameraDiscoveryItem Camera(string id, CameraModel model, string? transport = null, int? usbVersion = null) => new()
    {
        CameraId = id,
        MD5Id = Tool.GetMD5(id),
        CameraModel = model,
        Transport = transport,
        UsbVersion = usbVersion
    };

    public void Dispose()
    {
        string databaseDirectory = Path.GetDirectoryName(DatabasePath)!;
        if (Directory.Exists(databaseDirectory))
        {
            foreach (string file in Directory.EnumerateFiles(databaseDirectory)) File.Delete(file);
            Directory.Delete(databaseDirectory);
        }
        Directory.Delete(directory);
    }
}
