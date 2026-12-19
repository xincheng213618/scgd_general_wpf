using ColorVision.Themes;
using ColorVision.UI.Menus;
using ColorVision.Engine;
using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using DatabaseResources = ColorVision.Database.Properties.Resources;
using EngineResources = ColorVision.Engine.Properties.Resources;

namespace ColorVision.Database
{
    public class ExportMySqlTool : MenuItemBase
    {
        public override string OwnerGuid => MenuItemConstants.View;
        public override string GuidId => nameof(ExportMySqlTool);
        public override string Header => ColorVision.UI.Properties.Resources.MysqlTool;
        public override int Order => 20;

        public override void Execute()
        {
            new MySqlToolWindow() { Owner = WindowHelpers.GetActiveWindow(), WindowStartupLocation = WindowStartupLocation.CenterOwner }.Show();
        }
    }


    /// <summary>
    /// MySqlToolWindow.xaml 的交互逻辑
    /// </summary>
    public partial class MySqlToolWindow : Window
    {
        private ListCollectionView _backupsView = null!;
        private ListBoxItem? _renameItem;
        private string _sortProperty = nameof(MysqlBack.CreationTime);
        private ListSortDirection _sortDirection = ListSortDirection.Descending;

        public static MySqlControl MySqlControl => MySqlControl.GetInstance();

        public MySqlToolWindow()
        {
            InitializeComponent();
            this.ApplyCaption();
        }

        private void Window_Initialized(object sender, EventArgs e)
        {
            var manager = MySqlLocalServicesManager.GetInstance();
            DataContext = manager;
            _backupsView = new ListCollectionView(manager.Backups)
            {
                Filter = item => item is MysqlBack backup && IsSqlBackup(backup.FilePath)
            };
            BackupList.ItemsSource = _backupsView;
            ApplySort();

            void CanUseFile(object sender, CanExecuteRoutedEventArgs e) =>
                e.CanExecute = _renameItem == null && BackupList.SelectedItem is MysqlBack;

            BackupList.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (_, _) =>
            {
                if (BackupList.SelectedItem is MysqlBack backup)
                    Clipboard.SetFileDropList(new StringCollection { backup.FilePath });
            }, CanUseFile));

            BackupList.CommandBindings.Add(new CommandBinding(ApplicationCommands.Delete, (_, _) =>
            {
                if (BackupList.SelectedItem is not MysqlBack backup) return;
                File.Delete(backup.FilePath);
                manager.Backups.Remove(backup);
            }, CanUseFile));
        }

        private static bool IsSqlBackup(string filePath) =>
            string.Equals(Path.GetExtension(filePath), ".sql", StringComparison.OrdinalIgnoreCase);

        private void Sort_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string propertyName }) return;
            _sortDirection = _sortProperty == propertyName && _sortDirection == ListSortDirection.Ascending
                ? ListSortDirection.Descending : ListSortDirection.Ascending;
            _sortProperty = propertyName;
            ApplySort();
        }

        private void ApplySort()
        {
            using (_backupsView.DeferRefresh())
            {
                _backupsView.SortDescriptions.Clear();
                _backupsView.SortDescriptions.Add(new SortDescription(_sortProperty, _sortDirection));
            }

            string arrow = _sortDirection == ListSortDirection.Ascending ? " ↑" : " ↓";
            TimeSort.Content = EngineResources.CreateDate + (_sortProperty == nameof(MysqlBack.CreationTime) ? arrow : "");
            NameSort.Content = EngineResources.FileName_Mysql + (_sortProperty == nameof(MysqlBack.Name) ? arrow : "");
        }

        private void BackupItem_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            // Buttons consume MouseDown before ListBoxItem handles it. Select the
            // visible file first, including right-clicks and the rename action.
            if (sender is ListBoxItem item) item.IsSelected = true;
        }

        private void BackupList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_renameItem != null && _renameItem.Content != BackupList.SelectedItem)
                EndRename();
        }

        private void BackupList_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F2 && BackupList.SelectedItem is MysqlBack backup)
                BeginRename(backup);
            else if (e.Key == Key.Escape && _renameItem != null)
                EndRename();
            else
                return;
            e.Handled = true;
        }

        private void RenameBackup_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: MysqlBack backup })
                BeginRename(backup);
        }

        private void BeginRename(MysqlBack backup)
        {
            BackupList.SelectedItem = backup;
            if (_renameItem != null || BackupList.ItemContainerGenerator.ContainerFromItem(backup) is not ListBoxItem item)
                return;
            _renameItem = item;
            // A sort refresh replaces the ListBoxItem that owns the edit buffer.
            TimeSort.IsEnabled = NameSort.IsEnabled = false;
            item.ContextMenu = null;
            item.ContentTemplate = (DataTemplate)FindResource("BackupRename");
            BackupList.ScrollIntoView(backup);
        }

        private void RenameInput_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is not TextBox { DataContext: MysqlBack backup } input) return;
            input.Text = Path.GetFileNameWithoutExtension(backup.Name);
            input.Focus();
            input.SelectAll();
        }

        private void RenameInput_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || sender is not TextBox input) return;
            e.Handled = true;
            SaveRename(input);
        }

        private void SaveRename_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { CommandParameter: TextBox input }) SaveRename(input);
        }

        private void CancelRename_Click(object sender, RoutedEventArgs e) => EndRename();

        private void EndRename()
        {
            if (_renameItem is not { } item) return;
            _renameItem = null;
            TimeSort.IsEnabled = NameSort.IsEnabled = true;
            item.ClearValue(ContentControl.ContentTemplateProperty);
            item.ClearValue(ContextMenuProperty);
            if (item.IsSelected) item.Focus();
        }

        private void SaveRename(TextBox input)
        {
            if (input.DataContext is not MysqlBack backup || _renameItem?.Content != backup) return;
            if (!TryGetRenameTarget(backup, input.Text, out string targetPath, out string error))
            {
                MessageBox.Show(this, error, EngineLocalization.Get("重命名备份"), MessageBoxButton.OK, MessageBoxImage.Warning);
                input.Focus();
                return;
            }

            string sourcePath = Path.GetFullPath(backup.FilePath);
            if (string.Equals(sourcePath, targetPath, StringComparison.Ordinal))
            {
                EndRename();
                return;
            }

            try
            {
                File.Move(sourcePath, targetPath);
                backup.FilePath = targetPath;
                backup.Name = Path.GetFileName(targetPath);
                EndRename();
                _backupsView.Refresh();
                BackupList.SelectedItem = backup;
                BackupList.ScrollIntoView(backup);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                MessageBox.Show(this, EngineLocalization.Format($"重命名失败：{ex.Message}"), EngineLocalization.Get("重命名备份"), MessageBoxButton.OK, MessageBoxImage.Error);
                input.Focus();
            }
        }

        private static bool TryGetRenameTarget(MysqlBack backup, string input, out string targetPath, out string error)
        {
            targetPath = string.Empty;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(input))
            {
                error = EngineLocalization.Get("备份名称不能为空。");
                return false;
            }

            if (!string.Equals(input, input.Trim(), StringComparison.Ordinal))
            {
                error = EngineLocalization.Get("备份名称不能以空格开头或结尾。");
                return false;
            }

            string name = input;
            if (name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
                name = name[..^4];

            if (string.IsNullOrWhiteSpace(name))
            {
                error = EngineLocalization.Get("备份名称不能为空。");
                return false;
            }

            if (name.Length + ".sql".Length > 255)
            {
                error = EngineLocalization.Get("备份名称过长，请缩短后重试。");
                return false;
            }

            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.') || name.EndsWith(' '))
            {
                error = EngineLocalization.Get("备份名称包含 Windows 文件名不允许的字符或结尾。");
                return false;
            }

            string reservedName = name.Split('.')[0];
            string[] reservedNames = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];
            if (reservedNames.Contains(reservedName, StringComparer.OrdinalIgnoreCase))
            {
                error = EngineLocalization.Get("该名称是 Windows 保留文件名，请使用其他名称。");
                return false;
            }

            try
            {
                var manager = MySqlLocalServicesManager.GetInstance();
                string backupDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(manager.BackupPath));
                string sourcePath = Path.GetFullPath(backup.FilePath);
                if (!File.Exists(sourcePath) || !IsSqlBackup(sourcePath) ||
                    !string.Equals(Path.GetDirectoryName(sourcePath), backupDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    error = EngineLocalization.Get("只能重命名备份目录中的 SQL 文件。");
                    return false;
                }

                string candidateTargetPath = Path.GetFullPath(Path.Combine(backupDirectory, $"{name}.sql"));
                if (!IsSqlBackup(candidateTargetPath) ||
                    !string.Equals(Path.GetDirectoryName(candidateTargetPath), backupDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    error = EngineLocalization.Get("目标文件名超出了备份目录。");
                    return false;
                }

                bool isSameFile = string.Equals(sourcePath, candidateTargetPath, StringComparison.OrdinalIgnoreCase);
                if (!isSameFile && (File.Exists(candidateTargetPath) || manager.Backups.Any(item =>
                    !ReferenceEquals(item, backup) &&
                    string.Equals(Path.GetFullPath(item.FilePath), candidateTargetPath, StringComparison.OrdinalIgnoreCase))))
                {
                    error = EngineLocalization.Get("同名备份已经存在，请使用其他名称。");
                    return false;
                }

                targetPath = candidateTargetPath;
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or PathTooLongException)
            {
                error = EngineLocalization.Format($"备份名称无效：{ex.Message}");
                return false;
            }
        }

        private void OpenCleanupWindow_Click(object sender, RoutedEventArgs e)
        {
            DatabaseCleanupWindow.OpenWindow();
        }

        private async void InitializeTables_Click(object sender, RoutedEventArgs e)
        {
            MessageBoxResult confirmation = MessageBox.Show(
                this,
                $"{DatabaseResources.MenuMySqlInitTables}\r\n\r\n{EngineResources.ResetDatabasePrompt}",
                EngineResources.Engine_Msg_ConfirmResetTitle,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirmation != MessageBoxResult.Yes)
                return;

            InitializeTablesButton.IsEnabled = false;
            try
            {
                await MySqlTableInitializer.InitializeWithNotificationAsync(this);
            }
            finally
            {
                InitializeTablesButton.IsEnabled = true;
            }
        }

    }
}
