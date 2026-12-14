using ColorVision.UI;
using Conoscope.ApplicationServices;
using log4net;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;

namespace Conoscope.Core;

// One operation owns its new planes and files until the configuration points to them.
// The v1 file contents stay unchanged. The shared suffix keeps U/V in the same generation.
internal sealed class ConoscopeReferenceUpdate(string directory, Guid generation) : IDisposable
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ConoscopeReferenceUpdate));
    private readonly string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
    private readonly List<(string Role, string OldPath, string Path, Mat? Plane)> changes = [];
    private bool published;

    internal Mat? Stage(string role, string oldPath, Mat? source, out string path)
    {
        path = string.Empty;
        if (source == null)
        {
            changes.Add((role, oldPath, path, null));
            return null;
        }

        if (source.Empty() || source.Channels() != 1)
            throw new ArgumentException(Properties.Resources.InvalidReferencePlane, nameof(source));

        Mat plane = new();
        string destination = Path.Combine(root, $"{role}-{generation:N}.bin");
        bool created = false;
        try
        {
            // ConvertTo with an empty destination also copies CV_32FC1 source planes.
            source.ConvertTo(plane, MatType.CV_32FC1);
            Directory.CreateDirectory(root);
            using (FileStream stream = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                ConoscopeReferenceMatSerializer.Write(stream, plane);
                stream.Flush(flushToDisk: true);
            }

            path = destination;
            changes.Add((role, oldPath, path, plane));
            return plane;
        }
        catch
        {
            plane.Dispose();
            if (created) TryDelete(destination);
            throw;
        }
    }

    internal void Commit(ConoscopeConfig candidate, Action publish, Action notify)
    {
        var status = ConoscopeConfigPersistence.SaveAndApply(ConfigService.Instance, candidate, () =>
        {
            published = true;
            publish();
        }, out string error);

        if (status == ConfigSavePublicationStatus.NotPersisted)
            throw new IOException(CompositeFormatCache.Format(Properties.Resources.MsgSaveConfigFailedDetail, error));
        // Observers may trigger other configuration work. Notify after leaving the host save scope.
        notify();
        if (status == ConfigSavePublicationStatus.PersistedButPublishFailed)
            throw new InvalidOperationException(CompositeFormatCache.Format(Properties.Resources.ConfigPublishFailed, error));

        foreach (var change in changes)
        {
            // Configured legacy paths can belong to another application or another slot.
            if (IsOwnedFile(change.Role, change.OldPath) && !IsInUse(candidate, change.OldPath))
                TryDelete(change.OldPath);
        }
    }

    private static bool IsInUse(ConoscopeConfig candidate, string path)
    {
        return Same(candidate.ColorDifferenceReferenceUMatPath) || Same(candidate.ColorDifferenceReferenceVMatPath)
            || Same(candidate.ContrastBlackReferenceYMatPath) || Same(candidate.ContrastWhiteReferenceYMatPath);

        bool Same(string other) => string.Equals(path, other, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsOwnedFile(string role, string path)
    {
        if (!Path.IsPathFullyQualified(path) ||
            !string.Equals(Path.GetDirectoryName(path), root, StringComparison.OrdinalIgnoreCase)) return false;

        return Generation(role, path).HasValue;
    }

    internal static Guid? Generation(string role, string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        return string.Equals(Path.GetExtension(path), ".bin", StringComparison.OrdinalIgnoreCase)
            && name.StartsWith(role + "-", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParseExact(name.AsSpan(role.Length + 1), "N", out Guid generation) ? generation : null;
    }

    public void Dispose()
    {
        if (!published)
        {
            foreach (var change in changes)
            {
                change.Plane?.Dispose();
                if (change.Path.Length != 0) TryDelete(change.Path);
            }
        }
        changes.Clear();
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) { log.Warn("清理 Conoscope 参考文件失败", ex); }
    }
}
