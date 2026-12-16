using ColorVision.UI.Desktop.Marketplace;
using ColorVision.Update;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ColorVision.UI.Tests;

public sealed class UpdateDownloadHistoryTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("ColorVision-UpdateHistory-").FullName;

    [Fact]
    public void ApplicationRecordingKeepsThePreviouslyPublishedThreeParameterEntryPoint()
    {
        var method = typeof(UpdateDownloadHistory).GetMethod(nameof(UpdateDownloadHistory.RecordApplicationDownloadAsync),
            [typeof(string), typeof(Version), typeof(Version)]);
        Assert.NotNull(method);
        var receipt = Assert.IsAssignableFrom<Task>(method.Invoke(null,
            ["file:///C:/offline-updates", new Version(1, 4, 18, 85), new Version(1, 4, 18, 86)]));
        Assert.True(receipt.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task ConcurrentDeviceSeedCreationPreservesAStableOriginSpecificIdentity()
    {
        var seeds = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
            UpdateHistoryDeviceIdentity.LoadOrCreateSeed(_directory, DataProtectionScope.LocalMachine))));

        Assert.All(seeds, seed => Assert.Equal(seeds[0], seed));
        Assert.Equal(seeds[0], UpdateHistoryDeviceIdentity.LoadOrCreateSeed(_directory, DataProtectionScope.LocalMachine));
        Assert.NotEqual(seeds[0], File.ReadAllBytes(Path.Combine(_directory, "device-seed.dat")));

        string key = UpdateHistoryDeviceIdentity.DeriveKey(seeds[0], "https://updates.example.test");
        Assert.Matches("^[0-9a-f]{64}$", key);
        Assert.Equal(key, UpdateHistoryDeviceIdentity.DeriveKey(seeds[1], "https://updates.example.test"));
        Assert.NotEqual(key, UpdateHistoryDeviceIdentity.DeriveKey(seeds[1], "http://updates.example.test"));
    }

    [Theory]
    [InlineData(HttpStatusCode.PermanentRedirect, "{\"accepted\":1}")]
    [InlineData(HttpStatusCode.OK, "")]
    [InlineData(HttpStatusCode.OK, "<html>Sign in</html>")]
    [InlineData(HttpStatusCode.OK, "{\"accepted\":1")]
    [InlineData(HttpStatusCode.OK, "{\"accepted\":0}")]
    public async Task UnacknowledgedReceiptRemainsAvailableWithItsOriginalEvent(HttpStatusCode status, string rejection)
    {
        Uri endpoint = new("https://updates.example.test/api/app/update-history");
        const string key = "sample-device-key";
        var downloadedAt = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        var receipt = new PendingUpdateDownload(endpoint,
            new UpdateDownloadEvent(Guid.NewGuid(), "plugin", "_legacy", null, "2.3.4.5", downloadedAt));
        UpdateDownloadHistory.Persist(_directory, receipt);
        byte[]? firstBody = null;
        int count = 0;
        using HttpClient client = new(new StubHandler(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(endpoint, request.RequestUri);
            Assert.Equal(key, Assert.Single(request.Headers.GetValues("X-Update-Device-Key")));
            byte[] body = await request.Content!.ReadAsByteArrayAsync();
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement payload = document.RootElement;
            Assert.Equal("TEST-CV", payload.GetProperty("machineName").GetString());
            Assert.False(payload.TryGetProperty("deviceId", out _));
            JsonElement download = Assert.Single(payload.GetProperty("events").EnumerateArray());
            Assert.Equal(receipt.Event.EventId, download.GetProperty("eventId").GetGuid());
            Assert.Equal(JsonValueKind.Null, download.GetProperty("fromVersion").ValueKind);
            Assert.Equal(downloadedAt, download.GetProperty("updatedAt").GetDateTime());
            if (++count == 1)
            {
                firstBody = body;
                return new HttpResponseMessage(status) { Content = new StringContent(rejection) };
            }
            Assert.Equal(firstBody, body);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"accepted\":1}") };
        }));

        var batch = UpdateDownloadHistory.ReadPending(_directory).ToArray();
        Assert.Equal(UpdateHistorySubmissionResult.Deferred, await UpdateDownloadHistory.SendBatchAsync(client, endpoint, key, "TEST-CV", batch));
        Assert.Equal(receipt, Assert.Single(UpdateDownloadHistory.ReadPending(_directory)).Receipt);
        Assert.Equal(UpdateHistorySubmissionResult.Accepted, await UpdateDownloadHistory.SendBatchAsync(client, endpoint, key, "TEST-CV", batch));
        Assert.Empty(UpdateDownloadHistory.ReadPending(_directory));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "{\"code\":\"invalid_update_history\",\"error\":\"events must contain between 1 and 50 entries\"}", false)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "", true)]
    [InlineData(HttpStatusCode.TooManyRequests, "", false)]
    public async Task InstalledOperationCanRetryWithTheSameComponentsAndCompletionTime(HttpStatusCode rejection, string responseBody, bool permanent)
    {
        Uri endpoint = new("https://updates.example.test/api/app/update-history");
        var receipt = new PendingInstalledUpdate(endpoint, Guid.NewGuid(),
        [
            new(Guid.NewGuid(), "app", "ColorVision", "1.4.18.108", "1.4.18.110"),
            new(Guid.NewGuid(), "plugin", "ProjectKB", "1.4.6.31", "1.4.6.32"),
        ]);
        string path = Path.Combine(_directory, receipt.OperationId.ToString("N") + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(receipt));
        DateTime completedAt = new(2026, 12, 11, 10, 22, 51, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, completedAt);
        byte[]? firstBody = null;
        using HttpClient client = new(new StubHandler(async request =>
        {
            byte[] body = await request.Content!.ReadAsByteArrayAsync();
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement payload = document.RootElement;
            Assert.Equal("installed", payload.GetProperty("kind").GetString());
            Assert.Equal(receipt.OperationId, payload.GetProperty("operationId").GetGuid());
            Assert.False(payload.TryGetProperty("events", out _));
            var components = payload.GetProperty("components").EnumerateArray().ToArray();
            Assert.Equal(receipt.Components.Select(item => item.EventId), components.Select(item => item.GetProperty("eventId").GetGuid()));
            Assert.All(components, item => Assert.Equal(completedAt, item.GetProperty("updatedAt").GetDateTime()));
            if (firstBody == null)
            {
                firstBody = body;
                return new HttpResponseMessage(rejection) { Content = new StringContent(responseBody) };
            }
            Assert.Equal(firstBody, body);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"accepted\":2}") };
        }));

        Assert.Equal(permanent ? UpdateHistorySubmissionResult.Rejected : UpdateHistorySubmissionResult.Deferred,
            await UpdateDownloadHistory.SendInstalledAsync(client, endpoint, "device-write-key", "TEST-CV", path, receipt));
        Assert.True(File.Exists(path));
        Assert.Equal(UpdateHistorySubmissionResult.Accepted,
            await UpdateDownloadHistory.SendInstalledAsync(client, endpoint, "device-write-key", "TEST-CV", path, receipt));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void PluginReceiptUsesTheReleasedPackageMetadataAndAllowsVerifiedLegacyPackages()
    {
        var request = new MarketplacePackageRequest { PluginId = "_legacy", Version = "2.0.0.0" };
        string modern = CreatePackage("modern", """{"id":"_legacy","version":"2.1.0.0"}""");
        Assert.Equal(("_legacy", "2.1.0.0"),
            MarketplacePackageDownloadService.ReadDownloadIdentity(modern, request, null));
        Assert.Equal(("_legacy", "2.0.0.0"),
            MarketplacePackageDownloadService.ReadDownloadIdentity(modern, request, MarketplaceClient.ComputeFileHash(modern)));

        string old = CreatePackage("old", null);
        Assert.Null(MarketplacePackageDownloadService.ReadDownloadIdentity(old, request, null));
        string hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(old)));
        Assert.Equal(("_legacy", "2.0.0.0"),
            MarketplacePackageDownloadService.ReadDownloadIdentity(old, request, hash));
        Assert.Null(MarketplacePackageDownloadService.ReadDownloadIdentity(modern,
            new MarketplacePackageRequest { PluginId = "different", Version = "2.0.0.0" }, hash));
    }

    [Fact]
    public async Task DeliveryQueuedDuringAnActiveSourceFlushGetsItsOwnAttemptAndReleasesTheInstallOnAcknowledgement()
    {
        Uri source = new("https://updates.example.test/api/app/update-history");
        Guid eventId = Guid.NewGuid();
        var oldFlushStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishOldFlush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRemainingWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new ManualTimerProvider();
        var coordinator = new UpdateDownloadDeliveryCoordinator(async (endpoint, events, acknowledge) =>
        {
            Assert.Equal(source, endpoint);
            if (events.Count == 0)
            {
                oldFlushStarted.SetResult();
                await finishOldFlush.Task;
                return;
            }
            Assert.Equal(eventId, Assert.Single(events));
            acknowledge(eventId);
            acknowledged.SetResult();
            await finishRemainingWork.Task;
        }, clock);

        try
        {
            coordinator.RequestFlush(source);
            await oldFlushStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            coordinator.RequestFlush(source, eventId, ["selected.cvxp"]);

            Task install = coordinator.WaitForPackageDeliveriesAsync(["SELECTED.cvxP"], TimeSpan.FromSeconds(1.25));
            Assert.False(install.IsCompleted);
            Assert.True(coordinator.WaitForPackageDeliveriesAsync(["different.cvx"], TimeSpan.FromSeconds(1.25)).IsCompletedSuccessfully);

            finishOldFlush.SetResult();
            await acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await install.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(finishRemainingWork.Task.IsCompleted);
        }
        finally
        {
            finishOldFlush.TrySetResult();
            finishRemainingWork.TrySetResult();
        }
    }

    [Fact]
    public async Task SeveralSlowSourcesShareOneDeadlineWithoutCancelingTheirDelivery()
    {
        var firstSource = new Uri("https://updates.example.test/api/app/update-history");
        var secondSource = new Uri("https://plugins.example.test/api/app/update-history");
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeSends = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int startedCount = 0;
        var clock = new ManualTimerProvider();
        var coordinator = new UpdateDownloadDeliveryCoordinator((_, _, _) =>
        {
            if (Interlocked.Increment(ref startedCount) == 2)
                bothStarted.SetResult();
            return completeSends.Task;
        }, clock);

        try
        {
            Assert.True(coordinator.WaitForPackageDeliveriesAsync(["cached.cvx"], TimeSpan.FromSeconds(1.25)).IsCompletedSuccessfully);
            Assert.Equal(0, Volatile.Read(ref startedCount));
            coordinator.RequestFlush(firstSource, Guid.NewGuid(), ["app.cvx"]);
            coordinator.RequestFlush(secondSource, Guid.NewGuid(), ["plugin.cvxp"]);
            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Task install = coordinator.WaitForPackageDeliveriesAsync(["app.cvx", "plugin.cvxp"], TimeSpan.FromSeconds(1.25));
            var deadline = Assert.Single(clock.Timers);
            Assert.Equal(TimeSpan.FromSeconds(1.25), deadline.DueTime);
            deadline.Fire();
            await install.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(completeSends.Task.IsCompleted);
            Assert.Single(clock.Timers);
        }
        finally
        {
            completeSends.TrySetResult();
        }
    }

    [Fact]
    public async Task LoopbackHttpAcknowledgementReleasesTheInstallAndClearsThePersistedReceipt()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        Uri endpoint = new($"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/api/app/update-history");
        const string secret = "loopback-test-only";
        var receipt = new PendingUpdateDownload(endpoint,
            new UpdateDownloadEvent(Guid.NewGuid(), "app", "ColorVision", "1.4.18.85", "1.4.18.86", DateTime.UtcNow));
        UpdateDownloadHistory.Persist(_directory, receipt);
        using HttpClient client = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
        var coordinator = new UpdateDownloadDeliveryCoordinator(async (source, _, acknowledge) =>
        {
            var batch = UpdateDownloadHistory.ReadPending(_directory).ToArray();
            if (await UpdateDownloadHistory.SendBatchAsync(client, source, secret, "CV-LOOPBACK-TEST", batch)
                == UpdateHistorySubmissionResult.Accepted)
                acknowledge(receipt.Event.EventId);
        }, new ManualTimerProvider());

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        coordinator.RequestFlush(endpoint, receipt.Event.EventId, ["app.cvx"]);
        Task install = coordinator.WaitForPackageDeliveriesAsync(["app.cvx"], TimeSpan.FromSeconds(1.25), timeout.Token);

        using TcpClient connection = await server.AcceptTcpClientAsync(timeout.Token);
        using NetworkStream stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Assert.Equal("POST /api/app/update-history HTTP/1.1", await reader.ReadLineAsync(timeout.Token));
        var headers = new List<string>();
        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } header)
            headers.Add(header);
        Assert.Contains(headers, header => header.Equals($"X-Update-Device-Key: {secret}", StringComparison.OrdinalIgnoreCase));
        string body = await ReadLoopbackRequestBodyAsync(reader, headers, timeout.Token);
        using JsonDocument submitted = JsonDocument.Parse(body);
        JsonElement sent = Assert.Single(submitted.RootElement.GetProperty("events").EnumerateArray());
        Assert.Equal(receipt.Event.EventId, sent.GetProperty("eventId").GetGuid());
        Assert.Equal(receipt, Assert.Single(UpdateDownloadHistory.ReadPending(_directory)).Receipt);
        Assert.False(install.IsCompleted);

        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 14\r\nConnection: close\r\n\r\n{\"accepted\":1}"u8.ToArray(), timeout.Token);
        await install.WaitAsync(timeout.Token);
        Assert.Empty(UpdateDownloadHistory.ReadPending(_directory));
    }

    private static async Task<string> ReadLoopbackRequestBodyAsync(StreamReader reader, List<string> headers, CancellationToken cancellationToken)
    {
        string? contentLength = headers.SingleOrDefault(header => header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
        if (contentLength != null)
        {
            char[] body = new char[int.Parse(contentLength["Content-Length:".Length..], System.Globalization.CultureInfo.InvariantCulture)];
            Assert.Equal(body.Length, await reader.ReadBlockAsync(body, cancellationToken));
            return new string(body);
        }

        var chunks = new StringBuilder();
        while (await reader.ReadLineAsync(cancellationToken) is { } size)
        {
            int length = Convert.ToInt32(size, 16);
            if (length == 0)
            {
                Assert.Equal(string.Empty, await reader.ReadLineAsync(cancellationToken));
                return chunks.ToString();
            }
            char[] data = new char[length];
            Assert.Equal(length, await reader.ReadBlockAsync(data, cancellationToken));
            chunks.Append(data);
            Assert.Equal(string.Empty, await reader.ReadLineAsync(cancellationToken));
        }
        throw new EndOfStreamException("The loopback download receipt was incomplete.");
    }

    private sealed class ManualTimerProvider : TimeProvider
    {
        public List<ManualTimer> Timers { get; } = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, dueTime);
            Timers.Add(timer);
            return timer;
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
    {
        public TimeSpan DueTime { get; } = dueTime;
        public void Fire() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private string CreatePackage(string name, string? manifest)
    {
        string path = Path.Combine(_directory, name + ".cvxp");
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var payload = new StreamWriter(archive.CreateEntry("_legacy/_legacy.dll").Open()))
            payload.Write("test");
        if (manifest != null)
        {
            using var writer = new StreamWriter(archive.CreateEntry("_legacy/manifest.json").Open());
            writer.Write(manifest);
        }
        return path;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
