using ColorVision.UI.Desktop.Download;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ColorVision.UI.Tests;

// These tests protect file ownership, task lifecycle and legacy resume contracts shared by every downloader caller.
public sealed class DownloadManagerLifecycleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), nameof(DownloadManagerLifecycleTests), Guid.NewGuid().ToString("N"));
    private readonly string _dbPath;
    private readonly List<Aria2cDownloadManager> _managers = new();
    public DownloadManagerLifecycleTests()
    {
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "Downloads.db");
        WpfTestHost.Invoke(() => { });
    }
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private Aria2cDownloadManager Manager(FakeRpc rpc, FakeDaemon? daemon = null, DownloadManagerConfig? config = null)
    {
        var manager = new Aria2cDownloadManager(_dbPath, config ?? new DownloadManagerConfig { DefaultDownloadPath = _root },
            daemon ?? new FakeDaemon(), rpc, enablePolling: false, registerLifetime: false, directMode: () => true);
        _managers.Add(manager);
        return manager;
    }
    private DownloadEntry Entry(int id) => Assert.Single(new DownloadTaskStore(_dbPath).GetEntries(new[] { id }));
    private static Task Idle(DownloadTask task) => task.Runtime.Idle.WaitAsync(TimeSpan.FromSeconds(15));

    [Fact]
    public async Task HashMismatchCannotPromoteOrReportCompletion()
    {
        var rpc = new FakeRpc();
        var manager = Manager(rpc);
        var task = manager.AddVerifiedDownload("http://example.invalid/bad.bin", _root, expectedSha256: Hash("expected"));
        await Idle(task);
        rpc.Complete(task, "different");
        await manager.PollAsync();
        Assert.Equal(DownloadStatus.Failed, task.Status);
        Assert.False(File.Exists(task.SavePath));
        Assert.True(File.Exists(task.WorkingPath!));
    }

    [Fact]
    public async Task RestartLeavesUserPausedTaskPausedAndRestoresLegacyIncompleteTask()
    {
        var store = new DownloadTaskStore(_dbPath);
        store.Initialize();
        var paused = new DownloadEntry { Url = "http://example.invalid/paused.bin", FileName = "paused.bin", SavePath = Path.Combine(_root, "paused.bin"), Status = (int)DownloadStatus.Paused };
        var incomplete = new DownloadEntry { Url = "http://example.invalid/legacy.bin", FileName = "legacy.bin", SavePath = Path.Combine(_root, "legacy.bin"), Status = (int)DownloadStatus.Downloading };
        paused.Id = store.Insert(paused); incomplete.Id = store.Insert(incomplete);
        File.WriteAllText(incomplete.SavePath, "legacy partial");
        File.WriteAllText(incomplete.SavePath + ".aria2", "legacy resume");
        var rpc = new FakeRpc();
        var manager = Manager(rpc);
        manager.AutoRestartIncompleteDownloads();
        await manager.LoadRecordsAsync();
        var task = WpfTestHost.Invoke(() => manager.Tasks.Single(item => item.Id == incomplete.Id));
        await Idle(task);
        Assert.Equal((int)DownloadStatus.Paused, Entry(paused.Id).Status);
        Assert.Single(rpc.Calls.Where(call => call.Method == "aria2.addUri"));
        Assert.Equal("legacy partial", File.ReadAllText(incomplete.SavePath));
        Assert.True(File.Exists(incomplete.SavePath + ".aria2"));
        Assert.True(DownloadTaskStore.IsPathProtectedFromCleanup(_dbPath, incomplete.SavePath));
    }

    public void Dispose()
    {
        foreach (var manager in _managers) manager.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    internal sealed class FakeDaemon : IAria2Daemon
    {
        public bool IsRunning { get; private set; } = true;
        public bool IsRunningForNetworkMode(bool direct) => IsRunning;
        public int PreparePort(int port) => port;
        public void Start(int port, string secret, DownloadManagerConfig config, bool direct) => IsRunning = true;
        public void Stop(Action shutdown) => IsRunning = false;
        public void Dispose() { }
    }
    internal sealed class FakeRpc : IAria2RpcClient
    {
        public readonly ConcurrentQueue<(string Method, string? Gid)> Calls = new();
        public readonly ConcurrentDictionary<string, JObject> Statuses = new();
        public Task<JObject> CallAsync(string method, params object[] args) => CallAsync(method, CancellationToken.None, args);
        public Task<JObject> CallAsync(string method, CancellationToken token, params object[] args)
        {
            Calls.Enqueue((method, args.FirstOrDefault() as string));
            if (method == "aria2.addUri")
            {
                var options = (Dictionary<string, string>)args[1];
                string gid = options["gid"];
                Statuses[gid] = new JObject { ["status"] = "waiting", ["totalLength"] = "0", ["completedLength"] = "0", ["downloadSpeed"] = "0" };
                return Task.FromResult(new JObject { ["result"] = gid });
            }
            if (args.FirstOrDefault() is string target && Statuses.TryGetValue(target, out var status))
            {
                if (method == "aria2.remove") status["status"] = "removed";
                if (method == "aria2.pause") status["status"] = "paused";
                if (method == "aria2.unpause") status["status"] = "waiting";
            }
            return Task.FromResult(new JObject { ["result"] = "OK" });
        }
        public Task<Aria2StatusResult[]> GetStatusesAsync(string[] gids, string[] keys, CancellationToken token)
        {
            return Task.FromResult(gids.Select(gid => Statuses.TryGetValue(gid, out var status)
                ? new Aria2StatusResult(gid, (JObject)status.DeepClone(), null)
                : new Aria2StatusResult(gid, null, "GID is not found.")).ToArray());
        }
        public void Complete(DownloadTask task, string contents)
        {
            string path = task.WorkingPath ?? task.SavePath;
            File.WriteAllText(path, contents);
            Statuses[task.Gid!] = CompletedStatus(path, Encoding.UTF8.GetByteCount(contents));
        }
        public static JObject CompletedStatus(string path, long length) => new()
        {
            ["status"] = "complete", ["totalLength"] = length.ToString(), ["completedLength"] = length.ToString(), ["downloadSpeed"] = "0",
            ["files"] = new JArray(new JObject { ["path"] = path, ["selected"] = "true" })
        };
        public void Dispose() { }
    }
}
