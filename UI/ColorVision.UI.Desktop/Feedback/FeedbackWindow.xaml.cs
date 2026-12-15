#pragma warning disable CA1852,CA1863
using ColorVision.Common.Utilities;
using ColorVision.Themes;
using ColorVision.Themes.Controls;
using ColorVision.UI.LogImp;
using ColorVision.Update;
using log4net;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Desktop.Feedback
{
    public class AttachmentItem
    {
        public string FilePath { get; set; } = string.Empty;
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
            get => Collector is IFeedbackLogTimeRangeCollector collector ? collector.RecentDays : FeedbackConfig.DefaultLogRangeDays;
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
            TimeRangeOptions = FeedbackConfig.LogRangeOptions
                .Select(days => new FeedbackLogRangeOption(
                    days,
                    string.Format(Properties.Resources.FeedbackRecentDays, days)))
                .ToArray();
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
        private FeedbackUploadDraft? _pending;
        private bool _closed;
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
            Closed += (_, _) =>
            {
                _closed = true;
                _uploadCancellation?.Cancel();
            };
            ApplyInitialDraft(initialMessage, initialAttachmentPaths);
            if (_placeholderActive && _attachments.Count == 0)
            {
                LoadPendingDrafts();
                MessageTextBox.TextChanged += (_, _) => UpdatePendingVisibility();
                _attachments.CollectionChanged += (_, _) => UpdatePendingVisibility();
            }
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
            int logRangeDays = ConfigService.Instance?.GetRequiredService<FeedbackConfig>().LogRangeDays
                ?? FeedbackConfig.DefaultLogRangeDays;

            // Discover all IFeedbackLogCollector implementations and show them in the list
            try
            {
                var collectors = AssemblyHandler.GetInstance().LoadImplementations<IFeedbackLogCollector>();
                collectors.Sort((a, b) => a.Order.CompareTo(b.Order));
                foreach (var collector in collectors)
                {
                    var item = new CollectorItem(collector) { SelectedDays = logRangeDays };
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

            LogRangeComboBox.ItemsSource = FeedbackConfig.LogRangeOptions
                .Select(days => new FeedbackLogRangeOption(days, string.Format(Properties.Resources.FeedbackRecentDays, days)))
                .ToArray();
            LogRangeComboBox.SelectedValue = logRangeDays;
            LogRangeComboBox.SelectionChanged += LogRange_SelectionChanged;
            SetInputEnabled(true);
            UpdateDiagnosticSummary();
        }

        private void ConfigureDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            new FeedbackDiagnosticsWindow(_collectorItems) { Owner = this }.ShowDialog();
        }

        private void LogRange_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LogRangeComboBox.SelectedValue is not int days)
                return;

            foreach (CollectorItem item in _collectorItems)
                item.SelectedDays = days;

            var configService = ConfigService.Instance;
            if (configService?.GetRequiredService<FeedbackConfig>() is FeedbackConfig config && config.LogRangeDays != days)
            {
                config.LogRangeDays = days;
                configService.Save<FeedbackConfig>();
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

                var attachment = new AttachmentItem { FilePath = result.ZipPath };
                _generatedDiagnosticPackages.Add(result.ZipPath);
                _attachments.Add(attachment);
                _diagnosticsCollectedAtUtc = result.CollectedAtUtc;
                AttachmentsList.SelectedItem = attachment;
                AttachmentsList.ScrollIntoView(attachment);
                StatusText.Text = string.Format(Properties.Resources.LogsPackaged, Path.GetFileName(result.ZipPath));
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
            return new LogPackageResult(zipPath, totalFiles, DateTimeOffset.UtcNow);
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

        private void LoadPendingDrafts()
        {
            try
            {
                var pending = FeedbackUploadStore.Default.Load();
                PendingDrafts.ItemsSource = pending;
                PendingDrafts.SelectedIndex = 0;
                UpdatePendingVisibility();
            }
            catch (Exception ex)
            {
                log.Warn("Could not load feedback drafts.", ex);
                StatusText.Text = Properties.Resources.FeedbackDraftReadFailed;
            }
        }

        private bool CanRestore => _pending == null && _attachments.Count == 0
            && (_placeholderActive || string.IsNullOrWhiteSpace(MessageTextBox.Text));

        private void UpdatePendingVisibility()
        {
            PendingPanel.Visibility = CanRestore && PendingDrafts.HasItems ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Restore_Click(object sender, RoutedEventArgs e)
        {
            if (!CanRestore || PendingDrafts.SelectedItem is not FeedbackUploadDraft draft)
                return;
            _pending = draft;
            PendingPanel.Visibility = Visibility.Collapsed;
            _placeholderActive = false;
            MessageTextBox.Text = draft.Fields["message"];
            MessageTextBox.SetResourceReference(Control.ForegroundProperty, "GlobalTextBrush");
            foreach (var file in draft.Files)
            {
                _attachments.Add(new AttachmentItem { FilePath = file.Path });
                if (file.Generated)
                    _generatedDiagnosticPackages.Add(file.Path);
            }
            _diagnosticsCollectedAtUtc = DateTimeOffset.TryParse(draft.Fields.GetValueOrDefault("diagnosticsCollectedAt"),
                out var collected) ? collected : null;
            StatusText.Text = Properties.Resources.FeedbackUploadPaused;
            SetInputEnabled(true);
        }

        private void Forget_Click(object sender, RoutedEventArgs e)
        {
            if (_pending == null || MessageBox.Show(this, Properties.Resources.FeedbackForgetConfirm,
                    Properties.Resources.SendFeedback, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            try
            {
                FeedbackUploadStore.Default.Remove(_pending);
                _pending = null;
                LoadPendingDrafts();
                UploadProgressPanel.Visibility = Visibility.Collapsed;
                StatusText.Text = string.Empty;
                SetInputEnabled(true);
            }
            catch (Exception ex)
            {
                StatusText.Text = ex.Message;
            }
        }

        private Dictionary<string, string> CreateFields(string message)
        {
            var fields = new Dictionary<string, string>
            {
                ["message"] = message,
                ["userName"] = Environment.UserName,
                ["machineName"] = Environment.MachineName,
                ["appVersion"] = typeof(FeedbackWindow).Assembly.GetName().Version?.ToString() ?? "",
                ["machineInfo"] = $"{Environment.MachineName} / {Environment.OSVersion}",
                ["clientSubmittedAt"] = FormatFeedbackTimestamp(DateTimeOffset.UtcNow)
            };
            if (_diagnosticsCollectedAtUtc is DateTimeOffset collected)
                fields["diagnosticsCollectedAt"] = FormatFeedbackTimestamp(collected);
            return fields;
        }

        private void ShowProgress(FeedbackUploadProgress transfer)
        {
            UploadSizeText.Text = string.Format(Properties.Resources.FeedbackConfirmed,
                FormatUploadSize(transfer.Confirmed, transfer.Total));
            UploadProgressBar.IsIndeterminate = false;
            UploadProgressBar.Value = transfer.Percent;
            UploadSpeedText.Text = string.Empty;
            if (transfer.Retry > 0)
            {
                StatusText.Text = string.Format(Properties.Resources.FeedbackRetrying, transfer.Retry);
                return;
            }
            if (transfer.Confirmed == transfer.Total)
            {
                StatusText.Text = Properties.Resources.FeedbackSaving;
                return;
            }
            string status = Properties.Resources.Sending;
            if (transfer.BytesPerSecond > 0)
            {
                UploadSpeedText.Text = $"{FormatFileSize((long)transfer.BytesPerSecond)}/s";
                double seconds = Math.Ceiling((transfer.Total - transfer.Confirmed) / transfer.BytesPerSecond);
                if (seconds < TimeSpan.FromDays(1).TotalSeconds)
                {
                    var remaining = TimeSpan.FromSeconds(seconds);
                    string time = remaining.ToString(remaining.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture);
                    status += " · " + string.Format(Properties.Resources.UploadEstimatedRemaining, time);
                }
            }
            StatusText.Text = status;
        }

        private async void Send_Click(object sender, RoutedEventArgs e)
        {
            string message = _placeholderActive ? string.Empty : MessageTextBox.Text.Trim();
            SetInputEnabled(false);
            if (_pending == null && !HasDiagnosticPackage() && _collectorItems.Any(c => c.IsChecked))
                await AddLogPackageAttachmentAsync(false);
            if (_closed)
                return;
            if ((string.IsNullOrEmpty(message) && _attachments.Count == 0) || _attachments.Count > 10)
            {
                SetInputEnabled(true);
                MessageBox.Show(this, _attachments.Count > 10 ? Properties.Resources.FeedbackTooManyFiles : Properties.Resources.FeedbackEmptyWarning,
                    Properties.Resources.SendFeedback, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            using var cancellation = new CancellationTokenSource();
            _uploadCancellation = cancellation;
            var token = cancellation.Token;
            string[] paths = _attachments.Select(file => file.FilePath).ToArray();
            var fields = _pending?.Fields ?? CreateFields(message);
            UploadProgressBar.Value = 0;
            UploadProgressBar.IsIndeterminate = true;
            UploadSizeText.Text = string.Empty;
            UploadSpeedText.Text = string.Empty;
            UploadProgressPanel.Visibility = Visibility.Visible;
            StatusText.Text = paths.Length == 0 ? Properties.Resources.Sending : Properties.Resources.FeedbackPreparing;
            try
            {
                Uri endpoint = UpdateHistoryDeviceIdentity.OfficialFeedbackEndpoint;
                string? deviceId = await FeedbackUploadDeviceIdentity.TryGetAsync(endpoint, token);
                bool legacy = paths.Length == 0;
                if (!legacy)
                {
                    using var sources = new FeedbackUploadSources();
                    bool resuming = _pending != null;
                    var draft = await Task.Run(() => sources.OpenAsync(fields, paths, _generatedDiagnosticPackages, _pending, token), token);
                    token.ThrowIfCancellationRequested();
                    if (!resuming)
                        FeedbackUploadStore.Default.Save(draft);
                    _pending = draft;
                    PendingPanel.Visibility = Visibility.Collapsed;
                    CancelButton.Content = Properties.Resources.FeedbackPause;
                    StatusText.Text = Properties.Resources.Sending;
                    var progress = new Progress<FeedbackUploadProgress>(transfer =>
                    {
                        if (_uploadCancellation == cancellation && !token.IsCancellationRequested && _pending != null)
                            ShowProgress(transfer);
                    });
                    using var http = FeedbackUploadClient.CreateClient();
                    var client = new FeedbackUploadClient(http, endpoint, store: FeedbackUploadStore.Default);
                    string? id = await client.UploadAsync(draft, sources, deviceId, resuming, progress, token);
                    legacy = id == null;
                    if (legacy)
                    {
                        FeedbackUploadStore.Default.Remove(draft);
                        _pending = null;
                        CancelButton.Content = Properties.Resources.Cancel;
                        StatusText.Text = Properties.Resources.FeedbackLegacy;
                    }
                }
                if (legacy)
                    await FeedbackUploadClient.SendLegacyAsync(endpoint, fields, paths, deviceId, token);

                _uploadCancellation = null;
                if (_pending != null)
                {
                    ShowProgress(new(_pending.Total, _pending.Total));
                    try { FeedbackUploadStore.Default.Remove(_pending); }
                    catch (Exception ex) { log.Warn("Could not remove completed feedback draft.", ex); }
                    _pending = null;
                }
                CleanupCollectedFiles(_generatedDiagnosticPackages);
                _generatedDiagnosticPackages.Clear();
                if (_closed)
                    return;
                UploadProgressBar.IsIndeterminate = false;
                UploadProgressBar.Value = 100;
                StatusText.Text = Properties.Resources.FeedbackSent;
                MessageBox1.Show(this, Properties.Resources.FeedbackSent, Properties.Resources.SendFeedback, MessageBoxButton.OK, MessageBoxImage.Information);
                Close();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                StatusText.Text = Properties.Resources.FeedbackUploadPaused;
            }
            catch (Exception ex)
            {
                StatusText.Text = string.Format(Properties.Resources.SendFailed, ex.Message);
                log.Error($"Feedback send failed: {ex.Message}");
            }
            finally
            {
                _uploadCancellation = null;
                UploadProgressBar.IsIndeterminate = false;
                UploadSpeedText.Text = string.Empty;
                CancelButton.Content = Properties.Resources.Cancel;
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
            SendButton.Content = _pending == null ? Properties.Resources.SendFeedback : Properties.Resources.FeedbackResume;
            ForgetButton.Visibility = isEnabled && _pending != null ? Visibility.Visible : Visibility.Collapsed;
            PendingPanel.IsEnabled = isEnabled;
            isEnabled &= _pending == null;
            MessageTextBox.IsReadOnly = !isEnabled;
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
            if (_pending != null && _uploadCancellation != null)
                _uploadCancellation.Cancel();
            else
                Close();
        }

        internal readonly record struct LogPackageResult(string ZipPath, int TotalFiles, DateTimeOffset CollectedAtUtc);
    }
}
