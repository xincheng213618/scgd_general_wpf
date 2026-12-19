using ColorVision.UI.Desktop.Download;
using ColorVision.Update;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Interop;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class ApplicationVersionHistoryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ColorVisionHistory-");

    [Theory]
    [InlineData("1.4.18.155", true, true)]
    [InlineData("1.4.18.156", true, false)]
    [InlineData("1.4.18.157", false, false)]
    [InlineData("1.4.17.155", true, false)]
    [InlineData("1.3.18.155", false, false)]
    [InlineData("1.4.18.1", true, false)]
    [InlineData("1.4.18.1", false, true)]
    [InlineData("1.4.18.0", false, false)]
    public void OnlyOlderPackagesFromTheCurrentCheckpointAreEligible(string version, bool incremental, bool expected) =>
        Assert.Equal(expected, ApplicationVersionHistory.CanRestore(new Version(1, 4, 18, 156), Version.Parse(version), incremental));

    [Fact]
    public void OnlyCompletedDownloadsAreReadWithoutStartingTheManagerOrChangingItsDatabase()
    {
        string dbPath = Path.Combine(_root.FullName, "Downloads.db");
        Assert.Empty(DownloadTaskStore.ReadCompletedApplicationPackages(dbPath));
        Assert.False(File.Exists(dbPath));
        var store = new DownloadTaskStore(dbPath);
        store.Initialize();
        foreach (DownloadStatus status in new[] { DownloadStatus.Paused, DownloadStatus.Failed, DownloadStatus.Completed, DownloadStatus.FileDeleted })
            store.Insert(new DownloadEntry { Status = (int)status, Url = "https://example.invalid/update", FileName = "file.cvx",
                SavePath = Path.Combine(_root.FullName, "file.cvx"), ContentSha256 = new string('C', 64), Authorization = "test" });
        store.Insert(new DownloadEntry { Status = (int)DownloadStatus.Completed, FileName = "plugin.cvxp", SavePath = Path.Combine(_root.FullName, "plugin.cvxp") });

        byte[] DatabaseHash()
        {
            using var stream = File.Open(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return SHA256.HashData(stream);
        }
        var before = DatabaseHash();
        var record = Assert.Single(DownloadTaskStore.ReadCompletedApplicationPackages(dbPath));
        Assert.Equal((int)DownloadStatus.Completed, record.Status);
        Assert.Equal(new string('C', 64), record.ContentSha256);
        Assert.Null(record.Authorization);
        Assert.Empty(record.Url);
        Assert.Equal(before, DatabaseHash());
    }

    [Fact]
    public async Task RestoreRechecksRecordSizeVersionAndHashThenUsesOnlyTheSelectedFile()
    {
        var (current, entry) = MakeDownload();
        var package = Assert.Single(ApplicationVersionHistory.Find(current, [entry, entry], default));
        Assert.True(package.IsIncremental);
        Assert.Empty(ApplicationVersionHistory.Find(package.Version, [entry], default));

        int starts = 0;
        bool Start(DownloadedApplicationVersion selected)
        {
            starts++;
            Assert.Same(package, selected);
            Assert.Throws<IOException>(() => File.OpenWrite(selected.FilePath));
            return true;
        }
        Task<bool> Restore() => ApplicationVersionHistory.RestoreAsync(package, current, () => [entry], Start, default);
        Assert.True(await Restore());
        await Assert.ThrowsAsync<InvalidDataException>(() => ApplicationVersionHistory.RestoreAsync(package, current, () => [], Start, default));
        entry.Status = (int)DownloadStatus.Failed;
        await Assert.ThrowsAsync<InvalidDataException>(Restore);
        entry.Status = (int)DownloadStatus.Completed;
        entry.TotalBytes++;
        await Assert.ThrowsAsync<InvalidDataException>(Restore);
        entry.TotalBytes--;
        string resumeMarker = entry.SavePath + ".aria2";
        File.WriteAllText(resumeMarker, "partial");
        Assert.Empty(ApplicationVersionHistory.Find(current, [entry], default));
        await Assert.ThrowsAsync<InvalidDataException>(Restore);
        File.Delete(resumeMarker);
        // Change one byte without affecting the file size, ZIP directory or executable version.
        byte[] contents = await File.ReadAllBytesAsync(entry.SavePath);
        int index = contents.AsSpan().LastIndexOf("text"u8);
        Assert.True(index >= 0);
        contents[index] ^= 1;
        await File.WriteAllBytesAsync(entry.SavePath, contents);
        Assert.True(AutoUpdater.IsApplicationPackageFileReady(entry.SavePath, true, package.Version));
        await Assert.ThrowsAsync<InvalidDataException>(Restore);
        File.Delete(entry.SavePath);
        await Assert.ThrowsAsync<InvalidDataException>(Restore);
        Assert.Equal(1, starts);
    }

    [Fact]
    public void WrongEmbeddedVersionAndNonCanonicalExecutableAreNotOffered()
    {
        var (current, entry) = MakeDownload();
        string wrongName = AutoUpdater.GetIncrementalPackageFileName(new Version(current.Major, current.Minor, current.Build, current.Revision + 1));
        string renamed = Path.Combine(_root.FullName, wrongName);
        File.Copy(entry.SavePath, renamed);
        entry.SavePath = renamed;
        var later = new Version(current.Major, current.Minor, current.Build, current.Revision + 2);
        Assert.Empty(ApplicationVersionHistory.Find(later, [entry], default));
        Assert.False(AutoUpdater.IsApplicationPackageName("ColorVision-1.4.18.55-extra.exe", "ColorVision-1.4.18.55.exe"));
        Assert.True(AutoUpdater.IsApplicationPackageName("ColorVision-1.4.18.55(1).exe", "ColorVision-1.4.18.55.exe"));
        Assert.True(AutoUpdater.IsApplicationPackageName("ColorVision-Update-[1.4.18.55] (2).cvx", "ColorVision-Update-[1.4.18.55].cvx"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LocalPackagesAskOnceBeforeStartingAndSilentPackagesSkipTheQuestion(bool plugin)
    {
        string path = Path.Combine(_root.FullName, plugin ? "sample.cvxp" : "sample.cvx");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            if (plugin)
            {
                using var writer = new StreamWriter(zip.CreateEntry("Sample/manifest.json").Open());
                writer.Write("""{"id":"Sample.Plugin","version":"1.2.3.4"}""");
            }
            else
                zip.CreateEntryFromFile(typeof(AutoUpdater).Assembly.Location, "ColorVision.exe", CompressionLevel.NoCompression);
        }
        List<string> questions = [];
        int starts = 0;
        StartupUpdateOutcome Install(bool silent, bool accepted) => StartupUpdatePackageHandler.InstallLocalPackage(path, silent, null,
            message => { questions.Add(message); return accepted; },
            (apps, plugins) => { starts++; return Assert.Single(plugin ? plugins! : apps) == path; });
        Assert.Equal(StartupUpdateOutcome.Cancelled, Install(false, false));
        Assert.Equal(0, starts);
        string question = Assert.Single(questions);
        Assert.Contains(AppContext.BaseDirectory, question);
        Assert.Contains(AutoUpdater.CurrentVersion!.ToString(), question);
        if (plugin) Assert.Contains("Sample.Plugin 1.2.3.4", question);
        Assert.Equal(StartupUpdateOutcome.HandedOff, Install(false, true));
        Assert.Equal(StartupUpdateOutcome.HandedOff, Install(true, false));
        Assert.Equal(2, starts);
        Assert.Equal(2, questions.Count);
        File.WriteAllText(path + ".aria2", "partial");
        Assert.Equal(StartupUpdateOutcome.Failed, Install(true, true));
        Assert.Equal(2, starts);
    }

    [Fact]
    public void PackageMessagesAreDistinctFromCommandLineAndRequireAcknowledgement()
    {
        WpfTestHost.Invoke(() =>
        {
            using var source = new HwndSource(new HwndSourceParameters("ColorVision package test") { WindowStyle = 0 });
            bool accept = false;
            bool receivedPackage = false;
            string[] received = [];
            source.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg != SingleInstanceCommandLineTransport.MessageId) return IntPtr.Zero;
                handled = SingleInstanceCommandLineTransport.TryReceive(lParam, out received, out receivedPackage);
                return handled && accept ? 1 : 0;
            });
            string path = Path.Combine(_root.FullName, "旧版 [1.4.18.155].cvx");
            Assert.False(SingleInstanceCommandLineTransport.TrySendUpdatePackage(source.Handle, path));
            accept = true;
            Assert.True(SingleInstanceCommandLineTransport.TrySendUpdatePackage(source.Handle, path));
            Assert.True(receivedPackage);
            Assert.Equal([path, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)], received);
            Assert.True(SingleInstanceCommandLineTransport.TrySend(source.Handle, ["--input", path]));
            Assert.False(receivedPackage);
            Assert.Equal(["--input", path], received);
        });
    }

    [Fact]
    public void HistoryCanBeBrowsedWithoutPreparingTheRunningApplicationAndHonorsAVeto()
    {
        WpfTestHost.Invoke(() =>
        {
            int preparations = 0;
            var window = new ApplicationSnapshotsWindow
            {
                ShowDownloadedVersions = true, IsRunningApplication = true, ValidateRuntimeOperation = () => { },
                PrepareRuntimeOperation = _ => { preparations++; throw new OperationCanceledException("keep working"); },
            };
            try
            {
                Assert.True(window.ShowDownloadedVersions);
                Assert.False(window.SnapshotsTab.IsChecked);
                window.ShowDownloadedVersions = false;
                Assert.True(window.SnapshotsTab.IsChecked);
                Assert.False(window.ShowDownloadedVersions);
                Assert.Equal(0, preparations);
                window.ShowDownloadedVersions = true;
                bool installed = false;
                window.RestoreConfirmedAsync("test", () => { installed = true; return Task.CompletedTask; }).GetAwaiter().GetResult();
                Assert.Equal(1, preparations);
                Assert.False(installed);
                Assert.Equal("keep working", window.StatusText);
                Assert.False(window.IsBusy);
            }
            finally { window.Close(); }
        });
    }

    private (Version Current, DownloadEntry Entry) MakeDownload()
    {
        string executable = typeof(ZipFile).Assembly.Location;
        Version version = Version.Parse(FileVersionInfo.GetVersionInfo(executable).FileVersion!);
        Assert.True(version.Revision >= 2);
        string path = Path.Combine(_root.FullName, AutoUpdater.GetIncrementalPackageFileName(version));
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(executable, "ColorVision.exe", CompressionLevel.NoCompression);
            using var writer = new StreamWriter(zip.CreateEntry("extra.txt", CompressionLevel.NoCompression).Open());
            writer.Write("text");
        }
        return (new Version(version.Major, version.Minor, version.Build, version.Revision + 1), new DownloadEntry
        {
            Id = 42, SavePath = path, Status = (int)DownloadStatus.Completed,
            ContentSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), TotalBytes = new FileInfo(path).Length
        });
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (FileInfo file in _root.GetFiles()) file.Delete();
        _root.Delete();
    }
}
