using ColorVision.Engine.FlowProcessing.PostProcess;
using System.Diagnostics;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class FileCleanupPostProcessorTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("ColorVision-flow-file-cleanup-").FullName;
    private static readonly DateTime Timestamp = new(2026, 11, 29, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void KeepsTheNewestCandidatesBelowAtAndAboveRetentionCount(int fileCount)
    {
        string[] files = Enumerable.Range(0, fileCount).Select(i => CreateFile($"{i}.tmp", Timestamp.AddMinutes(i))).ToArray();
        var processor = CreateProcessor();
        processor.Config.KeepRecentFiles = 3;

        Assert.True(Process(processor));

        Assert.Equal(files.TakeLast(3), files.Where(File.Exists));
    }

    [Fact]
    public void EmptyFolderCleanupAlwaysPreservesTheConfiguredRoot()
    {
        string file = CreateFile("result.tmp", Timestamp);
        var processor = CreateProcessor();
        processor.Config.FolderPath += Path.DirectorySeparatorChar;
        processor.Config.DeleteEmptyFolders = true;

        Assert.True(Process(processor));

        Assert.False(File.Exists(file));
        Assert.True(Directory.Exists(directory));
    }

    [Fact]
    public void RecursiveCleanupSkipsChildJunctionsAndRejectsAConfiguredJunction()
    {
        string nested = Directory.CreateDirectory(Path.Combine(directory, "nested")).FullName;
        string nestedFile = Path.Combine(nested, "delete.tmp");
        string destination = Directory.CreateTempSubdirectory("ColorVision-flow-file-cleanup-target-").FullName;
        string target = Path.Combine(destination, "keep.tmp");
        string junction = Path.Combine(directory, "junction");
        try
        {
            File.WriteAllText(nestedFile, "synthetic nested file");
            File.WriteAllText(target, "synthetic link target");
            CreateJunction(junction, destination);
            var processor = CreateProcessor();
            processor.Config.IncludeSubfolders = true;
            processor.Config.DeleteEmptyFolders = true;

            Assert.True(Process(processor));
            Assert.False(Directory.Exists(nested));
            Assert.True(File.Exists(target));

            processor.Config.FolderPath = junction;
            Assert.False(Process(processor));
            Assert.True(File.Exists(target));
        }
        finally
        {
            if (Directory.Exists(junction)) Directory.Delete(junction);
            if (File.Exists(nestedFile)) File.Delete(nestedFile);
            if (Directory.Exists(nested)) Directory.Delete(nested);
            File.Delete(target);
            Directory.Delete(destination);
        }
    }

    [Fact]
    public void InvalidFolderIsAFailureAndAValidFolderWithNoMatchesIsASuccess()
    {
        string file = CreateFile("result.txt", Timestamp);
        var processor = CreateProcessor();
        Assert.True(Process(processor));
        Assert.True(File.Exists(file));

        processor.Config.FolderPath = Path.Combine(directory, "missing");
        Assert.False(Process(processor));
        processor.Config.Enabled = false;
        Assert.True(Process(processor));
    }

    [Fact]
    public void LockedFileReportsFailureAndDoesNotPreventDeletingOtherCandidates()
    {
        string lockedFile = CreateFile("locked.tmp", Timestamp);
        string otherFile = CreateFile("other.tmp", Timestamp.AddMinutes(-1));
        using var handle = File.Open(lockedFile, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.False(Process(CreateProcessor()));

        Assert.True(File.Exists(lockedFile));
        Assert.False(File.Exists(otherFile));
    }

    private FileCleanupPostProcessor CreateProcessor() => new() { Config = { FolderPath = directory } };

    private static bool Process(FileCleanupPostProcessor processor) => processor.Process(new PostProcessContext(new PostProcessConfig()));

    private static void CreateJunction(string link, string target)
    {
        var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add($"New-Item -ItemType Junction -Path '{link.Replace("'", "''")}' -Target '{target.Replace("'", "''")}' -ErrorAction Stop | Out-Null");
        using var process = System.Diagnostics.Process.Start(start)!;
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    private string CreateFile(string name, DateTime lastWriteTime)
    {
        string path = Path.Combine(directory, name);
        File.WriteAllText(path, name);
        File.SetLastWriteTimeUtc(path, lastWriteTime);
        return path;
    }

    public void Dispose()
    {
        if (!Directory.Exists(directory)) return;
        foreach (string path in Directory.EnumerateFiles(directory)) File.Delete(path);
        Directory.Delete(directory);
    }
}
