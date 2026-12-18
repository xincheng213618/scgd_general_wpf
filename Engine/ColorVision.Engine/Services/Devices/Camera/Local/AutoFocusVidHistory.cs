using log4net;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

// Only the final reporting coordinate is reserved. Never feed it back into motion or peak selection.
internal sealed class AutoFocusVidHistory(string databasePath, TimeProvider? clock = null)
{
    internal static AutoFocusVidHistory Local { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ColorVision", "Camera", "AutoFocusVid.db"));

    private static readonly ILog log = LogManager.GetLogger(typeof(AutoFocusVidHistory));

    internal LocalAutoFocusResult ResolveAndRecord(string cameraId, LocalAutoFocusSettings settings,
        LocalAutoFocusResult focus, JObject mapping, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        int source = focus.MotorPosition;
        double originalVid = LocalCameraMotorSession.ConvertVid(mapping, source)!.Value;
        bool enabled = settings.UseUniqueAutoFocusPosition;
        long? readbackOffset = (long?)focus.ActualPosition - focus.Position;
        int position = source;
        double vid = originalVid;
        bool reusedOldest = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath, Pooling = false, DefaultTimeout = 1
            }.ToString());
            db.Open();
            // Reserve under the same write transaction as the lookup, including across app instances.
            using var transaction = db.BeginTransaction(deferred: false);
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            DateTime now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS AutoFocusVid (
                    RecordedUtc TEXT NOT NULL, CameraId TEXT NOT NULL COLLATE NOCASE, Enabled INTEGER NOT NULL,
                    TargetPosition INTEGER NOT NULL, ActualPosition INTEGER, ReadbackOffset INTEGER,
                    SourcePosition INTEGER NOT NULL, OriginalVidMm REAL NOT NULL, ResultPosition INTEGER NOT NULL,
                    OffsetPulses INTEGER NOT NULL, ReusedOldest INTEGER NOT NULL, VidOffsetMm REAL NOT NULL, VidMm REAL NOT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_AutoFocusVid_Time ON AutoFocusVid (RecordedUtc);
                DELETE FROM AutoFocusVid WHERE RecordedUtc <= $cutoff;
                """;
            command.Parameters.AddWithValue("$cutoff", now.AddHours(-24).ToString("O", CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$camera", cameraId);
            if (enabled)
            {
                command.CommandText = """
                    SELECT ResultPosition, OffsetPulses FROM AutoFocusVid
                    WHERE CameraId = $camera ORDER BY RecordedUtc, rowid
                    """;
                var positions = new HashSet<int>();
                var lastUse = new Dictionary<long, int>();
                var (first, last) = VidMappingCoefficients.SegmentRange(mapping, source);
                int sequence = 0;
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        int used = reader.GetInt32(0);
                        if (used < first || used > last) continue;
                        positions.Add(used);
                        lastUse[reader.GetInt64(1)] = ++sequence;
                    }
                }
                if (positions.Contains(source))
                {
                    (position, reusedOldest) = SelectPoint(source, Math.Max(settings.Minimum, first), Math.Min(settings.Maximum, last),
                        positions, lastUse, stop);
                    vid = LocalCameraMotorSession.ConvertVid(mapping, position)!.Value;
                }
            }

            command.CommandText = """
                INSERT INTO AutoFocusVid (RecordedUtc, CameraId, Enabled, TargetPosition, ActualPosition, ReadbackOffset,
                    SourcePosition, OriginalVidMm, ResultPosition, OffsetPulses, ReusedOldest, VidOffsetMm, VidMm)
                VALUES ($utc, $camera, $enabled, $target, $actual, $readbackOffset, $source, $original,
                    $position, $offset, $reused, $vidOffset, $vid);
                """;
            command.Parameters.AddWithValue("$utc", now.ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$enabled", enabled);
            command.Parameters.AddWithValue("$target", focus.Position);
            command.Parameters.AddWithValue("$actual", (object?)focus.ActualPosition ?? DBNull.Value);
            command.Parameters.AddWithValue("$readbackOffset", (object?)readbackOffset ?? DBNull.Value);
            command.Parameters.AddWithValue("$source", source);
            command.Parameters.AddWithValue("$original", originalVid);
            command.Parameters.AddWithValue("$position", position);
            command.Parameters.AddWithValue("$offset", (long)position - source);
            command.Parameters.AddWithValue("$reused", reusedOldest);
            command.Parameters.AddWithValue("$vidOffset", vid - originalVid);
            command.Parameters.AddWithValue("$vid", vid);
            command.ExecuteNonQuery();
            stop.ThrowIfCancellationRequested();
            transaction.Commit();
        }
        catch (Exception error) when (!enabled && error is not OperationCanceledException)
        {
            log.Warn($"[AutoFocusVid] Camera={cameraId} 保存对焦历史失败，去重已关闭，保留原始结果。", error);
        }

        log.Info(FormattableString.Invariant($"[AutoFocusVid] Camera={cameraId} Enabled={enabled} TargetPosition={focus.Position} ActualPosition={focus.ActualPosition} ReadbackOffset={readbackOffset} SourcePosition={source} OriginalVidMm={originalVid:R} ResultPosition={position} OffsetPulses={(long)position - source} ReusedOldest={reusedOldest} VidOffsetMm={vid - originalVid:R} VidMm={vid:R}"));
        return focus with { VidPointOverride = position == source ? null : position, VidPosition = vid };
    }

    private static (int Position, bool Reused) SelectPoint(int source, int minimum, int maximum,
        HashSet<int> positions, Dictionary<long, int> lastUse, CancellationToken stop)
    {
        // Use long for +/-1 at Int32 endpoints. An actual readback may be just outside the scan.
        long upper = Math.Max((long)source + 1, minimum), lower = Math.Min((long)source - 1, maximum);
        while (upper <= maximum || lower >= minimum)
        {
            stop.ThrowIfCancellationRequested();
            if (upper <= maximum && !positions.Contains((int)upper)) return ((int)upper, false);
            if (lower >= minimum && !positions.Contains((int)lower)) return ((int)lower, false);
            upper++;
            lower--;
        }
        // Reapply the least recently used signed offset to this result, never a previous absolute coordinate.
        foreach (var entry in lastUse.OrderBy(pair => pair.Value))
        {
            long candidate = source + entry.Key;
            if (candidate >= minimum && candidate <= maximum) return ((int)candidate, true);
        }
        // None of the saved offsets is legal for this origin. Preserve its original conversion.
        return (source, true);
    }
}
