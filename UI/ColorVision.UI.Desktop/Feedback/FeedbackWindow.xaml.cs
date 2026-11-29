#pragma warning disable CA1852,CA1863
using ColorVision.Common.Utilities;
using ColorVision.Themes;
using ColorVision.Themes.Controls;
using ColorVision.UI.LogImp;
using ColorVision.UI.Marketplace;
using log4net;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Desktop.Feedback
{
    public class AttachmentItem
    {
        public string FilePath { get; set; } = string.Empty;
        internal int TruncatedAppLogCount { get; init; }
        public string FileName => Path.GetFileName(FilePath);
        public bool FileExists => File.Exists(FilePath);
        public string SizeText => FileExists ? FeedbackWindow.FormatFileSize(new FileInfo(FilePath).Length) : "—";
    }

    public readonly record struct FeedbackLogRangeOption(int Days, string DisplayName);

    /// <summary>
    /// Represents a selectable IFeedbackLogCollector shown in the diagnostic items list.
    /// </summary>
    public class CollectorItem : INotifyPropertyChanged
    {
        private static readonly int[] TimeRangeDays = [1, 3, 7, 14, 30];

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        public IFeedbackLogCollector Collector { get; }
        public string Name => Collector.Name;
        public string Description => Collector.Description ?? string.Empty;
        public Visibility TimeRangeVisibility => Collector is IFeedbackLogTimeRangeCollector
            ? Visibility.Visible
            : Visibility.Collapsed;
        public IReadOnlyList<FeedbackLogRangeOption> TimeRangeOptions { get; }
        public bool CanOpenLogDirectory => Collector is IFeedbackLogTimeRangeCollector collector
            && Directory.Exists(collector.LogDirectory);
        public int SelectedDays
        {
            get => Collector is IFeedbackLogTimeRangeCollector collector ? collector.RecentDays : 7;
            set
            {
                if (Collector is IFeedbackLogTimeRangeCollector collector && collector.RecentDays != value)
                {
                    collector.RecentDays = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool IsChecked { get => _isChecked; set { _isChecked = value; OnPropertyChanged(); } }
        private bool _isChecked;

        public CollectorItem(IFeedbackLogCollector collector)
        {
            Collector = collector;
            _isChecked = collector.IsSelectedByDefault;
            TimeRangeOptions = TimeRangeDays
                .Select(days => new FeedbackLogRangeOption(
                    days,
                    string.Format(Properties.Resources.FeedbackRecentDays, days)))
                .ToArray();
        }
    }

    internal readonly record struct FeedbackUploadProgress(long BytesSent, long? TotalBytes, bool IsComplete);

    /// <summary>
    /// HttpContent wrapper that reports upload progress via IProgress.
    /// </summary>
    internal class ProgressableStreamContent : HttpContent
    {
        private readonly HttpContent _innerContent;
        private readonly IProgress<FeedbackUploadProgress> _progress;

        public ProgressableStreamContent(HttpContent innerContent, IProgress<FeedbackUploadProgress> progress)
        {
            _innerContent = innerContent;
            foreach (var header in _innerContent.Headers)
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            _progress = progress;
        }

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context, CancellationToken cancellationToken)
        {
            long? totalLength = _innerContent.Headers.ContentLength;
            var progressStream = new ProgressWriteStream(stream, totalLength, _progress);
            await _innerContent.CopyToAsync(progressStream, cancellationToken);
            _progress.Report(new FeedbackUploadProgress(progressStream.BytesWritten, totalLength, IsComplete: true));
        }

        private sealed class ProgressWriteStream(Stream inner, long? totalLength, IProgress<FeedbackUploadProgress> progress) : Stream
        {
            private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(200);
            private long _lastReportTimestamp;

            public long BytesWritten { get; private set; }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override void Flush() => inner.Flush();
            public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

            public override void Write(byte[] buffer, int offset, int count)
            {
                inner.Write(buffer, offset, count);
                Report(count);
            }

            public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                await inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken);
                Report(count);
            }

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await inner.WriteAsync(buffer, cancellationToken);
                Report(buffer.Length);
            }

            private void Report(int count)
            {
                if (count == 0)
                    return;

                BytesWritten += count;
                long now = Stopwatch.GetTimestamp();
                if (BytesWritten != count && Stopwatch.GetElapsedTime(_lastReportTimestamp, now) < ReportInterval)
                    return;

                _lastReportTimestamp = now;
                progress.Report(new FeedbackUploadProgress(BytesWritten, totalLength, IsComplete: false));
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }

        protected override bool TryComputeLength(out long length)
        {
            var contentLength = _innerContent.Headers.ContentLength;
            length = contentLength ?? -1;
            return contentLength.HasValue;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _innerContent.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// FeedbackWindow — allows users to send feedback with log files, screenshots, and attachments.
    /// </summary>
    public partial class FeedbackWindow : Window
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(FeedbackWindow));

        private readonly ObservableCollection<AttachmentItem> _attachments = new();
        private readonly ObservableCollection<CollectorItem> _collectorItems = new();
        private readonly HashSet<string> _generatedDiagnosticPackages = new(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource? _uploadCancellation;
        private bool _placeholderActive = true;
        private DateTimeOffset? _diagnosticsCollectedAtUtc;

        public FeedbackWindow()
            : this(null, null)
        {
        }

        public FeedbackWindow(
            string? initialMessage,
            IEnumerable<string>? initialAttachmentPaths)
        {
            InitializeComponent();
            this.ApplyCaption();
            Closed += (_, _) => _uploadCancellation?.Cancel();
            ApplyInitialDraft(initialMessage, initialAttachmentPaths);
        }

        private void ApplyInitialDraft(
            string? initialMessage,
            IEnumerable<string>? initialAttachmentPaths)
        {
            var message = (initialMessage ?? string.Empty).Trim();
            if (message.Length > 0)
            {
                _placeholderActive = false;
                MessageTextBox.Text = message;
                MessageTextBox.SetResourceReference(Control.ForegroundProperty, "GlobalTextBrush");
            }

            foreach (var attachmentPath in initialAttachmentPaths ?? [])
            {
                if (_attachments.Count >= 16)
                    break;
                if (string.IsNullOrWhiteSpace(attachmentPath))
                    continue;

                string fullPath;
                try
                {
                    fullPath = Path.GetFullPath(attachmentPath);
                }
                catch
                {
                    continue;
                }

                if (!File.Exists(fullPath)
                    || _attachments.Any(
                        attachment => string.Equals(
                            attachment.FilePath,
                            fullPath,
                            StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                _attachments.Add(new AttachmentItem { FilePath = fullPath });
            }
        }

        private void Window_Initialized(object sender, EventArgs e)
        {
            AttachmentsList.ItemsSource = _attachments;
            DiagnosticsPanel.DataContext = _collectorItems;
            _attachments.CollectionChanged += (_, _) => UpdateDiagnosticSummary();

            // Discover all IFeedbackLogCollector implementations and show them in the list
            try
            {
                var collectors = AssemblyHandler.GetInstance().LoadImplementations<IFeedbackLogCollector>();
                collectors.Sort((a, b) => a.Order.CompareTo(b.Order));
                foreach (var collector in collectors)
                {
                    var item = new CollectorItem(collector);
                    item.PropertyChanged += (_, args) =>
                    {
                        if (args.PropertyName == nameof(CollectorItem.IsChecked))
                            UpdateDiagnosticSummary();
                    };
                    _collectorItems.Add(item);
                }
            }
            catch (Exception ex)
            {
                log.Debug($"Failed to discover collectors: {ex.Message}");
            }

            LogRangeComboBox.ItemsSource = new[] { 1, 3, 7, 14, 30 }
                .Select(days => new FeedbackLogRangeOption(days, string.Format(Properties.Resources.FeedbackRecentDays, days)))
                .ToArray();
            LogRangeComboBox.SelectedValue = 7;
            SetInputEnabled(true);
            UpdateDiagnosticSummary();
        }

        private void ConfigureDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            new FeedbackDiagnosticsWindow(_collectorItems) { Owner = this }.ShowDialog();
        }

        private void LogRange_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LogRangeComboBox.SelectedValue is int days)
            {
                foreach (CollectorItem item in _collectorItems)
                    item.SelectedDays = days;
            }
        }

        private void OpenLogFolders_Click(object sender, RoutedEventArgs e)
        {
            var menu = new ContextMenu { PlacementTarget = OpenLogFoldersButton };
            foreach (CollectorItem item in _collectorItems.Where(item => item.Collector is IFeedbackLogTimeRangeCollector))
            {
                var entry = new MenuItem { Header = item.Name, Tag = item, IsEnabled = item.CanOpenLogDirectory };
                entry.Click += OpenLogFolder_Click;
                menu.Items.Add(entry);
            }
            OpenLogFoldersButton.ContextMenu = menu;
            menu.IsOpen = true;
        }

        private void UpdateDiagnosticSummary()
        {
            DiagnosticsSummaryText.Text = string.Format(Properties.Resources.FeedbackDiagnosticsSummary, _collectorItems.Count(item => item.IsChecked), _collectorItems.Count);
            DiagnosticsHintText.Text = HasDiagnosticPackage()
                ? Properties.Resources.FeedbackPackageReadyHint
                : Properties.Resources.FeedbackDiagnosticsHint;
        }

        private void MessageTextBox_GotFocus(object sender, RoutedEventArgs e)
        {
            if (_placeholderActive)
            {
                _placeholderActive = false;
                MessageTextBox.Text = string.Empty;
                MessageTextBox.SetResourceReference(Control.ForegroundProperty, "GlobalTextBrush");
            }
        }

        private void MessageTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(MessageTextBox.Text))
            {
                _placeholderActive = true;
                MessageTextBox.Text = Properties.Resources.FeedbackPlaceholder;
                MessageTextBox.SetResourceReference(Control.ForegroundProperty, "SecondaryTextBrush");
            }
        }

        private void AddFile_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Multiselect = true,
                Title = Properties.Resources.AddFile,
                Filter = "All Files (*.*)|*.*"
            };

            if (dialog.ShowDialog() == true)
            {
                foreach (var file in dialog.FileNames)
                {
                    _attachments.Add(new AttachmentItem { FilePath = file });
                }
            }
        }

        private async void CaptureScreenshot_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // Minimize this window, capture screen, then restore
                this.WindowState = WindowState.Minimized;
                await Task.Delay(300);

                var screen = System.Windows.Forms.Screen.PrimaryScreen;
                if (screen == null) return;

                var bounds = screen.Bounds;
                using var bitmap = new System.Drawing.Bitmap(bounds.Width, bounds.Height);
                using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
                {
                    graphics.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);
                }

                string tempPath = Path.Combine(Path.GetTempPath(), $"ColorVision_Screenshot_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                bitmap.Save(tempPath, System.Drawing.Imaging.ImageFormat.Png);

                _attachments.Add(new AttachmentItem { FilePath = tempPath });
                StatusText.Text = Properties.Resources.ScreenshotCaptured;

                this.WindowState = WindowState.Normal;
            }
            catch (Exception ex)
            {
                this.WindowState = WindowState.Normal;
                log.Error($"Screenshot capture failed: {ex.Message}");
                StatusText.Text = string.Format(Properties.Resources.SendFailed, ex.Message);
            }
        }

        private async void PackLogs_Click(object sender, RoutedEventArgs e)
        {
            await AddLogPackageAttachmentAsync();
        }

        private async void ClearDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            MessageBoxResult confirmation = MessageBox.Show(
                this,
                Properties.Resources.ClearDiagnosticsConfirm,
                Properties.Resources.ClearDiagnosticsTitle,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirmation != MessageBoxResult.Yes)
                return;

            List<IFeedbackDiagnosticCleanupSource> sources = _collectorItems
                .Select(item => item.Collector)
                .OfType<IFeedbackDiagnosticCleanupSource>()
                .ToList();
            if (sources.Count == 0)
            {
                StatusText.Text = Properties.Resources.ClearDiagnosticsNone;
                return;
            }

            SetInputEnabled(false);
            StatusText.Text = Properties.Resources.ClearingDiagnostics;
            try
            {
                DateTime preserveFromUtc = DateTime.UtcNow;
                DiagnosticFileCleanupResult result = await Task.Run(() =>
                    DiagnosticFileCleanupService.Cleanup(sources, preserveFromUtc));
                StatusText.Text = result.DeletedFileCount == 0 && result.FailedFileCount == 0
                    ? Properties.Resources.ClearDiagnosticsNone
                    : string.Format(
                        Properties.Resources.ClearDiagnosticsCompleted,
                        result.DeletedFileCount,
                        FormatFileSize(result.ReleasedBytes),
                        result.FailedFileCount);
            }
            catch (Exception ex)
            {
                log.Error("Historical diagnostic cleanup failed.", ex);
                StatusText.Text = string.Format(Properties.Resources.SendFailed, ex.Message);
            }
            finally
            {
                SetInputEnabled(true);
            }
        }

        private async Task<bool> AddLogPackageAttachmentAsync(bool manageButtonState = true)
        {
            var selectedCollectors = _collectorItems.Where(c => c.IsChecked).Select(c => c.Collector).ToList();
            if (selectedCollectors.Count == 0)
            {
                StatusText.Text = Properties.Resources.NoLocalLog4Output;
                return false;
            }

            if (manageButtonState)
                SetInputEnabled(false);

            try
            {
                var progress = new Progress<string>(collectorName =>
                {
                    StatusText.Text = string.Format(Properties.Resources.CollectingLogs, collectorName);
                });

                var result = await Task.Run(() => CreateLogPackage(selectedCollectors, progress));

                if (result.TotalFiles == 0)
                {
                    StatusText.Text = Properties.Resources.NoLocalLog4Output;
                    TryDeleteFile(result.ZipPath);
                    return false;
                }

                var attachment = new AttachmentItem { FilePath = result.ZipPath, TruncatedAppLogCount = result.TruncatedAppLogCount };
                _generatedDiagnosticPackages.Add(result.ZipPath);
                _attachments.Add(attachment);
                _diagnosticsCollectedAtUtc = result.CollectedAtUtc;
                AttachmentsList.SelectedItem = attachment;
                AttachmentsList.ScrollIntoView(attachment);
                StatusText.Text = WithLogTailNotice(string.Format(Properties.Resources.LogsPackaged, Path.GetFileName(result.ZipPath)),
                    result.TruncatedAppLogCount);
                return true;
            }
            catch (Exception ex)
            {
                log.Error($"PackLogs failed: {ex.Message}");
                StatusText.Text = string.Format(Properties.Resources.SendFailed, ex.Message);
                return false;
            }
            finally
            {
                if (manageButtonState)
                    SetInputEnabled(true);
            }
        }

        internal static LogPackageResult CreateLogPackage(IReadOnlyList<IFeedbackLogCollector> collectors, IProgress<string> progress)
        {
            string zipPath = Path.Combine(Path.GetTempPath(), $"ColorVision_Diagnostics_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.zip");
            var collectedFiles = new List<string>();
            var usedEntryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int totalFiles = 0;
            int truncatedAppLogCount = 0;

            try
            {
                using var zipArchive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
                foreach (var collector in collectors)
                {
                    try
                    {
                        progress.Report(collector.Name);

                        foreach (var (entryPath, filePath) in collector.CollectFiles())
                        {
                            try
                            {
                                if (!File.Exists(filePath))
                                    continue;

                                collectedFiles.Add(filePath);
                                string safeEntryPath = NormalizeZipEntryPath(entryPath, Path.GetFileName(filePath));
                                safeEntryPath = EnsureUniqueEntryPath(safeEntryPath, usedEntryPaths);
                                CompressionLevel compression = string.Equals(Path.GetExtension(filePath), ".dmp", StringComparison.OrdinalIgnoreCase)
                                    ? CompressionLevel.SmallestSize : CompressionLevel.Optimal;
                                zipArchive.CreateEntryFromFile(filePath, safeEntryPath, compression);
                                totalFiles++;
                                if (collector is AppLogCollector && entryPath.StartsWith(AppLogCollector.TruncatedEntryPrefix, StringComparison.Ordinal))
                                    truncatedAppLogCount++;
                            }
                            catch (Exception ex)
                            {
                                log.Debug($"Could not add {entryPath} from {collector.Name}: {ex.Message}");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        log.Debug($"Collector '{collector.Name}' failed: {ex.Message}");
                    }
                }
            }
            catch
            {
                TryDeleteFile(zipPath);
                throw;
            }
            finally
            {
                CleanupCollectedFiles(collectedFiles);
            }
            return new LogPackageResult(zipPath, totalFiles, DateTimeOffset.UtcNow, truncatedAppLogCount);
        }

        private static string NormalizeZipEntryPath(string entryPath, string fallbackFileName)
        {
            string normalized = string.IsNullOrWhiteSpace(entryPath) || Path.IsPathRooted(entryPath)
                ? fallbackFileName
                : entryPath.Replace('\\', '/').Trim('/');

            var parts = normalized
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Where(part => part != "." && part != "..")
                .ToArray();

            return parts.Length == 0 ? fallbackFileName : string.Join("/", parts);
        }

        private static string EnsureUniqueEntryPath(string entryPath, HashSet<string> usedEntryPaths)
        {
            if (usedEntryPaths.Add(entryPath))
                return entryPath;

            string directory = Path.GetDirectoryName(entryPath)?.Replace('\\', '/') ?? string.Empty;
            string fileName = Path.GetFileNameWithoutExtension(entryPath);
            string extension = Path.GetExtension(entryPath);

            for (int index = 2; ; index++)
            {
                string candidateName = $"{fileName}_{index}{extension}";
                string candidate = string.IsNullOrEmpty(directory) ? candidateName : $"{directory}/{candidateName}";
                if (usedEntryPaths.Add(candidate))
                    return candidate;
            }
        }

        private static void CleanupCollectedFiles(IEnumerable<string> collectedFiles)
        {
            foreach (var filePath in collectedFiles)
            {
                if (IsUnderTempPath(filePath))
                    TryDeleteFile(filePath);
            }
        }

        private static bool IsUnderTempPath(string filePath)
        {
            try
            {
                string tempPath = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string fullPath = Path.GetFullPath(filePath);
                return fullPath.StartsWith(tempPath, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static void TryDeleteFile(string filePath)
        {
            try
            {
                if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
                    File.Delete(filePath);
            }
            catch
            {
            }
        }

        private void RemoveAttachment_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is AttachmentItem item)
            {
                _attachments.Remove(item);
            }
        }

        private async void Send_Click(object sender, RoutedEventArgs e)
        {
            string message = _placeholderActive ? string.Empty : MessageTextBox.Text.Trim();

            SetInputEnabled(false);

            if (!HasDiagnosticPackage() && _collectorItems.Any(c => c.IsChecked))
                await AddLogPackageAttachmentAsync(false);

            if (string.IsNullOrEmpty(message) && _attachments.Count == 0)
            {
                SetInputEnabled(true);
                MessageBox.Show(this, Properties.Resources.FeedbackEmptyWarning, Properties.Resources.SendFeedback, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            UploadProgressBar.Value = 0;
            UploadProgressBar.IsIndeterminate = false;
            UploadSizeText.Text = FormatUploadSize(0, null);
            UploadSpeedText.Text = string.Empty;
            UploadProgressPanel.Visibility = Visibility.Visible;
            StatusText.Text = Properties.Resources.Sending + "...";

            using var uploadCancellation = new CancellationTokenSource();
            _uploadCancellation = uploadCancellation;
            bool uploadCompleted = false;
            bool feedbackSubmitted = false;
            try
            {
                string baseUrl = MarketplaceConfig.ServiceBaseUrl;

                using var httpClient = new HttpClient { Timeout = TimeSpan.FromHours(4) };
                using var form = new MultipartFormDataContent();

                form.Add(new StringContent(message), "message");
                form.Add(new StringContent(Environment.UserName), "userName");
                form.Add(new StringContent(Environment.MachineName), "machineName");
                form.Add(new StringContent(typeof(FeedbackWindow).Assembly.GetName().Version?.ToString() ?? ""), "appVersion");
                form.Add(new StringContent($"{Environment.MachineName} / {Environment.OSVersion}"), "machineInfo");
                form.Add(new StringContent(FormatFeedbackTimestamp(DateTimeOffset.UtcNow)), "clientSubmittedAt");
                if (_diagnosticsCollectedAtUtc is DateTimeOffset collectedAt)
                    form.Add(new StringContent(FormatFeedbackTimestamp(collectedAt)), "diagnosticsCollectedAt");

                foreach (var attachment in _attachments)
                {
                    if (File.Exists(attachment.FilePath))
                    {
                        var fileContent = new StreamContent(File.OpenRead(attachment.FilePath));
                        form.Add(fileContent, "files", attachment.FileName);
                    }
                }

                long? totalBytes = form.Headers.ContentLength;
                UploadSizeText.Text = FormatUploadSize(0, totalBytes);
                var uploadWatch = Stopwatch.StartNew();
                var progress = new Progress<FeedbackUploadProgress>(transfer =>
                {
                    if (uploadCompleted || uploadCancellation.IsCancellationRequested)
                        return;

                    UploadSizeText.Text = FormatUploadSize(transfer.BytesSent, transfer.TotalBytes);
                    UploadProgressBar.IsIndeterminate = !transfer.IsComplete && transfer.TotalBytes is not > 0;
                    if (transfer.IsComplete)
                    {
                        UploadProgressBar.Value = 100;
                        UploadSpeedText.Text = string.Empty;
                        StatusText.Text = Properties.Resources.UploadWaitingForConfirmation;
                        return;
                    }

                    int percent = transfer.TotalBytes is > 0
                        ? (int)Math.Min(99, 100.0 * transfer.BytesSent / transfer.TotalBytes.Value)
                        : 0;
                    UploadProgressBar.Value = percent;
                    string status = Properties.Resources.Sending;

                    double elapsedSeconds = uploadWatch.Elapsed.TotalSeconds;
                    if (elapsedSeconds >= 1 && transfer.BytesSent > 0)
                    {
                        double bytesPerSecond = transfer.BytesSent / elapsedSeconds;
                        UploadSpeedText.Text = $"{FormatFileSize((long)bytesPerSecond)}/s";
                        if (transfer.TotalBytes is long total && total > transfer.BytesSent)
                        {
                            double seconds = (total - transfer.BytesSent) / bytesPerSecond;
                            if (elapsedSeconds >= 3 && seconds < TimeSpan.FromDays(1).TotalSeconds)
                            {
                                var remaining = TimeSpan.FromSeconds(Math.Ceiling(seconds));
                                string time = remaining.TotalHours >= 1
                                    ? remaining.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
                                    : remaining.ToString(@"m\:ss", CultureInfo.InvariantCulture);
                                status += " · " + string.Format(Properties.Resources.UploadEstimatedRemaining, time);
                            }
                        }
                    }
                    StatusText.Text = status;
                });

                using var progressContent = new ProgressableStreamContent(form, progress);
                using var response = await httpClient.PostAsync($"{baseUrl}/api/feedback", progressContent, uploadCancellation.Token);
                uploadCompleted = true;
                if (response.IsSuccessStatusCode)
                {
                    feedbackSubmitted = true;
                    UploadProgressBar.Value = 100;
                    string sentMessage = WithLogTailNotice(Properties.Resources.FeedbackSent,
                        _attachments.Where(attachment => attachment.FileExists).Sum(attachment => attachment.TruncatedAppLogCount));
                    StatusText.Text = sentMessage;
                    MessageBox1.Show(this, sentMessage, Properties.Resources.SendFeedback, MessageBoxButton.OK, MessageBoxImage.Information);
                    this.Close();
                }
                else
                {
                    string body = await response.Content.ReadAsStringAsync();
                    StatusText.Text = string.Format(Properties.Resources.SendFailed, response.StatusCode);
                    log.Error($"Feedback send failed: {response.StatusCode} {body}");
                }
            }
            catch (OperationCanceledException) when (uploadCancellation.IsCancellationRequested)
            {
                // Closing the window cancels the in-flight upload.
            }
            catch (Exception ex)
            {
                StatusText.Text = string.Format(Properties.Resources.SendFailed, ex.Message);
                log.Error($"Feedback send failed: {ex.Message}");
            }
            finally
            {
                uploadCompleted = true;
                UploadProgressBar.IsIndeterminate = false;
                UploadSpeedText.Text = string.Empty;
                _uploadCancellation = null;
                // Multipart content has disposed its file streams before this cleanup runs.
                if (feedbackSubmitted)
                {
                    CleanupCollectedFiles(_generatedDiagnosticPackages);
                    _generatedDiagnosticPackages.Clear();
                }
                SetInputEnabled(true);
            }
        }

        private static string FormatFeedbackTimestamp(DateTimeOffset value)
            => value.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture);

        private void OpenAttachmentFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: AttachmentItem item } && File.Exists(item.FilePath))
                PlatformHelper.OpenFolderAndSelectFile(item.FilePath);
        }

        private void OpenLogFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem { Tag: CollectorItem { Collector: IFeedbackLogTimeRangeCollector collector } }
                && Directory.Exists(collector.LogDirectory))
            {
                PlatformHelper.OpenFolder(collector.LogDirectory);
            }
        }

        private bool HasDiagnosticPackage()
        {
            return _attachments.Any(attachment =>
                attachment.FileName.StartsWith("ColorVision_Diagnostics_", StringComparison.OrdinalIgnoreCase)
                && attachment.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
        }

        private void SetInputEnabled(bool isEnabled)
        {
            SendButton.IsEnabled = isEnabled;
            PackLogsButton.IsEnabled = isEnabled;
            ClearDiagnosticsButton.IsEnabled = isEnabled && _collectorItems.Any(item => item.Collector is IFeedbackDiagnosticCleanupSource);
            AddFileButton.IsEnabled = isEnabled;
            AddScreenshotButton.IsEnabled = isEnabled;
            ConfigureDiagnosticsButton.IsEnabled = isEnabled;
            LogRangeComboBox.IsEnabled = isEnabled && _collectorItems.Any(item => item.Collector is IFeedbackLogTimeRangeCollector);
            OpenLogFoldersButton.IsEnabled = LogRangeComboBox.IsEnabled;
            AttachmentsList.IsEnabled = isEnabled;
        }

        private static string FormatUploadSize(long bytesSent, long? totalBytes) =>
            $"{FormatFileSize(bytesSent)} / {(totalBytes is long total ? FormatFileSize(total) : "—")}";

        internal static string FormatFileSize(long bytes)
        {
            string[] units = ["B", "KB", "MB", "GB"];
            double value = Math.Max(0, bytes);
            int unitIndex = 0;
            while (value >= 1024 && unitIndex < units.Length - 1)
            {
                value /= 1024;
                unitIndex++;
            }

            return unitIndex == 0 ? $"{value:F0} {units[unitIndex]}" : $"{value:F1} {units[unitIndex]}";
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            this.Close();
        }

        private static string WithLogTailNotice(string message, int count) => count == 0
            ? message : message + Environment.NewLine + string.Format(Properties.Resources.FeedbackAppLogTailNotice, count);

        internal readonly record struct LogPackageResult(string ZipPath, int TotalFiles, DateTimeOffset CollectedAtUtc, int TruncatedAppLogCount);
    }
}
