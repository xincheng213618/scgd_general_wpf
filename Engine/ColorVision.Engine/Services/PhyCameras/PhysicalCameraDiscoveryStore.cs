using cvColorVision;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace ColorVision.Engine.Services.PhyCameras;

internal sealed class PhysicalCameraDiscoveryStore
{
    internal static PhysicalCameraDiscoveryStore Local { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ColorVision", "Camera", "Discovery.db"));

    private readonly string databasePath;

    internal PhysicalCameraDiscoveryStore(string databasePath) => this.databasePath = Path.GetFullPath(databasePath);

    internal void Save(IEnumerable<cvCameraCSLib.CameraDiscoveryItem> cameras)
    {
        cvCameraCSLib.CameraDiscoveryItem[] observations = cameras.Where(PhysicalCameraModelSelection.IsValidObservation).ToArray();
        if (observations.Length == 0) return;

        string observedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        using var connection = CreateConnection(SqliteOpenMode.ReadWriteCreate);
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS physical_camera_discovery (
                md5_id TEXT NOT NULL,
                camera_model INTEGER NOT NULL,
                camera_id TEXT NOT NULL,
                transport TEXT,
                usb_version INTEGER,
                observed_utc TEXT NOT NULL,
                PRIMARY KEY (md5_id, camera_model)
            );
            """;
        command.ExecuteNonQuery();

        command.CommandText = """
            INSERT INTO physical_camera_discovery (md5_id, camera_model, camera_id, transport, usb_version, observed_utc)
            VALUES ($code, $model, $id, $transport, $usb, $observed)
            ON CONFLICT (md5_id, camera_model) DO UPDATE SET
                camera_id = excluded.camera_id,
                transport = excluded.transport,
                usb_version = excluded.usb_version,
                observed_utc = excluded.observed_utc
            WHERE excluded.observed_utc >= physical_camera_discovery.observed_utc;
            """;
        SqliteParameter code = command.Parameters.Add("$code", SqliteType.Text);
        SqliteParameter model = command.Parameters.Add("$model", SqliteType.Integer);
        SqliteParameter id = command.Parameters.Add("$id", SqliteType.Text);
        SqliteParameter transport = command.Parameters.Add("$transport", SqliteType.Text);
        SqliteParameter usb = command.Parameters.Add("$usb", SqliteType.Integer);
        command.Parameters.AddWithValue("$observed", observedUtc);
        foreach (var camera in observations)
        {
            code.Value = camera.MD5Id.ToUpperInvariant();
            model.Value = (int)camera.CameraModel;
            id.Value = camera.CameraId;
            transport.Value = (object?)camera.Transport ?? DBNull.Value;
            usb.Value = (object?)camera.UsbVersion ?? DBNull.Value;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    internal CameraModel[] GetModels(string? cameraCode)
    {
        if (cameraCode is not { Length: 32 } || !cameraCode.All(Uri.IsHexDigit) || !File.Exists(databasePath)) return [];

        using var connection = CreateConnection(SqliteOpenMode.ReadOnly);
        connection.Open();
        using var command = connection.CreateCommand();
        // The file can be visible before a concurrent first scan commits its schema.
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'physical_camera_discovery';";
        if (command.ExecuteScalar() == null) return [];

        command.CommandText = """
            SELECT camera_model FROM physical_camera_discovery
            WHERE md5_id = $code AND observed_utc = (
                SELECT MAX(observed_utc) FROM physical_camera_discovery WHERE md5_id = $code
            )
            ORDER BY camera_model;
            """;
        command.Parameters.AddWithValue("$code", cameraCode.ToUpperInvariant());
        using var reader = command.ExecuteReader();
        var result = new List<CameraModel>();
        while (reader.Read())
        {
            var model = (CameraModel)reader.GetInt32(0);
            if (Enum.IsDefined(model)) result.Add(model);
        }
        return result.ToArray();
    }

    private SqliteConnection CreateConnection(SqliteOpenMode mode) => new(new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = mode,
        Pooling = false,
        DefaultTimeout = 5
    }.ToString());
}
