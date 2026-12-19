using ColorVision.Rbac.CloudDrive;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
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
    public async Task QuickUploadTargetsOnlyTheExactFileAndCanLocateItsReceipt()
    {
        string path = CreateItem(1024).SourcePath;
        string other = Path.Combine(Directory.CreateDirectory(Path.Combine(_directory, "other")).FullName, Path.GetFileName(path));
        File.WriteAllBytes(other, [42]);
        using var server = new UploadServer();
        using var http = new HttpClient(server);
        var manager = new CloudDriveManager(new CloudDriveStore(_directory), _server, http);
        var pending = manager.QueueFile(other, 1, File.GetLastWriteTimeUtc(other).Ticks);
        long modified = File.GetLastWriteTimeUtc(path).Ticks;
        var selected = manager.QueueFile(path, 1024, modified);
        Assert.Same(selected, manager.QueueFile(path, 1024, modified));
        Assert.Throws<FileNotFoundException>(() => manager.QueueFile(_directory, 0, 0));
        Assert.Equal(0, server.CreateCount);
        await WpfTestHost.Invoke<Task>(() => manager.UploadAsync(selected));
        Assert.Equal(1, server.CreateCount);
        Assert.Equal(File.ReadAllBytes(path), server.Data.ToArray());
        Assert.True(selected.CanShare);
        Assert.Empty(pending.UploadId);
        Assert.Equal(2, manager.Items.Count);
        WpfTestHost.Invoke(() =>
        {
            var window = new CloudDriveWindow(manager);
            try
            {
                var list = Assert.IsType<ListBox>(window.FindName("FilesList"));
                window.SelectTransfer(pending);
                Assert.Same(pending, list.SelectedItem);
                Assert.IsType<TextBox>(window.FindName("SearchBox")).Text = "unrelated";
                window.SelectTransfer(selected);
                Assert.Same(selected, list.SelectedItem);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task QuickUploadRejectsReplacementDuringConnectionEvenAfterRestart(bool reusePending, bool sameLength)
    {
        string path = CreateItem(1024).SourcePath;
        DateTime previewedAt = File.GetLastWriteTimeUtc(path);
        using var server = new UploadServer
        {
            BeforeCapabilitiesResponse = () =>
            {
                File.WriteAllBytes(path, new byte[sameLength ? 1024 : 512]);
                File.SetLastWriteTimeUtc(path, sameLength ? previewedAt.AddMinutes(1) : previewedAt);
            }
        };
        using var http = new HttpClient(server);
        var store = new CloudDriveStore(_directory);
        var manager = new CloudDriveManager(store, _server, http);
        if (reusePending) manager.AddPaths([path]);
        CloudDriveItem? ordinary = manager.Items.SingleOrDefault();
        var queued = manager.QueueFile(path, 1024, previewedAt.Ticks);
        if (reusePending) Assert.Same(ordinary, queued);

        var restored = new CloudDriveManager(store, _server, http);
        var item = Assert.Single(restored.Items);
        await WpfTestHost.Invoke<Task>(() => restored.UploadAsync());
        Assert.Single(server.ClientIds);
        Assert.Equal(0, server.CreateCount);
        Assert.Empty(item.Fingerprint);
        Assert.Empty(item.ShareUrl);
        Assert.NotEmpty(item.Error);
        Assert.Equal(1024, item.Size);

        var replacement = new FileInfo(path);
        Assert.Throws<IOException>(() => restored.QueueFile(path, replacement.Length, replacement.LastWriteTimeUtc.Ticks));
        Assert.Same(item, Assert.Single(restored.Items));
    }

    [Fact]
    public void StalePreviewCannotCreateAnUploadOrRetargetAnExistingTask()
    {
        string path = CreateItem(256).SourcePath;
        long modified = File.GetLastWriteTimeUtc(path).Ticks;
        using var http = new HttpClient(new UploadServer());
        var manager = new CloudDriveManager(new CloudDriveStore(_directory), _server, http);
        Assert.Throws<IOException>(() => manager.QueueFile(path, 256, modified - 1));
        Assert.Empty(manager.Items);

        manager.AddPaths([path]);
        var pending = Assert.Single(manager.Items);
        pending.LastWriteTicks = modified - 1;
        Assert.Throws<IOException>(() => manager.QueueFile(path, 256, modified));
        Assert.Equal(modified - 1, pending.LastWriteTicks);
        Assert.Same(pending, Assert.Single(manager.Items));
    }

    [Fact]
    public void UploadHistoryShowsLatestAdditionsFirstBeforeAndAfterRestart()
    {
        var store = new CloudDriveStore(_directory);
        var state = store.Load(_server.AbsoluteUri);
        state.Items = [new() { DisplayName = "z-first.bin" }, new() { DisplayName = "a-second.bin" }];
        store.Save(state);
        string path = Path.Combine(_directory, "m-third.bin");
        File.WriteAllBytes(path, []);
        using var http = new HttpClient(new UploadServer());

        WpfTestHost.Invoke(() =>
        {
            var manager = new CloudDriveManager(store, _server, http);
            var window = new CloudDriveWindow(manager);
            var list = Assert.IsType<ListBox>(window.FindName("FilesList"));
            Assert.IsType<RadioButton>(window.FindName("QueueTab")).IsChecked = true;
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
            Assert.Equal(["a-second.bin", "z-first.bin"], list.Items.Cast<CloudDriveItem>().Select(item => item.DisplayName));

            manager.AddPaths([path]);
            string[] expected = ["m-third.bin", "a-second.bin", "z-first.bin"];
            Assert.Equal(expected, list.Items.Cast<CloudDriveItem>().Select(item => item.DisplayName));
            window.Close();

            var restored = new CloudDriveManager(store, _server, http);
            Assert.Equal(expected, restored.Items.Select(item => item.DisplayName));
            Assert.Equal(expected.Reverse(), store.Load(_server.AbsoluteUri).Items.Select(item => item.DisplayName));
        });
    }

    [Fact]
    public void CompletedItemsEnterSearchableHistoryAndBatchRemovalPreservesOriginals()
    {
        var store = new CloudDriveStore(_directory);
        string[] files = ["measurement.csv", "reference.png", "capture.png"];
        var paths = files.Select(name => Path.Combine(_directory, name)).ToArray();
        foreach (var path in paths)
            File.WriteAllBytes(path, []);
        using var http = new HttpClient(new UploadServer());

        WpfTestHost.Invoke(() =>
        {
            var manager = new CloudDriveManager(store, _server, http);
            var window = new CloudDriveWindow(manager);
            try
            {
                var list = Assert.IsType<ListBox>(window.FindName("FilesList"));
                var history = Assert.IsType<RadioButton>(window.FindName("HistoryTab"));
                var queue = Assert.IsType<RadioButton>(window.FindName("QueueTab"));
                var search = Assert.IsType<TextBox>(window.FindName("SearchBox"));
                Assert.True(history.IsChecked);
                manager.AddPaths([.. paths, paths[0]]);
                Assert.Equal(3, manager.Items.Count);
                Assert.Empty(list.Items);
                var uploaded = manager.Items.Single(item => item.SourcePath == paths[0]);
                uploaded.ShareUrl = "https://fixture.invalid/transfer/share/measurement";
                uploaded.Refresh();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Same(uploaded, Assert.Single(list.Items));
                search.Text = "measurement";
                Assert.Same(uploaded, Assert.Single(list.Items));
                search.Text = "reference";
                Assert.Empty(list.Items);

                queue.IsChecked = true;
                foreach (var item in list.Items)
                    list.SelectedItems.Add(item);
                var remove = Assert.IsType<Button>(window.FindName("RemoveButton"));
                Assert.True(remove.IsEnabled);
                remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, remove));

                Assert.Empty(list.Items);
                Assert.Same(uploaded, Assert.Single(manager.Items));
                Assert.Equal(files[0], Assert.Single(store.Load(_server.AbsoluteUri).Items).DisplayName);
                Assert.All(paths, path => Assert.True(File.Exists(path)));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task FileDropWhileUploadingPersistsNewPathsWithoutChangingTheActiveBatch()
    {
        var store = new CloudDriveStore(_directory);
        var secondBlockReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmSecondBlock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new UploadServer
        {
            BeforePatchResponse = (offset, token) =>
            {
                if (offset == 0) return Task.CompletedTask;
                secondBlockReceived.TrySetResult();
                return confirmSecondBlock.Task.WaitAsync(token);
            }
        });
        string activePath = CreateItem(65536 + 1).SourcePath;
        string nextPath = Path.Combine(_directory, "next.cvraw");
        string nextFolder = Directory.CreateDirectory(Path.Combine(_directory, "next-folder")).FullName;
        File.WriteAllBytes(nextPath, [1]);

        var (manager, window) = WpfTestHost.Invoke(() =>
        {
            var manager = new CloudDriveManager(store, _server, http);
            manager.AddPaths([activePath]);
            var window = new CloudDriveWindow(manager)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000,
                Top = -10000,
                ShowActivated = false
            };
            window.Show();
            return (manager, window);
        });
        Task upload = WpfTestHost.Invoke<Task>(() => manager.UploadAsync());

        try
        {
            await secondBlockReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            WpfTestHost.Invoke(() =>
            {
                Assert.True(manager.IsBusy);
                window.Hide();
                window.Show();
                var queue = Assert.IsType<RadioButton>(window.FindName("QueueTab"));
                var history = Assert.IsType<RadioButton>(window.FindName("HistoryTab"));
                Assert.True(queue.IsChecked);

                history.IsChecked = true;
                var list = Assert.IsType<ListBox>(window.FindName("FilesList"));
                var data = new DataObject(DataFormats.FileDrop, new[] { activePath, nextPath, nextFolder });
                var constructor = Assert.Single(typeof(DragEventArgs).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic));
                foreach (var routedEvent in new[] { DragDrop.PreviewDragOverEvent, DragDrop.PreviewDropEvent })
                {
                    var args = (DragEventArgs)constructor.Invoke(
                        [data, DragDropKeyStates.None, DragDropEffects.Copy | DragDropEffects.Move, list, new Point()]);
                    args.RoutedEvent = routedEvent;
                    list.RaiseEvent(args);
                    Assert.True(args.Handled);
                    Assert.Equal(DragDropEffects.Copy, args.Effects);
                }

                Assert.True(queue.IsChecked);
                Assert.Equal(3, list.Items.Count);
                var records = store.Load(_server.AbsoluteUri).Items;
                Assert.Equal(new[] { activePath, nextPath, nextFolder }, records.Select(item => item.SourcePath));
                Assert.Equal(65536, records[0].Offset);
                Assert.True(records[2].IsFolder);
            });

            confirmSecondBlock.SetResult();
            await upload.WaitAsync(TimeSpan.FromSeconds(10));
            var saved = store.Load(_server.AbsoluteUri).Items;
            Assert.True(saved[0].IsComplete);
            Assert.All(saved.Skip(1), item => Assert.Empty(item.UploadId));
            WpfTestHost.Invoke(() =>
            {
                Assert.False(manager.IsBusy);
                window.Hide();
                window.Show();
                Assert.True(Assert.IsType<RadioButton>(window.FindName("HistoryTab")).IsChecked);
                var list = Assert.IsType<ListBox>(window.FindName("FilesList"));
                Assert.Equal(activePath, Assert.IsType<CloudDriveItem>(Assert.Single(list.Items)).SourcePath);
            });
            Assert.True(File.Exists(nextPath));
            Assert.True(Directory.Exists(nextFolder));
        }
        finally
        {
            WpfTestHost.Invoke(window.Close);
            await upload.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(64 * 1024, 64 * 1024)]
    [InlineData(8 * 1024 * 1024, 1024 * 1024)]
    public async Task RestartResumesPersistedAnonymousIdentityAndConfirmedOffset(int suggestedChunkSize, int expectedChunkSize)
    {
        var store = new CloudDriveStore(_directory);
        var state = store.Load(_server.AbsoluteUri);
        var item = CreateItem(2 * expectedChunkSize + 18928);
        state.Items.Add(item);
        using var handler = new UploadServer { SuggestedChunkSize = suggestedChunkSize };
        using var http = new HttpClient(handler);
        var client = new TransferClient(http, _server, state.ClientId);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.UploadAsync(item, () =>
        {
            store.Save(state);
            if (item.Offset == expectedChunkSize) cancel.Cancel();
        }, null, cancel.Token));

        var restored = store.Load(_server.AbsoluteUri);
        Assert.Equal(state.ClientId, restored.ClientId);
        Assert.Equal(expectedChunkSize, restored.Items[0].Offset);
        var resumedClient = new TransferClient(http, _server, restored.ClientId);
        await resumedClient.UploadAsync(restored.Items[0], () => store.Save(restored), null, CancellationToken.None);
        Assert.True(restored.Items[0].CanShare);
        Assert.Equal(1, handler.CreateCount);
        Assert.Equal(new long[] { 0, expectedChunkSize, 2L * expectedChunkSize }, handler.Offsets);
        Assert.Equal(File.ReadAllBytes(item.UploadPath), handler.Data.ToArray());
        Assert.Single(handler.ClientIds.Distinct());
        Assert.Equal(restored.Items[0].ShareUrl, store.Load(_server.AbsoluteUri).Items[0].ShareUrl);
    }

    [Fact]
    public async Task ShowsSentAndConfirmedBytesWithSpeedAndEstimatedTime()
    {
        var store = new CloudDriveStore(_directory);
        var confirmFirstBlock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new UploadServer
        {
            BeforePatchResponse = (offset, token) => offset == 0
                ? confirmFirstBlock.Task.WaitAsync(token) : Task.Delay(Timeout.InfiniteTimeSpan, token)
        };
        using var http = new HttpClient(handler);
        var manager = new CloudDriveManager(store, _server, http);
        manager.AddPaths([CreateItem(150000).UploadPath]);
        var item = Assert.Single(manager.Items);
        var row = WpfTestHost.Invoke(() =>
        {
            var window = new CloudDriveWindow(manager);
            Assert.IsType<RadioButton>(window.FindName("QueueTab")).IsChecked = true;
            var list = Assert.IsType<ListBox>(window.FindName("FilesList"));
            var template = Assert.IsType<Grid>(list.ItemTemplate.LoadContent());
            template.DataContext = item;
            window.Close();
            return template;
        });
        var firstBlockShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var speedSampleShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondBlockShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        item.PropertyChanged += (_, _) =>
        {
            if (item.Progress > 0) firstBlockShown.TrySetResult();
            if (item.Offset == 0 && item.CurrentSpeedText.StartsWith("当前速度 ", StringComparison.Ordinal) && item.CurrentSpeedText != "当前速度 0 B/s")
                speedSampleShown.TrySetResult();
            if (item.Progress > 50) secondBlockShown.TrySetResult();
        };

        Task upload = WpfTestHost.Invoke<Task>(() => manager.UploadAsync());
        try
        {
            await firstBlockShown.Task.WaitAsync(TimeSpan.FromSeconds(10));
            WpfTestHost.Invoke(() =>
            {
                var detail = Assert.IsType<TextBlock>(row.FindName("UploadDetail"));
                Assert.StartsWith("已发送 64 KB / ", detail.Text);
                Assert.EndsWith("服务端已确认 0 B", detail.Text);
                var speed = Assert.IsType<TextBlock>(row.FindName("UploadCurrentSpeed"));
                Assert.Equal(item.CurrentSpeedText, speed.Text);
                Assert.Equal(Visibility.Visible, speed.Visibility);
                var bar = Assert.IsType<ProgressBar>(row.FindName("UploadProgressBar"));
                var percentage = Assert.IsType<TextBlock>(row.FindName("UploadPercentage"));
                Assert.Equal(100d * 65536 / item.Size, bar.Value);
                Assert.Equal($"{bar.Value:0.0}%", percentage.Text);
                Assert.Equal(Visibility.Visible, percentage.Visibility);
            });
            Assert.Equal(0, item.Offset);
            Assert.Equal(0, Assert.Single(store.Load(_server.AbsoluteUri).Items).Offset);

            // The first rate sample must include bytes sent before the server confirms them.
            await speedSampleShown.Task.WaitAsync(TimeSpan.FromSeconds(10));
            confirmFirstBlock.SetResult();
            await secondBlockShown.Task.WaitAsync(TimeSpan.FromSeconds(10));
            WpfTestHost.Invoke(() =>
            {
                var detail = Assert.IsType<TextBlock>(row.FindName("UploadDetail"));
                Assert.StartsWith("已发送 128 KB / ", detail.Text);
                Assert.EndsWith("服务端已确认 64 KB", detail.Text);
                var remaining = Assert.IsType<TextBlock>(row.FindName("UploadRemainingTime"));
                Assert.StartsWith("预计剩余", remaining.Text);
                Assert.Equal(Visibility.Visible, remaining.Visibility);
            });
            Assert.Equal(65536, item.Offset);
        }
        finally
        {
            WpfTestHost.Invoke(manager.Pause);
            await upload;
        }

        Assert.Equal("已暂停，可继续", item.Status);
        Assert.Equal(100d * 65536 / item.Size, item.Progress);
        Assert.Equal(65536, Assert.Single(store.Load(_server.AbsoluteUri).Items).Offset);
    }

    [Fact]
    public async Task LostFinalResponseRecoversReceiptWithoutUploadingAgain()
    {
        var item = CreateItem(1234);
        using var handler = new UploadServer { LoseFinalResponse = true };
        using var http = new HttpClient(handler);
        await new TransferClient(http, _server, Guid.NewGuid().ToString()).UploadAsync(item, () => { }, null, CancellationToken.None);
        Assert.True(item.IsComplete);
        Assert.Equal(item.Size, item.Offset);
        Assert.Single(handler.Offsets);
        Assert.Equal(1, handler.StatusCount);
        Assert.Equal("http://localhost:9998/transfer/share/" + UploadServer.ShareId, item.ShareUrl);
    }

    [Fact]
    public async Task TransientStatusFailureDoesNotResendAnUnconfirmedBlock()
    {
        var item = CreateItem(150000);
        using var handler = new UploadServer
        {
            BeforePatchResponse = (offset, _) => offset == 65536
                ? Task.FromException(new HttpRequestException("response lost after committing block")) : Task.CompletedTask,
            BeforeStatusResponse = (attempt, _) => attempt == 1
                ? Task.FromException(new HttpRequestException("server unavailable", null, HttpStatusCode.ServiceUnavailable)) : Task.CompletedTask
        };
        using var http = new HttpClient(handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var client = new TransferClient(http, _server, Guid.NewGuid().ToString());
        await client.UploadAsync(item, () => { }, null, deadline.Token);

        Assert.True(item.CanShare);
        Assert.Equal(item.Size, item.Offset);
        Assert.Equal(1, handler.CreateCount);
        Assert.Equal(2, handler.StatusCount);
        Assert.Equal(new long[] { 0, 65536, 131072 }, handler.Offsets);
        Assert.Equal(File.ReadAllBytes(item.UploadPath), handler.Data.ToArray());
    }

    [Fact]
    public async Task FastConfirmationsGrowBlocksAndSlowConfirmationReducesThem()
    {
        const int mib = 1024 * 1024;
        const int trailingBytes = 32768;
        var item = CreateItem(38 * mib + trailingBytes);
        var clock = new UploadClock();
        var requestedLengths = new List<long>();
        using var handler = new UploadServer
        {
            SuggestedChunkSize = 16 * mib,
            BeforePatchBody = (length, _) =>
            {
                requestedLengths.Add(length);
                return Task.CompletedTask;
            },
            BeforePatchResponse = (offset, _) =>
            {
                clock.Advance(TimeSpan.FromSeconds(offset == 14 * mib ? 12 : 1));
                return Task.CompletedTask;
            }
        };
        using var http = new HttpClient(handler);
        var client = new TransferClient(http, _server, Guid.NewGuid().ToString());
        typeof(TransferClient).GetProperty("Clock", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(client, clock);

        await client.UploadAsync(item, () => { }, null, CancellationToken.None);

        Assert.True(item.CanShare);
        Assert.Equal(new long[] { mib, mib, 2 * mib, 2 * mib, 4 * mib, 4 * mib, 8 * mib, 4 * mib, 4 * mib, 8 * mib, trailingBytes }, requestedLengths);
        Assert.Equal(File.ReadAllBytes(item.UploadPath), handler.Data.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedLargerBlockChecksOffsetAndRetriesWithSmallerBlock(bool connectionLost)
    {
        const int mib = 1024 * 1024;
        const int trailingBytes = 32768;
        var item = CreateItem(7 * mib + trailingBytes);
        var requestedLengths = new List<long>();
        using var handler = new UploadServer
        {
            SuggestedChunkSize = 8 * mib,
            MaxPatchLength = connectionLost ? null : mib,
            BeforePatchBody = (length, _) =>
            {
                requestedLengths.Add(length);
                if (connectionLost && requestedLengths.Count == 3) throw new HttpRequestException("connection reset");
                return Task.CompletedTask;
            },
            BeforeStatusResponse = (_, _) =>
            {
                Assert.Equal(new long[] { mib, mib, 2 * mib }, requestedLengths);
                return Task.CompletedTask;
            }
        };
        using var http = new HttpClient(handler);
        var client = new TransferClient(http, _server, Guid.NewGuid().ToString());
        typeof(TransferClient).GetProperty("Clock", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(client, new UploadClock());

        await client.UploadAsync(item, () => { }, null, CancellationToken.None);

        Assert.True(item.CanShare);
        Assert.Equal(1, handler.StatusCount);
        long[] expectedLengths = connectionLost
            ? [mib, mib, 2 * mib, mib, mib, 2 * mib, mib + trailingBytes]
            : [mib, mib, 2 * mib, mib, mib, mib, mib, mib, trailingBytes];
        Assert.Equal(expectedLengths, requestedLengths);
        Assert.Equal(File.ReadAllBytes(item.UploadPath), handler.Data.ToArray());
    }

    [Fact]
    public async Task PatchTimeoutKeepsTheConfirmedPrefixAndRetriesWithSmallerBlocks()
    {
        const int originalChunkSize = 1024 * 1024;
        const int resumedChunkSize = originalChunkSize / 2;
        const int trailingBytes = 32768;
        var item = CreateItem(2 * originalChunkSize + trailingBytes);
        var requestedLengths = new List<long>();
        using var handler = new UploadServer
        {
            SuggestedChunkSize = originalChunkSize,
            BeforePatchBody = (length, token) =>
            {
                requestedLengths.Add(length);
                // The second request hangs before reaching the server's upload data stream.
                return requestedLengths.Count == 2 ? Task.Delay(Timeout.InfiniteTimeSpan, token) : Task.CompletedTask;
            }
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var client = new TransferClient(http, _server, Guid.NewGuid().ToString());
        await client.UploadAsync(item, () => { }, null, deadline.Token);

        Assert.True(item.CanShare);
        Assert.Equal(1, handler.CreateCount);
        Assert.Equal(1, handler.StatusCount);
        Assert.Equal(new long[] { 0, originalChunkSize, originalChunkSize, originalChunkSize + resumedChunkSize, 2 * originalChunkSize }, handler.Offsets);
        Assert.Equal(new long[] { originalChunkSize, originalChunkSize, resumedChunkSize, resumedChunkSize, trailingBytes }, requestedLengths);
        Assert.Equal(File.ReadAllBytes(item.UploadPath), handler.Data.ToArray());
    }

    [Fact]
    public async Task PausingDuringRecoveryKeepsTheConfirmedCheckpointAndCanResume()
    {
        var store = new CloudDriveStore(_directory);
        var state = store.Load(_server.AbsoluteUri);
        var item = CreateItem(150000);
        state.Items.Add(item);
        var statusRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new UploadServer
        {
            BeforePatchResponse = (offset, _) => offset == 65536
                ? Task.FromException(new HttpRequestException("response lost after committing block")) : Task.CompletedTask,
            BeforeStatusResponse = (attempt, token) =>
            {
                if (attempt != 1) return Task.CompletedTask;
                statusRequested.TrySetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
        };
        using var http = new HttpClient(handler);
        using var pause = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var client = new TransferClient(http, _server, state.ClientId);
        Task upload = client.UploadAsync(item, () => store.Save(state), null, pause.Token);
        try
        {
            await statusRequested.Task.WaitAsync(deadline.Token);
        }
        finally
        {
            pause.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upload);
        }

        var restoredState = store.Load(_server.AbsoluteUri);
        Assert.Equal(state.ClientId, restoredState.ClientId);
        var restored = Assert.Single(restoredState.Items);
        Assert.Equal(item.UploadId, restored.UploadId);
        Assert.Equal(65536, restored.Offset);
        await new TransferClient(http, _server, restoredState.ClientId)
            .UploadAsync(restored, () => store.Save(restoredState), null, deadline.Token);

        Assert.True(restored.CanShare);
        Assert.Equal(1, handler.CreateCount);
        Assert.Equal(new long[] { 0, 65536, 131072 }, handler.Offsets);
        Assert.Equal(File.ReadAllBytes(item.UploadPath), handler.Data.ToArray());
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
    public async Task ZeroByteFileCompletesWithoutPatch()
    {
        var item = CreateItem(0);
        using var handler = new UploadServer();
        using var http = new HttpClient(handler);
        await new TransferClient(http, _server, Guid.NewGuid().ToString()).UploadAsync(item, () => { }, null, CancellationToken.None);
        Assert.True(item.IsComplete);
        Assert.Empty(handler.Offsets);
    }

    [Fact]
    public async Task OffsetConflictQueriesServerAndContinuesAtItsPosition()
    {
        var item = CreateItem(150000);
        using var handler = new UploadServer { CommitThenConflict = true };
        using var http = new HttpClient(handler);
        await new TransferClient(http, _server, Guid.NewGuid().ToString()).UploadAsync(item, () => { }, null, CancellationToken.None);
        Assert.True(item.IsComplete);
        Assert.Equal(new long[] { 0, 65536, 131072 }, handler.Offsets);
        Assert.Equal(File.ReadAllBytes(item.UploadPath), handler.Data.ToArray());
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
    public async Task CanceledOrOversizedPackageDoesNotLeaveCompletedArchive()
    {
        string source = Path.Combine(_directory, "folder");
        Directory.CreateDirectory(source);
        await File.WriteAllBytesAsync(Path.Combine(source, "data.bin"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(10000));
        string zip = Path.Combine(_directory, "package.zip");
        await Assert.ThrowsAsync<IOException>(() => CloudDrivePackage.CreateAsync(source, zip, 100, null, CancellationToken.None));
        Assert.False(File.Exists(zip));
        Assert.False(File.Exists(zip + ".partial"));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CloudDrivePackage.CreateAsync(source, zip, 100000, null, cancel.Token));
        Assert.False(File.Exists(zip));
        Assert.False(File.Exists(zip + ".partial"));
    }

    [Fact]
    public void CorruptStoreIsNotSilentlyReplacedWithNewIdentity()
    {
        string path = Path.Combine(_directory, "transfers.json");
        File.WriteAllText(path, "{ broken");
        Assert.Throws<JsonException>(() => new CloudDriveStore(_directory).Load(_server.AbsoluteUri));
        Assert.Equal("{ broken", File.ReadAllText(path));
    }

    private CloudDriveItem CreateItem(int size)
    {
        string path = Path.Combine(_directory, "图像.bin");
        File.WriteAllBytes(path, Enumerable.Range(0, size).Select(i => (byte)(i % 251)).ToArray());
        return new CloudDriveItem { SourcePath = path, UploadPath = path, DisplayName = "图像.bin", RemoteName = "图像_abc.bin", Size = size };
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class UploadClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan duration) => _ticks += duration.Ticks;
    }

    private sealed class UploadServer : HttpMessageHandler
    {
        public const string ShareId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        private const string UploadId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        public MemoryStream Data { get; } = new();
        public List<long> Offsets { get; } = [];
        public List<string> ClientIds { get; } = [];
        public bool LoseFinalResponse { get; set; }
        public bool CommitThenConflict { get; set; }
        public int SuggestedChunkSize { get; init; } = 65536;
        public long? MaxPatchLength { get; init; }
        public Action? BeforeCapabilitiesResponse { get; init; }
        public Func<long, CancellationToken, Task>? BeforePatchBody { get; init; }
        public Func<long, CancellationToken, Task>? BeforePatchResponse { get; init; }
        public Func<int, CancellationToken, Task>? BeforeStatusResponse { get; init; }
        public int CreateCount { get; private set; }
        public int StatusCount { get; private set; }
        private string _name = "";
        private long _size;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            ClientIds.Add(request.Headers.GetValues("X-Transfer-Client").Single());
            if (request.RequestUri!.AbsolutePath == "/api/auth/session")
            {
                BeforeCapabilitiesResponse?.Invoke();
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"anonymous_transfer_upload_enabled":true,"anonymous_transfer_max_bytes":2147483648}""", System.Text.Encoding.UTF8, "application/json")
                };
            }
            if (request.Method == HttpMethod.Post)
            {
                CreateCount++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                _name = body.RootElement.GetProperty("filename").GetString()!;
                _size = body.RootElement.GetProperty("total_size").GetInt64();
            }
            else if (request.Method == HttpMethod.Patch)
            {
                long offset = long.Parse(request.Headers.GetValues("Upload-Offset").Single(), System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(Data.Length, offset);
                Offsets.Add(offset);
                var content = request.Content!;
                if (BeforePatchBody != null) await BeforePatchBody(content.Headers.ContentLength!.Value, cancellationToken);
                if (content.Headers.ContentLength > MaxPatchLength)
                    return new(HttpStatusCode.RequestEntityTooLarge) { Content = new StringContent("") };
                await content.CopyToAsync(Data, cancellationToken);
                if (BeforePatchResponse != null) await BeforePatchResponse(offset, cancellationToken);
                if (CommitThenConflict) { CommitThenConflict = false; return new(HttpStatusCode.Conflict) { Content = new StringContent("{}") }; }
                if (LoseFinalResponse && Data.Length == _size) { LoseFinalResponse = false; throw new HttpRequestException("response lost"); }
            }
            else
            {
                StatusCount++;
                if (BeforeStatusResponse != null) await BeforeStatusResponse(StatusCount, cancellationToken);
            }
            bool complete = Data.Length == _size;
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    upload_id = UploadId, name = _name, total_size = _size, offset = Data.Length, complete,
                    share_url = complete ? "/transfer/share/" + ShareId : "", expires_at = complete ? DateTimeOffset.UtcNow.AddDays(1).ToString("O") : null,
                    chunk_size = SuggestedChunkSize
                }), System.Text.Encoding.UTF8, "application/json")
            };
        }
        protected override void Dispose(bool disposing) { if (disposing) Data.Dispose(); base.Dispose(disposing); }
    }
}
