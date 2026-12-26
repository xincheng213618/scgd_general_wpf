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
