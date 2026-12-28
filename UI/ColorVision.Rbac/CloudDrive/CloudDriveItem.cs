using ColorVision.Common.MVVM;
using System.IO;
using System.Text.Json.Serialization;

namespace ColorVision.Rbac.CloudDrive;

internal sealed record UploadSourceVersion(long Length, long LastWriteTicks)
{
    public void Verify(long length, long lastWriteTicks)
    {
        if (Length != length || LastWriteTicks != lastWriteTicks)
            throw new IOException(DisplayText.Get("原图已变化，请移除旧的上传任务，重新预览后再上传。"));
    }
}

public sealed class CloudDriveItem : ViewModelBase
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SourcePath { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool IsFolder { get; set; }
    public string UploadPath { get; set; } = "";
    public string RemoteName { get; set; } = "";
    public long Size { get; set; }
    public long LastWriteTicks { get; set; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal UploadSourceVersion? PreviewVersion { get; set; }
    public string Fingerprint { get; set; } = "";
    public string UploadId { get; set; } = "";
    public long ConfirmedBytes { get; set; }
    public string ShareUrl { get; set; } = "";
    public DateTimeOffset? ExpiresAt { get; set; }
    public string Status { get; set; } = DisplayText.Get("已暂存");
    public string Error { get; set; } = "";

    internal long? SentBytes { get; set; }
    internal double? UploadBytesPerSecond { get; set; }
    internal TimeSpan? EstimatedRemaining { get; set; }
    internal string TransferNotice { get; set; } = "";

    [JsonIgnore] public double Progress
    {
        get
        {
            long displayedBytes = SentBytes ?? ConfirmedBytes;
            if (IsComplete || (Size > 0 && displayedBytes >= Size)) return 100;
            return Size > 0 ? Math.Min(99.9, 100d * displayedBytes / Size) : 0;
        }
    }

    [JsonIgnore] public bool HasUploadProgress => SentBytes.HasValue && !IsComplete;
    [JsonIgnore] public string ProgressText => $"{Progress:0.0}%";
    [JsonIgnore] public string ProgressSizeText => FormatSize(SentBytes ?? ConfirmedBytes);
    [JsonIgnore] public bool IsComplete => !string.IsNullOrEmpty(ShareUrl);
    [JsonIgnore] public bool IsFailed => !IsComplete && !string.IsNullOrEmpty(Error);
    [JsonIgnore] public bool CanShare => IsComplete && (!ExpiresAt.HasValue || ExpiresAt > DateTimeOffset.Now);
    [JsonIgnore] public string SizeText => IsFolder && Size == 0 ? "—" : FormatSize(Size);
    [JsonIgnore] public bool ShowProgress => !IsComplete && (HasUploadProgress || ConfirmedBytes > 0);
    [JsonIgnore] public string Detail
    {
        get
        {
            if (IsComplete)
                return ExpiresAt.HasValue ? $"分享有效至 {ExpiresAt.Value.LocalDateTime:yyyy-MM-dd HH:mm}" : "上传完成，可分享";
            if (SentBytes is long sent)
                return $"已发送 {FormatSize(sent)} / {SizeText} · 服务端已确认 {FormatSize(ConfirmedBytes)}";
            return ConfirmedBytes > 0 || !string.IsNullOrEmpty(UploadId) ? $"服务端已确认 {FormatSize(ConfirmedBytes)} / {SizeText}" : SizeText;
        }
    }
    [JsonIgnore] public string UploadMessage => string.IsNullOrEmpty(Error) ? TransferNotice : Error;
    [JsonIgnore] public bool HasUploadMessage => !string.IsNullOrEmpty(UploadMessage);
    [JsonIgnore] public string CurrentSpeedText => HasUploadMessage ? "" : UploadBytesPerSecond is double speed
        ? DisplayText.Format($"近期均速 {FormatSize((long)Math.Round(speed))}/s")
        : "正在测速…";
    [JsonIgnore] public string RemainingTimeText => HasUploadProgress && SentBytes < Size && !HasUploadMessage
        ? EstimatedRemaining is TimeSpan remaining ? $"预计剩余 {FormatRemainingTime(remaining)}" : "正在估算剩余时间…"
        : "";

    private static string FormatRemainingTime(TimeSpan remaining) => remaining switch
    {
        { TotalHours: >= 1 } => $"{(long)remaining.TotalHours} 小时 {remaining.Minutes} 分",
        { TotalMinutes: >= 1 } => $"{remaining.Minutes} 分 {remaining.Seconds} 秒",
        _ => $"{remaining.Seconds} 秒"
    };

    public void Refresh()
    {
        OnPropertyChanged(string.Empty);
    }

    internal void RefreshShareAvailability() => OnPropertyChanged(nameof(CanShare));

    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024d * 1024 * 1024):0.##} GB",
        >= 1024 * 1024 => $"{bytes / (1024d * 1024):0.##} MB",
        >= 1024 => $"{bytes / 1024d:0.##} KB",
        _ => $"{bytes} B"
    };
}

public sealed class CloudDriveState
{
    public int Version { get; set; } = 1;
    public string ClientId { get; set; } = Guid.NewGuid().ToString();
    public string ServiceUrl { get; set; } = "";
    public List<CloudDriveItem> Items { get; set; } = [];
}
