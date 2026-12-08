using ColorVision.UI;
using log4net;
using Microsoft.Win32;
using Spectrum.Configs;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LocalizedText = global::Spectrum.DisplayText;

namespace Spectrum.Calibration
{
    public partial class CalibrationGroupWindow : Window
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(CalibrationGroupWindow));

        private readonly SpectrometerManager _manager;
        private readonly CalibrationGroupConfig _workingConfig;
        private readonly string _serialNumber;
        private bool _updatingSelection = true;
        private bool _hasUnsavedChanges;
        private bool _saveInProgress;

        public CalibrationGroupWindow(SpectrometerManager manager)
        {
            _manager = manager;
            _serialNumber = manager.SerialNumber;
            _workingConfig = manager.CalibrationGroupConfig.Clone();

            InitializeComponent();
            ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(this);
            ComboBoxGroups.ItemsSource = _workingConfig.Groups;
            SelectGroup(_workingConfig.ActiveGroup ?? _workingConfig.Groups.FirstOrDefault());
            TextConfigPath.Text = string.IsNullOrEmpty(_serialNumber)
                ? LocalizedText.Get("设备未连接，SN未知")
                : CalibrationGroupConfig.GetConfigFilePath(_serialNumber);
        }

        private CalibrationGroup? SelectedGroup => ComboBoxGroups.SelectedItem as CalibrationGroup;

        private void SelectGroup(CalibrationGroup? group)
        {
            _updatingSelection = true;
            ComboBoxGroups.SelectedItem = group;
            _updatingSelection = false;
            UpdateGroupDetail();
        }

        private void UpdateGroupDetail()
        {
            CalibrationGroup? group = SelectedGroup;
            FileFields.DataContext = group;
            FileFields.IsEnabled = group != null;
            BtnRenameGroup.IsEnabled = group != null;
            BtnRemoveGroup.IsEnabled = group != null && _workingConfig.Groups.Count > 1;
            BtnSave.IsEnabled = group != null;

            var positions = new List<FilterWheelPosition> { new(-1, LocalizedText.Get("无关联")) };
            for (int position = 0; position <= 4; position++)
            {
                string? name = _manager.FilterWheelConfig.GetHoleName(position);
                positions.Add(new(position, string.IsNullOrWhiteSpace(name) ? position.ToString() : $"{position}: {name}"));
            }

            int selectedPosition = group?.FilterWheelPosition ?? -1;
            if (selectedPosition is < -1 or > 4)
                positions.Add(new(selectedPosition, string.Format(LocalizedText.Get("CalibrationGroup_UnmappedPosition"), selectedPosition)));

            _updatingSelection = true;
            ComboBoxFilterWheelPosition.ItemsSource = positions;
            ComboBoxFilterWheelPosition.SelectedValue = selectedPosition;
            ComboBoxFilterWheelPosition.IsEnabled = group != null;
            _updatingSelection = false;

            if (group != null)
            {
                _workingConfig.ActiveGroupName = group.GroupName;
                ValidateWavelength(group.WavelengthFile);
                ValidateMaguide(group.MaguideFile);
            }
            else
            {
                TextWavelengthStatus.Text = string.Empty;
                TextMaguideStatus.Text = string.Empty;
            }
        }

        private sealed record FilterWheelPosition(int Position, string Label);

        private void MarkUnsaved()
        {
            if (_hasUnsavedChanges) return;
            _hasUnsavedChanges = true;
            Title = LocalizedText.Get("标定文件分组管理 *");
            SaveHintText.Text = LocalizedText.Get("CalibrationGroup_SaveHint");
        }

        private void ComboBoxGroups_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingSelection) return;
            UpdateGroupDetail();
            MarkUnsaved();
        }

        private void BtnAddGroup_Click(object sender, RoutedEventArgs e)
        {
            int index = _workingConfig.Groups.Count;
            string suggestedName;
            do
            {
                suggestedName = $"Group{index++}";
            }
            while (GroupNameExists(suggestedName, null));

            string? name = PromptGroupName(LocalizedText.Get("添加分组"), suggestedName);
            if (name == null) return;

            var group = new CalibrationGroup
            {
                GroupName = name,
                WavelengthFile = _manager.WavelengthFile,
                MaguideFile = _manager.MaguideFile
            };
            _workingConfig.Groups.Add(group);
            SelectGroup(group);
            MarkUnsaved();
        }

        private void BtnRenameGroup_Click(object sender, RoutedEventArgs e)
        {
            if (SelectedGroup is not { } group) return;
            string? name = PromptGroupName(LocalizedText.Get("CalibrationGroup_Rename"), group.GroupName, group);
            if (name == null || name == group.GroupName) return;

            group.GroupName = name;
            _workingConfig.ActiveGroupName = name;
            MarkUnsaved();
        }

        private bool GroupNameExists(string name, CalibrationGroup? renamedGroup)
            => _workingConfig.Groups.Any(group => !ReferenceEquals(group, renamedGroup)
                && string.Equals(group.GroupName?.Trim(), name, StringComparison.OrdinalIgnoreCase));

        private string? PromptGroupName(string title, string initialName, CalibrationGroup? renamedGroup = null)
        {
            var dialog = new Window
            {
                Owner = this,
                Title = title,
                Width = 400,
                SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            dialog.SetResourceReference(BackgroundProperty, "GlobalBackground");
            ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(dialog);

            var panel = new StackPanel { Margin = new Thickness(20) };
            var label = new TextBlock { Text = LocalizedText.Get("分组名称") };
            label.SetResourceReference(TextBlock.ForegroundProperty, "GlobalTextBrush");
            var input = new TextBox { Text = initialName, Margin = new Thickness(0, 6, 0, 0), MinHeight = 32 };
            ColorVision.Themes.InputKeyboardNavigation.SetEnterMovesFocus(input, false);
            AutomationProperties.SetLabeledBy(input, label);
            var error = new TextBlock
            {
                Text = LocalizedText.Get("CalibrationGroup_InvalidName"),
                Visibility = Visibility.Collapsed,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0)
            };
            error.SetResourceReference(TextBlock.ForegroundProperty, "CV.Status.Error");
            panel.Children.Add(label);
            panel.Children.Add(input);
            panel.Children.Add(error);

            var actions = new StackPanel { Margin = new Thickness(0, 16, 0, 0), Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancel = new Button { Content = LocalizedText.Get("取消"), IsCancel = true, Style = (Style)FindResource("CV.Button.Secondary") };
            var confirm = new Button
            {
                Content = LocalizedText.Get("确定"),
                IsDefault = true,
                Margin = new Thickness(8, 0, 0, 0),
                Style = (Style)FindResource("CV.Button.Primary")
            };
            actions.Children.Add(cancel);
            actions.Children.Add(confirm);
            panel.Children.Add(actions);
            dialog.Content = panel;

            dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
            input.TextChanged += (_, _) => error.Visibility = Visibility.Collapsed;
            confirm.Click += (_, _) =>
            {
                string name = input.Text.Trim();
                if (name.Length == 0 || GroupNameExists(name, renamedGroup))
                {
                    error.Visibility = Visibility.Visible;
                    input.Focus();
                    return;
                }

                dialog.DialogResult = true;
            };
            return dialog.ShowDialog() == true ? input.Text.Trim() : null;
        }

        private void BtnRemoveGroup_Click(object sender, RoutedEventArgs e)
        {
            if (SelectedGroup is not { } group || _workingConfig.Groups.Count <= 1) return;
            int index = _workingConfig.Groups.IndexOf(group);
            _updatingSelection = true;
            _workingConfig.Groups.Remove(group);
            SelectGroup(_workingConfig.Groups[Math.Min(index, _workingConfig.Groups.Count - 1)]);
            MarkUnsaved();
        }

        private void BtnSelectWavelength_Click(object sender, RoutedEventArgs e)
        {
            if (SelectedGroup is not { } group || BrowseCalibrationFile(group.WavelengthFile) is not string file) return;
            group.WavelengthFile = file;
            MarkUnsaved();
            ValidateWavelength(file);
        }

        private void BtnSelectMaguide_Click(object sender, RoutedEventArgs e)
        {
            if (SelectedGroup is not { } group || BrowseCalibrationFile(group.MaguideFile) is not string file) return;
            group.MaguideFile = file;
            MarkUnsaved();
            ValidateMaguide(file);
        }

        private string? BrowseCalibrationFile(string? currentPath)
        {
            var configService = ConfigService.Instance;
            var preferences = configService.GetRequiredService<CalibrationFilePickerConfig>();
            var dialog = new OpenFileDialog { Filter = "DAT files (*.dat)|*.dat|All Files|*.*", RestoreDirectory = true };
            if (File.Exists(currentPath))
            {
                dialog.InitialDirectory = Path.GetDirectoryName(Path.GetFullPath(currentPath)) ?? string.Empty;
                dialog.FileName = Path.GetFileName(currentPath);
            }
            else
            {
                dialog.InitialDirectory = Directory.Exists(preferences.LastOpenDirectory)
                    ? preferences.LastOpenDirectory
                    : PathSelectionHelper.GetExistingDirectory(currentPath) ?? string.Empty;
            }

            if (dialog.ShowDialog(this) != true)
                return null;

            preferences.LastOpenDirectory = Path.GetDirectoryName(dialog.FileName) ?? string.Empty;
            configService.Save<CalibrationFilePickerConfig>();
            return dialog.FileName;
        }

        private void BtnValidateWavelength_Click(object sender, RoutedEventArgs e)
        {
            if (SelectedGroup is { } group) ValidateWavelength(group.WavelengthFile);
        }

        private void BtnValidateMaguide_Click(object sender, RoutedEventArgs e)
        {
            if (SelectedGroup is { } group) ValidateMaguide(group.MaguideFile);
        }

        private void ValidateWavelength(string filePath)
        {
            var result = CalibrationFileValidator.ValidateWavelengthFile(filePath);
            ShowValidation(TextWavelengthStatus, result, result.IsValid ? LocalizedText.Format($"✓ {result.DataCount} 个数据点") : result.Message);
        }

        private void ValidateMaguide(string filePath)
        {
            var result = CalibrationFileValidator.ValidateMaguideFile(filePath);
            ShowValidation(TextMaguideStatus, result, result.IsValid ? LocalizedText.Format($"✓ {result.DataCount} 点, 积分={result.MagExpTime}ms") : result.Message);
        }

        private static void ShowValidation(TextBlock target, CalibrationFileValidationResult result, string message)
        {
            target.Text = message;
            target.SetResourceReference(TextBlock.ForegroundProperty, result.IsValid ? "CV.Status.Success" : "CV.Status.Error");
        }

        private void ComboBoxFilterWheelPosition_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingSelection || SelectedGroup is not { } group) return;
            if (ComboBoxFilterWheelPosition.SelectedValue is not int position || group.FilterWheelPosition == position) return;

            group.FilterWheelPosition = position;
            MarkUnsaved();
        }

        private async void BtnSave_Click(object sender, RoutedEventArgs e) => await SaveChangesAsync();

        private async Task SaveChangesAsync(bool closeWhenSaved = false)
        {
            if (_saveInProgress) return;

            _saveInProgress = true;
            IsEnabled = false;
            try
            {
                SpectrumCalibrationApplyResult result = await ApplyAndSaveAsync();
                if (!result.IsSuccess)
                {
                    MessageBox.Show(this, result.ErrorMessage, LocalizedText.Get("标定配置未完成"), MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                _hasUnsavedChanges = false;
                Title = LocalizedText.Get("标定文件分组管理");
                SaveHintText.Text = LocalizedText.Get(_manager.IsConnected ? "CalibrationGroup_SavedAndLoaded" : "CalibrationGroup_SavedWhileDisconnected");
                if (closeWhenSaved) _ = Dispatcher.BeginInvoke(new Action(Close));
            }
            catch (Exception ex)
            {
                log.Error("Failed to save and apply calibration files", ex);
                MessageBox.Show(this, ex.GetBaseException().Message, LocalizedText.Get("标定文件加载失败"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                IsEnabled = true;
                _saveInProgress = false;
            }
        }

        private async Task<SpectrumCalibrationApplyResult> ApplyAndSaveAsync()
        {
            if (string.IsNullOrEmpty(_serialNumber))
                return new SpectrumCalibrationApplyResult(false, LocalizedText.Get("CalibrationGroup_UnknownDevice"));
            if (!string.Equals(_serialNumber, _manager.SerialNumber, StringComparison.Ordinal))
                return new SpectrumCalibrationApplyResult(false, LocalizedText.Get("CalibrationGroup_DeviceChanged"));

            CalibrationGroupConfig candidate = _workingConfig.Clone();
            CalibrationGroup? group = candidate.ActiveGroup;
            if (group == null)
                return new SpectrumCalibrationApplyResult(false, LocalizedText.Get("CalibrationGroup_SelectGroup"));

            SpectrumCalibrationApplyResult result = _manager.IsConnected
                ? await _manager.ApplyCalibrationAsync(group.GroupName, group.WavelengthFile, group.MaguideFile).ConfigureAwait(false)
                : SpectrumCalibrationApplyResult.Success;
            if (!result.IsSuccess) return result;
            if (!string.Equals(_serialNumber, _manager.SerialNumber, StringComparison.Ordinal))
                return new SpectrumCalibrationApplyResult(false, LocalizedText.Get("CalibrationGroup_DeviceChanged"));
            if (_manager.CommitCalibrationConfiguration(candidate, result.RequestVersion)) return result;

            string saveError = _manager.LastOperationError;
            if (_manager.IsConnected && _manager.IsCalibrationRequestCurrent(result.RequestVersion))
            {
                SpectrumCalibrationApplyResult restore = await _manager.RestoreConfiguredCalibrationAsync(result.RequestVersion).ConfigureAwait(false);
                if (!restore.IsSuccess)
                    saveError = $"{saveError}；恢复原标定失败：{restore.ErrorMessage}";
            }

            return new SpectrumCalibrationApplyResult(false, saveError);
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_saveInProgress)
            {
                e.Cancel = true;
                return;
            }

            if (_hasUnsavedChanges)
            {
                var result = MessageBox.Show(this, LocalizedText.Get("有未保存的更改，是否保存？"), LocalizedText.Get("提示"), MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (result == MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    _ = SaveChangesAsync(closeWhenSaved: true);
                    return;
                }
                if (result == MessageBoxResult.Cancel)
                {
                    e.Cancel = true;
                    return;
                }
            }

            base.OnClosing(e);
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
    }
}
