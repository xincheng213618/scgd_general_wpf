using ColorVision.UI.Desktop.Download;
using ColorVision.UI.Search;
using System.IO;
using System.Text;

namespace ColorVision.UI.Tests;

public sealed class DownloadInfrastructureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), nameof(DownloadInfrastructureTests), Guid.NewGuid().ToString("N"));
    public DownloadInfrastructureTests() => Directory.CreateDirectory(_root);
    private string Write(string name, string data) { string path = Path.Combine(_root, name); File.WriteAllText(path, data); return path; }

    [Fact]
    public async Task PackageLookupReturnsPathsWithoutOpeningArchivesAndSkipsUnfinishedDownloads()
    {
        var search = new LocalPackageSearch(new SearchConfig { EnableEverythingSearch = false });
        const string name = "CVWindowsService[4.1.2.3] (现场).zip";
        Directory.CreateDirectory(Path.Combine(_root, "unfinished"));
        string incomplete = Write(Path.Combine("unfinished", name), "good");
        Write(Path.Combine("unfinished", name + ".aria2"), "pending");
        string folder = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        string local = Write(Path.Combine(folder, name), "path only");
        using var held = File.Open(local, FileMode.Open, FileAccess.Read, FileShare.None);
        var results = await search.FindAsync(_root, "CVWindowsService*.zip").ToListAsync();
        Assert.Equal(local, Assert.Single(results));
        Assert.True(File.Exists(incomplete));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            search.FindAsync(_root, name, new CancellationToken(true)).ToListAsync().AsTask());
    }

    [Fact]
    public void EverythingReplyUsesUnicodeOffsetsAndRejectsTruncatedOrInvalidPaths()
    {
        byte[] data = new byte[128];
        BitConverter.TryWriteBytes(data.AsSpan(20), 1);
        BitConverter.TryWriteBytes(data.AsSpan(32), 40);
        BitConverter.TryWriteBytes(data.AsSpan(36), 72);
        Encoding.Unicode.GetBytes("相机驱动.exe", data.AsSpan(40));
        Encoding.Unicode.GetBytes(@"D:\交付 软件", data.AsSpan(72));
        Assert.Equal(@"D:\交付 软件\相机驱动.exe", Assert.Single(EverythingIndex.ReadResults(data)));
        Assert.Empty(EverythingIndex.ReadResults(data.AsSpan(0, 75)));
        BitConverter.TryWriteBytes(data.AsSpan(36), int.MaxValue);
        Assert.Empty(EverythingIndex.ReadResults(data));
        BitConverter.TryWriteBytes(data.AsSpan(20), int.MaxValue);
        Assert.Empty(EverythingIndex.ReadResults(data));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyFailureOrCancellationPreservesPreexistingDestination(bool cancel)
    {
        string source = Write("source.bin", "DATA");
        string destination = Write("destination.bin", "FOREIGN");
        using var cancellation = new CancellationTokenSource();
        Task copy = LocalFileCopyService.CopyAsync(source, destination, 4, _ => { if (cancel) cancellation.Cancel(); }, cancellation.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copy);
        else await Assert.ThrowsAsync<IOException>(() => copy);
        Assert.Equal("FOREIGN", File.ReadAllText(destination));
        Assert.Empty(Directory.EnumerateFiles(_root, ".cvdownload-*.tmp"));
    }

    [Theory]
    [InlineData("..%5Coutside.bin", "outside.bin")]
    [InlineData("C%3A%5CWindows%5Coutside.bin", "outside.bin")]
    [InlineData("CON", "_CON")]
    public void MagnetNamesStayInsideSelectedDirectory(string encoded, string expected)
    {
        string name = DownloadPathResolver.GetFileNameFromUrl("magnet:?xt=urn:btih:123&dn=" + encoded);
        string path = DownloadPathResolver.GetUniqueFilePath(_root, name);
        Assert.Equal(expected, Path.GetFileName(path));
        Assert.Equal(Path.GetFullPath(_root), Path.GetDirectoryName(path));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
