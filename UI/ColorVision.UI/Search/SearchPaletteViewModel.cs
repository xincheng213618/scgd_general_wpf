using ColorVision.Common.MVVM;
using log4net;
using System.Globalization;

namespace ColorVision.UI.Search;

internal sealed record SearchCategoryOption(string? Key, string Label);

internal sealed class SearchPaletteViewModel : ViewModelBase
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(SearchPaletteViewModel));
    private readonly Func<string, string?, CancellationToken, Task<SearchQueryResult>> _query;
    private readonly Func<SearchResultItem, bool> _canExecute;
    private readonly TimeSpan _debounce;
    private CancellationTokenSource? _pending;
    private long _version;
    private bool _ready;
    private string _searchText = string.Empty;
    private SearchCategoryOption _category;
    private SearchPaletteEntry? _selected;

    internal SearchPaletteViewModel(Func<string, string?, CancellationToken, Task<SearchQueryResult>> query,
        Func<SearchResultItem, bool> canExecute, TimeSpan? debounce = null)
    {
        _query = query;
        _canExecute = canExecute;
        _debounce = debounce ?? TimeSpan.FromMilliseconds(120);
        Categories = new[] { new SearchCategoryOption(null, SearchPaletteText.AllCategories) }
            .Concat(new[] { "Commands", "Settings", "Templates", "FlowNodes", "Tools", "External" }
                .Select(key => new SearchCategoryOption(key, SearchPaletteText.Get("Category" + key)))).ToArray();
        _category = Categories[0];
    }

    public IReadOnlyList<SearchCategoryOption> Categories { get; }
    public IReadOnlyList<SearchPaletteEntry> Results { get; private set; } = [];
    public bool IsOpen { get; private set; }
    public bool IsSearching { get; private set; }
    public bool IsEmpty => !IsSearching && Results.Count == 0;
    public bool HasSearch => SearchText.Length > 0;
    public string Placeholder => Category.Key == null ? SearchPaletteText.Placeholder : SearchPaletteText.Get("Placeholder" + Category.Key);
    public bool HasStatus => !string.IsNullOrEmpty(Status);
    public string EmptyTitle => SearchPaletteText.Get(string.IsNullOrWhiteSpace(SearchText) ? Category.Key switch
    {
        "FlowNodes" => "FindNode",
        "External" => "FindExternal",
        _ => "NoEntries"
    } : "NoResults");
    public string EmptyHint => SearchPaletteText.Get(string.IsNullOrWhiteSpace(SearchText) ? Category.Key switch
    {
        "FlowNodes" => "FindNodeHint",
        "External" => "FindExternalHint",
        _ => "CheckSources"
    } : "NoResultsHelp");
    public string SelectionHint => Selected?.Description ?? (Results.FirstOrDefault()?.Result.CategoryKey == "External"
        ? SearchPaletteText.Get("SelectExternal") : string.Empty);
    public string Status { get; private set; } = string.Empty;
    internal Task PendingSearch { get; private set; } = Task.CompletedTask;

    public string SearchText
    {
        get => _searchText;
        set
        {
            value ??= string.Empty;
            if (value == _searchText) return;
            _searchText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSearch));
            Refresh(immediate: string.IsNullOrWhiteSpace(value));
        }
    }

    public SearchCategoryOption Category
    {
        get => _category;
        set
        {
            if (value == null || value == _category) return;
            _category = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Placeholder));
            Refresh(immediate: true);
        }
    }

    public SearchPaletteEntry? Selected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectionHint));
        }
    }

    internal void Open()
    {
        IsOpen = true;
        _searchText = string.Empty;
        _category = Categories[0];
        OnPropertyChanged(nameof(SearchText));
        OnPropertyChanged(nameof(HasSearch));
        OnPropertyChanged(nameof(Category));
        OnPropertyChanged(nameof(Placeholder));
        Refresh(immediate: true);
    }

    internal void Close()
    {
        IsOpen = false;
        Invalidate();
        Results = [];
        Selected = null;
        IsSearching = false;
        NotifyResults();
    }

    internal void Refresh(bool immediate = false)
    {
        if (!IsOpen) return;
        Invalidate();
        // Clear acceptance immediately, not when debounce expires. Old rows must never execute.
        Results = [];
        Selected = null;
        IsSearching = true;
        Status = string.Empty;
        NotifyResults();
        var cancellation = new CancellationTokenSource();
        _pending = cancellation;
        PendingSearch = QueryAsync(SearchText, Category.Key, _version, cancellation, immediate);
    }

    private async Task QueryAsync(string query, string? category, long version, CancellationTokenSource cancellation, bool immediate)
    {
        try
        {
            if (!immediate && _debounce > TimeSpan.Zero) await Task.Delay(_debounce, cancellation.Token);
            // Yield so even synchronous legacy providers run after the loading state can render.
            await Task.Yield();
            cancellation.Token.ThrowIfCancellationRequested();
            SearchQueryResult response = await _query(query, category, cancellation.Token);
            if (!IsOpen || version != _version || cancellation.IsCancellationRequested) return;
            Results = string.IsNullOrWhiteSpace(query) && category == null
                ? SearchHome.CreateEntries(response, _canExecute)
                : CreateResults(response, category);
            // A local miss must not send the query to the web on Enter.
            var selectable = Results.Where(entry => category == "External" || entry.Result.CategoryKey != "External");
            Selected = selectable.FirstOrDefault(entry => entry.IsAvailable) ?? selectable.FirstOrDefault();
            Status = response.FailedSources.Count > 0 ? SearchPaletteText.Get("PartialFailure") : string.Empty;
            _ready = true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!IsOpen || version != _version) return;
            Log.Warn("Search palette query failed.", exception);
            Results = [];
            Selected = null;
            Status = SearchPaletteText.Get("SearchFailed");
        }
        finally
        {
            if (IsOpen && version == _version)
            {
                IsSearching = false;
                NotifyResults();
            }
            if (ReferenceEquals(_pending, cancellation)) _pending = null;
            cancellation.Dispose();
        }
    }

    private SearchPaletteEntry[] CreateResults(SearchQueryResult response, string? category)
    {
        int localCount = response.Items.Count(item => item.CategoryKey != "External");
        string summary = string.Format(CultureInfo.CurrentCulture,
            SearchPaletteText.Get(response.IsTruncated ? "TruncatedCount" : "ResultCount"), localCount);
        string external = SearchPaletteText.Get(localCount == 0 && category == null ? "ExternalOnly" : "CategoryExternal");
        return response.Items.Select((item, index) => new SearchPaletteEntry(item, _canExecute(item),
            index == localCount ? external : index == 0 ? summary : null)).ToArray();
    }

    internal bool TryGetSelection(out SearchPaletteEntry? selected)
    {
        selected = _ready && IsOpen && Selected != null && Results.Contains(Selected) ? Selected : null;
        return selected != null;
    }

    internal void MoveSelection(int direction)
    {
        if (!_ready || Results.Count == 0) return;
        int index = Selected == null ? -1 : Results.ToList().IndexOf(Selected);
        Selected = Results[Math.Clamp(index + direction, 0, Results.Count - 1)];
    }

    internal void SetStatus(string message)
    {
        Status = message;
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(HasStatus));
    }

    private void Invalidate()
    {
        _ready = false;
        _version++;
        _pending?.Cancel();
        _pending = null;
    }

    private void NotifyResults()
    {
        OnPropertyChanged(nameof(Results));
        OnPropertyChanged(nameof(IsSearching));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(SelectionHint));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyHint));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(HasStatus));
    }
}
