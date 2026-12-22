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
    private bool _showHistory;
    private string _search = string.Empty;

    public static void ShowCloudDrive()
    {
        _window ??= new CloudDriveWindow();
        if (Application.Current?.GetActiveWindow() is { IsVisible: true } owner && owner != _window && owner is not RbacManagerWindow)
            _window.Owner = owner;
        if (_window.IsVisible) _window.SelectOpeningView();
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    /// <summary>Opens the existing queue with selected source files; upload starts from the cloud window.</summary>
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
        if (item.IsComplete) SearchBox.Clear();
        (item.IsComplete ? HistoryTab : QueueTab).IsChecked = true;
        _view.Refresh();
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
        _view.IsLiveFiltering = true;
        FilesList.ItemsSource = _view;
        ((INotifyCollectionChanged)_view).CollectionChanged += ViewCollectionChanged;
        _manager.PropertyChanged += ManagerPropertyChanged;

        _expiryTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(30) };
        _expiryTimer.Tick += (_, _) => RefreshShareAvailability();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) SelectOpeningView();
            UpdateExpiryTimer();
        };
        SelectOpeningView();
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

    private void SelectOpeningView() => (_manager.IsBusy ? QueueTab : HistoryTab).IsChecked = true;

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
            QueueTab.IsChecked = true;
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
        QueueTab.IsChecked = true;
        await _manager.UploadAsync();
    }

    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        var selection = FilesList.SelectedItems.OfType<CloudDriveItem>().ToArray();
        if (selection.Length > 0)
            await _manager.UploadSelectedAsync(selection);
    }

    private void Pause_Click(object sender, RoutedEventArgs e) => _manager.Pause();
    private void Hide_Click(object sender, RoutedEventArgs e) => Hide();

    private bool MatchesView(object item) =>
        item is CloudDriveItem file && file.IsComplete == _showHistory &&
        (!_showHistory || file.DisplayName.Contains(_search, StringComparison.CurrentCultureIgnoreCase));

    private void View_Changed(object sender, RoutedEventArgs e)
    {
        if (_view != null)
            UpdateView();
    }

    private void UpdateView()
    {
        _showHistory = HistoryTab.IsChecked == true;
        FilesList.ItemTemplate = (DataTemplate)FindResource(_showHistory ? "HistoryRow" : "QueueRow");
        RemoveButton.Content = LocalizedText.Get(_showHistory ? "移除本机记录" : "移出队列");
        _view.Refresh();
        UpdateEmptyText();
        UpdateExpiryTimer();
        UpdateActions();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        _search = SearchBox.Text.Trim();
        if (_view == null || !_showHistory) return;
        _view.Refresh();
        UpdateEmptyText();
    }

    private void UpdateEmptyText() => EmptyText.Text = LocalizedText.Get(!_showHistory
        ? "拖入文件或文件夹，或使用上方按钮添加。"
        : _search.Length == 0 ? "暂无上传记录。" : "没有匹配的上传记录。");

    private void UpdateExpiryTimer()
    {
        if (_showHistory && IsVisible)
        {
            RefreshShareAvailability();
            _expiryTimer.Start();
        }
        else
        {
            _expiryTimer.Stop();
        }
    }

    private void RefreshShareAvailability()
    {
        foreach (var item in _view.OfType<CloudDriveItem>())
            item.RefreshShareAvailability();
    }

    private void ManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CloudDriveManager.IsBusy)) UpdateActions();
    }

    private void ViewCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateActions();
    private void Selection_Changed(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private void UpdateActions()
    {
        bool hasSelection = FilesList.SelectedItems.Count > 0;
        RemoveButton.IsEnabled = _manager.IsIdle && hasSelection;
        RetryButton.IsEnabled = _manager.IsIdle && !_showHistory && hasSelection;
        StartButton.IsEnabled = _manager.IsIdle && (_showHistory ? _manager.Items.Any(item => !item.IsComplete) : _view.Count > 0);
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

        string? confirmation = _showHistory
            ? LocalizedText.Format($"移除 {selection.Length} 条本机记录？已经发出的分享链接在原有效期内仍可使用。")
            : selection.Any(item => item.Offset > 0 || !string.IsNullOrEmpty(item.UploadId))
                ? LocalizedText.Format($"移出选中的 {selection.Length} 项？本机续传记录将一并移除。")
                : null;
        if (confirmation != null && MessageBox.Show(this, confirmation, (string)RemoveButton.Content,
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        try { _manager.RemoveRecords(selection); }
        catch (Exception ex) { ShowError(ex); }
    }

    private void ShowError(Exception ex) => MessageBox.Show(this, ex.Message, LocalizedText.Get("云盘"), MessageBoxButton.OK, MessageBoxImage.Warning);
}
