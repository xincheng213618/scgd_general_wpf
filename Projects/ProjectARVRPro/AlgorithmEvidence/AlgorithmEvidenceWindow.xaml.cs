using ColorVision.Engine.Services.Devices.Algorithm.Local;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms.Evidence;
using ColorVision.Themes;
using Microsoft.Win32;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ProjectARVRPro.AlgorithmEvidence;

public partial class AlgorithmEvidenceWindow : Window
{
    private readonly EvidenceSource[] _history;
    private readonly Dictionary<EvidenceCategory, EvidenceSource[]> _categories;
    private EvidenceSource[]? _modelScope;
    private readonly EvidenceSource? _initial;
    private EvidenceSource[] _local = [], _matching = [], _sources = [];
    private EvidenceSource? _current;
    private EvidenceFile? _file;
    private long _imageRevision;
    private int _index = -1;
    private bool _initialized, _syncing, _closed;
    private CancellationTokenSource? _browse, _validation;
    private bool IsLocalSelection => SourceFilter.SelectedIndex == 2;
    private bool CanFilter => _initialized && !_syncing && !_closed && _validation == null;
    private bool HasImage => _file != null && EvidenceImage.IsCurrentImageRevision(_imageRevision)
        && EvidenceImage.ViewBitmapSource != null && string.Equals(_file.Path, EvidenceImage.Config.FilePath, StringComparison.OrdinalIgnoreCase);
    internal string? CurrentSourcePath => HasImage && _file!.LastWriteTicks.HasValue && EvidenceFile.Find(_file.Path) == _file ? _file.Path : null;

    public AlgorithmEvidenceWindow(IEnumerable<ProjectARVRReuslt> records, int? initialRecordId = null,
        IReadOnlyList<ImageEvidenceAlgorithm>? algorithms = null)
    {
        _history = records.Select(record => new EvidenceSource(record)).ToArray();
        _categories = Enum.GetValues<EvidenceCategory>().ToDictionary(category => category,
            category => _history.Where(row => ArvrEvidenceImages.Matches(row.Record!, category)).ToArray());
        _initial = _history.FirstOrDefault(source => source.Record!.Id == initialRecordId);
        _customAlgorithms = algorithms;
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        CommandManager.AddPreviewExecutedHandler(this, ImageOpen_PreviewExecuted);
        this.ApplyCaption();
        var themes = ThemeManager.Current;
        SetStatusColors(themes.CurrentUITheme);
        themes.CurrentUIThemeChanged += SetStatusColors;
        Closed += (_, _) => themes.CurrentUIThemeChanged -= SetStatusColors;
        EvidenceImage.Config.IsToolBarAlVisible = false;
        SetImageToolsVisible(false);
        EvidenceImage.EditorContext.DrawEditorContext.Zoombox.ContentMatrixChanged += OverlayZoomChanged;
        EvidenceImage.ClearImageEventHandler += ImageCleared;
        AlgorithmCategory.ItemsSource = _categories.Select(pair =>
        {
            string name = DisplayText.Get(pair.Key switch
            {
                EvidenceCategory.LuminousArea => "发光区",
                EvidenceCategory.RgbCross => "十字 RGB",
                _ => "点阵畸变"
            });
            int count = pair.Value.Count(row => row.IsError);
            return new { Category = pair.Key, Name = name, ErrorLabel = DisplayText.Format($"报错 {count}"), ShowErrors = count > 0,
                Hint = DisplayText.Format($"当前查询 · {name} {pair.Value.Length} 条，报错 {count} 条") };
        }).ToArray();
        AlgorithmCategory.SelectedIndex = 0;
        if (algorithms == null)
        {
            _serviceLibrary = ServiceAlgorithmLocator.FindInstalled(includeDevelopmentService: true);
            ServerAaParameters.ItemsSource = ServerAaEvidenceSettings.ReadParameters();
            ServerAaParameters.SelectedIndex = 0;
            ServerDistortionParameters.ItemsSource = ServerDistortionEvidenceSettings.ReadParameters();
            ServerDistortionParameters.SelectedIndex = 0;
            var selected = _initial ?? _history.FirstOrDefault(row => _categories.Keys.Any(key => ArvrEvidenceImages.Matches(row.Record!, key)));
            if (selected?.Record is { } record)
                AlgorithmCategory.SelectedValue = _categories.Keys.FirstOrDefault(key => ArvrEvidenceImages.Matches(record, key));
        }
        else AlgorithmCategory.Visibility = Visibility.Collapsed;
        ConfigureAlgorithms();
        if (_history.Length == 0) SourceFilter.SelectedIndex = 2;
        else if (_initial != null ? !ArvrEvidenceImages.Matches(_initial.Record!, Category)
            : _categories[Category].Length == 0) SourceFilter.SelectedIndex = 1;
        _initialized = true;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_current == null && _browse == null) await ResetAsync();
    }

    private async void AlgorithmCategory_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!CanFilter) return;
        if (AlgorithmCategory.SelectedIndex < 0)
        {
            _syncing = true;
            AlgorithmCategory.SelectedItem = e.RemovedItems.Count > 0 ? e.RemovedItems[0] : AlgorithmCategory.Items[0];
            _syncing = false;
            return;
        }
        ConfigureAlgorithms();
        ClearReviews();
        if (IsLoaded)
        {
            if (!IsLocalSelection) ClearFilters(sourceIndex: 0, keepStatus: true);
            else if (ReviewFilter.IsChecked == true) ClearFilters();
            await ResetAsync();
        }
    }

    private async void SourceFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!CanFilter || !IsLoaded) return;
        ClearFilters();
        await ResetAsync();
    }

    private void ClearFilters(int? sourceIndex = null, bool keepStatus = false)
    {
        _syncing = true;
        if (sourceIndex.HasValue) SourceFilter.SelectedIndex = sourceIndex.Value;
        ModelFilter.SelectedIndex = 0;
        if (!keepStatus || ReviewFilter.IsChecked == true) AllFilter.IsChecked = true;
        SourceSearch.Clear();
        _syncing = false;
    }

    private async void ShowAll_Click(object sender, RoutedEventArgs e)
    {
        if (!CanFilter) return;
        ClearFilters(1);
        await ResetAsync();
    }

    private async void ResetFilters_Click(object sender, RoutedEventArgs e)
    {
        ClearFilters();
        await ResetAsync();
    }

    private async void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (CanFilter && IsLoaded) await ResetAsync();
    }

    private async void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (CanFilter && IsLoaded) await BrowseAsync(token => ApplyFiltersAsync(token, delayPreview: true));
    }

    private sealed record ModelChoice(string? Model, string Label);
    private sealed record IssueChoice(string? AlgorithmId, string Label);
    private string? IssueId => (IssueFilter.SelectedItem as IssueChoice)?.AlgorithmId;
    private EvidenceFilter Filter => ErrorFilter.IsChecked == true ? EvidenceFilter.ExecutionError
        : NgFilter.IsChecked == true ? EvidenceFilter.InspectionNg
        : ReviewFilter.IsChecked == true ? EvidenceFilter.VerificationError : EvidenceFilter.All;

    internal Task ResetAsync() => BrowseAsync(token => ApplyFiltersAsync(token));

    private async Task ApplyFiltersAsync(CancellationToken token, bool delayPreview = false)
    {
        token.ThrowIfCancellationRequested();
        EvidenceSource[] scope = IsLocalSelection ? _local : SourceFilter.SelectedIndex == 0 ? _categories[Category] : _history;
        string? model = IsLocalSelection ? null : (ModelFilter.SelectedItem as ModelChoice)?.Model;
        _syncing = true;
        try
        {
            ModelFilter.Visibility = ErrorNavigationPanel.Visibility = ErrorFilter.Visibility = NgFilter.Visibility =
                IsLocalSelection ? Visibility.Collapsed : Visibility.Visible;
            SearchHint.Text = DisplayText.Get(IsLocalSelection ? "搜索文件名或路径" : "搜索流程名、SN、文件或报错");
            SearchPanel.Visibility = StatusFilters.Visibility = scope.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (!IsLocalSelection && _modelScope != scope)
            {
                _modelScope = scope;
                var names = scope.GroupBy(source => source.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(group => new { group.Key, Count = group.Count(), Errors = group.Count(source => source.IsError) })
                    .OrderByDescending(group => group.Errors).ThenBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
                    .Select(group => new ModelChoice(group.Key, DisplayText.Format($"{group.Key}  ·  {group.Count} 条  ·  报错 {group.Errors}")))
                    .Prepend(new(null, DisplayText.Get("全部流程名称"))).ToArray();
                ModelFilter.ItemsSource = names;
                ModelFilter.SelectedItem = names.FirstOrDefault(choice => choice.Model == model) ?? names[0];
                model = ((ModelChoice)ModelFilter.SelectedItem).Model;
            }
            string[] keywords = SourceSearch.Text.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            _matching = scope.Where(row => (model == null || string.Equals(row.Name, model, StringComparison.OrdinalIgnoreCase))
                && (keywords.Length == 0 || keywords.All(row.Contains))).ToArray();
            RefreshIssueOptions();
            var filter = Filter;
            string? issue = IssueId;
            _sources = _matching.Where(source => source.Matches(filter, issue)).ToArray();
            SourcesList.ItemsSource = _sources;
            NavigationPanel.Visibility = DetailsSplitter.Visibility = _sources.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            RefreshCounts();
            _index = -1;
        }
        finally { _syncing = false; }

        if (_sources.Length == 0)
        {
            ClearSource();
            string message = IsLocalSelection && _local.Length == 0 ? DisplayText.Get("拖入一张或多张原图")
                : scope.Length == 0 ? DisplayText.Get("当前查询中没有匹配的流程图像。") : DisplayText.Get("没有符合筛选条件的图像。");
            EmptyList.Text = IsLocalSelection && _local.Length == 0
                ? DisplayText.Get("支持 CVRAW、CVCIE、TIFF、PNG、BMP、JPEG 等图像。")
                : DisplayText.Get("尝试重置筛选或切换图像来源。");
            ShowPlaceholder(message);
            StatusText.Text = DisplayText.Get("可拖入或选择多张本地图像。打开和换图不会自动计算或上传。");
            return;
        }

        EmptyList.Text = "";
        int preferred = Array.IndexOf(_sources, _current ?? _initial);
        if (preferred < 0 && _initial != null) preferred = Array.IndexOf(_sources, _initial);
        int start = Math.Max(0, preferred);
        // Update the list immediately, but avoid decoding an image for every keystroke.
        if (delayPreview) await Task.Delay(180, token);
        // Keep the selected row when possible, including an earlier usable frame if the tail is missing.
        for (int n = 0; n < _sources.Length; n++)
            if (await LoadAsync((start + n) % _sources.Length, token)) return;
        ShowMissing(start);
    }

    private void RefreshIssueOptions()
    {
        if (Filter != EvidenceFilter.VerificationError)
        {
            IssueFilter.Visibility = Visibility.Collapsed;
            IssueFilter.ItemsSource = null;
            return;
        }
        string? selected = IssueId;
        var failed = _matching.Where(row => row.HasVerificationError).ToArray();
        List<IssueChoice> choices = [new(null, DisplayText.Format($"全部异常 · {failed.Length} 条"))];
        var counts = failed.SelectMany(row => row.FailedAlgorithms).CountBy(id => id).ToDictionary();
        // Narrowing a search or picking another model must never widen a retry to unrelated algorithms.
        if (selected != null) counts.TryAdd(selected, 0);
        foreach (var (id, count) in counts.OrderByDescending(pair => pair.Value))
        {
            string name = id.Length == 0 ? DisplayText.Get("读取或验证失败")
                : Choices.FirstOrDefault(choice => choice.Algorithm.Id == id)?.Name ?? id;
            choices.Add(new(id, DisplayText.Format($"{name} · 异常 {count} 条")));
        }
        IssueFilter.ItemsSource = choices;
        IssueFilter.SelectedItem = choices.First(choice => choice.AlgorithmId == selected);
        IssueFilter.Visibility = counts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshCounts()
    {
        AllFilter.Content = DisplayText.Format($"全部 {_matching.Length}");
        ErrorFilter.Content = DisplayText.Format($"报错 {_matching.Count(source => source.IsError)}");
        NgFilter.Content = $"NG {_matching.Count(source => source.IsNg)}";
        int rejected = _matching.Count(source => source.HasVerificationError);
        ReviewFilter.Content = DisplayText.Format($"验证异常 {rejected}");
        ReviewFilter.Visibility = rejected > 0 || ReviewFilter.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        BatchButton.Content = DisplayText.Format($"验证列表 ({_sources.Length})");
    }

    private async void SourcesList_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!CanFilter || SourcesList.SelectedIndex < 0) return;
        int index = SourcesList.SelectedIndex;
        await BrowseAsync(async token =>
        {
            if (!await LoadAsync(index, token)) ShowMissing(index);
        });
    }

    private async Task BrowseAsync(Func<CancellationToken, Task> action)
    {
        if (!CanFilter) return;
        _browse?.Cancel();
        using CancellationTokenSource request = new();
        _browse = request;
        UpdateActions();
        try
        {
            await action(request.Token);
            // A file may have been restored or replaced since the previous verification.
            while (!request.IsCancellationRequested && ReviewListChanged(advanceAfterRetry: false))
                await ApplyFiltersAsync(request.Token);
        }
        catch (Exception) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ClearSource();
            ShowPlaceholder(DisplayText.Get("读取失败"));
            StatusText.Text = ex.Message;
        }
        finally
        {
            if (!_closed && ReferenceEquals(_browse, request))
            {
                _browse = null;
                RefreshCounts();
                UpdateActions();
            }
        }
    }

    private bool ReviewListChanged(bool advanceAfterRetry = true)
    {
        if (Filter != EvidenceFilter.VerificationError) return false;
        string? issue = IssueId;
        if (_sources.All(source => source.Matches(EvidenceFilter.VerificationError, issue))) return false;
        // Losing a result while previewing a replaced file does not resolve the selected algorithm's failure.
        if (!advanceAfterRetry && issue != null) return true;
        if (!_matching.Any(source => source.Matches(EvidenceFilter.VerificationError, issue)))
        {
            _syncing = true;
            try
            {
                if (_matching.Any(source => source.HasVerificationError)) IssueFilter.SelectedIndex = 0;
                else AllFilter.IsChecked = true;
            }
            finally { _syncing = false; }
        }
        return true;
    }

    private async void Previous_Click(object sender, RoutedEventArgs e) => await NavigateAsync(-1);
    private async void Next_Click(object sender, RoutedEventArgs e) => await NavigateAsync(1);
    private async void PreviousError_Click(object sender, RoutedEventArgs e) => await NavigateAsync(-1, errorsOnly: true);
    private async void NextError_Click(object sender, RoutedEventArgs e) => await NavigateAsync(1, errorsOnly: true);

    private IEnumerable<int> NavigationIndices(int direction, bool errorsOnly)
    {
        for (int index = _index + direction; index >= 0 && index < _sources.Length; index += direction)
            if (!errorsOnly || _sources[index].IsError) yield return index;
    }

    internal Task NavigateAsync(int direction, bool errorsOnly = false) => _browse != null ? Task.CompletedTask : BrowseAsync(async token =>
    {
        if (direction is not (1 or -1) || errorsOnly && IsLocalSelection) return;
        foreach (int index in NavigationIndices(direction, errorsOnly))
            if (await LoadAsync(index, token)) return;

        StatusText.Text = errorsOnly ? DisplayText.Format($"该方向没有可查看的报错记录。已跳过缺图 {SkippedCount} 条。")
            : direction > 0 ? DisplayText.Format($"已到最后一张。已跳过缺图 {SkippedCount} 条。")
            : DisplayText.Format($"已到最前一张。已跳过缺图 {SkippedCount} 条。");
    });

    private async void ImageOpen_PreviewExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.Command != ApplicationCommands.Open) return;
        e.Handled = true;
        await SelectImagesWithDialogAsync();
    }

    private async void SelectImages_Click(object sender, RoutedEventArgs e) => await SelectImagesWithDialogAsync();

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Handled = true;
        e.Effects = CanFilter ? e.AllowedEffects & DragDropEffects.Copy : DragDropEffects.None;
    }

    private async void Window_PreviewDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Handled = true;
        if (!CanFilter || (e.AllowedEffects & DragDropEffects.Copy) == 0 || e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        string[] images = files.Where(ImageViewWindow.CanOpenFile).ToArray();
        if (images.Length == 0) StatusText.Text = DisplayText.Get("不支持此图像格式。");
        else await SelectImagesAsync(images);
    }

    private void ImageTools_Click(object sender, RoutedEventArgs e) => SetImageToolsVisible(ImageTools.IsChecked == true);

    private void SetImageToolsVisible(bool visible)
    {
        var config = EvidenceImage.Config;
        config.IsToolBarLeftVisible = config.IsToolBarRightVisible = config.IsToolBarTopVisible = visible;
        if (!visible) config.IsToolBarDrawVisible = false;
    }

    private async Task SelectImagesWithDialogAsync()
    {
        if (!CanFilter) return;
        OpenFileDialog dialog = new()
        {
            Title = DisplayText.Get("选择用于算法实证的原图"), Multiselect = true,
            Filter = DisplayText.Get("图像|*.cvraw;*.cvcie;*.tif;*.tiff;*.png;*.bmp;*.jpg;*.jpeg;*.webp;*.ico;*.gif")
        };
        if (dialog.ShowDialog(this) == true) await SelectImagesAsync(dialog.FileNames);
    }

    internal async Task SelectImagesAsync(IEnumerable<string> paths)
    {
        if (!CanFilter) return;
        var selected = paths.Where(path => !string.IsNullOrWhiteSpace(path)).Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(path => new EvidenceSource(path)).ToArray();
        if (selected.Length == 0) return;
        _local = selected;
        ClearFilters(2);
        await ResetAsync();
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _validation != null) { Stop_Click(sender, e); e.Handled = true; return; }
        if (!CanFilter) return;
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
        {
            e.Handled = true;
            SourceSearch.Focus();
            SourceSearch.SelectAll();
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.O)
        {
            e.Handled = true;
            await SelectImagesWithDialogAsync();
            return;
        }
        if (Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Shift)) return;
        bool shift = Keyboard.Modifiers == ModifierKeys.Shift;
        if (e.Key == Key.F5)
        {
            e.Handled = true;
            if (shift) await RunBatchAsync(); else await RunCurrentAsync();
        }
        else if (e.Key == Key.F8 && !IsLocalSelection)
        {
            e.Handled = true;
            await NavigateAsync(shift ? -1 : 1, true);
        }
        else if (e.Key is Key.PageUp or Key.PageDown && e.OriginalSource is not TextBox && !ModelFilter.IsDropDownOpen
            && !SourceFilter.IsDropDownOpen && !IssueFilter.IsDropDownOpen)
        {
            e.Handled = true;
            await NavigateAsync(e.Key == Key.PageUp ? -1 : 1);
        }
    }

    private void UpdateActions()
    {
        bool running = _validation != null;
        bool idle = !running && _browse == null;
        FiltersPanel.IsEnabled = SourcesList.IsEnabled = AlgorithmCategory.IsEnabled =
            AlgorithmsList.IsEnabled = ParameterPanel.IsEnabled = ParametersButton.IsEnabled = !running;
        EvidenceImage.IsEnabled = NavigationPanel.IsEnabled = idle;
        bool any = Choices.Any(choice => choice.Selected);
        RunButton.IsEnabled = idle && any && _index >= 0 && HasImage;
        BatchButton.IsEnabled = idle && any && _sources.Length > 0;
        BatchButton.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        StopButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        StopButton.IsEnabled = running && !_validation!.IsCancellationRequested;
        ExportButton.IsEnabled = idle && (_reports.Count > 0 || _skipped.Count > 0 || _skippedFiles.Count > 0);
        PreviousButton.IsEnabled = _index > 0;
        NextButton.IsEnabled = _index < _sources.Length - 1;
        PreviousErrorButton.IsEnabled = !IsLocalSelection && NavigationIndices(-1, true).Any();
        NextErrorButton.IsEnabled = !IsLocalSelection && NavigationIndices(1, true).Any();
        UpdateUploadActions();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _closed = true;
        _browse?.Cancel();
        _validation?.Cancel();
        if (_transfer != null) _transfer.PropertyChanged -= TransferChanged;
        if (_uploading) _cloud?.Pause();
        EvidenceImage.EditorContext.DrawEditorContext.Zoombox.ContentMatrixChanged -= OverlayZoomChanged;
        EvidenceImage.ClearImageEventHandler -= ImageCleared;
        ClearResults();
        EvidenceImage.Dispose();
    }
}
