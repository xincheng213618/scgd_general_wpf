using ColorVision.UI.Desktop.Download;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class DownloadInfrastructureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), nameof(DownloadInfrastructureTests), Guid.NewGuid().ToString("N"));
    public DownloadInfrastructureTests() => Directory.CreateDirectory(_root);
    private string Write(string name, string data) { string path = Path.Combine(_root, name); File.WriteAllText(path, data); return path; }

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
