using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ColorVision.UI.Desktop.Feedback;

internal sealed record FeedbackUploadFile(string Path, long Size, string Sha256, bool Generated);

internal sealed record FeedbackUploadDraft(string Key, Dictionary<string, string> Fields, FeedbackUploadFile[] Files)
{
    public bool CompletionStarted { get; set; }

    [JsonIgnore]
    public long Total => Files.Sum(file => file.Size);

    [JsonIgnore]
    public string Label => $"{DateTimeOffset.Parse(Fields["clientSubmittedAt"]).LocalDateTime:g}  ·  {System.IO.Path.GetFileName(Files[0].Path)}";

    internal byte[] Manifest()
    {
        var manifest = Fields.ToDictionary(pair => pair.Key, pair => (object)pair.Value);
        manifest["files"] = Files.Select(f => new { name = Path.GetFileName(f.Path), size = f.Size, sha256 = f.Sha256 });
        return JsonSerializer.SerializeToUtf8Bytes(manifest);
    }
}

// Keep read handles open from fingerprint verification through the final receipt.
internal sealed class FeedbackUploadSources : IDisposable
{
    private readonly List<FileStream> _streams = [];
    public FileStream this[int index] => _streams[index];

    public async Task<FeedbackUploadDraft> OpenAsync(Dictionary<string, string> fields, string[] paths,
        IReadOnlySet<string> generated, FeedbackUploadDraft? previous, CancellationToken token)
    {
        var files = new List<FeedbackUploadFile>();
        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
            _streams.Add(stream);
            string hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
            files.Add(new FeedbackUploadFile(path, stream.Length, hash, generated.Contains(path)));
        }
        if (previous != null)
        {
            if (!previous.Files.SequenceEqual(files))
                throw new InvalidDataException(Properties.Resources.FeedbackFileChanged);
            return previous;
        }
        return new FeedbackUploadDraft(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), fields, [.. files]);
    }

    public void Dispose()
    {
        foreach (var stream in _streams)
            stream.Dispose();
    }
}

// The offset lives on the server. Only the immutable submission needs to survive a client restart.
internal sealed class FeedbackUploadStore(string directory)
{
    public static FeedbackUploadStore Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ColorVision", "FeedbackUploads"));

    private string FileName(FeedbackUploadDraft draft) =>
        Path.Combine(directory, Convert.ToHexStringLower(SHA256.HashData(Convert.FromHexString(draft.Key))) + ".dat");

    public void Save(FeedbackUploadDraft draft)
    {
        Directory.CreateDirectory(directory);
        string target = FileName(draft);
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            byte[] bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(draft), null, DataProtectionScope.CurrentUser);
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(true);
            }
            File.Move(temp, target, true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    public List<FeedbackUploadDraft> Load()
    {
        var drafts = new List<FeedbackUploadDraft>();
        if (!Directory.Exists(directory))
            return drafts;
        foreach (string path in Directory.EnumerateFiles(directory, "*.dat"))
        {
            try
            {
                byte[] json = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
                if (JsonSerializer.Deserialize<FeedbackUploadDraft>(json) is { Files.Length: > 0 } draft
                    && FileName(draft) == path && draft.Fields.ContainsKey("message")
                    && DateTimeOffset.TryParse(draft.Fields.GetValueOrDefault("clientSubmittedAt"), out _))
                    drafts.Add(draft);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException
                                       or JsonException or FormatException)
            {
                log4net.LogManager.GetLogger(typeof(FeedbackUploadStore)).Warn("Could not open a saved feedback upload.", ex);
            }
        }
        return [.. drafts.OrderByDescending(d => d.Fields["clientSubmittedAt"])];
    }

    public void Remove(FeedbackUploadDraft draft) => File.Delete(FileName(draft));
}
