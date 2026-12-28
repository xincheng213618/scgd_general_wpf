#pragma warning disable CA1852,CA1863
using ColorVision.Common.Utilities;
using ColorVision.Themes;
using ColorVision.UI.LogImp;
using ColorVision.Update;
using log4net;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Desktop.Feedback
{
    public class AttachmentItem
    {
        public string FilePath { get; set; } = string.Empty;
        internal DateTimeOffset? CollectedAtUtc { get; init; }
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
        }
    }

    /// <summary>
    /// FeedbackWindow — allows users to send feedback with log files, screenshots, and attachments.
    /// </summary>
    public partial class FeedbackWindow : Window
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(FeedbackWindow));
        private const int MaxAttachments = 10;
        private const int MaxMessageLength = 4000;

        private readonly ObservableCollection<AttachmentItem> _attachments = new();
        private readonly ObservableCollection<CollectorItem> _collectorItems = new();
        private readonly HashSet<string> _generatedDiagnosticPackages = new(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource? _uploadCancellation;
        private FeedbackUploadDraft? _pending;
        private bool _closed;
        private FeedbackPackage? _package;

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
            Activated += (_, _) =>
            {
                if (_uploadCancellation == null)
                    RefreshRelay();
            };
            Closed += (_, _) =>
            {
                _closed = true;
                _uploadCancellation?.Cancel();
            };
            MessageTextBox.TextChanged += (_, _) => UpdateMessageCount();
            ApplyInitialDraft(initialMessage, initialAttachmentPaths);
            UpdateMessageCount();
            if (CanRestore)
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
            MessageTextBox.Text = initialMessage?.Trim() ?? string.Empty;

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
        }

        private void ConfigureDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            var previous = _collectorItems.Where(item => item.IsChecked).ToArray();
            new FeedbackDiagnosticsWindow(_collectorItems) { Owner = this }.ShowDialog();
            if (!previous.SequenceEqual(_collectorItems.Where(item => item.IsChecked)))
                InvalidatePackage();
            UpdateDiagnosticSummary();
        }

        private void LogRange_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LogRangeComboBox.SelectedValue is not int days)
                return;

            foreach (CollectorItem item in _collectorItems)
                item.SelectedDays = days;
            if (_collectorItems.Any(item => item.IsChecked && item.Collector is IFeedbackLogTimeRangeCollector))
                InvalidatePackage();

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
            int selected = _collectorItems.Count(item => item.IsChecked);
            bool suppliedPackage = _package == null && HasDiagnosticPackage();
            bool needsSlot = NeedsPackage && _attachments.Count >= MaxAttachments;
            DiagnosticsSummaryText.Text = _pending == null
                ? string.Format(Properties.Resources.FeedbackDiagnosticsSummary, selected, _collectorItems.Count)
                : string.Empty;
            if (_pending != null)
                DiagnosticsHintText.Text = Properties.Resources.FeedbackResumeHint;
            else if (_package != null)
                DiagnosticsHintText.Text = FeedbackPackageWindow.Summary(_package);
            else if (suppliedPackage)
                DiagnosticsHintText.Text = Properties.Resources.FeedbackPackageReadyHint;
            else if (needsSlot)
                DiagnosticsHintText.Text = Properties.Resources.FeedbackReservePackageSlot;
            else
                DiagnosticsHintText.Text = selected == 0 ? Properties.Resources.FeedbackNoDiagnostics : Properties.Resources.FeedbackDiagnosticsHint;
            DiagnosticsWarningIcon.Visibility = needsSlot || _package is { RequiresReview: true } or { WarningCount: > 0 }
                ? Visibility.Visible : Visibility.Collapsed;
            ReviewPackageButton.Visibility = _package == null ? Visibility.Collapsed : Visibility.Visible;
            PackLogsButton.Content = _package == null ? Properties.Resources.PackLogs : Properties.Resources.FeedbackRepack;
            PackLogsButton.IsEnabled = ConfigureDiagnosticsButton.IsEnabled && selected > 0;
            ReviewBeforeSendCheckBox.Visibility = _pending == null && selected > 0 && !suppliedPackage
                ? Visibility.Visible : Visibility.Collapsed;
            AttachmentCountText.Text = $"{_attachments.Count} / {MaxAttachments}";
        }

        private void InvalidatePackage()
        {
            if (_package == null)
                return;
            // Only detach the package created in this window. Manually supplied ZIP files remain user's attachments.
            var oldAttachment = _attachments.FirstOrDefault(attachment => attachment.FilePath == _package.ZipPath);
            _package = null;
            if (oldAttachment != null)
                _attachments.Remove(oldAttachment);
            StatusText.Text = Properties.Resources.FeedbackReviewChanged;
            UpdateDiagnosticSummary();
        }

        private void ReviewPackage_Click(object sender, RoutedEventArgs e)
        {
            if (_package != null)
                new FeedbackPackageWindow(_package, confirmSend: false) { Owner = this }.ShowDialog();
        }

        private void UpdateMessageCount()
        {
            // The server counts Unicode code points, including line endings, after we trim the submitted text.
            int count = MessageTextBox.Text.Trim().EnumerateRunes().Count();
            MessageCountText.Text = $"{count} / {MaxMessageLength}";
            MessageCountText.SetResourceReference(TextBlock.ForegroundProperty, count > MaxMessageLength ? "DangerBrush" : "SecondaryTextBrush");
        }

        private void AddFile_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Multiselect = true,
                Title = Properties.Resources.AddFile,
                Filter = "All Files (*.*)|*.*"
            };

            if (dialog.ShowDialog(this) == true)
            {
                string[] additions = dialog.FileNames.Except(_attachments.Select(file => file.FilePath), StringComparer.OrdinalIgnoreCase).ToArray();
                if (_attachments.Count + additions.Length > MaxAttachments)
                {
                    StatusText.Text = Properties.Resources.FeedbackTooManyFiles;
                    return;
                }
                foreach (var file in additions)
                    _attachments.Add(new AttachmentItem { FilePath = file });
                StatusText.Text = string.Empty;
            }
        }

        private async void CaptureScreenshot_Click(object sender, RoutedEventArgs e)
        {
            if (_attachments.Count >= MaxAttachments)
            {
                StatusText.Text = Properties.Resources.FeedbackTooManyFiles;
                return;
            }
            var previous = WindowState;
            SetInputEnabled(false);
            try
            {
                // Minimize this window, capture screen, then restore
                this.WindowState = WindowState.Minimized;
                await Task.Delay(300);

                var screen = System.Windows.Forms.Screen.PrimaryScreen;
                if (screen == null || _closed) return;

                var bounds = screen.Bounds;
                using var bitmap = new System.Drawing.Bitmap(bounds.Width, bounds.Height);
                using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
                {
                    graphics.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);
                }

                string tempPath = Path.Combine(Path.GetTempPath(), $"ColorVision_Screenshot_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.png");
                bitmap.Save(tempPath, System.Drawing.Imaging.ImageFormat.Png);

                _attachments.Add(new AttachmentItem { FilePath = tempPath });
                StatusText.Text = Properties.Resources.ScreenshotCaptured;
            }
            catch (Exception ex)
            {
                log.Error($"Screenshot capture failed: {ex.Message}");
                StatusText.Text = string.Format(Properties.Resources.SendFailed, ex.Message);
            }
            finally
            {
                if (!_closed)
                {
                    WindowState = previous;
                    SetInputEnabled(true);
                }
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
                StatusText.Text = Properties.Resources.FeedbackNoDiagnostics;
                return false;
            }
            if (_attachments.Count - (_package?.ZipPath != null ? 1 : 0) >= MaxAttachments)
            {
                StatusText.Text = Properties.Resources.FeedbackReservePackageSlot;
                return false;
            }

            if (manageButtonState)
                SetInputEnabled(false);

            try
            {
                InvalidatePackage();
                var progress = new Progress<string>(collectorName =>
                {
                    StatusText.Text = string.Format(Properties.Resources.CollectingLogs, collectorName);
                });

                _package = await Task.Run(() => FeedbackPackage.Create(selectedCollectors, progress));
                if (_closed)
                    return false;
                if (_package.ZipPath is not string zipPath)
                {
                    UpdateDiagnosticSummary();
                    StatusText.Text = Properties.Resources.FeedbackPackageEmpty;
                    return true;
                }

                var attachment = new AttachmentItem { FilePath = zipPath, CollectedAtUtc = _package.CollectedAtUtc };
                _generatedDiagnosticPackages.Add(zipPath);
                _attachments.Add(attachment);
                AttachmentsList.SelectedItem = attachment;
                AttachmentsList.ScrollIntoView(attachment);
                StatusText.Text = string.Format(Properties.Resources.FeedbackPackedAt, _package.CollectedAtUtc.LocalDateTime, attachment.SizeText);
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

        private void RemoveAttachment_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is AttachmentItem item)
            {
                if (_package?.ZipPath == item.FilePath)
                    _package = null;
                _attachments.Remove(item);
                StatusText.Text = string.Empty;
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

        private bool CanRestore => _pending == null && _attachments.Count == 0 && string.IsNullOrWhiteSpace(MessageTextBox.Text);

        private void UpdatePendingVisibility()
        {
            PendingPanel.Visibility = CanRestore && PendingDrafts.HasItems ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Restore_Click(object sender, RoutedEventArgs e)
        {
            if (!CanRestore || PendingDrafts.SelectedItem is not FeedbackUploadDraft draft)
                return;
            _pending = draft;
            _package = null;
            PendingPanel.Visibility = Visibility.Collapsed;
            MessageTextBox.Text = draft.Fields["message"];
            DateTimeOffset? collected = DateTimeOffset.TryParse(draft.Fields.GetValueOrDefault("diagnosticsCollectedAt"),
                out var timestamp) ? timestamp : null;
            foreach (var file in draft.Files)
            {
                _attachments.Add(new AttachmentItem { FilePath = file.Path, CollectedAtUtc = file.Generated ? collected : null });
                if (file.Generated)
                    _generatedDiagnosticPackages.Add(file.Path);
            }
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
                ["appVersion"] = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? string.Empty,
                ["machineInfo"] = $"{Environment.MachineName} / {Environment.OSVersion}",
                ["clientSubmittedAt"] = FormatFeedbackTimestamp(DateTimeOffset.UtcNow)
            };
            if (_attachments.Max(item => item.CollectedAtUtc) is DateTimeOffset collected)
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

        private IPEndPoint? RefreshRelay()
        {
            var relay = ConfigService.Instance?.GetRequiredService<UpdateNetworkConfig>().GetFeedbackRelay();
            RelayText.Visibility = relay == null ? Visibility.Collapsed : Visibility.Visible;
            RelayText.Text = relay == null ? string.Empty : string.Format(Properties.Resources.FeedbackViaRelay, relay);
            return relay;
        }

        private async void Send_Click(object sender, RoutedEventArgs e)
        {
            string message = MessageTextBox.Text.Trim();
            if (_attachments.Count > MaxAttachments)
            {
                StatusText.Text = Properties.Resources.FeedbackTooManyFiles;
                return;
            }
            if (_pending == null && message.EnumerateRunes().Count() > MaxMessageLength)
            {
                StatusText.Text = string.Format(Properties.Resources.FeedbackMessageTooLong, MaxMessageLength);
                MessageTextBox.Focus();
                return;
            }
            SetInputEnabled(false);
            if (NeedsPackage && !await AddLogPackageAttachmentAsync(false))
            {
                SetInputEnabled(true);
                return;
            }
            if (_closed)
                return;
            if (string.IsNullOrEmpty(message) && _attachments.Count == 0)
            {
                SetInputEnabled(true);
                StatusText.Text = _package != null ? Properties.Resources.FeedbackPackageEmpty : Properties.Resources.FeedbackEmptyWarning;
                return;
            }
            if (_pending == null && _package != null && (_package.RequiresReview || ReviewBeforeSendCheckBox.IsChecked == true))
            {
                var review = new FeedbackPackageWindow(_package, confirmSend: true) { Owner = this };
                if (review.ShowDialog() != true || _closed)
                {
                    SetInputEnabled(true);
                    return;
                }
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
            string? feedbackId = null;
            try
            {
                Uri endpoint = UpdateHistoryDeviceIdentity.OfficialFeedbackEndpoint;
                IPEndPoint? relay = RefreshRelay();
                string? deviceId = await FeedbackUploadDeviceIdentity.TryGetAsync(endpoint, token);
                if (paths.Length != 0)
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
                    using var http = FeedbackUploadClient.CreateClient(relay);
                    var client = new FeedbackUploadClient(http, endpoint, store: FeedbackUploadStore.Default);
                    feedbackId = await client.UploadAsync(draft, sources, deviceId, resuming, progress, token);
                    if (feedbackId == null)
                    {
                        FeedbackUploadStore.Default.Remove(draft);
                        _pending = null;
                        CancelButton.Content = Properties.Resources.Cancel;
                        StatusText.Text = Properties.Resources.FeedbackLegacy;
                    }
                }
                feedbackId ??= await FeedbackUploadClient.SendLegacyAsync(endpoint, fields, paths, deviceId, relay, token);

                _uploadCancellation = null;
                if (_pending != null)
                {
                    ShowProgress(new(_pending.Total, _pending.Total));
                    try { FeedbackUploadStore.Default.Remove(_pending); }
                    catch (Exception ex) { log.Warn("Could not remove completed feedback draft.", ex); }
                    _pending = null;
                }
                FeedbackPackage.CleanupCollectedFiles(_generatedDiagnosticPackages);
                _generatedDiagnosticPackages.Clear();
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
                if (feedbackId == null)
                    SetInputEnabled(true);
            }

            if (feedbackId != null && !_closed)
                ShowReceipt(feedbackId, fields);
        }

        private void ShowReceipt(string feedbackId, Dictionary<string, string> fields)
        {
            UploadProgressBar.Value = 100;
            StatusText.Text = Properties.Resources.FeedbackSent;
            FeedbackContentScrollViewer.Visibility = DiagnosticsPanel.Visibility = FeedbackFooter.Visibility = Visibility.Collapsed;
            ReceiptIdText.Text = feedbackId;
            ReceiptDetailsText.Text = string.Format(Properties.Resources.FeedbackReceiptDetails,
                fields.GetValueOrDefault("machineName"), fields.GetValueOrDefault("appVersion"), _attachments.Count);
            if (_package != null)
            {
                ReceiptPackageText.Text = FeedbackPackageWindow.Summary(_package);
                ReceiptReviewButton.Visibility = Visibility.Visible;
            }
            ReceiptPanel.Visibility = Visibility.Visible;
            ReceiptDoneButton.Focus();
        }

        private void CopyReceipt_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(ReceiptIdText.Text);
                ReceiptCopyStatus.Text = Properties.Resources.FeedbackReceiptCopied;
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                ReceiptIdText.Focus();
                ReceiptIdText.SelectAll();
                ReceiptCopyStatus.Text = Properties.Resources.FeedbackReceiptCopyFailed;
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

        private bool NeedsPackage => _pending == null && _package == null && _collectorItems.Any(item => item.IsChecked)
            && !HasDiagnosticPackage();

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
            ReviewPackageButton.IsEnabled = isEnabled;
            isEnabled &= _pending == null;
            MessageTextBox.IsReadOnly = !isEnabled;
            ReviewBeforeSendCheckBox.IsEnabled = isEnabled;
            ClearDiagnosticsButton.IsEnabled = isEnabled && _collectorItems.Any(item => item.Collector is IFeedbackDiagnosticCleanupSource);
            AddFileButton.IsEnabled = isEnabled;
            AddScreenshotButton.IsEnabled = isEnabled;
            ConfigureDiagnosticsButton.IsEnabled = isEnabled;
            LogRangeComboBox.IsEnabled = isEnabled && _collectorItems.Any(item => item.Collector is IFeedbackLogTimeRangeCollector);
            OpenLogFoldersButton.IsEnabled = LogRangeComboBox.IsEnabled;
            AttachmentsList.IsEnabled = isEnabled;
            UpdateDiagnosticSummary();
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
    }
}
