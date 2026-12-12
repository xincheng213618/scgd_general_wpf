using ColorVision.Common.MVVM;
using ColorVision.UI.Maintenance;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.Settings.Maintenance;

public sealed record StorageCacheSnapshot(long Bytes, int Count, object? Token);
public sealed record StorageCacheCleanupResult(long DeletedBytes, int DeletedCount, int SkippedCount, string? Error, string? Notice = null);

public sealed class StorageCleanupItem : ViewModelBase
{
    public string Id { get; }
    public string Title { get; }
    public string Description { get; }
    private string _notice = string.Empty;
    public string Notice { get => _notice; internal set { _notice = value; OnPropertyChanged(); } }
    public bool HasRetention { get; }
    public IReadOnlyList<int> RetentionOptions { get; } = new[] { 7, 14, 30, 90, 180, 0 };
    public bool HasRetentionPeriod => RetentionDays > 0;
    private int _retentionDays;
    public int RetentionDays
    {
        get => _retentionDays;
        set
        {
            if (!RetentionOptions.Contains(value) || _retentionDays == value) return;
            _retentionDays = value;
            Invalidate();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasRetentionPeriod));
            RetentionChanged?.Invoke(this);
        }
    }
    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsIncluded));
            Changed?.Invoke();
        }
    }
    public bool IsIncluded
    {
        get => CanClean && IsSelected;
        set { if (CanClean) IsSelected = value; }
    }
    public bool IsScanned { get; private set; }
    public long Bytes { get; private set; }
    public int Count { get; private set; }
    public string SizeText => IsScanned ? $"{FormatBytes(Bytes)} · {Count:N0} {MaintenanceText.Files}" : MaintenanceText.NotScanned;
    public bool CanClean => IsScanned && Count > 0;
    public string CandidateSize => CanClean ? FormatBytes(Bytes) : string.Empty;
    public string CategoryInfo => string.Join("  ·  ", new[]
    {
        HasRetention ? RetentionLabel(RetentionDays) : null,
        LastResult != null ? MaintenanceText.Processed
            : ScanError != null ? MaintenanceText.ScanFailed : !IsScanned ? MaintenanceText.NotScanned
            : CanClean ? $"{Count:N0} {MaintenanceText.Files}" : MaintenanceText.EmptyCategory,
        Snapshot?.Issues.Count > 0 ? MaintenanceText.HasNotes : null
    }.Where(text => text != null));
    public bool HasFiles => Files.Count > 0;
    public string EmptyMessage => LastResult != null ? LastResult + Environment.NewLine + MaintenanceText.ScanFirst
        : ScanError != null ? MaintenanceText.ScanFailed
        : !IsScanned ? MaintenanceText.ScanFirst
        : CacheScan != null && CanClean ? MaintenanceText.ThumbnailList
        : HasReadErrors ? MaintenanceText.ScanPartial
        : Snapshot?.Issues.Count > 0 ? MaintenanceText.CheckNotes
        : CanClean ? MaintenanceText.NoManifest : MaintenanceText.NoFiles;
    internal string? ScanError { get; private set; }
    internal string? LastResult { get; private set; }
    internal bool HasReadErrors { get; private set; }
    internal static string RetentionLabel(int days) => days == 0 ? MaintenanceText.ClearAll : string.Format(MaintenanceText.Keep, days);
    internal MaintenanceFileCleanupScanResult? FileScan { get; private set; }
    internal StorageCacheSnapshot? CacheScan { get; private set; }
    internal FileMaintenanceSnapshot? Snapshot { get; private set; }
    internal FileMaintenanceSnapshot? PreviousSnapshot { get; private set; }
    public IReadOnlyList<FileMaintenanceEntry> Files => Snapshot?.Files ?? Array.Empty<FileMaintenanceEntry>();
    public IReadOnlyList<string> SourceDirectories { get; private set; } = Array.Empty<string>();
    public bool CanOpenLocation => SourceDirectories.Any(Directory.Exists);
    internal event Action? Changed;
    internal event Action<StorageCleanupItem>? RetentionChanged;

    public StorageCleanupItem(string id, string title, string description, int retentionDays, bool selected, bool hasRetention = true)
    {
        Id = id; Title = title; Description = description;
        // Keep legacy/custom retention visible. Never advertise a different age than the rule uses.
        if (hasRetention && retentionDays > 0 && !RetentionOptions.Contains(retentionDays))
            RetentionOptions = RetentionOptions.Append(retentionDays).OrderBy(days => days == 0 ? int.MaxValue : days).ToArray();
        _retentionDays = RetentionOptions.Contains(retentionDays) ? retentionDays : 30;
        _isSelected = selected;
        HasRetention = hasRetention;
    }

    internal void SetScan(FileMaintenanceSnapshot snapshot)
    {
        if (snapshot.IsCancelled) { Invalidate(); return; }
        Snapshot = PreviousSnapshot = snapshot;
        ScanError = null;
        FileScan = snapshot.Token as MaintenanceFileCleanupScanResult;
        CacheScan = snapshot.Token as StorageCacheSnapshot;
        HasReadErrors = FileScan?.Issues.Any(issue => issue.Kind == MaintenanceFileCleanupIssueKind.Failed) == true;
        SetStatistics(snapshot.Bytes, snapshot.Count, true);
    }

    internal void SetSourceDirectories(IEnumerable<string> directories)
    {
        SourceDirectories = directories.Where(path => !string.IsNullOrWhiteSpace(path)).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        OnPropertyChanged(nameof(SourceDirectories));
        OnPropertyChanged(nameof(CanOpenLocation));
    }

    public void Invalidate() => ResetScan(null);

    internal void ResetScan(string? error, string? result = null)
    {
        LastResult = result;
        ScanError = error;
        HasReadErrors = error != null;
        Snapshot = null;
        FileScan = null; CacheScan = null;
        Notice = string.Empty;
        SetStatistics(0, 0, false);
    }

    private void SetStatistics(long bytes, int count, bool scanned)
    {
        Bytes = bytes; Count = count; IsScanned = scanned;
        OnPropertyChanged(nameof(SizeText)); OnPropertyChanged(nameof(CanClean)); OnPropertyChanged(nameof(IsScanned));
        OnPropertyChanged(nameof(CandidateSize)); OnPropertyChanged(nameof(CategoryInfo)); OnPropertyChanged(nameof(IsIncluded));
        OnPropertyChanged(nameof(HasFiles)); OnPropertyChanged(nameof(Files)); OnPropertyChanged(nameof(EmptyMessage));
        Changed?.Invoke();
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = Math.Max(0, bytes);
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }
}

public sealed class StorageMaintenanceViewModel : ViewModelBase
{
    private static readonly SemaphoreSlim OperationGate = new(1, 1);
    private readonly Dictionary<string, FileMaintenanceCategory> _categories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IFileMaintenanceProvider> _categoryOwners = new(StringComparer.Ordinal);
    private readonly List<string> _discoveryIssues = new();
    private readonly StorageMaintenanceConfig _config;
    private CancellationTokenSource? _cancellation;
    private bool _busy;
    private string _status = MaintenanceText.ScanFirst;
    public ObservableCollection<StorageCleanupItem> Items { get; } = new();
    public List<string> Issues { get; } = new();
    public bool IsBusy { get => _busy; private set { _busy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsIdle)); NotifySelection(); } }
    public bool IsIdle => !IsBusy;
    public IEnumerable<StorageCleanupItem> IncludedItems => Items.Where(item => item.IsIncluded);
    public bool CanCleanSelected => !IsBusy && IncludedItems.Any();
    public bool HasIssues => Issues.Count > 0;
    public string Summary => StorageCleanupItem.FormatBytes(IncludedItems.Sum(item => item.Bytes));
    public string SelectionText => string.Format(MaintenanceText.Selection, IncludedItems.Count(), IncludedItems.Sum(item => (long)item.Count));
    public string AvailableText => string.Format(MaintenanceText.Available, Items.Count(item => item.CanClean));
    public string DetailsText => string.Format(MaintenanceText.ViewWarnings, Issues.Count);
    public string Status { get => _status; set { _status = value; OnPropertyChanged(); } }

    public StorageMaintenanceViewModel(StorageMaintenanceConfig config,
        Func<int, int, int, IEnumerable<MaintenanceFileCleanupRule>> rulesFactory,
        Func<StorageCacheSnapshot> scanThumbnails,
        Func<StorageCacheSnapshot, StorageCacheCleanupResult> clearThumbnails,
        Func<string, string>? protectionNotice = null)
        : this(config, [new BuiltInFileMaintenanceProvider(config, rulesFactory, scanThumbnails, clearThumbnails, protectionNotice)]) { }

    public StorageMaintenanceViewModel(StorageMaintenanceConfig config, IEnumerable<IFileMaintenanceProvider> providers)
    {
        _config = config;
        foreach (var provider in providers)
        {
            try
            {
                foreach (FileMaintenanceCategory category in provider.GetCategories())
                {
                    if (string.IsNullOrWhiteSpace(category.Id) || _categories.ContainsKey(category.Id))
                        throw new InvalidOperationException($"Duplicate or empty file maintenance category: {category.Id}");
                    _categories.Add(category.Id, category);
                    _categoryOwners.Add(category.Id, provider);
                    int retention = category.Id switch
                    {
                        "logs" => config.LogRetentionDays,
                        "temp" => config.TemporaryRetentionDays,
                        "packages" => config.PackageRetentionDays,
                        _ => config.FileRetentionDays.TryGetValue(category.Id, out int value) ? value : category.DefaultRetentionDays ?? 30,
                    };
                    Items.Add(new(category.Id, category.Title, category.Description, retention, category.DefaultSelected, category.DefaultRetentionDays.HasValue));
                }
            }
            catch (Exception ex) { _discoveryIssues.Add($"{provider.GetType().Name}: {ex.Message}"); }
        }
        foreach (var item in Items)
        {
            item.Changed += NotifySelection;
            item.RetentionChanged += OnRetentionChanged;
        }
        Issues.AddRange(_discoveryIssues);
    }

    internal void ResetSelection()
    {
        foreach (var item in Items) item.IsSelected = _categories[item.Id].DefaultSelected;
    }

    private void OnRetentionChanged(StorageCleanupItem item)
    {
        if (!item.HasRetention) return;
        switch (item.Id)
        {
            case "logs": _config.LogRetentionDays = item.RetentionDays; break;
            case "temp": _config.TemporaryRetentionDays = item.RetentionDays; break;
            case "packages": _config.PackageRetentionDays = item.RetentionDays; break;
            default: _config.FileRetentionDays[item.Id] = item.RetentionDays; break;
        }
        Status = MaintenanceText.ScanChanged;
    }

    private void NotifySelection()
    {
        OnPropertyChanged(nameof(CanCleanSelected)); OnPropertyChanged(nameof(Summary)); OnPropertyChanged(nameof(HasIssues));
        OnPropertyChanged(nameof(SelectionText)); OnPropertyChanged(nameof(AvailableText)); OnPropertyChanged(nameof(DetailsText));
    }

    public void Cancel() => _cancellation?.Cancel();

    public Task ScanAsync() => ScanAsync(null);

    internal async Task ScanAsync(StorageCleanupItem? only)
    {
        if (IsBusy || (only != null && !Items.Contains(only))) return;
        if (!await OperationGate.WaitAsync(0)) { Status = MaintenanceText.OperationBusy; return; }
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        try
        {
            Issues.Clear();
            IsBusy = true;
            Status = MaintenanceText.Scanning;
            StorageCleanupItem[] targets = only == null ? Items.ToArray() : [only];
            // Invalidate all pending proposals before yielding. Cancellation must not leave older rows executable.
            foreach (var item in targets) item.Invalidate();

            // Prepare on the UI thread, including the new retention value, before scanning on a worker.
            foreach (var provider in targets.Select(item => _categoryOwners[item.Id]).Distinct())
            {
                try { provider.PrepareScan(); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    foreach (var item in Items.Where(item => _categoryOwners[item.Id] == provider))
                    {
                        item.SetSourceDirectories([]);
                        item.ResetScan($"{provider.GetType().Name}: {ex.Message}");
                    }
                }
            }

            foreach (var item in targets)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (item.ScanError != null) continue;
                Status = $"{MaintenanceText.Scanning} {item.Title}";
                try
                {
                    FileMaintenanceCategory category = _categories[item.Id];
                    item.SetSourceDirectories(category.SourceDirectories);
                    item.Notice = category.ProtectionNotice;
                    int retention = item.RetentionDays;
                    var scan = await Task.Run(() => category.Scan(retention, item.PreviousSnapshot, cancellation.Token), cancellation.Token);
                    if (scan.IsCancelled || retention != item.RetentionDays) throw new OperationCanceledException();
                    cancellation.Token.ThrowIfCancellationRequested();
                    item.SetScan(scan);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { item.ResetScan($"{item.Title}: {ex.Message}"); }
            }
            CollectScanIssues();
            Status = ScanStatus(only != null);
        }
        catch (OperationCanceledException)
        {
            CollectScanIssues();
            Status = MaintenanceText.ScanCancelled;
        }
        catch (Exception ex) { Status = MaintenanceText.ScanFailed; Issues.Add(ex.Message); }
        finally { _cancellation = null; IsBusy = false; OperationGate.Release(); }
    }

    private string ScanStatus(bool singleCategory)
    {
        if (Items.Count == 0) return _discoveryIssues.Count > 0 ? MaintenanceText.ScanFailed : MaintenanceText.NoCategories;
        if (Items.All(item => item.ScanError != null)) return MaintenanceText.ScanFailed;
        if (Items.Any(item => item.HasReadErrors) || _discoveryIssues.Count > 0) return MaintenanceText.ScanPartial;
        if (Issues.Count > 0) return MaintenanceText.ScanNotes;
        return singleCategory || Items.Any(item => item.CanClean) ? MaintenanceText.ScanComplete : MaintenanceText.NoFiles;
    }

    private void CollectScanIssues()
    {
        Issues.AddRange(_discoveryIssues);
        Issues.AddRange(Items.Select(item => item.ScanError).OfType<string>().Distinct());
        foreach (var item in Items)
            if (item.Snapshot is { } scan) Issues.AddRange(scan.Issues.Distinct().Select(issue => $"{item.Title}: {issue}"));
    }

    public async Task CleanupAsync(IReadOnlyList<StorageCleanupItem> confirmedItems)
    {
        if (IsBusy || confirmedItems.Count == 0) return;
        if (!await OperationGate.WaitAsync(0)) { Status = MaintenanceText.OperationBusy; return; }
        // Only rows belonging to this model and still holding their confirmed scan may be executed.
        if (confirmedItems.Any(item => !Items.Contains(item) || !item.CanClean)) { OperationGate.Release(); return; }
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        Issues.Clear(); IsBusy = true; Status = MaintenanceText.Cleaning;
        long bytes = 0;
        int deleted = 0, skipped = 0, failed = 0;
        try
        {
            foreach (var item in confirmedItems.Distinct())
            {
                if (cancellation.IsCancellationRequested) break;
                Status = $"{MaintenanceText.Cleaning} {item.Title}";
                string? itemResult = null;
                try
                {
                    if (item.Snapshot is { } scan)
                    {
                        var result = await Task.Run(() => _categories[item.Id].Cleanup(scan, cancellation.Token));
                        bytes += result.DeletedBytes; deleted += result.DeletedCount;
                        skipped += result.SkippedCount; failed += result.FailedCount;
                        itemResult = string.Format(MaintenanceText.Result, StorageCleanupItem.FormatBytes(result.DeletedBytes),
                            result.DeletedCount, result.SkippedCount, result.FailedCount);
                        Issues.AddRange(result.Issues.Select(issue => $"{item.Title}: {issue}"));
                    }
                }
                catch (OperationCanceledException) { itemResult = MaintenanceText.Cancelled; cancellation.Cancel(); break; }
                catch (Exception ex)
                {
                    failed++;
                    itemResult = string.Format(MaintenanceText.Result, StorageCleanupItem.FormatBytes(0), 0, 0, 1);
                    Issues.Add($"{item.Title}: {ex.Message}");
                }
                finally { item.ResetScan(null, itemResult); }
            }
            CollectScanIssues();
            Status = string.Format(MaintenanceText.Result, StorageCleanupItem.FormatBytes(bytes), deleted, skipped, failed);
            if (cancellation.IsCancellationRequested) Status += " " + MaintenanceText.Cancelled;
        }
        finally { _cancellation = null; IsBusy = false; OperationGate.Release(); }
    }
}
