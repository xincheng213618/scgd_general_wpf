using ColorVision.UI.Desktop.Feedback;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace ColorVision.UI.Tests;

public sealed class FeedbackPackageTests
{
    [Fact]
    public void ReviewReflectsActualArchiveNamesAndSizesEvenWhenSomeSourcesFail()
    {
        var package = FeedbackPackage.Create([
            new Source("Logs", () => [
                (@"AppLogs\today.log", TemporaryFile("first")),
                ("AppLogs/today.log", TemporaryFile("second")),
                ("AppLogs/missing.log", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")))]),
            new Source("Broken", () => throw new IOException("Interrupted")),
            new Source("Empty", () => []),
            new Source("Other", () => [("Other/settings.txt", TemporaryFile("last"))])
        ], new Progress<string>());

        Assert.NotNull(package.ZipPath);
        try
        {
            using var archive = ZipFile.OpenRead(package.ZipPath);
            Assert.Equal(["AppLogs/today.log", "AppLogs/today_2.log", "Other/settings.txt"], archive.Entries.Select(entry => entry.FullName));
            Assert.Equal(archive.Entries.Select(entry => (entry.FullName, entry.Length)),
                package.Sources.SelectMany(source => source.Files).Select(file => (file.EntryPath, file.Length)));
            Assert.True(package.RequiresReview);
            Assert.Equal(2, package.WarningCount);
            Assert.Equal(1, package.EmptyCount);
            Assert.Equal(1, package.Sources[0].Skipped);
            Assert.True(package.Sources[1].Interrupted);
            Assert.False(package.Sources[2].HasWarning);
        }
        finally
        {
            File.Delete(package.ZipPath);
        }
    }

    [Fact]
    public void ReportsAreFlaggedWithoutTreatingAnErrorInsideADataRowAsACollectionFailure()
    {
        string rows = new('x', 10000);
        var package = FeedbackPackage.Create([
            new Source("Database", () => [
                ("Database/CameraCaptureTiming.json", TemporaryFile($$"""{"Status":"ok","Rows":[{"Status":"error","Name":"{{rows}}"}]}""")),
                ("Database/flow.db.export.json", TemporaryFile("""{"Status":"partial"}""")),
                ("Database/messages.db.export.json", TemporaryFile("""{"Status":"error"}"""))]),
            new Source("Config", () => [("Config/app.json.collection-error.txt", TemporaryFile("invalid"))]),
            new Source("Empty", () => [])
        ], new Progress<string>());

        Assert.NotNull(package.ZipPath);
        try
        {
            Assert.Equal([FeedbackCollectionWarning.None, FeedbackCollectionWarning.Partial,
                FeedbackCollectionWarning.Error, FeedbackCollectionWarning.Error],
                package.Sources.SelectMany(source => source.Files).Select(file => file.Warning));
            Assert.Equal(2, package.WarningCount);
            Assert.False(package.RequiresReview);
        }
        finally
        {
            File.Delete(package.ZipPath);
        }
    }

    [Fact]
    public void EmptyCollectionRequiresReviewAndLeavesNoEmptyArchive()
    {
        var package = FeedbackPackage.Create([new Source("None", () => [])], new Progress<string>());

        Assert.Null(package.ZipPath);
        Assert.True(package.RequiresReview);
        Assert.Equal(1, package.EmptyCount);
        Assert.Equal(0, package.TotalFiles);
    }

    private static string TemporaryFile(string contents)
    {
        string path = Path.GetTempFileName();
        File.WriteAllText(path, contents, Encoding.UTF8);
        return path;
    }

    private sealed class Source(string name, Func<IEnumerable<(string, string)>> collect) : IFeedbackLogCollector
    {
        public string Name => name;
        public int Order => 0;
        public IEnumerable<(string EntryPath, string FilePath)> CollectFiles() => collect();
    }
}
