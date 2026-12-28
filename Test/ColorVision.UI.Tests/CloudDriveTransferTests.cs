using ColorVision.Rbac.CloudDrive;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class CloudDriveTransferTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ColorVisionCloudDriveTests", Guid.NewGuid().ToString("N"));
    private readonly Uri _server = new("http://localhost:9998/");

    public CloudDriveTransferTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public Task AddStartsImmediatelyAndAppendsFilesAndFoldersInOrder() => WpfTestHost.Invoke<Task>(async () =>
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new UploadServer
        {
            BeforePartResponse = (_, token) =>
            {
                started.TrySetResult();
                return release.Task.WaitAsync(token);
            }
        };
        using var http = new HttpClient(handler);
        var manager = new CloudDriveManager(new CloudDriveStore(_directory), _server, http);
        var first = CreateItem(200);
        string second = Path.Combine(_directory, "second.bin");
        File.WriteAllText(second, "second");
        string folder = Directory.CreateDirectory(Path.Combine(_directory, "images")).FullName;
        File.WriteAllText(Path.Combine(folder, "sample.txt"), "inside folder");
        manager.AddPaths([first.SourcePath]);
        try
        {
            Assert.True(manager.IsBusy);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            manager.AddPaths([first.SourcePath, second, second, Path.Combine(_directory, "missing"), folder]);
            Assert.Equal(3, manager.Items.Count);
            Assert.Single(handler.CreatedNames);
            Assert.Equal("—", manager.Items.Single(x => x.IsFolder).SizeText);
        }
        finally
        {
            release.SetResult();
            await WaitForIdleAsync(manager);
        }
        var expected = new[] { first.SourcePath, second, folder }.Select(path => manager.Items.Single(item => item.SourcePath == path));
        Assert.Equal(expected.Select(x => x.RemoteName), handler.CreatedNames);
        Assert.All(manager.Items, item => Assert.True(item.CanShare));
        var package = manager.Items.Single(x => x.IsFolder);
        Assert.Equal(CloudDriveItem.FormatSize(handler.Data.Length), package.SizeText);
        Assert.False(File.Exists(package.UploadPath));
        using var zip = new ZipArchive(handler.Data, ZipArchiveMode.Read, leaveOpen: true);
        using var reader = new StreamReader(zip.GetEntry("sample.txt")!.Open());
        Assert.Equal("inside folder", await reader.ReadToEndAsync());
    });

    [Fact]
    public Task AddingDuringPauseOnlyStartsTheNewFiles() => WpfTestHost.Invoke<Task>(async () =>
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new UploadServer
        {
            BeforePartResponse = (_, _) =>
            {
                started.TrySetResult();
                return release.Task;
            }
        };
        using var http = new HttpClient(handler);
        var manager = new CloudDriveManager(new CloudDriveStore(_directory), _server, http);
        string NewFile(string name)
        {
            string path = Path.Combine(_directory, name);
            File.WriteAllText(path, name);
            return path;
        }
        StagePreview(manager, NewFile("preview.bin"));
        var first = NewFile("first.bin");
        var waiting = NewFile("waiting.bin");
        var next = NewFile("next.bin");
        manager.AddPaths([first, waiting]);
        try
        {
            Assert.True(manager.IsBusy);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            manager.Pause();
            // The first request is still unwinding. The next addition belongs to a new batch.
            manager.AddPaths([next]);
            Assert.Single(handler.CreatedNames);
        }
        finally
        {
            release.SetResult();
            await WaitForIdleAsync(manager);
        }
        var completed = Assert.Single(manager.Items, item => item.CanShare);
        Assert.Equal(next, completed.SourcePath);
        Assert.Equal(new[] { manager.Items.Single(item => item.SourcePath == first).RemoteName, completed.RemoteName }, handler.CreatedNames);
        Assert.All(manager.Items.Where(item => item != completed), item => Assert.False(item.IsComplete || item.IsFailed));
        manager.AddPaths([waiting, Path.Combine(_directory, "missing")]);
        Assert.True(manager.IsIdle);
        Assert.Equal(4, manager.Items.Count);
        Assert.Equal(2, handler.CreatedNames.Count);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CloseHidesOnlyWhileUploading(bool pauseAfterReopening) => WpfTestHost.Invoke<Task>(async () =>
    {
        var firstPart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new UploadServer
        {
            BeforePartResponse = (_, token) =>
            {
                firstPart.TrySetResult();
                return confirm.Task.WaitAsync(token);
            }
        };
        using var http = new HttpClient(handler);
        var manager = new CloudDriveManager(new CloudDriveStore(_directory), _server, http);
        var file = CreateItem(handler.PartSize + 1);
        manager.AddPaths([file.SourcePath]);
        var window = new CloudDriveWindow(manager) { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        window.Show();
        try
        {
            await firstPart.Task.WaitAsync(TimeSpan.FromSeconds(10));
            window.Close();
            Assert.False(window.IsVisible);
            Assert.False(closed);
            if (pauseAfterReopening)
            {
                window.Show();
                Assert.True(window.IsVisible);
                manager.Pause();
            }
        }
        finally
        {
            confirm.SetResult();
            await WaitForIdleAsync(manager);
            if (!closed) window.Close();
        }
        Assert.True(closed);
        var item = Assert.Single(manager.Items);
        if (pauseAfterReopening)
        {
            Assert.False(item.IsComplete);
            Assert.False(item.IsFailed);
        }
        else
        {
            Assert.True(item.CanShare);
            Assert.Equal(File.ReadAllBytes(file.SourcePath), handler.Data.ToArray());
        }
    });

    [Fact]
    public Task UploadStaysInTheSameListAndStartDoesNotSendHiddenFiles() => WpfTestHost.Invoke<Task>(async () =>
    {
        using var handler = new UploadServer();
        using var http = new HttpClient(handler);
        var manager = new CloudDriveManager(new CloudDriveStore(_directory), _server, http);
        var image = CreateItem(1900);
        var other = Path.Combine(_directory, "other.txt");
        File.WriteAllText(other, "keep local");
        StagePreview(manager, other);
        var item = StagePreview(manager, image.SourcePath);
        var window = new CloudDriveWindow(manager) { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        window.Show();
        try
        {
            var files = (ListBox)window.FindName("FilesList");
            var search = (TextBox)window.FindName("SearchBox");
            var start = (Button)window.FindName("StartButton");
            var retry = (Button)window.FindName("RetryButton");
            Assert.Equal(2, files.Items.Count);
            search.Text = "图像";
            Assert.Same(item, Assert.Single(files.Items.Cast<CloudDriveItem>()));
            files.SelectedItem = item;
            Assert.True(start.IsEnabled);
            start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForIdleAsync(manager);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(item.CanShare);
            Assert.Same(item, files.SelectedItem);
            Assert.False(retry.IsEnabled);
            Assert.False(start.IsEnabled);
            Assert.Single(handler.CreatedNames);
            Assert.False(manager.Items[1].IsComplete);

            search.Text = item.ShareUrl;
            Assert.Same(item, Assert.Single(files.Items.Cast<CloudDriveItem>()));
            search.Clear();
            Assert.Equal(2, files.Items.Count);
            ((RadioButton)window.FindName("FilterActive")).IsChecked = true;
            Assert.Same(manager.Items[1], Assert.Single(files.Items.Cast<CloudDriveItem>()));
            ((RadioButton)window.FindName("FilterCompleted")).IsChecked = true;
            Assert.Same(item, Assert.Single(files.Items.Cast<CloudDriveItem>()));
            search.Text = "no matches";
            window.SelectTransfer(manager.Items[1]);
            Assert.Equal(2, files.Items.Count);
            Assert.Same(manager.Items[1], files.SelectedItem);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task FailureFilterTracksFailureAndSuccessfulRetry() => WpfTestHost.Invoke<Task>(async () =>
    {
        using var handler = new UploadServer();
        using var http = new HttpClient(handler);
        var store = new CloudDriveStore(_directory);
        var image = CreateItem(1500);
        var state = store.Load(_server.AbsoluteUri);
        state.Items.Add(image);
        store.Save(state);
        var manager = new CloudDriveManager(store, _server, http);
        var item = Assert.Single(manager.Items);
        var window = new CloudDriveWindow(manager) { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        window.Show();
        try
        {
            var files = (ListBox)window.FindName("FilesList");
            ((RadioButton)window.FindName("FilterFailed")).IsChecked = true;
            Assert.Empty(files.Items);
            File.Delete(image.SourcePath);
            await manager.UploadAsync(item);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Same(item, Assert.Single(files.Items.Cast<CloudDriveItem>()));
            Assert.True(Assert.Single(store.Load(_server.AbsoluteUri).Items).IsFailed);
            CreateItem(1500);
            await manager.UploadAsync(item);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(item.CanShare);
            Assert.Empty(files.Items);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(64 * 1024)]
    [InlineData(1024 * 1024)]
    public async Task RestartResumesPersistedAnonymousIdentityAndConfirmedParts(int partSize)
    {
        var store = new CloudDriveStore(_directory);
        var state = store.Load(_server.AbsoluteUri);
        var item = CreateItem(2 * partSize + 18928);
        state.Items.Add(item);
        using var handler = new UploadServer { PartSize = partSize };
        using var http = new HttpClient(handler);
        var client = new TransferClient(http, _server, state.ClientId);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.UploadAsync(item, () =>
        {
            store.Save(state);
            if (item.ConfirmedBytes == partSize) cancel.Cancel();
        }, null, cancel.Token));

        var restored = store.Load(_server.AbsoluteUri);
        Assert.Equal(state.ClientId, restored.ClientId);
        Assert.Equal(partSize, restored.Items[0].ConfirmedBytes);
        var resumedClient = new TransferClient(http, _server, restored.ClientId);
        await resumedClient.UploadAsync(restored.Items[0], () => store.Save(restored), null, CancellationToken.None);
        Assert.True(restored.Items[0].CanShare);
        Assert.Equal(1, handler.CreateCount);
        Assert.Equal(new[] { 1, 2, 3 }, handler.Requests);
        Assert.Equal(File.ReadAllBytes(item.UploadPath), handler.Data.ToArray());
        Assert.Single(handler.ClientIds.Distinct());
        Assert.Equal(restored.Items[0].ShareUrl, store.Load(_server.AbsoluteUri).Items[0].ShareUrl);
    }

    [Fact]
    public Task SharingOnePreviewLeavesOtherFilesQueuedAndRejectsStaleVersions() => WpfTestHost.Invoke<Task>(async () =>
    {
        using var handler = new UploadServer();
        using var http = new HttpClient(handler);
        var manager = new CloudDriveManager(new CloudDriveStore(_directory), _server, http);
        string unrelated = Path.Combine(_directory, "other.txt");
        File.WriteAllText(unrelated, "not selected");
        var pending = StagePreview(manager, unrelated);
        var source = new FileInfo(CreateItem(1500).SourcePath);
        long ticks = source.LastWriteTimeUtc.Ticks;
        Assert.Throws<IOException>(() => manager.QueueFile(source.FullName, source.Length, ticks - 1));
        var selected = manager.QueueFile(source.FullName, source.Length, ticks);
        await manager.UploadAsync(selected);

        Assert.True(selected.CanShare);
        Assert.Equal(File.ReadAllBytes(source.FullName), handler.Data.ToArray());
        Assert.False(pending.IsComplete);
        Assert.Equal(0, pending.ConfirmedBytes);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ShareRequestsDuringUploadRunOnceInOrderUnlessPaused(bool pause) => WpfTestHost.Invoke<Task>(async () =>
    {
        var firstPart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new UploadServer
        {
            BeforePartResponse = (_, token) =>
            {
                firstPart.TrySetResult();
                return confirm.Task.WaitAsync(token);
            }
        };
        using var http = new HttpClient(handler);
        var manager = new CloudDriveManager(new CloudDriveStore(_directory), _server, http);
        CloudDriveItem Queue(string name)
        {
            var file = new FileInfo(Path.Combine(_directory, name));
            File.WriteAllText(file.FullName, name);
            return manager.QueueFile(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
        }

        var first = Queue("first.bin");
        var upload = manager.UploadAsync(first);
        await firstPart.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var manual = Queue("manual.bin");
        var second = Queue("second.bin");
        var next = manager.UploadAsync(second);
        var duplicate = manager.UploadAsync(second);
        var third = Queue("third.bin");
        var last = manager.UploadAsync(third);
        try
        {
            Assert.False(next.IsCompleted);
            Assert.False(duplicate.IsCompleted);
            Assert.NotEqual(manual.Status, second.Status);
            Assert.Single(handler.CreatedNames);
            if (pause) manager.Pause();
        }
        finally
        {
            confirm.SetResult();
            await Task.WhenAll(upload, next, duplicate, last).WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.False(manager.IsBusy);
        Assert.False(manual.IsComplete);
        if (pause)
        {
            Assert.Single(handler.CreatedNames);
            Assert.False(second.IsComplete);
            Assert.False(third.IsComplete);
            await manager.UploadAsync(second);
            Assert.True(second.CanShare);
            Assert.False(third.IsComplete);
        }
        else
        {
            Assert.Equal(new[] { first.RemoteName, second.RemoteName, third.RemoteName }, handler.CreatedNames);
            Assert.True(first.CanShare && second.CanShare && third.CanShare);
        }
    });

    [Fact]
    public Task ConfirmationWaitRetainsMeasuredRateUntilTransferStalls() => WpfTestHost.Invoke<Task>(async () =>
    {
        var secondPart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new UploadServer
        {
            BeforePartResponse = (number, token) =>
            {
                if (number == 1) return Task.Delay(650, token);
                secondPart.TrySetResult();
                return confirm.Task.WaitAsync(token);
            }
        };
        using var http = new HttpClient(handler);
        var manager = new CloudDriveManager(new CloudDriveStore(_directory), _server, http);
        manager.AddPaths([CreateItem(handler.PartSize * 3).SourcePath]);
        var item = Assert.Single(manager.Items);
        try
        {
            await secondPart.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(2300);
            Assert.Equal(handler.PartSize, item.ConfirmedBytes);
            Assert.Contains("KB/s", item.CurrentSpeedText);
            Assert.Contains("预计剩余", item.RemainingTimeText);
            await Task.Delay(4200);
            Assert.True(item.HasUploadMessage);
            Assert.Empty(item.CurrentSpeedText);
            Assert.Empty(item.RemainingTimeText);
        }
        finally
        {
            confirm.SetResult();
            await WaitForIdleAsync(manager);
        }
        Assert.True(item.CanShare);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstPartCanStallWhileEveryOtherPartFinishesAndOnlyTheGapIsRetried(bool pause)
    {
        const int partSize = 65536;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0, otherParts = 0;
        using var handler = new UploadServer
        {
            ParallelLimit = 3,
            BeforePartBody = async (number, token) =>
            {
                if (number == 1 && Interlocked.Increment(ref attempts) == 1)
                {
                    first.SetResult();
                    await release.Task.WaitAsync(token);
                    throw new HttpRequestException("network interrupted before commit");
                }
            },
            BeforePartResponse = (number, _) =>
            {
                if (number != 1 && Interlocked.Increment(ref otherParts) == 7) last.TrySetResult();
                return Task.CompletedTask;
            }
        };
        using var http = new HttpClient(handler);
        var store = new CloudDriveStore(_directory);
        var state = store.Load(_server.AbsoluteUri);
        var client = new TransferClient(http, _server, state.ClientId);
        var item = CreateItem(7 * partSize + 33);
        state.Items.Add(item);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var upload = client.UploadAsync(item, () => store.Save(state), null, cancel.Token);
        try
        {
            await Task.WhenAll(first.Task, last.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(upload.IsCompleted);
            Assert.Empty(item.ShareUrl);
            Assert.InRange(handler.Peak, 2, handler.ParallelLimit);
            if (pause) cancel.Cancel();
        }
        finally { release.TrySetResult(); }
        if (pause)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upload);
            var restored = store.Load(_server.AbsoluteUri);
            item = restored.Items.Single();
            await new TransferClient(http, _server, restored.ClientId).UploadAsync(item, () => store.Save(restored), null, CancellationToken.None);
        }
        else await upload;
        Assert.True(item.CanShare);
        Assert.Equal(new[] { 1, 1, 2, 3, 4, 5, 6, 7, 8 }, handler.Requests.Order());
        Assert.Equal(File.ReadAllBytes(item.SourcePath), handler.Data.ToArray());
        Assert.Equal(item.Size, item.ConfirmedBytes);
    }

    [Fact]
    public async Task LostPartAndCompletionResponsesDoNotDuplicateProgressOrRetransmitCommittedParts()
    {
        using var handler = new UploadServer
        {
            ParallelLimit = 4, LoseFinalResponse = true,
            BeforePartResponse = (number, _) => number == 2 ? throw new HttpRequestException("response lost") : Task.CompletedTask
        };
        using var http = new HttpClient(handler);
        var client = new TransferClient(http, _server, Guid.NewGuid().ToString());
        var item = CreateItem(8 * handler.PartSize + 71);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var progress = new ReceiptLog();
        await client.UploadAsync(item, () => { }, progress, timeout.Token);
        Assert.True(item.CanShare);
        Assert.Equal(Enumerable.Range(1, 9), handler.Requests.Order());
        Assert.Equal(File.ReadAllBytes(item.SourcePath), handler.Data.ToArray());
        Assert.All(progress.Values, p => Assert.InRange(p.Sent, p.Confirmed, p.Total));
        Assert.Equal(progress.Values.Select(p => p.Confirmed).Order(), progress.Values.Select(p => p.Confirmed));
        Assert.Equal(item.Size, progress.Values.Last().Confirmed);
    }

    [Fact]
    public async Task ProxyPartLimitRenegotiatesGeometryAndPreservesAllBytes()
    {
        using var handler = new UploadServer { PartSize = 4 << 20, MaxPutLength = 1 << 20, ParallelLimit = 3 };
        using var http = new HttpClient(handler);
        var client = new TransferClient(http, _server, Guid.NewGuid().ToString());
        var item = CreateItem(5 * 1024 * 1024 + 100);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.UploadAsync(item, () => { }, null, timeout.Token);
        Assert.True(item.CanShare);
        Assert.Equal(File.ReadAllBytes(item.SourcePath), handler.Data.ToArray());
        Assert.Equal(2, handler.CreateCount);
    }

    [Fact]
    public async Task FinalVerificationCanRequestOnlyTheDamagedPartAgain()
    {
        using var handler = new UploadServer { ParallelLimit = 3, DamagedPart = 2 };
        using var http = new HttpClient(handler);
        var client = new TransferClient(http, _server, Guid.NewGuid().ToString());
        var item = CreateItem(3 * handler.PartSize + 1);
        await client.UploadAsync(item, () => { }, null, CancellationToken.None);
        Assert.True(item.CanShare);
        Assert.Equal(new[] { 1, 2, 2, 3, 4 }, handler.Requests.Order());
        Assert.Equal(File.ReadAllBytes(item.SourcePath), handler.Data.ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidDigestCannotProduceAShare(bool badPart)
    {
        using var handler = new UploadServer { BadPartReceipt = badPart, BadFileReceipt = !badPart };
        using var http = new HttpClient(handler);
        var client = new TransferClient(http, _server, Guid.NewGuid().ToString());
        var item = CreateItem(500);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.UploadAsync(item, () => { }, null, CancellationToken.None));
        Assert.False(item.CanShare);
    }

    private sealed class ReceiptLog : IProgress<TransferProgress>
    {
        public List<TransferProgress> Values { get; } = [];
        public void Report(TransferProgress value)
        {
            lock (Values) Values.Add(value);
        }
    }

    [Fact]
    public async Task ChangedFileIsRejectedBeforeAnyResumeRequest()
    {
        var item = CreateItem(300);
        using var handler = new UploadServer();
        using var http = new HttpClient(handler);
        var client = new TransferClient(http, _server, Guid.NewGuid().ToString());
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.UploadAsync(item, () => cancel.Cancel(), null, cancel.Token));
        await File.WriteAllBytesAsync(item.UploadPath, Enumerable.Repeat((byte)99, 300).ToArray());
        var exception = await Assert.ThrowsAsync<IOException>(() => client.UploadAsync(item, () => { }, null, CancellationToken.None));
        Assert.Contains("原文件已变化", exception.Message);
        Assert.Equal(0, handler.CreateCount);
    }

    [Fact]
    public async Task FolderPackagePreservesUnicodeNestedFilesAndEmptyDirectories()
    {
        string source = Path.Combine(_directory, "图像数据");
        Directory.CreateDirectory(Path.Combine(source, "子目录"));
        Directory.CreateDirectory(Path.Combine(source, "空目录"));
        await File.WriteAllTextAsync(Path.Combine(source, "子目录", "测量.txt"), "原始图像参数");
        string zip = Path.Combine(_directory, "package.zip");
        await CloudDrivePackage.CreateAsync(source, zip, 1024 * 1024, null, CancellationToken.None);
        using var archive = ZipFile.OpenRead(zip);
        using var reader = new StreamReader(archive.GetEntry("子目录/测量.txt")!.Open());
        Assert.Equal("原始图像参数", await reader.ReadToEndAsync());
        Assert.NotNull(archive.GetEntry("空目录/"));
        Assert.True(File.Exists(Path.Combine(source, "子目录", "测量.txt")));
    }

    [Fact]
    public void CorruptStoreIsNotSilentlyReplacedWithNewIdentity()
    {
        string path = Path.Combine(_directory, "transfers.json");
        File.WriteAllText(path, "{ broken");
        Assert.Throws<JsonException>(() => new CloudDriveStore(_directory).Load(_server.AbsoluteUri));
        Assert.Equal("{ broken", File.ReadAllText(path));
    }

    private static CloudDriveItem StagePreview(CloudDriveManager manager, string path)
    {
        var file = new FileInfo(path);
        return manager.QueueFile(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
    }

    private static async Task WaitForIdleAsync(CloudDriveManager manager)
    {
        if (manager.IsIdle) return;
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(manager.IsBusy) && manager.IsIdle) idle.TrySetResult();
        }
        manager.PropertyChanged += Changed;
        try { await idle.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { manager.PropertyChanged -= Changed; }
    }

    private CloudDriveItem CreateItem(int size)
    {
        string path = Path.Combine(_directory, "图像.bin");
        File.WriteAllBytes(path, Enumerable.Range(0, size).Select(i => (byte)(i % 251)).ToArray());
        return new CloudDriveItem { SourcePath = path, UploadPath = path, DisplayName = "图像.bin", RemoteName = "图像_abc.bin", Size = size };
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class UploadServer : HttpMessageHandler
    {
        private const string ShareId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        private readonly object _gate = new();
        private readonly Dictionary<int, string> _parts = [];
        private string _id = "", _name = "", _digest = "";
        private long _size;
        private int _partSize, _active;
        public MemoryStream Data { get; } = new();
        public List<int> Requests { get; } = [];
        public List<string> CreatedNames { get; } = [];
        public List<string> ClientIds { get; } = [];
        public int ParallelLimit { get; init; } = 1;
        public int PartSize { get; init; } = 65536;
        public int Peak { get; private set; }
        public int? MaxPutLength { get; init; }
        public bool LoseFinalResponse { get; set; }
        public int? DamagedPart { get; set; }
        public bool BadPartReceipt { get; init; }
        public bool BadFileReceipt { get; init; }
        public Func<int, CancellationToken, Task>? BeforePartBody { get; init; }
        public Func<int, CancellationToken, Task>? BeforePartResponse { get; init; }
        public int CreateCount => CreatedNames.Count;

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json")
        };

        private HttpResponseMessage Session()
        {
            lock (_gate)
            {
                bool complete = _digest != "";
                return Json(new
                {
                    upload_id = _id, name = _name, total_size = _size, part_size = _partSize,
                    parts = _parts, max_parallel_parts = ParallelLimit, complete,
                    sha256 = complete && BadFileReceipt ? new string('0', 64) : _digest,
                    share_url = complete ? "/transfer/share/" + ShareId : "",
                    expires_at = complete ? DateTimeOffset.UtcNow.AddDays(1).ToString("O") : null
                });
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            lock (_gate) ClientIds.Add(request.Headers.GetValues("X-Transfer-Client").Single());
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/auth/session")
                return Json(new { anonymous_transfer_upload_enabled = true, anonymous_transfer_max_bytes = 2147483648 });
            if (path == "/api/transfer/uploads")
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                _name = body.RootElement.GetProperty("filename").GetString()!;
                _size = body.RootElement.GetProperty("total_size").GetInt64();
                _partSize = Math.Min(PartSize, body.RootElement.GetProperty("max_part_size").GetInt32());
                _id = Guid.NewGuid().ToString("N");
                _parts.Clear();
                _digest = "";
                Data.SetLength(0);
                CreatedNames.Add(_name);
                return Session();
            }
            string url = "/api/transfer/uploads/" + _id;
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal(url, path);
                return Session();
            }
            if (request.Method == HttpMethod.Put)
            {
                Assert.StartsWith(url + "/parts/", path);
                int number = int.Parse(path.Split('/')[^1], System.Globalization.CultureInfo.InvariantCulture);
                lock (_gate)
                {
                    Requests.Add(number);
                    Peak = Math.Max(Peak, ++_active);
                }
                try
                {
                    var content = request.Content!;
                    if (content.Headers.ContentLength > MaxPutLength) return new(HttpStatusCode.RequestEntityTooLarge);
                    if (BeforePartBody != null) await BeforePartBody(number, cancellationToken);
                    byte[] data = await content.ReadAsByteArrayAsync(cancellationToken);
                    string digest = Convert.ToHexStringLower(SHA256.HashData(data));
                    Assert.Equal(digest, content.Headers.GetValues("X-Part-SHA256").Single());
                    lock (_gate)
                    {
                        Data.Position = (number - 1L) * _partSize;
                        Assert.Equal(Math.Min(_partSize, _size - Data.Position), data.Length);
                        Data.Write(data);
                        _parts[number] = digest;
                    }
                    if (BeforePartResponse != null) await BeforePartResponse(number, cancellationToken);
                    return Json(new { part_number = number, sha256 = BadPartReceipt ? new string('0', 64) : digest });
                }
                finally { lock (_gate) _active--; }
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(url + "/complete", path);
            using var confirmation = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Assert.Equal((_size + _partSize - 1) / _partSize, _parts.Count);
            if (DamagedPart is int damaged)
            {
                _parts.Remove(damaged);
                DamagedPart = null;
                return new(HttpStatusCode.Conflict);
            }
            _digest = Convert.ToHexStringLower(SHA256.HashData(Data.ToArray()));
            Assert.Equal(_digest, confirmation.RootElement.GetProperty("sha256").GetString());
            if (LoseFinalResponse) { LoseFinalResponse = false; throw new HttpRequestException("lost receipt"); }
            return Session();
        }

        protected override void Dispose(bool disposing) { if (disposing) Data.Dispose(); base.Dispose(disposing); }
    }
}
