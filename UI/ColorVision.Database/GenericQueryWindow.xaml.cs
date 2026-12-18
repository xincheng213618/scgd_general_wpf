#pragma warning disable CA1863
using ColorVision.Themes;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Labels = ColorVision.Database.Properties.Resources;
using static ColorVision.Database.GenericQueryConditionSupport;

namespace ColorVision.Database;

public partial class GenericQueryWindow : Window
{
    private readonly CancellationTokenSource _queryLifetime = new();
    private readonly GenericQueryView _view;
    private readonly QuerySessionKey _session;
    private readonly List<GenericQueryConditionEditor> _editors = [];
    private QueryCondition? _dateCondition;
    private bool _loading;
    private bool _busy;
    private bool _closed;

    public GenericQueryBase GenericQueryBase { get; }

    public static void ShowFor(GenericQueryBase query, GenericQueryViewOptions? options = null)
    {
        var owner = Application.Current.GetActiveWindow();
        new GenericQueryWindow(query, options ?? new()) { Owner = owner }.ShowDialog();
    }

    public GenericQueryWindow(GenericQueryBase query) : this(query, new GenericQueryViewOptions()) { }

    public GenericQueryWindow(GenericQueryBase query, GenericQueryViewOptions options)
    {
        GenericQueryBase = query;
        _view = new GenericQueryView(query, options);
        _session = new QuerySessionKey(query.EntityType, query.IsReadOnly);
        InitializeComponent();
        this.ApplyCaption();
        if (!string.IsNullOrWhiteSpace(options.Title)) Title = $"{Labels.DB_AdvancedQuery} · {options.Title}";
        var state = query.QueryConditions.Count == 0 ? GenericQuerySessionStore.Load(_session) : null;
        LoadFilters(state, query.QueryConditions.ToArray());
        MaxResultsTextBox.TextChanged += (_, _) => FiltersChanged();
        SortDirectionCB.SelectionChanged += (_, _) => FiltersChanged();
        Loaded += (_, _) => FocusFirstField();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (WindowState != WindowState.Normal || !sizeInfo.HeightChanged) return;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        var area = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        MaxHeight = Math.Max(MinHeight, area.Height / scale - 24);
        // Expanding the preview must keep the footer reachable on the owner's monitor.
        if (IsLoaded && sizeInfo.NewSize.Height > sizeInfo.PreviousSize.Height && Top + ActualHeight > area.Bottom / scale)
            Top = Math.Max(area.Top / scale, area.Bottom / scale - ActualHeight - 12);
    }

    private void LoadFilters(GenericQuerySessionState? state, IReadOnlyList<QueryCondition>? initial = null)
    {
        _loading = true;
        var conditions = GenericQueryBase.QueryConditions;
        conditions.Clear();
        _editors.Clear();
        QuickFields.Children.Clear();
        AdditionalFields.Children.Clear();
        var fields = state != null ? _view.Restore(state).ToList() : initial?.ToList() ?? [];

        if (state != null || initial != null)
        {
            int count = state?.Count ?? GenericQueryBase.QueryConfig.Count;
            MaxResultsTextBox.Text = count.ToString(CultureInfo.CurrentCulture);
            SortDirectionCB.SelectedIndex = (state?.OrderByType ?? GenericQueryBase.QueryConfig.OrderByType) == OrderByType.Desc ? 0 : 1;
        }

        DatePanel.Visibility = _view.DateField == null ? Visibility.Collapsed : Visibility.Visible;
        if (_view.DateField is { } date)
        {
            DateLabel.Text = GetDisplayName(date);
            _dateCondition = fields.FirstOrDefault(c => c.Property == date && c.Value is QueryDateRange)
                ?? new QueryCondition { Property = date, Operator = QueryOperator.OnDay };
            fields.Remove(_dateCondition);
            conditions.Add(_dateCondition);
            var range = _dateCondition.Value as QueryDateRange;
            StartDate.SelectedDate = range?.Start ?? DateTime.Today;
            EndDate.SelectedDate = range?.End ?? DateTime.Today;
            var preset = range?.Preset ?? QueryDatePreset.All;
            DateOptions.Children.OfType<RadioButton>().First(b => Equals(b.Tag, preset)).IsChecked = true;
            CustomRange.Visibility = preset == QueryDatePreset.Custom ? Visibility.Visible : Visibility.Collapsed;
        }

        foreach (var field in _view.QuickFields)
        {
            var condition = fields.FirstOrDefault(c => c.Property == field) ?? CreateCondition(field);
            fields.Remove(condition);
            AddEditor(condition, quick: true);
        }
        foreach (var condition in fields) AddEditor(condition, quick: false);
        if (_editors.Count == 0) AddEditor(new QueryCondition(), quick: false);
        _loading = false;
        FilterScroller.ScrollToTop();
        UpdateActions();
    }

    private GenericQueryConditionEditor AddEditor(QueryCondition condition, bool quick)
    {
        GenericQueryBase.QueryConditions.Add(condition);
        var editor = new GenericQueryConditionEditor(condition, GenericQueryBase.PropertyInfos, quick)
        {
            Margin = quick ? new Thickness(8, 0, 8, 0) : new Thickness(0, 8, 0, 0)
        };
        editor.Changed += (_, _) => FiltersChanged();
        editor.RemoveRequested += (_, _) =>
        {
            int index = _editors.IndexOf(editor);
            _editors.Remove(editor);
            AdditionalFields.Children.Remove(editor);
            GenericQueryBase.QueryConditions.Remove(condition);
            FiltersChanged();
            if (index < _editors.Count) _editors[index].FocusInput();
            else AddConditionButton.Focus();
        };
        _editors.Add(editor);
        (quick ? (Panel)QuickFields : AdditionalFields).Children.Add(editor);
        return editor;
    }

    private void FocusFirstField()
    {
        if (_editors.Count > 0) _editors[0].FocusInput();
        else AddConditionButton.Focus();
    }

    private void DateOption_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || e.OriginalSource is not RadioButton { Tag: QueryDatePreset preset }) return;
        CustomRange.Visibility = preset == QueryDatePreset.Custom ? Visibility.Visible : Visibility.Collapsed;
        UpdateDate(preset);
    }

    private void DateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && CustomDates.IsChecked == true) UpdateDate(QueryDatePreset.Custom);
    }

    private void InvalidRangeDate(object? sender, DatePickerDateValidationErrorEventArgs e)
    {
        // DatePicker would otherwise silently restore the previous, still valid date.
        if (sender is DatePicker picker) picker.SelectedDate = null;
    }

    private void UpdateDate(QueryDatePreset preset)
    {
        if (_dateCondition == null) return;
        _dateCondition.Value = preset switch
        {
            QueryDatePreset.All => null,
            QueryDatePreset.Custom => new QueryDateRange(preset, StartDate.SelectedDate, EndDate.SelectedDate),
            _ => new QueryDateRange(preset)
        };
        FiltersChanged();
    }

    private void UpdateActions()
    {
        int active = GenericQueryBase.QueryConditions.Count(HasConditionValue);
        MatchLabel.Text = string.Format(Labels.DB_MatchAll, active);
        MatchLabel.Visibility = active > 1 ? Visibility.Visible : Visibility.Collapsed;
        ResetConditionsButton.IsEnabled = active > 0 || AdditionalFields.Children.Count > 0;
        RecentButton.IsEnabled = GenericQuerySessionStore.HasRecent(_session);
    }

    private void FiltersChanged()
    {
        if (_loading || _busy) return;
        UpdateActions();
        PreviousHint.Visibility = ResultsPanel.IsVisible ? Visibility.Visible : Visibility.Collapsed;
        SetStatus(string.Empty);
    }

    private void AddCondition_Click(object sender, RoutedEventArgs e)
    {
        var editor = _editors.FirstOrDefault(row => row.Condition.Property == null) ?? AddEditor(new QueryCondition(), quick: false);
        UpdateActions();
        editor.FocusInput(openList: true);
    }

    private void AddAllPropertyInfo_Click(object sender, RoutedEventArgs e)
    {
        foreach (var field in GenericQueryBase.PropertyInfos)
            if (GenericQueryBase.QueryConditions.All(condition => condition.Property != field.Value))
                AddEditor(CreateCondition(field.Value), quick: false);
        UpdateActions();
    }

    private void ResetConditions_Click(object sender, RoutedEventArgs e)
    {
        GenericQuerySessionStore.ClearCurrent(_session);
        LoadFilters(null);
        FiltersChanged();
        FocusFirstField();
    }

    private void RecentButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = RecentButton, Placement = PlacementMode.Bottom };
        foreach (var state in GenericQuerySessionStore.Recent(_session))
        {
            string description = _view.Describe(state);
            var item = new MenuItem
            {
                Header = new TextBlock { Text = description, MaxWidth = 530, TextTrimming = TextTrimming.CharacterEllipsis },
                ToolTip = description
            };
            item.Click += (_, _) =>
            {
                LoadFilters(state);
                FiltersChanged();
                if (!ResultsPanel.IsVisible) SetStatus(Labels.DB_Restored);
                FocusFirstField();
            };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var clear = new MenuItem { Header = Labels.DB_ClearHistory };
        clear.Click += (_, _) =>
        {
            GenericQuerySessionStore.Clear(_session);
            UpdateActions();
        };
        menu.Items.Add(clear);
        menu.IsOpen = true;
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
        if (_editors.Any(editor => editor.FieldEditor.IsKeyboardFocusWithin)) return;
        e.Handled = true;
        await RunQueryAsync(returnToList: true);
    }

    private async void Query_Click(object sender, RoutedEventArgs e) => await RunQueryAsync(returnToList: false);

    private async Task RunQueryAsync(bool returnToList)
    {
        if (_closed || _busy) return;
        if (Keyboard.FocusedElement is DatePickerTextBox) ApplyFilterButton.Focus();
        if (_editors.FirstOrDefault(editor => editor.HasInvalidDate) is { } invalidDate)
        {
            invalidDate.ShowError(Labels.DB_InvalidDate);
            return;
        }
        if (!int.TryParse(MaxResultsTextBox.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out int maxResults)
            || maxResults is < 1 or > 10000)
        {
            SetStatus(Labels.DB_MaxResultsRange, error: true);
            MaxResultsTextBox.Focus();
            MaxResultsTextBox.SelectAll();
            return;
        }

        var query = GenericQueryBase;
        query.QueryConfig.Count = maxResults;
        query.QueryConfig.OrderByType = SortDirectionCB.SelectedIndex == 1 ? OrderByType.Asc : OrderByType.Desc;
        var state = GenericQuerySessionState.Capture(query);
        QueryCompletedEventArgs? result = null;
        void Completed(object? _, QueryCompletedEventArgs args) => result = args;
        query.QueryCompleted += Completed;
        SetBusy(true);
        SetStatus(string.Empty);
        try
        {
            if (!query.RunsQueryInBackground) await Dispatcher.Yield(DispatcherPriority.Background);
            if (_closed) return;
            await query.QueryDBAsync(_queryLifetime.Token);
            if (_closed) return;
            if (result == null)
            {
                HideResults();
                return;
            }
            GenericQuerySessionStore.Remember(_session, state);
            if (returnToList && result.ResultCount != 0)
            {
                Close();
                return;
            }
            ShowResults(result);
        }
        catch (QueryInputException error)
        {
            if (_closed) return;
            SetBusy(false);
            if (error.Condition == _dateCondition)
            {
                SetStatus(error.Message, error: true);
                (StartDate.SelectedDate == null ? StartDate : EndDate).Focus();
            }
            else
            {
                var editor = _editors.FirstOrDefault(row => row.Condition == error.Condition);
                if (editor == null) SetStatus(error.Message, error: true);
                else editor.ShowError(error.Message);
            }
        }
        catch (OperationCanceledException) when (query.RunsQueryInBackground)
        {
            if (!_closed) HideResults();
        }
        catch (Exception ex)
        {
            if (_closed) return;
            HideResults();
            SetStatus(string.Format(Labels.DB_QueryFailed, ex.Message), error: true);
        }
        finally
        {
            query.QueryCompleted -= Completed;
            if (!_closed) SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        QueryButtonText.Text = busy ? Labels.DB_Querying : Labels.DB_Query;
        QueryToolbar.IsEnabled = FilterPanel.IsEnabled = QueryOptions.IsEnabled = ApplyFilterButton.IsEnabled = !busy;
        Cursor = busy ? Cursors.Wait : null;
    }

    private void SetStatus(string message, bool error = false)
    {
        StatusText.Text = message;
        StatusText.ToolTip = message;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, error ? "CV.Status.Error" : "CV.Text.Secondary");
        StatusText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowResults(QueryCompletedEventArgs result)
    {
        SetStatus(string.Empty);
        PreviousHint.Visibility = Visibility.Collapsed;
        UpdateActions();
        var summary = new List<string> { string.Format(Labels.DB_ResultSummary, result.ResultCount) };
        if (result.ResultCount >= GenericQueryBase.QueryConfig.Count) summary.Add(Labels.DB_LimitReached);
        if (result.PreviewRows.Count < result.ResultCount) summary.Add(string.Format(Labels.DB_PreviewLimit, result.PreviewRows.Count));
        summary.Add($"{result.Elapsed.TotalMilliseconds:N0} ms");
        ResultSummary.Text = string.Join("   ·   ", summary);
        ResultSummary.ToolTip = ResultSummary.Text;
        SqlText.Text = result.Sql;
        SqlToggle.IsChecked = false;
        PreviewColumns.Columns.Clear();
        for (int i = 0; i < _view.PreviewFields.Count; i++)
        {
            var property = _view.PreviewFields[i];
            PreviewColumns.Columns.Add(new GridViewColumn
            {
                Header = GetDisplayName(property),
                DisplayMemberBinding = new Binding($"[{i}]") { Mode = BindingMode.OneWay }
            });
        }
        PreviewList.ItemsSource = result.PreviewRows.Select(row => _view.PreviewFields.Select(p => PreviewValue(p, row)).ToArray()).ToArray();
        ResizeColumns();
        ResultsPanel.Visibility = Visibility.Visible;
        MinHeight = Math.Min(430, MaxHeight);
        CloseButton.Content = Labels.DB_BackToResults;
        UpdateResultView();
    }

    private static string PreviewValue(PropertyInfo property, object row)
    {
        try { return GenericQueryView.FormatValue(property.GetValue(row)); }
        catch (TargetInvocationException) { return "—"; }
    }

    private void PreviewList_SizeChanged(object sender, SizeChangedEventArgs e) => ResizeColumns();

    private void ResizeColumns()
    {
        var columns = PreviewColumns.Columns;
        if (columns.Count == 0) return;
        double available = PreviewList.ActualWidth - SystemParameters.VerticalScrollBarWidth - 8;
        double Weight(PropertyInfo p) => p.Name == nameof(IEntity.Id) ? 0.65 : p == _view.DateField ? 1.8 : 1;
        double unit = available / _view.PreviewFields.Sum(Weight);
        for (int i = 0; i < columns.Count; i++)
            columns[i].Width = Math.Floor(Math.Max(unit, 98) * Weight(_view.PreviewFields[i]));
    }

    private void SqlToggle_Changed(object sender, RoutedEventArgs e) => UpdateResultView();

    private void UpdateResultView()
    {
        bool sql = SqlToggle.IsChecked == true;
        bool empty = PreviewList.Items.Count == 0;
        PreviewList.Visibility = !sql && !empty ? Visibility.Visible : Visibility.Collapsed;
        EmptyResults.Visibility = !sql && empty ? Visibility.Visible : Visibility.Collapsed;
        SqlText.Visibility = sql ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HideResults()
    {
        PreviewList.ItemsSource = null;
        SqlText.Clear();
        ResultsPanel.Visibility = Visibility.Collapsed;
        MinHeight = 245;
        CloseButton.Content = Labels.DB_Close;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _queryLifetime.Cancel();
        _queryLifetime.Dispose();
        base.OnClosed(e);
    }

    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (MoreButton.ContextMenu == null)
            return;

        MoreButton.ContextMenu.PlacementTarget = MoreButton;
        MoreButton.ContextMenu.Placement = PlacementMode.Bottom;
        MoreButton.ContextMenu.IsOpen = true;
    }

    private void MoreMenu_Opened(object sender, RoutedEventArgs e)
    {
        var maintenanceVisibility = GenericQueryBase.IsReadOnly ? Visibility.Collapsed : Visibility.Visible;
        TableMaintenanceMenuSeparator.Visibility = maintenanceVisibility;
        TableMaintenanceMenuItem.Visibility = maintenanceVisibility;
        TruncateTableMenuItem.Visibility = GenericQueryBase.SupportsTruncateTable ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DeleteAll_Click(object sender, RoutedEventArgs e)
    {
        if (GenericQueryBase.IsReadOnly) return;
        if (MessageBox.Show(Labels.DB_ClearTableConfirm, Labels.DB_TableMaintenance,
            MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        RunTableOperation(GenericQueryBase.DeleteAll);
    }

    private void TruncateTable_Click(object sender, RoutedEventArgs e)
    {
        if (GenericQueryBase.IsReadOnly || !GenericQueryBase.SupportsTruncateTable) return;
        if (MessageBox.Show(Labels.DB_TruncateTableConfirm, Labels.DB_TableMaintenance,
            MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        RunTableOperation(GenericQueryBase.TruncateTable);
    }

    private void RunTableOperation(Action operation)
    {
        if (GenericQueryBase.IsReadOnly) return;
        try
        {
            operation();
            HideResults();
            SetStatus(Labels.DB_Success);
        }
        catch (Exception ex)
        {
            SetStatus(string.Format(Labels.DB_OperationFailed, ex.Message), error: true);
        }
    }
}
