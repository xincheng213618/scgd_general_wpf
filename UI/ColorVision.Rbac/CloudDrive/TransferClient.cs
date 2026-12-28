using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using log4net;

namespace ColorVision.Rbac.CloudDrive;

public sealed record TransferCapabilities(bool AnonymousTransferUploadEnabled, long AnonymousTransferMaxBytes);
public sealed record TransferProgress(long Sent, long Confirmed, long Total)
{
    internal bool AwaitingConfirmation { get; init; }
    internal int PendingParts { get; init; }
    internal string? RetryNotice { get; init; }
}

public sealed class TransferClient(HttpClient http, Uri baseUri, string clientId)
{
    private sealed record TransferSession(string UploadId, string Name, long TotalSize, int PartSize, int MaxParallelParts,
        Dictionary<int, string> Parts, bool Complete, string Sha256, string ShareUrl, DateTimeOffset? ExpiresAt)
    {
        public int Count => checked((int)((TotalSize + PartSize - 1) / PartSize));
        public long Start(int number) => (long)(number - 1) * PartSize;
        public int Length(int number) => (int)Math.Min(PartSize, TotalSize - Start(number));
        public long ConfirmedBytes => Parts.Keys.Sum(number => (long)Length(number));
    }

    private sealed record PartReceipt(int PartNumber, string Sha256);

    private const int SmallPartSize = 1024 * 1024;
    private const int MaxPartSize = 8 * SmallPartSize;
    private const int MaxConcurrency = 4;
    private int _nextPartSize = MaxPartSize;
    private int _proxyLimit = MaxPartSize;
    private static readonly TimeSpan CompletionTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan UploadInactivityTimeout = TimeSpan.FromSeconds(60);
    private static readonly ILog Log = LogManager.GetLogger(typeof(TransferClient));
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public Task<TransferCapabilities> GetCapabilitiesAsync(CancellationToken token) =>
        RequestAsync<TransferCapabilities>(HttpMethod.Get, "api/auth/session", null, token);

    public async Task UploadAsync(CloudDriveItem item, Action checkpoint, IProgress<TransferProgress>? progress, CancellationToken token)
    {
        await using var file = new FileStream(item.UploadPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        long modified = File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks;
        item.PreviewVersion?.Verify(file.Length, modified);
        // Full hashing also catches changes that preserve file size and timestamp.
        string fingerprint = Convert.ToHexStringLower(await Task.Run(() => SHA256.HashDataAsync(file, token).AsTask(), token));
        file.Position = 0;
        if (item.Fingerprint.Length > 0 && (item.Fingerprint != fingerprint || item.Size != file.Length))
            throw new IOException("原文件已变化，不能续传旧内容。请移除此记录后重新添加。");
        item.Size = file.Length;
        item.LastWriteTicks = modified;
        item.Fingerprint = fingerprint;
        checkpoint();

        void ReportRetry(string message) => progress?.Report(new(item.ConfirmedBytes, item.ConfirmedBytes, item.Size) { RetryNotice = message });

        Task<TransferSession> CreateAsync(int limit) => RetryRequestAsync(() => RequestAsync<TransferSession>(
            HttpMethod.Post, "api/transfer/uploads", JsonContent.Create(new
            {
                filename = item.RemoteName, total_size = item.Size, fingerprint, max_part_size = limit
            }), token), ReportRetry, token);

        TransferSession? session = null;
        if (!string.IsNullOrEmpty(item.UploadId))
        {
            try { session = await RetryRequestAsync(() => GetSessionAsync(item.UploadId, token), ReportRetry, token); }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                // Expired receipts and legacy offset sessions have no reusable parts.
                item.UploadId = "";
                item.RemoteName = UniqueRemoteName(item.DisplayName);
                item.ConfirmedBytes = 0;
                checkpoint();
            }
        }
        session ??= await CreateAsync(Math.Min(_proxyLimit, _nextPartSize));
        bool repaired = false;
        while (true)
        {
            ApplySession(item, session, checkpoint, progress);
            if (session.Complete) return;
            try
            {
                await SendPartsAsync(file, item, session, checkpoint, progress, token);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.RequestEntityTooLarge && session.PartSize > SmallPartSize)
            {
                // A proxy body limit changes part boundaries. Never reinterpret old part numbers.
                _proxyLimit = SmallPartSize;
                var smaller = await CreateAsync(_proxyLimit);
                if (smaller.PartSize > SmallPartSize) throw;
                item.UploadId = "";
                session = smaller;
                continue;
            }

            try
            {
                // Completion is idempotent, even when the response was lost after publication.
                session = await RetryRequestAsync(() => RequestAsync<TransferSession>(
                    HttpMethod.Post, $"api/transfer/uploads/{item.UploadId}/complete",
                    JsonContent.Create(new { sha256 = fingerprint }), token), ReportRetry, token);
                if (!session.Complete) throw new InvalidDataException("服务器尚未确认上传完成，断点已保留。");
            }
            catch (HttpRequestException ex) when (!repaired && ex.StatusCode == HttpStatusCode.Conflict)
            {
                // Assembly found a missing or damaged staged file. Only resend the invalidated parts.
                session = await RetryRequestAsync(() => GetSessionAsync(item.UploadId, token), ReportRetry, token);
                ValidateSession(item, session);
                if (!session.Complete && session.Parts.Count == session.Count) throw;
                repaired = true;
            }
        }
    }

    private async Task SendPartsAsync(FileStream file, CloudDriveItem item, TransferSession session,
        Action checkpoint, IProgress<TransferProgress>? progress, CancellationToken token)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = new List<Task<(int Number, bool Retried)>>();
        var pacing = new UploadPacing(session.MaxParallelParts);
        var tracker = new PartProgress(session, progress);
        long startedAt = Stopwatch.GetTimestamp();
        int next = 1;
        long savedAt = 0;
        try
        {
            while (next <= session.Count || pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                while (next <= session.Count && pending.Count < pacing.Concurrency)
                {
                    int number = next++;
                    if (session.Parts.ContainsKey(number)) continue;
                    tracker.Start(number);
                    // File reads, hashing and HTTP callbacks must not occupy the WPF dispatcher.
                    pending.Add(Task.Run(() => SendPartAsync(file, item, session, number, tracker, attempt.Token), attempt.Token));
                }
                if (pending.Count == 0) break;
                var finished = await Task.WhenAny(pending);
                pending.Remove(finished);
                var (part, retried) = await finished;
                int length = session.Length(part);
                item.ConfirmedBytes += length;
                tracker.Confirm(part);
                pacing.Observe(length, retried);
                // The server's manifest is authoritative. Avoid flushing the entire local queue per part.
                if (savedAt == 0 || Stopwatch.GetElapsedTime(savedAt).TotalSeconds >= 1)
                {
                    checkpoint();
                    savedAt = Stopwatch.GetTimestamp();
                }
            }

            // Keep this session's boundaries immutable. Use sustained throughput to size the
            // next file on this connection, targeting a few seconds per part with two senders.
            long transferred = item.Size - session.ConfirmedBytes;
            if (transferred >= 4 * SmallPartSize)
            {
                double bytesPerSecond = transferred / Math.Max(0.001, Stopwatch.GetElapsedTime(startedAt).TotalSeconds);
                _nextPartSize = bytesPerSecond < SmallPartSize ? SmallPartSize : bytesPerSecond < 4 * SmallPartSize ? 4 * SmallPartSize : MaxPartSize;
            }
        }
        finally
        {
            attempt.Cancel();
            try { await Task.WhenAll(pending); }
            catch (Exception ex) { Log.Debug("已停止其余分片请求。", ex); }
        }
    }

    private async Task<(int Number, bool Retried)> SendPartAsync(FileStream file, CloudDriveItem item, TransferSession session,
        int number, PartProgress tracker, CancellationToken token)
    {
        int length = session.Length(number);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            int read = 0;
            while (read < length)
            {
                int count = await RandomAccess.ReadAsync(file.SafeFileHandle, buffer.AsMemory(read, length - read), session.Start(number) + read, token);
                if (count == 0) throw new EndOfStreamException("原文件读取不完整。");
                read += count;
            }
            string digest = Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, length)));
            bool retried = false;
            await RetryRequestAsync(async () =>
            {
                if (retried)
                {
                    // A timed-out PUT may have reached disk. Don't replay already confirmed bytes.
                    var current = await GetSessionAsync(session.UploadId, token);
                    ValidateSession(item, current);
                    if (current.PartSize != session.PartSize) throw new InvalidDataException("服务器改变了分片大小。");
                    if (current.Parts.TryGetValue(number, out var received))
                    {
                        if (received != digest) throw new InvalidDataException("已上传分片与原文件不一致。");
                        return true;
                    }
                }
                tracker.Sending(number, 0);
                var content = new ProgressContent(buffer, length, bytes => tracker.Sending(number, bytes));
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                content.Headers.Add("X-Part-SHA256", digest);
                string path = $"api/transfer/uploads/{session.UploadId}/parts/{number.ToString(CultureInfo.InvariantCulture)}";
                var receipt = await RequestAsync<PartReceipt>(HttpMethod.Put, path, content, token);
                if (receipt.PartNumber != number || receipt.Sha256 != digest)
                    throw new InvalidDataException("服务器返回的分片校验值不匹配。");
                return true;
            }, message =>
            {
                retried = true;
                tracker.Retry(number, message);
            }, token);
            return (number, retried);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private sealed class PartProgress(TransferSession session, IProgress<TransferProgress>? progress)
    {
        private readonly Dictionary<int, long> _sent = [];
        private readonly Dictionary<int, string> _retrying = [];
        private readonly object _gate = new();
        private long _confirmed = session.ConfirmedBytes;
        private long _lastUpdate;

        public void Start(int number)
        {
            lock (_gate) _sent.Add(number, 0);
        }

        public void Sending(int number, long bytes)
        {
            lock (_gate)
            {
                _retrying.Remove(number);
                // A retry or redirect can write the same bytes twice.
                _sent[number] = Math.Max(_sent[number], bytes);
                if (bytes == session.Length(number) || Stopwatch.GetElapsedTime(_lastUpdate).TotalMilliseconds >= 100)
                    Report();
            }
        }

        public void Retry(int number, string message)
        {
            lock (_gate)
            {
                _retrying[number] = message;
                Report();
            }
        }

        public void Confirm(int number)
        {
            lock (_gate)
            {
                _retrying.Remove(number);
                _sent.Remove(number);
                _confirmed += session.Length(number);
                Report();
            }
        }

        private void Report()
        {
            _lastUpdate = Stopwatch.GetTimestamp();
            progress?.Report(new(_confirmed + _sent.Values.Sum(), _confirmed, session.TotalSize)
            {
                PendingParts = _sent.Count,
                AwaitingConfirmation = _sent.Count > 0 && _sent.All(p => p.Value == session.Length(p.Key)),
                RetryNotice = _retrying.Count > 0 && _retrying.Count == _sent.Count ? _retrying.Values.First() : null
            });
        }
    }

    private sealed class UploadPacing(int serverLimit)
    {
        private readonly int _limit = Math.Min(serverLimit, MaxConcurrency);
        private long _sampledAt = Stopwatch.GetTimestamp();
        private int _samples, _cooldown;
        private long _bytes;
        private double _baseline;
        public int Concurrency { get; private set; } = Math.Min(serverLimit, 2);

        public void Observe(int bytes, bool retried)
        {
            _bytes += bytes;
            TimeSpan elapsed = Stopwatch.GetElapsedTime(_sampledAt);
            if (++_samples < 2 * Concurrency && !retried && elapsed.TotalSeconds < 12) return;
            double rate = _bytes / Math.Max(0.001, elapsed.TotalSeconds);
            double secondsPerPart = elapsed.TotalSeconds * Concurrency / _samples;
            if (retried || secondsPerPart > 12 || _baseline > 0 && rate < _baseline * 1.05)
            {
                // Reduce future requests only. Healthy in-flight work is never canceled.
                Concurrency = Math.Max(1, Concurrency - 1);
                _cooldown = 2;
            }
            _baseline = 0;
            if (_cooldown > 0) _cooldown--;
            else if (Concurrency < _limit && secondsPerPart < 4)
            {
                _baseline = rate;
                Concurrency++;
            }
            _sampledAt = Stopwatch.GetTimestamp();
            _samples = 0;
            _bytes = 0;
        }
    }

    public static string UniqueRemoteName(string name)
    {
        string extension = Path.GetExtension(name);
        string stem = Path.GetFileNameWithoutExtension(name);
        // Keep filenames within common filesystem limits, including multibyte characters.
        if (stem.Length > 60) stem = stem[..60];
        if (extension.Length > 15) extension = extension[..15];
        return $"{stem}_{Guid.NewGuid():N}{extension}";
    }

    internal static async Task<T> RetryRequestAsync<T>(Func<Task<T>> request, Action<string> onRetry, CancellationToken token)
    {
        int delaySeconds = 1;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return await request(); }
            catch (Exception ex) when (!token.IsCancellationRequested && IsTransient(ex))
            {
                string message = $"{ex.Message} · {delaySeconds} 秒后自动重试。";
                Log.Warn(message);
                onRetry(message);
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), token);
                delaySeconds = Math.Min(delaySeconds * 2, 30);
            }
        }
    }

    private static bool IsTransient(Exception ex) => ex is TimeoutException or HttpIOException || ex is HttpRequestException httpError &&
        (httpError.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)httpError.StatusCode >= 500);

    private static void ValidateSession(CloudDriveItem item, TransferSession session)
    {
        if (!Guid.TryParseExact(session.UploadId, "N", out _) || (!string.IsNullOrEmpty(item.UploadId) && item.UploadId != session.UploadId) ||
            session.Name != item.RemoteName || session.TotalSize != item.Size || session.PartSize is <= 0 or > MaxPartSize ||
            session.MaxParallelParts < 1 || session.Parts == null ||
            session.Parts.Any(p => p.Key < 1 || p.Key > session.Count || p.Value?.Length != 64 || !p.Value.All(Uri.IsHexDigit)) ||
            (session.Complete && (session.Parts.Count != session.Count || session.Sha256 != item.Fingerprint || string.IsNullOrEmpty(session.ShareUrl))))
            throw new InvalidDataException("服务器返回的上传会话或文件校验值不匹配。请确认客户端与服务端均已更新。");
    }

    private void ApplySession(CloudDriveItem item, TransferSession session, Action checkpoint, IProgress<TransferProgress>? progress)
    {
        ValidateSession(item, session);
        item.UploadId = session.UploadId;
        item.ConfirmedBytes = session.ConfirmedBytes;
        if (session.Complete)
        {
            var share = new Uri(baseUri, session.ShareUrl);
            if (share.Scheme != baseUri.Scheme || share.Authority != baseUri.Authority || !share.AbsolutePath.StartsWith("/transfer/share/", StringComparison.Ordinal))
                throw new InvalidDataException("服务器返回的分享地址无效。");
            item.ShareUrl = share.AbsoluteUri;
            item.ExpiresAt = session.ExpiresAt;
        }
        checkpoint();
        progress?.Report(new(item.ConfirmedBytes, item.ConfirmedBytes, item.Size));
    }

    private Task<TransferSession> GetSessionAsync(string id, CancellationToken token) =>
        RequestAsync<TransferSession>(HttpMethod.Get, "api/transfer/uploads/" + Uri.EscapeDataString(id), null, token);

    private async Task<T> RequestAsync<T>(HttpMethod method, string path, HttpContent? content, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        var uploadContent = content as ProgressContent;
        TimeSpan idleTimeout = uploadContent != null ? UploadInactivityTimeout :
            path.EndsWith("/complete", StringComparison.Ordinal) ? CompletionTimeout : RequestTimeout;
        timeout.CancelAfter(idleTimeout);
        if (uploadContent != null) uploadContent.OnActivity = () => timeout.CancelAfter(idleTimeout);
        using var request = new HttpRequestMessage(method, new Uri(baseUri, path)) { Content = content };
        request.Headers.Add("X-Transfer-Client", clientId);
        request.Headers.Accept.ParseAdd("application/json");
        try
        {
            using var response = await http.SendAsync(request, timeout.Token);
            return await ReadResponseAsync<T>(response, timeout.Token);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            string operation = uploadContent == null ? "等待云盘服务器响应" : "等待分块发送或服务器确认";
            throw new TimeoutException($"{operation}超时", ex);
        }
    }

    private static async Task<T> ReadResponseAsync<T>(HttpResponseMessage response, CancellationToken token)
    {
        if (!response.IsSuccessStatusCode)
        {
            string message = $"服务器返回 HTTP {(int)response.StatusCode}";
            try
            {
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                if (body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                    message += $"：{error.GetString()}";
            }
            catch (JsonException) { }
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) message = "服务器尚未开放免账号上传，请联系管理员启用匿名文件中转。";
            if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge) message = "文件或分块超过服务器限制，请分批上传。";
            throw new HttpRequestException(message, null, response.StatusCode);
        }
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, token) ?? throw new InvalidDataException("服务器返回了空的上传结果。");
    }

    private sealed class ProgressContent(byte[] buffer, int length, Action<long> progress) : HttpContent
    {
        public Action? OnActivity { get; set; }

        protected override bool TryComputeLength(out long size) { size = length; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => WriteAsync(stream, CancellationToken.None);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token) => WriteAsync(stream, token);
        private async Task WriteAsync(Stream stream, CancellationToken token)
        {
            for (int sent = 0; sent < length;)
            {
                int count = Math.Min(65536, length - sent);
                await stream.WriteAsync(buffer.AsMemory(sent, count), token);
                sent += count;
                OnActivity?.Invoke();
                progress(sent);
            }
        }
    }
}
