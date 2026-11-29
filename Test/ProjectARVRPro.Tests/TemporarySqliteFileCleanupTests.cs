using System.Diagnostics;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class TemporarySqliteFileCleanupTests
{
    [Fact]
    public void CleanupDeletesDatabaseAndSidecarAfterSharingLockIsReleased()
    {
        var directory = Directory.CreateTempSubdirectory("ProjectARVRPro.SqliteCleanup.");
        string database = Path.Combine(directory.FullName, "results.db");
        string wal = database + "-wal";
        try
        {
            File.WriteAllText(database, "database");
            File.WriteAllText(wal, "sidecar");
            using FileStream held = File.OpenRead(wal);
            int sharingViolations = 0;

            TemporarySqliteFileCleanup.DeleteFiles([wal, database], () =>
            {
                sharingViolations++;
                held.Dispose();
            });

            Assert.Equal(1, sharingViolations);
            Assert.Empty(directory.EnumerateFileSystemInfos());
        }
        finally
        {
            File.Delete(wal);
            File.Delete(database);
            directory.Delete();
        }
    }

    [Fact]
    public void CleanupReportsSharingLockThatRemainsHeld()
    {
        var directory = Directory.CreateTempSubdirectory("ProjectARVRPro.SqliteCleanup.");
        string database = Path.Combine(directory.FullName, "results.db");
        try
        {
            File.WriteAllText(database, "database");
            using FileStream held = File.OpenRead(database);

            IOException error = Assert.Throws<IOException>(() => TemporarySqliteFileCleanup.DeleteFiles([database]));

            Assert.Equal(unchecked((int)0x80070020), error.HResult);
            Assert.True(File.Exists(database));
        }
        finally
        {
            File.Delete(database);
            directory.Delete();
        }
    }

    [Fact]
    public void CleanupPropagatesOtherErrorsWithoutRetrying()
    {
        var directory = Directory.CreateTempSubdirectory("ProjectARVRPro.SqliteCleanup.");
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => TemporarySqliteFileCleanup.DeleteFiles(
                [directory.FullName],
                () => throw new InvalidOperationException("Only file sharing violations may be retried.")));
        }
        finally
        {
            directory.Delete();
        }
    }
}

internal static class TemporarySqliteFileCleanup
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private static readonly TimeSpan RetryBudget = TimeSpan.FromMilliseconds(350);

    internal static void DeleteFiles(IEnumerable<string> paths, Action? onSharingViolation = null)
    {
        long started = Stopwatch.GetTimestamp();
        foreach (string path in paths)
        {
            while (true)
            {
                try
                {
                    File.Delete(path);
                    break;
                }
                catch (IOException error) when (error.HResult == SharingViolation && Stopwatch.GetElapsedTime(started) < RetryBudget)
                {
                    // A transient Windows handle can outlive the fixture's SQLite connections.
                    onSharingViolation?.Invoke();
                    Thread.Sleep(20);
                }
            }
        }
    }
}
