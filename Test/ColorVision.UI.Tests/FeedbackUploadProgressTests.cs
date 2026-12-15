using ColorVision.UI.Desktop.Feedback;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class FeedbackUploadProgressTests
{
    private static readonly Uri Endpoint = new("http://127.0.0.1/api/feedback");
    private static readonly Dictionary<string, string> Fields = new()
    {
        ["message"] = "private feedback", ["clientSubmittedAt"] = "2026-12-15T11:00:00.000000+00:00"
    };

    private static HttpResponseMessage Ack(long offset, long total, bool complete = false) =>
        new(complete ? HttpStatusCode.Created : HttpStatusCode.OK)
        {
            Content = System.Net.Http.Json.JsonContent.Create(new { offset, total, complete, feedbackId = complete ? "saved" : null })
        };

    [Fact]
    public void RestoreRequiresAnEmptyWindowAndWaitsForExplicitResume()
    {
        WpfTestHost.Invoke(() =>
        {
            var window = new FeedbackWindow();
            try
            {
                var draft = new FeedbackUploadDraft(new string('a', 64), Fields, [new("test.txt", 7, "unused", false)]);
                var pending = (ComboBox)window.FindName("PendingDrafts");
                var panel = (DockPanel)window.FindName("PendingPanel");
                var restore = (Button)window.FindName("RestoreButton");
                var message = (TextBox)window.FindName("MessageTextBox");
                pending.ItemsSource = new[] { draft };
                pending.SelectedIndex = 0;
                message.RaiseEvent(new RoutedEventArgs(UIElement.GotFocusEvent));
                message.Text = "unsent edit";
                Assert.Equal(Visibility.Collapsed, panel.Visibility);
                restore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("unsent edit", message.Text);
                message.Clear();
                Assert.Equal(Visibility.Visible, panel.Visibility);
                restore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Fields["message"], message.Text);
                Assert.True(message.IsReadOnly);
                Assert.Single(((ListBox)window.FindName("AttachmentsList")).Items);
                Assert.Equal(Visibility.Collapsed, ((StackPanel)window.FindName("UploadProgressPanel")).Visibility);
                Assert.Equal(Visibility.Visible, ((Button)window.FindName("ForgetButton")).Visibility);
                Assert.True(((Button)window.FindName("SendButton")).IsEnabled);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task LostChunkAndFinalReceiptsResynchronizeWithoutReplayingBytes()
    {
        string path = Path.GetTempFileName();
        byte[] bytes = new byte[200000];
        new Random(19).NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
        try
        {
            using var sources = new FeedbackUploadSources();
            var draft = await sources.OpenAsync(Fields, [path], new HashSet<string>(), null, default);
            var updates = new List<FeedbackUploadProgress>();
            int opened = 0, finished = 0;
            using var received = new MemoryStream();
            using var http = new HttpClient(new Handler(async request =>
            {
                Assert.Equal(draft.Key, request.Headers.GetValues("X-Feedback-Upload").Single());
                Assert.False(request.Headers.Contains("X-Update-Device-Id"));
                if (request.Method == HttpMethod.Put)
                {
                    Assert.Equal(received.Length.ToString(), request.Headers.GetValues("Upload-Offset").Single());
                    Assert.Equal(received.Length, updates[^1].Confirmed);
                    byte[] block = await request.Content!.ReadAsByteArrayAsync();
                    received.Write(block);
                    if (received.Length == block.Length)
                    {
                        Assert.Equal(65536, block.Length);
                        throw new HttpRequestException("lost chunk response");
                    }
                }
                else if (request.RequestUri!.AbsolutePath.EndsWith("/complete"))
                {
                    Assert.Equal(99, updates[^1].Percent);
                    finished++;
                    throw new HttpRequestException("lost final response");
                }
                else
                {
                    Assert.Equal("/api/feedback/uploads", request.RequestUri.AbsolutePath);
                    Assert.Equal(finished == 1, request.Headers.Contains("X-Feedback-Require-Existing"));
                    var body = await request.Content!.ReadAsStringAsync();
                    Assert.Contains(draft.Files[0].Sha256, body);
                    Assert.DoesNotContain("Path", body);
                    opened++;
                }
                return Ack(received.Length, bytes.Length, finished == 1);
            }));
            var client = new FeedbackUploadClient(http, Endpoint, (_, _) => Task.CompletedTask);
            string? id = await client.UploadAsync(draft, sources, new string('a', 64), false, new InlineProgress(updates.Add), default);
            Assert.Equal("saved", id);
            Assert.Equal(3, opened);
            Assert.Equal(1, finished);
            Assert.Equal(bytes, received.ToArray());
            Assert.All(updates, item => Assert.InRange(item.Percent, 0, 99));
            Assert.Equal(2, updates.Count(item => item.Retry > 0));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ReopeningAPausedDraftVerifiesFilesAndUsesServerOffsetAcrossEmptyAttachments()
    {
        var root = Directory.CreateTempSubdirectory();
        string[] paths = ["first.txt", "empty.txt", "last.txt"];
        paths = paths.Select(name => Path.Combine(root.FullName, name)).ToArray();
        File.WriteAllText(paths[0], "first");
        File.WriteAllBytes(paths[1], []);
        File.WriteAllText(paths[2], "last");
        try
        {
            var store = new FeedbackUploadStore(root.FullName);
            var generated = new HashSet<string> { paths[1] };
            using (var opened = new FeedbackUploadSources())
            {
                store.Save(await opened.OpenAsync(Fields, paths, generated, null, default));
            }
            Assert.DoesNotContain("private feedback", File.ReadAllText(root.GetFiles("*.dat").Single().FullName));
            var draft = Assert.Single(new FeedbackUploadStore(root.FullName).Load());
            using (var sources = new FeedbackUploadSources())
            {
                await sources.OpenAsync(Fields, paths, generated, draft, default);
                using var http = new HttpClient(new Handler(async request =>
                {
                    if (request.Method == HttpMethod.Put)
                    {
                        Assert.Equal("6", request.Headers.GetValues("Upload-Offset").Single());
                        Assert.Equal("ast", await request.Content!.ReadAsStringAsync());
                        return Ack(9, 9);
                    }
                    return request.RequestUri!.AbsolutePath.EndsWith("/complete") ? Ack(9, 9, true) : Ack(6, 9);
                }));
                var updates = new List<FeedbackUploadProgress>();
                Assert.Equal("saved", await new FeedbackUploadClient(http, Endpoint)
                    .UploadAsync(draft, sources, null, true, new InlineProgress(updates.Add), default));
                Assert.Equal([6L, 9L], updates.Select(x => x.Confirmed).ToArray());
                Assert.Equal(0, updates[0].BytesPerSecond);
            }
            File.WriteAllText(paths[0], "other");
            using var changed = new FeedbackUploadSources();
            await Assert.ThrowsAsync<InvalidDataException>(() => changed.OpenAsync(Fields, paths, generated, draft, default));
            store.Remove(draft);
            Assert.Empty(store.Load());
            Assert.All(paths, file => Assert.True(File.Exists(file)));
        }
        finally
        {
            foreach (var file in root.EnumerateFiles()) file.Delete();
            root.Delete();
        }
    }

    [Fact]
    public async Task CancellationStopsRetriesAndInvalidAcksNeverAdvanceProgress()
    {
        var draft = new FeedbackUploadDraft(new string('c', 64), Fields, [new("empty.txt", 0, "", false)]);
        using var sources = new FeedbackUploadSources();
        using var cancel = new CancellationTokenSource();
        var updates = new List<FeedbackUploadProgress>();
        using var http = new HttpClient(new Handler(request => Task.FromResult(Ack(1, 0))));
        await Assert.ThrowsAsync<InvalidDataException>(() => new FeedbackUploadClient(http, Endpoint)
            .UploadAsync(draft, sources, null, false, new InlineProgress(updates.Add), default));
        Assert.Empty(updates);
        using var offline = new HttpClient(new Handler(request => throw new HttpRequestException("offline")));
        var client = new FeedbackUploadClient(offline, Endpoint, (_, token) =>
        {
            cancel.Cancel();
            return Task.FromCanceled(token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.UploadAsync(draft, sources, null, false,
            new InlineProgress(updates.Add), cancel.Token));
        Assert.Equal(1, Assert.Single(updates).Retry);
    }

    [Fact]
    public async Task OnlyNewUploadsCanFallBackWhenTheBackendLacksTheProtocol()
    {
        var draft = new FeedbackUploadDraft(new string('c', 64), Fields, [new("empty.txt", 0, "", false)]);
        using var sources = new FeedbackUploadSources();
        using var http = new HttpClient(new Handler(request => Task.FromResult(new HttpResponseMessage(HttpStatusCode.MethodNotAllowed))));
        var client = new FeedbackUploadClient(http, Endpoint);
        var progress = new InlineProgress(_ => Assert.Fail("No byte was confirmed."));
        Assert.Null(await client.UploadAsync(draft, sources, null, false, progress, default));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.UploadAsync(draft, sources, null, true, progress, default));
        using var expired = new HttpClient(new Handler(request =>
        {
            Assert.Equal("1", request.Headers.GetValues("X-Feedback-Require-Existing").Single());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Gone));
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => new FeedbackUploadClient(expired, Endpoint)
            .UploadAsync(draft with { CompletionStarted = true }, sources, null, true, progress, default));
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> run) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => run(request);
    }

    private sealed class InlineProgress(Action<FeedbackUploadProgress> report) : IProgress<FeedbackUploadProgress>
    {
        public void Report(FeedbackUploadProgress value) => report(value);
    }
}
