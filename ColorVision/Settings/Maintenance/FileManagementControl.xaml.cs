using ColorVision.Common.Utilities;
using ColorVision.UI.Maintenance;
using ColorVision.Themes;
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace ColorVision.Settings.Maintenance;

public partial class FileManagementControl : UserControl
{
    public StorageMaintenanceViewModel ViewModel { get; }

    public FileManagementControl(StorageMaintenanceViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
    }

    internal async System.Threading.Tasks.Task ScanAsync()
    {
        FileSearch.Clear();
        bool selectInitial = CategoriesList.SelectedItem == null;
        if (selectInitial) CategoriesList.SelectedItem = ViewModel.Items.FirstOrDefault();
        await ViewModel.ScanAsync();
        if (!selectInitial) return;
        var initial = ViewModel.IncludedItems.FirstOrDefault(item => item.HasFiles)
            ?? ViewModel.IncludedItems.FirstOrDefault() ?? ViewModel.Items.FirstOrDefault(item => item.CanClean);
        if (initial != null) FocusCategory(initial);
    }

    private async void Scan_Click(object sender, RoutedEventArgs e) => await ScanAsync();

    internal void FocusCategory(StorageCleanupItem item)
    {
        FileSearch.Clear();
        CategoriesList.SelectedItem = item;
        CategoriesList.ScrollIntoView(item);
    }

    private void Category_Changed(object sender, SelectionChangedEventArgs e) => FileSearch.Clear();

    private async void Retention_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel.IsBusy || sender is not ComboBox { DataContext: StorageCleanupItem item, SelectedItem: int days }
            || !item.HasRetention || days == item.RetentionDays) return;
        item.RetentionDays = days;
        FileSearch.Clear();
        await ViewModel.ScanAsync(item);
    }

    private void ResetSelection_Click(object sender, RoutedEventArgs e) => ViewModel.ResetSelection();

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in ViewModel.Items) item.IsSelected = false;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => ViewModel.Cancel();

    private void OpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not StorageCleanupItem item) return;
        string[] directories = item.SourceDirectories.Where(Directory.Exists).ToArray();
        if (directories.Length == 1) { OpenLocation(directories[0]); return; }
        if (directories.Length == 0) { ShowMessage(MaintenanceText.FileGone); return; }
        var menu = new ContextMenu { PlacementTarget = button };
        foreach (string directory in directories)
        {
            var entry = new MenuItem { Header = directory };
            entry.Click += (_, _) => OpenLocation(directory);
            menu.Items.Add(entry);
        }
        menu.IsOpen = true;
    }

    private void OpenLocation(string path)
    {
        try { PlatformHelper.OpenFolder(path); }
        catch (Exception ex) { ViewModel.Status = string.Format(MaintenanceText.Failed, ex.Message); }
    }
    private async void CleanSelected_Click(object sender, RoutedEventArgs e) => await ConfirmAndClean(ViewModel.IncludedItems.ToArray());

    private async void CleanItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is StorageCleanupItem item && item.CanClean)
            await ConfirmAndClean([item]);
    }

    private async System.Threading.Tasks.Task ConfirmAndClean(IReadOnlyList<StorageCleanupItem> items)
    {
        if (ViewModel.IsBusy || items.Count == 0 || FileSearch.Text.Length != 0) return;
        var confirmed = items.Select(item => item.Snapshot).ToArray();
        var dialog = new CleanupConfirmationWindow(items) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        // A modal window pumps dispatcher messages, including requests to reactivate and rescan.
        if (ViewModel.IsBusy || items.Where((item, index) => !ReferenceEquals(item.Snapshot, confirmed[index])).Any())
        {
            ShowMessage(MaintenanceText.ProposalChanged);
            return;
        }
        FileSearch.Clear();
        await ViewModel.CleanupAsync(items);
    }

    private void Find_CanExecute(object sender, System.Windows.Input.CanExecuteRoutedEventArgs e) =>
        e.CanExecute = FileSearch is { IsVisible: true, IsEnabled: true };

    private void Find_Executed(object sender, System.Windows.Input.ExecutedRoutedEventArgs e)
    {
        FileSearch.Focus();
        FileSearch.SelectAll();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e) => FileSearch.Clear();

    private void Search_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape) FileSearch.Clear();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        string query = FileSearch.Text;
        FileGrid.Items.Filter = query.Length == 0 ? null : value =>
            value is FileMaintenanceEntry file && file.FullPath.Contains(query, StringComparison.OrdinalIgnoreCase);
        SearchSummary.Visibility = query.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        SearchSummary.Text = string.Format(MaintenanceText.FilterNotice, FileGrid.Items.Count);
    }

    private void FileMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
            foreach (MenuItem item in menu.Items) item.IsEnabled = FileGrid.SelectedItem is FileMaintenanceEntry;
    }

    private void File_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton == System.Windows.Input.MouseButton.Left && sender is DataGridRow { Item: FileMaintenanceEntry file }) LocateFile(file);
    }

    private void LocateFile_Click(object sender, RoutedEventArgs e)
    {
        if (FileGrid.SelectedItem is FileMaintenanceEntry file) LocateFile(file);
    }

    private void LocateFile(FileMaintenanceEntry file)
    {
        if (!File.Exists(file.FullPath)) { ShowMessage(MaintenanceText.FileGone); return; }
        try { PlatformHelper.OpenFolderAndSelectFile(file.FullPath); }
        catch (Exception ex) { ShowMessage(string.Format(MaintenanceText.Failed, ex.Message)); }
    }

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (FileGrid.SelectedItem is not FileMaintenanceEntry file) return;
        try { Clipboard.SetText(file.FullPath); }
        catch (Exception ex) { ShowMessage(string.Format(MaintenanceText.Failed, ex.Message)); }
    }

    private void Warnings_Click(object sender, RoutedEventArgs e) => ShowDetails(MaintenanceText.Warnings,
        new TextBox { Text = string.Join(Environment.NewLine, ViewModel.Issues), IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(14) });

    private void ShowDetails(string title, UIElement content)
    {
        var window = new Window { Title = title, Width = 900, Height = 520, MinWidth = 650, MinHeight = 320, Content = content, Owner = Window.GetWindow(this), WindowStartupLocation = WindowStartupLocation.CenterOwner };
        window.SetResourceReference(Window.BackgroundProperty, "GlobalBackground");
        window.SetResourceReference(Window.ForegroundProperty, "GlobalTextBrush");
        window.ApplyCaption();
        window.ShowDialog();
    }

    private void ShowMessage(string message) => MessageBox.Show(Window.GetWindow(this), message, MaintenanceText.FileManagement, MessageBoxButton.OK, MessageBoxImage.Information);
}

public sealed class RetentionLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is int days ? StorageCleanupItem.RetentionLabel(days) : string.Empty;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class FileEntryConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        long length => StorageCleanupItem.FormatBytes(length),
        string path => Path.GetFileName(path),
        _ => string.Empty
    };
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
