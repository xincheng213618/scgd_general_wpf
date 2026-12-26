using ColorVision.UI.Maintenance;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class MaintenanceFileCleanupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ColorVisionMaintenanceTests-").FullName;

    [Fact]
    public void IncrementalScanReusesUnchangedEntriesAndReconcilesChangedNewAndRemovedFiles()
    {
        string unchanged = CreateFile("unchanged.log");
        string changed = CreateFile("changed.log");
        string removed = CreateFile("removed.log");
        var first = MaintenanceFileCleanup.Scan([Rule()]);
        File.AppendAllText(changed, "new bytes");
        File.SetLastWriteTimeUtc(changed, DateTime.UtcNow.AddDays(-60));
        File.Delete(removed);
        string added = CreateFile("added.log");

        var second = MaintenanceFileCleanup.Scan([Rule()], previous: first);

        Assert.Equal(1, second.ReusedFileCount);
        Assert.Equal(new[] { unchanged, changed, added }.OrderBy(path => path), second.Files.Select(file => file.FullPath).OrderBy(path => path));
        Assert.Equal(new FileInfo(changed).Length, second.Files.Single(file => file.FullPath == changed).Length);
        Assert.Equal(second.Files.Sum(file => new FileInfo(file.FullPath).Length), second.TotalBytes);
    }

    [Fact]
    public void CleanupSkipsFileChangedSinceConfirmation()
    {
        string file = CreateFile("changed.log");
        MaintenanceFileCleanupScanResult scan = MaintenanceFileCleanup.Scan([Rule()]);
        File.AppendAllText(file, "changed");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-90));

        MaintenanceFileCleanupResult result = MaintenanceFileCleanup.Cleanup(scan);

        Assert.Equal(1, result.SkippedFileCount);
        Assert.Equal(0, result.DeletedFileCount);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void CancellationBeforeScanOrCleanupDoesNotDeleteAnything()
    {
        string file = CreateFile("keep.log");
        MaintenanceFileCleanupScanResult scan = MaintenanceFileCleanup.Scan([Rule()]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.True(MaintenanceFileCleanup.Scan([Rule()], cancellation.Token).IsCancelled);
        MaintenanceFileCleanupResult result = MaintenanceFileCleanup.Cleanup(scan, cancellation.Token);
        Assert.True(result.IsCancelled);
        Assert.Equal(0, result.DeletedFileCount);
        Assert.True(File.Exists(file));
    }

    private MaintenanceFileCleanupRule Rule() => new("logs", _root, "*.log", RetentionDays: 30);

    private string CreateFile(string relativePath, int ageDays = 90)
    {
        string file = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "test data");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-ageDays));
        return file;
    }

    public void Dispose()
    {
        string fullRoot = Path.GetFullPath(_root);
        string tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
        if (!fullRoot.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(fullRoot).StartsWith("ColorVisionMaintenanceTests-", StringComparison.Ordinal))
            throw new InvalidOperationException("Refusing to remove an unexpected test directory.");
        if (Directory.Exists(fullRoot))
            Directory.Delete(fullRoot, recursive: true);
    }
}
