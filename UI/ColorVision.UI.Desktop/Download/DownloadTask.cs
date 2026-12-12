using ColorVision.Common.MVVM;

namespace ColorVision.UI.Desktop.Download
{
    public class DownloadTask : ViewModelBase
    {
        internal DownloadTaskState Runtime { get; } = new();
        internal string? DownloadDirectory { get; set; }
        internal string? WorkingPath { get; set; }
        internal string? ContentSha256 { get; set; }
        public bool CompletedNetworkTransfer { get; internal set; }
        public string? ExpectedSha256 { get; set; }

        public int Id { get => _Id; set { if (_Id == value) return; _Id = value; OnPropertyChanged(); } }
        private int _Id;

        public string Url { get => _Url; set { if (_Url == value) return; _Url = value; OnPropertyChanged(); } }
        private string _Url = string.Empty;

        public string FileName { get => _FileName; set { if (_FileName == value) return; _FileName = value; OnPropertyChanged(); OnPropertyChanged(nameof(FileIconSource)); OnPropertyChanged(nameof(FileExtension)); } }
        private string _FileName = string.Empty;
        public string FileExtension => System.IO.Path.GetExtension(FileName).ToLowerInvariant();

        public System.Windows.Media.ImageSource? FileIconSource
        {
            get
            {
                try
                {
                    if (!string.IsNullOrEmpty(_FileName))
                    {
                        string ext = System.IO.Path.GetExtension(_FileName);
                        if (!string.IsNullOrEmpty(ext))
                            return ColorVision.Common.NativeMethods.FileIcon.GetFileIconImageSource("file" + ext);
                    }
                }
                catch (Exception ex)
                {
                    log4net.LogManager.GetLogger(nameof(DownloadTask)).Debug($"Failed to get file icon for {_FileName}: {ex.Message}");
                }
                return null;
            }
        }

        public string SavePath { get => _SavePath; set { if (_SavePath == value) return; _SavePath = value; OnPropertyChanged(); } }
        private string _SavePath = string.Empty;

        public DownloadStatus Status { get => _Status; set { if (_Status == value) return; _Status = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusText)); OnPropertyChanged(nameof(IsDownloading)); OnPropertyChanged(nameof(IsActiveDownloading)); OnPropertyChanged(nameof(IsCompleted)); OnPropertyChanged(nameof(IsPaused)); OnPropertyChanged(nameof(IsRetryable)); OnPropertyChanged(nameof(IsFinished)); OnPropertyChanged(nameof(FileSizeDisplayText)); } }
        private DownloadStatus _Status;

        public bool IsDownloading => Status == DownloadStatus.Downloading || Status == DownloadStatus.Waiting;
        public bool IsActiveDownloading => Status == DownloadStatus.Downloading;
        public bool IsCompleted => Status == DownloadStatus.Completed;
        public bool IsFinished => Status == DownloadStatus.Completed || Status == DownloadStatus.FileDeleted;
        public bool IsPaused => Status == DownloadStatus.Paused;
        public bool IsRetryable => Status == DownloadStatus.Failed || Status == DownloadStatus.FileDeleted;

        public string StatusText
        {
            get
            {
                string text = Status switch
                {
                    DownloadStatus.Waiting => Properties.Resources.Waiting,
                    DownloadStatus.Downloading => Properties.Resources.Downloading,
                    DownloadStatus.Completed => Properties.Resources.Completed,
                    DownloadStatus.Failed => Properties.Resources.Failed,
                    DownloadStatus.Paused => Properties.Resources.Paused,
                    DownloadStatus.FileDeleted => Properties.Resources.FileDeleted,
                    _ => Status.ToString()
                };
                return Status == DownloadStatus.Failed && !string.IsNullOrWhiteSpace(ErrorMessage) ? $"{text}: {ErrorMessage}" : text;
            }
        }

        public int ProgressValue { get => _ProgressValue; set { if (_ProgressValue == value) return; _ProgressValue = value; OnPropertyChanged(); } }
        private int _ProgressValue;

        public long TotalBytes { get => _TotalBytes; set { if (_TotalBytes == value) return; _TotalBytes = value; OnPropertyChanged(); OnPropertyChanged(nameof(FileSizeDisplayText)); OnPropertyChanged(nameof(TotalSizeText)); } }
        private long _TotalBytes;
        public string TotalSizeText => TotalBytes > 0 ? FormatBytes(TotalBytes) : "—";

        public long DownloadedBytes { get => _DownloadedBytes; set { if (_DownloadedBytes == value) return; _DownloadedBytes = value; OnPropertyChanged(); OnPropertyChanged(nameof(FileSizeDisplayText)); OnPropertyChanged(nameof(DownloadedSizeText)); } }
        private long _DownloadedBytes;
        public string DownloadedSizeText => FormatBytes(DownloadedBytes);

        public string SpeedText { get => _SpeedText; set { if (_SpeedText == value) return; _SpeedText = value; OnPropertyChanged(); } }
        private string _SpeedText = string.Empty;

        public string? ErrorMessage { get => _ErrorMessage; set { if (_ErrorMessage == value) return; _ErrorMessage = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusText)); } }
        private string? _ErrorMessage;

        public DateTime CreateTime { get => _CreateTime; set { if (_CreateTime == value) return; _CreateTime = value; OnPropertyChanged(); } }
        private DateTime _CreateTime = DateTime.Now;

        internal bool HasLocalFiles => new[] { SavePath, SavePath + ".aria2", WorkingPath, WorkingPath == null ? null : WorkingPath + ".aria2" }
            .Any(path => path != null && System.IO.File.Exists(path));

        public string FileSizeDisplayText
        {
            get
            {
                if (Status == DownloadStatus.Completed || Status == DownloadStatus.FileDeleted)
                    return FormatBytes(TotalBytes);
                if (IsDownloading && TotalBytes > 0)
                    return $"{FormatBytes(DownloadedBytes)} / {FormatBytes(TotalBytes)}";
                if (TotalBytes > 0)
                    return FormatBytes(TotalBytes);
                return string.Empty;
            }
        }

        /// <summary>
        /// The aria2c GID for this download (used with JSON-RPC)
        /// </summary>
        public string? Gid { get; set; }

        /// <summary>
        /// Per-task completion callback. When set, the global ShowCompletedNotification is skipped for this task.
        /// </summary>
        public Action<DownloadTask>? OnCompletedCallback { get; set; }

        /// <summary>
        /// HTTP authorization (user:password) for authenticated downloads. Persisted for resume/retry.
        /// </summary>
        public string? Authorization { get; set; }

        /// <summary>
        /// Local source file reused for this task. Used to support copy retry/cancel.
        /// </summary>
        public string? LocalReuseSourcePath { get; set; }

        public static string FormatBytes(long bytes)
        {
            if (bytes <= 0) return "0 B";
            string[] sizes = { "B", "KB", "MB", "GB", "TB" };
            int order = 0;
            double size = bytes;
            while (size >= 1024 && order < sizes.Length - 1)
            {
                order++;
                size /= 1024;
            }
            return $"{size:F2} {sizes[order]}";
        }

        public static string FormatSpeed(long bytesPerSecond)
        {
            if (bytesPerSecond <= 0) return "0 B/s";
            if (bytesPerSecond < 1024) return $"{bytesPerSecond} B/s";
            if (bytesPerSecond < 1024 * 1024) return $"{bytesPerSecond / 1024.0:F1} KB/s";
            if (bytesPerSecond < 1024L * 1024 * 1024) return $"{bytesPerSecond / 1024.0 / 1024.0:F2} MB/s";
            return $"{bytesPerSecond / 1024.0 / 1024.0 / 1024.0:F2} GB/s";
        }
    }
}
