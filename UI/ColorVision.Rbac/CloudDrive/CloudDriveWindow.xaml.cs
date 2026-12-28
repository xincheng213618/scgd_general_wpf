using LocalizedText = global::ColorVision.Rbac.DisplayText;
using ColorVision.Themes;
using Microsoft.Win32;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace ColorVision.Rbac.CloudDrive;

public partial class CloudDriveWindow : Window
{
    private static CloudDriveWindow? _window;
    private readonly CloudDriveManager _manager;
    private readonly ListCollectionView _view;
    private readonly DispatcherTimer _expiryTimer;
    private string _search = string.Empty;

    public static void ShowCloudDrive()
    {
        _window ??= new CloudDriveWindow();
        if (Application.Current?.GetActiveWindow() is { IsVisible: true } owner && owner != _window && owner is not RbacManagerWindow)
            _window.Owner = owner;
        if (_window.IsVisible) _window.ShowAll();
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    /// <summary>Opens Cloud Drive and automatically uploads the newly added paths.</summary>
    public static void ShowCloudDrive(IEnumerable<string> paths)
    {
        ShowCloudDrive();
        _window!.AddPaths(paths);
    }

    public static void ShowTransfer(CloudDriveItem item)
    {
        ShowCloudDrive();
        _window!.SelectTransfer(item);
    }

    public void SelectTransfer(CloudDriveItem item)
    {
        if (!_manager.Items.Contains(item)) return;
        ShowAll();
        FilesList.SelectedItem = item;
        FilesList.ScrollIntoView(item);
    }

    public CloudDriveWindow(CloudDriveManager? manager = null)
    {
        _manager = manager ?? CloudDriveManager.Instance;
        InitializeComponent();
        DataContext = _manager;
        this.ApplyCaption();

        _view = new ListCollectionView(_manager.Items) { Filter = MatchesView };
        _view.LiveFilteringProperties.Add(nameof(CloudDriveItem.IsComplete));
        _view.LiveFilteringProperties.Add(nameof(CloudDriveItem.IsFailed));
        _view.LiveFilteringProperties.Add(nameof(CloudDriveItem.ShareUrl));
        _view.IsLiveFiltering = true;
        FilesList.ItemsSource = _view;
        ((INotifyCollectionChanged)_view).CollectionChanged += ViewCollectionChanged;
        _manager.PropertyChanged += ManagerPropertyChanged;

        _expiryTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(30) };
        _expiryTimer.Tick += (_, _) => RefreshShareAvailability();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                ShowAll();
                RefreshShareAvailability();
                _expiryTimer.Start();
            }
            else _expiryTimer.Stop();
        };
        UpdateView();
        Loaded += async (_, _) => await _manager.RefreshCapabilitiesAsync();
        Closed += (_, _) =>
        {
            _expiryTimer.Stop();
            _manager.PropertyChanged -= ManagerPropertyChanged;
            ((INotifyCollectionChanged)_view).CollectionChanged -= ViewCollectionChanged;
            _view.IsLiveFiltering = false;
            _view.DetachFromSourceCollection();
            if (ReferenceEquals(_window, this)) _window = null;
        };
        Closing += (_, e) =>
        {
            if (!_manager.IsBusy) return;
            e.Cancel = true;
            Hide();
        };
    }

    private void ShowAll()
    {
        FilterAll.IsChecked = true;
        SearchBox.Clear();
    }

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Multiselect = true, Title = LocalizedText.Get("选择要分享的文件"), Filter = LocalizedText.Get("所有文件|*.*") };
        if (dialog.ShowDialog(this) == true) AddPaths(dialog.FileNames);
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Multiselect = true, Title = LocalizedText.Get("选择要打包分享的文件夹") };
        if (dialog.ShowDialog(this) == true) AddPaths(dialog.FolderNames);
    }

    private bool AddPaths(IEnumerable<string> paths)
    {
        try
        {
            _manager.AddPaths(paths);
            ShowAll();
            if (_view.Count > 0)
                FilesList.ScrollIntoView(_view.GetItemAt(0));
            return true;
        }
        catch (Exception ex)
        {
            ShowError(ex);
            return false;
        }
    }

    private void Files_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = e.AllowedEffects & DragDropEffects.Copy;
        e.Handled = true;
    }

    private void Files_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = (e.AllowedEffects & DragDropEffects.Copy) != 0 &&
            e.Data.GetData(DataFormats.FileDrop) is string[] paths && AddPaths(paths)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        // Snapshot the visible tasks before live filtering removes items as they finish.
        await UploadItemsAsync(_view.OfType<CloudDriveItem>());
    }

    private async void Retry_Click(object sender, RoutedEventArgs e) =>
        await UploadItemsAsync(FilesList.SelectedItems.OfType<CloudDriveItem>());

    private async void UploadItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: CloudDriveItem item })
            await UploadItemsAsync([item]);
    }

    private bool CanUpload(CloudDriveItem item) => !item.IsComplete && !_manager.IsScheduled(item);

    private async Task UploadItemsAsync(IEnumerable<CloudDriveItem> items)
    {
        var selection = items.Where(CanUpload).ToArray();
        if (selection.Length == 0) return;
        var upload = _manager.UploadSelectedAsync(selection);
        UpdateActions();
        await upload;
        UpdateActions();
    }

    private void Pause_Click(object sender, RoutedEventArgs e) => _manager.Pause();
    private void Hide_Click(object sender, RoutedEventArgs e) => Hide();

    private bool MatchesView(object item)
    {
        if (item is not CloudDriveItem file) return false;
        if (FilterActive.IsChecked == true && (file.IsComplete || file.IsFailed)) return false;
        if (FilterCompleted.IsChecked == true && !file.IsComplete) return false;
        if (FilterFailed.IsChecked == true && !file.IsFailed) return false;
        return _search.Length == 0 || file.DisplayName.Contains(_search, StringComparison.CurrentCultureIgnoreCase)
            || file.ShareUrl.Contains(_search, StringComparison.OrdinalIgnoreCase);
    }

    private void View_Changed(object sender, RoutedEventArgs e) => UpdateView();

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        _search = SearchBox.Text.Trim();
        UpdateView();
    }

    private void Find_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        SearchBox.Clear();
        e.Handled = true;
    }

    private void UpdateView()
    {
        if (_view == null) return;
        _view.Refresh();
        EmptyText.Text = LocalizedText.Get(FilterAll.IsChecked == true && _search.Length == 0
            ? "拖入文件或文件夹即可上传，多个任务会自动排队。" : "没有匹配的上传记录。");
        UpdateActions();
    }

    private void RefreshShareAvailability()
    {
        foreach (var item in _manager.Items)
            if (item.IsComplete) item.RefreshShareAvailability();
    }

    private void ManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CloudDriveManager.IsBusy)) UpdateActions();
    }

    private void ViewCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateActions();
    private void Selection_Changed(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private void UpdateActions()
    {
        var selected = FilesList.SelectedItems.OfType<CloudDriveItem>();
        RemoveButton.IsEnabled = _manager.IsIdle && FilesList.SelectedItems.Count > 0;
        RetryButton.IsEnabled = selected.Any(CanUpload);
        StartButton.IsEnabled = _manager.IsIdle && _view.OfType<CloudDriveItem>().Any(CanUpload);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: CloudDriveItem item } || !CheckShare(item)) return;
        try
        {
            Clipboard.SetText(item.ShareUrl);
            _manager.ReportLinkCopied();
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void ShowShare_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: CloudDriveItem item } || !CheckShare(item)) return;
        try { new CloudDriveShareWindow(item) { Owner = this }.ShowDialog(); }
        catch (Exception ex) { ShowError(ex); }
    }

    private bool CheckShare(CloudDriveItem item)
    {
        if (item.CanShare) return true;
        item.RefreshShareAvailability();
        return false;
    }

    private void FilesList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || !RemoveButton.IsEnabled) return;
        e.Handled = true;
        RemoveSelection();
    }

    private void Remove_Click(object sender, RoutedEventArgs e) => RemoveSelection();

    private void RemoveSelection()
    {
        if (_manager.IsBusy) return;
        var selection = FilesList.SelectedItems.OfType<CloudDriveItem>().ToArray();
        if (selection.Length == 0) return;

        int completed = selection.Count(item => item.IsComplete);
        int unfinished = selection.Length - completed;
        string? confirmation = null;
        if (completed > 0 && unfinished > 0)
            confirmation = LocalizedText.Format($"移除 {completed} 条已完成记录和 {unfinished} 个未完成任务？本机断点将被移除，已分享的链接仍按原期限有效。");
        else if (completed > 0)
            confirmation = LocalizedText.Format($"移除 {completed} 条本机记录？已经发出的分享链接在原有效期内仍可使用。");
        else if (selection.Any(item => item.ConfirmedBytes > 0 || !string.IsNullOrEmpty(item.UploadId)))
            confirmation = LocalizedText.Format($"移出选中的 {unfinished} 项？本机续传记录将一并移除。");
        if (confirmation != null && MessageBox.Show(this, confirmation, (string)RemoveButton.Content,
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        try { _manager.RemoveRecords(selection); }
        catch (Exception ex) { ShowError(ex); }
    }

    private void ShowError(Exception ex) => MessageBox.Show(this, ex.Message, LocalizedText.Get("云盘"), MessageBoxButton.OK, MessageBoxImage.Warning);
}
