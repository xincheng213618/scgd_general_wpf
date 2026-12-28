using LocalizedText = global::ColorVision.Rbac.DisplayText;
using ColorVision.Common.MVVM;
using ColorVision.UI.Marketplace;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows.Threading;
using log4net;

namespace ColorVision.Rbac.CloudDrive;

public sealed class CloudDriveManager : ViewModelBase
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(CloudDriveManager));
    private static CloudDriveManager? _instance;
    public static CloudDriveManager Instance => _instance ??= new CloudDriveManager();
    private readonly CloudDriveStore _store;
    private readonly CloudDriveState _state;
    private readonly TransferClient _client;
    // The FIFO excludes paused tasks, failed tasks and previews explicitly staged without uploading.
    private readonly Queue<CloudDriveItem> _pending = new();
    private readonly Dictionary<CloudDriveItem, TaskCompletionSource> _scheduled = [];
    private CancellationTokenSource? _cancellation;
    public ObservableCollection<CloudDriveItem> Items { get; }
    private bool _isBusy;
    public bool IsBusy { get => _isBusy; private set { SetProperty(ref _isBusy, value); OnPropertyChanged(nameof(IsIdle)); } }
    public bool IsIdle => !IsBusy;
    private string _status = string.Empty;
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    private string _limitText = "免账号分享 · 分享有效期 24 小时 · 正在读取服务器限制…";
    public string LimitText { get => _limitText; private set => SetProperty(ref _limitText, value); }

    private CloudDriveManager() : this(
        new CloudDriveStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ColorVision", "CloudDrive")),
        new Uri(MarketplaceConfig.ServiceBaseUrl.TrimEnd('/') + "/"),
        new HttpClient(new HttpClientHandler { UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan })
    { }

    public CloudDriveManager(CloudDriveStore store, Uri serviceUri, HttpClient http)
    {
        _store = store;
        _state = _store.Load(serviceUri.AbsoluteUri);
        // Stored records are oldest first; the window shows the latest additions first.
        Items = new ObservableCollection<CloudDriveItem>(Enumerable.Reverse(_state.Items));
        // The cloud drive always uses its own anonymous identity, independent of RBAC and browser login.
        _client = new TransferClient(http, serviceUri, _state.ClientId);
        Save();
    }

    private void Save(IEnumerable<CloudDriveItem>? newestFirst = null)
    {
        var previous = _state.Items;
        _state.Items = (newestFirst ?? Items).Reverse().ToList();
        try { _store.Save(_state); }
        catch { _state.Items = previous; throw; }
    }

    public async Task RefreshCapabilitiesAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var capabilities = await _client.GetCapabilitiesAsync(timeout.Token);
            SetCapabilities(capabilities);
        }
        catch (Exception ex) { LimitText = "无法读取服务器限制：" + ex.Message; }
    }

    private void SetCapabilities(TransferCapabilities capabilities)
    {
        LimitText = capabilities.AnonymousTransferUploadEnabled
            ? $"无需账号 · 单文件 / 压缩包上限 {CloudDriveItem.FormatSize(capabilities.AnonymousTransferMaxBytes)} · 分享有效期 24 小时"
            : "服务器尚未开放免账号上传，需启用匿名文件中转。";
    }

    /// <summary>Saves and starts only the files and folders newly added by this operation.</summary>
    public void AddPaths(IEnumerable<string> paths)
    {
        var added = StorePaths(paths, null);
        if (added.Count > 0) _ = ScheduleAsync(added);
    }

    private List<CloudDriveItem> StorePaths(IEnumerable<string> paths, UploadSourceVersion? preview)
    {
        var pendingPaths = Items.Where(item => !item.IsComplete).Select(item => Path.TrimEndingDirectorySeparator(item.SourcePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<CloudDriveItem>();
        int skipped = 0;
        foreach (string path in paths)
        {
            bool folder = preview == null && Directory.Exists(path);
            if (!folder && !File.Exists(path))
            {
                skipped++;
                continue;
            }
            string fullPath = Path.GetFullPath(path);
            if (folder) fullPath = Path.TrimEndingDirectorySeparator(fullPath);
            if (!pendingPaths.Add(fullPath))
            {
                skipped++;
                continue;
            }
            string displayName = folder ? new DirectoryInfo(fullPath).Name + ".zip" : Path.GetFileName(fullPath);
            var entry = new CloudDriveItem
            {
                SourcePath = fullPath, DisplayName = displayName, IsFolder = folder,
                RemoteName = TransferClient.UniqueRemoteName(displayName), PreviewVersion = preview,
                Size = folder ? 0 : preview?.Length ?? new FileInfo(fullPath).Length
            };
            entry.UploadPath = folder ? Path.Combine(_store.PackagesDirectory, entry.Id + ".zip") : fullPath;
            added.Add(entry);
        }
        if (added.Count > 0)
        {
            Save(Enumerable.Reverse(added).Concat(Items));
            foreach (var entry in added) Items.Insert(0, entry);
        }
        string summary = skipped > 0
            ? LocalizedText.Format($"已添加 {added.Count} 项，跳过 {skipped} 个重复或不存在的路径。")
            : LocalizedText.Format($"已添加 {added.Count} 项。");
        if (!IsBusy || skipped > 0) Status = summary;
        return added;
    }

    /// <summary>Queue one previewed file. Pass the returned item to UploadAsync to leave other pending items alone.</summary>
    public CloudDriveItem QueueFile(string path, long expectedLength, long expectedLastWriteTicks)
    {
        string fullPath = Path.GetFullPath(path);
        var file = new FileInfo(fullPath);
        if (!file.Exists) throw new FileNotFoundException(LocalizedText.Get("文件不存在。"), fullPath);
        var preview = new UploadSourceVersion(expectedLength, expectedLastWriteTicks);
        preview.Verify(file.Length, file.LastWriteTimeUtc.Ticks);
        var pending = Items.FirstOrDefault(item => !item.IsComplete && !item.IsFolder
            && string.Equals(item.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(item.UploadPath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (pending == null)
            return StorePaths([fullPath], preview).SingleOrDefault() ?? throw new IOException(LocalizedText.Get("无法将文件加入上传队列。"));

        if (pending.PreviewVersion is { } original)
        {
            original.Verify(expectedLength, expectedLastWriteTicks);
            return pending;
        }
        // Ordinary queue entries have no timestamp until their first fingerprint is saved.
        preview.Verify(pending.Size, pending.LastWriteTicks == 0 ? expectedLastWriteTicks : pending.LastWriteTicks);
        pending.PreviewVersion = preview;
        try { Save(); }
        catch { pending.PreviewVersion = null; throw; }
        return pending;
    }

    public void Remove(CloudDriveItem item) => RemoveRecords([item]);

    internal void RemoveRecords(IEnumerable<CloudDriveItem> items)
    {
        if (IsBusy) return;
        var selection = items.ToHashSet();
        var removed = Items.Where(selection.Contains).ToArray();
        if (removed.Length == 0) return;

        Save(Items.Where(item => !selection.Contains(item)));
        bool cleanupFailed = false;
        foreach (var item in removed)
        {
            Items.Remove(item);
            try { DeleteOwnedPackage(item); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                cleanupFailed = true;
                Log.Warn("Unable to remove obsolete cloud drive package.", ex);
            }
        }
        Status = cleanupFailed
            ? LocalizedText.Get("已移除本机记录，部分临时压缩包未能清理。")
            : LocalizedText.Format($"已移除 {removed.Length} 条本机记录。");
    }

    private void DeleteOwnedPackage(CloudDriveItem item)
    {
        if (!item.IsFolder) return;
        string expected = Path.GetFullPath(Path.Combine(_store.PackagesDirectory, item.Id + ".zip"));
        if (!string.Equals(expected, Path.GetFullPath(item.UploadPath), StringComparison.OrdinalIgnoreCase)) return;
        if (File.Exists(expected)) File.Delete(expected);
    }

    public void Pause()
    {
        if (_cancellation is not { } current) return;
        // Pause the work already in the queue. A later drop can arrive before the active request stops.
        StopWaiting(null);
        current.Cancel();
    }

    private void StopWaiting(string? error)
    {
        while (_pending.TryDequeue(out var item))
        {
            item.Error = error ?? "";
            item.Status = LocalizedText.Get(item.IsFailed ? "上传失败，可重试" : "已暂停，可继续");
            item.Refresh();
            FinishRequest(item);
        }
    }

    private void FinishRequest(CloudDriveItem item)
    {
        _scheduled.Remove(item, out var completion);
        completion!.TrySetResult();
    }

    internal void ReportLinkCopied() => Status = LocalizedText.Get("分享链接已复制，可发送给其他人。");

    public Task UploadAsync(CloudDriveItem? selected = null) => UploadSelectedAsync(selected == null ? null : [selected]);

    internal bool IsScheduled(CloudDriveItem item) => _scheduled.ContainsKey(item);

    internal Task UploadSelectedAsync(IReadOnlyCollection<CloudDriveItem>? selected)
    {
        var selection = selected?.ToHashSet();
        return ScheduleAsync(Items.Reverse().Where(item => selection == null || selection.Contains(item)));
    }

    private Task ScheduleAsync(IEnumerable<CloudDriveItem> items)
    {
        var requests = new List<Task>();
        foreach (var item in items)
        {
            if (item.IsComplete) continue;
            if (!_scheduled.TryGetValue(item, out var completion))
            {
                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _scheduled.Add(item, completion);
                _pending.Enqueue(item);
                item.Error = "";
                item.Status = LocalizedText.Get("排队中，将自动上传");
                item.Refresh();
            }
            requests.Add(completion.Task);
        }
        if (requests.Count == 0)
        {
            if (!IsBusy) Status = "请先添加要上传的文件或文件夹。";
            return Task.CompletedTask;
        }
        if (!IsBusy) _ = ProcessQueueAsync();
        return Task.WhenAll(requests);
    }

    private async Task ProcessQueueAsync()
    {
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        IsBusy = true;
        int done = 0, attempted = 0;
        try
        {
            Status = "正在连接云盘服务器…";
            var capabilities = await TransferClient.RetryRequestAsync(() => _client.GetCapabilitiesAsync(cancellation.Token), message => Status = message, cancellation.Token);
            SetCapabilities(capabilities);
            if (!capabilities.AnonymousTransferUploadEnabled) throw new IOException(LimitText);
            while (!cancellation.IsCancellationRequested && _pending.TryDequeue(out var item))
            {
                attempted++;
                bool showProgress = true;
                DispatcherTimer? speedTimer = null;
                try
                {
                    if (item.IsFolder && !File.Exists(item.UploadPath))
                    {
                        if (item.Fingerprint.Length > 0) throw new IOException("续传所需的本地 ZIP 已丢失，请移除此记录后重新添加文件夹。");
                        item.Status = "正在打包";
                        item.Refresh();
                        Status = $"正在打包 {item.DisplayName}，完成后开始上传。";
                        var packageProgress = new Progress<long>(bytes => { Status = $"正在打包 {item.DisplayName} · 已读取 {CloudDriveItem.FormatSize(bytes)}"; });
                        await Task.Run(() => CloudDrivePackage.CreateAsync(item.SourcePath, item.UploadPath, capabilities.AnonymousTransferMaxBytes, packageProgress, cancellation.Token), cancellation.Token);
                    }
                    item.Size = item.PreviewVersion?.Length ?? new FileInfo(item.UploadPath).Length;
                    if (item.Size > capabilities.AnonymousTransferMaxBytes) throw new IOException($"超过服务器上限 {CloudDriveItem.FormatSize(capabilities.AnonymousTransferMaxBytes)}，请分批上传。");
                    item.Status = "校验文件 / 查询断点";
                    item.Refresh();
                    Status = LocalizedText.Format($"关闭云盘窗口不影响上传。正在处理 {item.DisplayName}。");
                    var transferTime = Stopwatch.StartNew();
                    var lastActivity = new Stopwatch();
                    var samples = new Queue<(long Bytes, double Seconds)>();
                    string? retryNotice = null;
                    var progress = new Progress<TransferProgress>(value =>
                    {
                        if (!showProgress || item.IsComplete) return;
                        if (retryNotice != null || value.RetryNotice != null || value.Sent < item.SentBytes)
                        {
                            samples.Clear();
                            item.UploadBytesPerSecond = null;
                        }

                        // Count each byte only once, even after retries. Write progress keeps the
                        // estimate responsive on slow links before the first full part is committed.
                        double now = transferTime.Elapsed.TotalSeconds;
                        while (samples.Count > 1 && now - samples.Peek().Seconds > 10)
                            samples.Dequeue();
                        if (samples.TryPeek(out var first) && now - first.Seconds >= 0.5 && value.Sent > first.Bytes)
                            item.UploadBytesPerSecond = (value.Sent - first.Bytes) / (now - first.Seconds);
                        samples.Enqueue((value.Sent, now));
                        lastActivity.Restart();
                        retryNotice = value.RetryNotice;
                        item.TransferNotice = retryNotice ?? "";
                        item.SentBytes = value.Sent;
                        item.EstimatedRemaining = item.UploadBytesPerSecond is double rate && rate > 0 && value.Sent < value.Total
                            ? TimeSpan.FromSeconds(Math.Ceiling((value.Total - value.Sent) / rate))
                            : null;
                        item.Status = retryNotice != null ? "等待自动重试" : value.Confirmed == value.Total ? "正在合并校验"
                            : value.Sent == value.Total ? "服务器确认中"
                            : value.AwaitingConfirmation ? "等待分块确认"
                            : value.PendingParts > 1 ? LocalizedText.Format($"正在上传 · {value.PendingParts} 块并行") : "正在上传";
                        item.Refresh();
                    });
                    speedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                    speedTimer.Tick += (_, _) =>
                    {
                        if (!showProgress || item.IsComplete || !item.HasUploadProgress || item.HasUploadMessage || lastActivity.Elapsed.TotalSeconds < 5) return;
                        item.TransferNotice = item.Status is "服务器确认中" or "等待分块确认" or "正在合并校验"
                            ? "等待服务器确认，已确认的数据可用于续传。"
                            : "暂时没有发送进展，连接超时后将自动重试。";
                        item.EstimatedRemaining = null;
                        item.UploadBytesPerSecond = null;
                        item.Refresh();
                    };
                    speedTimer.Start();
                    await _client.UploadAsync(item, () => { Save(); item.Refresh(); }, progress, cancellation.Token);
                    item.Status = LocalizedText.Get(item.CanShare ? "已完成" : "分享已过期");
                    Save();
                    // Only remove the ZIP created by this item, after persisting the completed receipt.
                    try { DeleteOwnedPackage(item); } catch (IOException) { }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    item.Status = LocalizedText.Get("已暂停，可继续");
                }
                catch (Exception ex)
                {
                    item.Status = LocalizedText.Get(item.IsComplete ? "已完成" : "上传失败，可重试");
                    item.Error = ex.Message;
                    Log.Warn($"云盘上传失败（服务器已确认 {item.ConfirmedBytes} / {item.Size} 字节）：{ex.Message}");
                }
                finally
                {
                    showProgress = false;
                    speedTimer?.Stop();
                    item.SentBytes = null;
                    item.UploadBytesPerSecond = null;
                    item.EstimatedRemaining = null;
                    item.TransferNotice = "";
                }
                try
                {
                    item.Refresh();
                    Save();
                    if (item.IsComplete) done++;
                }
                finally { FinishRequest(item); }
            }
            Status = cancellation.IsCancellationRequested ? LocalizedText.Get("已暂停，上传记录已保留。")
                : LocalizedText.Format($"本次完成 {done} / {attempted} 项。");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { Status = LocalizedText.Get("已暂停，上传记录已保留。"); }
        catch (Exception ex)
        {
            Status = ex.Message;
            if (!cancellation.IsCancellationRequested) StopWaiting(Status);
        }
        finally
        {
            _cancellation = null;
            // Only new requests made after Pause can still be waiting. Keep one worker at a time.
            if (_pending.Count == 0) IsBusy = false;
            else _ = ProcessQueueAsync();
        }
    }
}
