using ColorVision.UI.Maintenance;
using log4net;
using HostProcess = System.Diagnostics.Process;
using System.IO;
using System.Text.Json;

namespace ProjectARVRPro.Offline;

public sealed class OfflineFileMaintenanceProvider : IFileMaintenanceProvider
{
    internal static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ColorVision", "OfflineData");
    private static readonly ILog Log = LogManager.GetLogger(typeof(OfflineFileMaintenanceProvider));
    private static readonly string[] CopyFileNames = ArvrOfflineDataSource.DatabaseNames
        .SelectMany(name => new[] { name, name + ".export.json", name + "-wal", name + "-shm", name + "-journal" }).ToArray();
    private readonly string _root;
    public OfflineFileMaintenanceProvider() : this(DefaultRoot) { }
    internal OfflineFileMaintenanceProvider(string root) => _root = Path.GetFullPath(root);
    public void PrepareScan() { }
    public IEnumerable<FileMaintenanceCategory> GetCategories() => [new Category(_root)];

    private static Owner GetCurrentOwner()
    {
        using HostProcess process = HostProcess.GetCurrentProcess();
        return new(process.Id, process.StartTime.ToUniversalTime().Ticks);
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    // Other processes (including older versions) protect a live import until its owner releases it.
    internal static void CreateImportDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(directory + ".owner.json", JsonSerializer.Serialize(GetCurrentOwner()));
    }

    internal static async Task ReleaseImportAsync(string directory)
    {
        string marker = directory + ".owner.json";
        try
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _) || !File.Exists(marker)) return;
            Owner owner = GetCurrentOwner();
            for (int attempt = 0; ; attempt++)
            {
                if (IsLink(Path.GetDirectoryName(directory)!) || IsLink(marker)
                    || JsonSerializer.Deserialize<Owner>(File.ReadAllText(marker)) != owner) return;
                try
                {
                    if (!Directory.Exists(directory)) break;
                    if (IsLink(directory)) return;
                    foreach (string name in CopyFileNames)
                        File.Delete(Path.Combine(directory, name));
                    if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
                    break;
                }
                catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33 && attempt < 5)
                {
                    // A cancelled flow analysis can briefly hold the SQLite file after its window closes.
                    await Task.Delay(100 << attempt).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Release the marker so confirmed cache maintenance can retry a persistent lock.
                    Log.Warn($"清理现场数据副本失败：{directory}", error);
                    break;
                }
            }
            File.Delete(marker);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warn($"无法释放现场数据副本标记：{marker}", error);
        }
    }

    internal static bool IsProtected(string directory, int retentionDays)
    {
        try
        {
            if (Directory.GetCreationTimeUtc(directory) >= DateTime.UtcNow.AddDays(-retentionDays)) return true;
            string marker = directory + ".owner.json";
            if (!File.Exists(marker))
            {
                // Older hosts do not write ownership markers. Keep legacy copies while another host may use them.
                foreach (HostProcess process in HostProcess.GetProcessesByName("ColorVision"))
                {
                    using (process) { if (process.Id != Environment.ProcessId && !process.HasExited) return true; }
                }
                return false;
            }
            if (IsLink(marker)) return true;
            Owner owner = JsonSerializer.Deserialize<Owner>(File.ReadAllText(marker)) ?? throw new InvalidDataException("Invalid offline ownership marker.");
            if (owner.ProcessId <= 0 || owner.StartTimeUtcTicks <= 0) return true;
            try
            {
                using HostProcess process = HostProcess.GetProcessById(owner.ProcessId);
                return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == owner.StartTimeUtcTicks;
            }
            catch (ArgumentException) { return false; }
        }
        catch { return true; }
    }

    private sealed record Owner(int ProcessId, long StartTimeUtcTicks);

    private static IEnumerable<string> CopyDirectories(string root)
    {
        if (!Directory.Exists(root) || IsLink(root)) yield break;
        foreach (DirectoryInfo directory in new DirectoryInfo(root).EnumerateDirectories())
        {
            if (Guid.TryParseExact(directory.Name, "N", out _) && (directory.Attributes & FileAttributes.ReparsePoint) == 0)
                yield return directory.FullName;
        }
    }

    internal sealed record IdleCopies(FileMaintenanceSnapshot Files, string[] Directories, int EmptyCount);

    internal IdleCopies ScanIdleCopies()
    {
        FileMaintenanceSnapshot files = new Category(_root).Scan(0, null, CancellationToken.None);
        var directories = files.Files.Select(file => Path.GetDirectoryName(file.FullPath)!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int count = directories.Count;
        // File-only cleanup in older versions can leave empty directories with an owner marker.
        foreach (string directory in CopyDirectories(_root))
        {
            if (!directories.Contains(directory) && File.Exists(directory + ".owner.json") && !IsProtected(directory, 0)
                && !Directory.EnumerateFileSystemEntries(directory).Any())
                directories.Add(directory);
        }
        return new IdleCopies(files, directories.ToArray(), directories.Count - count);
    }

    internal FileMaintenanceCleanupResult CleanupIdleCopies(IdleCopies confirmed)
    {
        FileMaintenanceCleanupResult result = new Category(_root).Cleanup(confirmed.Files, CancellationToken.None);
        var issues = result.Issues.ToList();
        foreach (string directory in confirmed.Directories)
        {
            try
            {
                if (!Directory.Exists(directory) || IsLink(_root) || IsLink(directory) || IsProtected(directory, 0)
                    || Directory.EnumerateFileSystemEntries(directory).Any()) continue;
                Directory.Delete(directory);
                File.Delete(directory + ".owner.json");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                issues.Add($"{directory} — {error.Message}");
            }
        }
        return result with { FailedCount = result.FailedCount + issues.Count - result.Issues.Count, Issues = issues };
    }

    private sealed class Category(string root) : FileMaintenanceCategory
    {
        public override string Id => "ProjectARVRPro.OfflineData";
        public override string Title => DisplayText.Get("现场数据副本");
        public override string Description => DisplayText.Get("清理遗留的现场只读副本，保留正在使用的副本和原始资料。");
        public override int? DefaultRetentionDays => 7;
        public override IReadOnlyList<string> SourceDirectories => [root];

        public override FileMaintenanceSnapshot Scan(int retentionDays, FileMaintenanceSnapshot? previous, CancellationToken cancellationToken)
        {
            var rules = new List<MaintenanceFileCleanupRule>();
            bool scanning = true;
            foreach (string directory in CopyDirectories(root))
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Do not even enumerate database files held by a live window.
                if (IsProtected(directory, retentionDays)) continue;
                Func<string, bool> checkProtection = _ => !scanning && IsProtected(directory, retentionDays);
                foreach (string name in CopyFileNames)
                    rules.Add(new(Id, directory, name, RetentionDays: retentionDays, IsProtected: checkProtection));
            }
            try
            {
                return FileMaintenanceSnapshot.FromFiles(MaintenanceFileCleanup.Scan(rules, cancellationToken, previous?.Token as MaintenanceFileCleanupScanResult));
            }
            finally
            {
                // The confirmed snapshot retains these rules. Cleanup must read current ownership for each file.
                scanning = false;
            }
        }

        public override FileMaintenanceCleanupResult Cleanup(FileMaintenanceSnapshot confirmed, CancellationToken cancellationToken)
        {
            if (confirmed.Token is not MaintenanceFileCleanupScanResult files) throw new InvalidOperationException("Invalid offline file scan.");
            return FileMaintenanceCleanupResult.FromFiles(MaintenanceFileCleanup.Cleanup(files, cancellationToken));
        }
    }
}
