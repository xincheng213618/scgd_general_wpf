using cvColorVision;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

// Read the existing per-camera trace once when the editor opens. No writes on the acquisition path.
internal sealed class LocalAutoFocusTiming
{
    private readonly Dictionary<EvaFunc, Queue<double>> milliseconds = new();

    internal static LocalAutoFocusTiming ReadRecent(string? logPath, string cameraId)
    {
        var history = new LocalAutoFocusTiming();
        if (string.IsNullOrWhiteSpace(cameraId)) return history;
        try
        {
            string? directory = string.IsNullOrEmpty(logPath) ? Path.Combine(AppContext.BaseDirectory, "log")
                : Directory.Exists(logPath) ? logPath : Path.GetDirectoryName(logPath);
            if (!Directory.Exists(directory)) return history;
            EvaFunc? pending = null;
            foreach (string file in Directory.EnumerateFiles(directory, "????????.txt").Order(StringComparer.Ordinal).TakeLast(7))
            {
                try { history.ReadFile(file, cameraId, ref pending); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { pending = null; }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Missing or inaccessible logs must not interfere with editing.
        }
        return history;
    }

    private void ReadFile(string file, string cameraId, ref EvaFunc? pending)
    {
        const int tail = 4 * 1024 * 1024;
        using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > tail)
        {
            pending = null;
            stream.Seek(-tail, SeekOrigin.End);
        }

        string begin = $"[LocalAutoFocus] Begin Camera={cameraId} Method=";
        string completed = $"[LocalAutoFocus] Completed Camera={cameraId} Position=";
        string failed = $"[LocalAutoFocus] Failed Camera={cameraId}";
        string stopped = $"[LocalAutoFocus] Stopped Camera={cameraId}";
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            if (!line.Contains("[LocalAutoFocus]", StringComparison.Ordinal)) continue;
            if (line.Contains(begin, StringComparison.OrdinalIgnoreCase))
            {
                pending = line.Contains(" Method=FindMaxDiff ", StringComparison.Ordinal)
                    && line.Contains(" FineOnly=False ", StringComparison.Ordinal)
                    && !line.Contains(" HardwareRoi=", StringComparison.Ordinal)
                    && Enum.TryParse<EvaFunc>(Field(line, " Evaluation="), out var evaluation) ? evaluation : null;
                continue;
            }
            if (pending is not { } metric) continue;
            if (line.EndsWith(failed, StringComparison.OrdinalIgnoreCase) || line.EndsWith(stopped, StringComparison.OrdinalIgnoreCase))
            {
                pending = null;
                continue;
            }
            if (!line.Contains(completed, StringComparison.OrdinalIgnoreCase)) continue;
            pending = null;
            if (!int.TryParse(Field(line, " Samples="), NumberStyles.None, CultureInfo.InvariantCulture, out int samples) || samples <= 0
                || !long.TryParse(Field(line, " TotalMs="), NumberStyles.None, CultureInfo.InvariantCulture, out long ms) || ms <= 0)
                continue;
            if (!milliseconds.TryGetValue(metric, out var times)) milliseconds[metric] = times = new();
            times.Enqueue((double)ms / samples);
            if (times.Count > 5) times.Dequeue();
        }
    }

    private static ReadOnlySpan<char> Field(string line, string key)
    {
        int index = line.IndexOf(key, StringComparison.Ordinal);
        if (index < 0) return default;
        var value = line.AsSpan(index + key.Length);
        int end = value.IndexOf(' ');
        return end < 0 ? value : value[..end];
    }

    internal (double MinimumMs, double MaximumMs, int Runs)? Estimate(EvaFunc evaluation, (long Coarse, long MinFine, long MaxFine) points)
    {
        if (!milliseconds.TryGetValue(evaluation, out var times)) return null;
        var sorted = times.Order().ToArray();
        int n = sorted.Length;
        double median = (sorted[(n - 1) / 2] + sorted[n / 2]) / 2;
        return (median * (points.Coarse + points.MinFine), median * (points.Coarse + points.MaxFine + 1), n);
    }
}
