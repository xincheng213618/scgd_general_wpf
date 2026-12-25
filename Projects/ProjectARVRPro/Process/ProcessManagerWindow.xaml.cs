using LocalizedText = global::ProjectARVRPro.DisplayText;
#pragma warning disable CA1822,CA1859,CS8622,CS8625
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.FlowProcessing.PreProcess;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;
using ColorVision.Themes;
using ColorVision.UI;
using FlowEngineLib;
using FlowEngineLib.Start;
using Newtonsoft.Json;
using ProjectARVRPro.Process.MTF;
using ST.Library.UI.NodeEditor;
using System.ComponentModel;
using System.Collections.Specialized;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace ProjectARVRPro.Process
{
    /// <summary>
    /// ProcessManagerWindow.xaml 的交互逻辑
    /// </summary>
    public partial class ProcessManagerWindow : Window
    {
        private const string ProcessMetaDragFormat = "ProjectARVRPro.Process.ProcessMeta";
        private ProcessMeta? _currentSelectedMeta;
        private ProcessMeta? _lastStep;
        private ProcessMeta? _lastParser;
        private ProcessManager? _recipeImportManager;
        private ObservableCollection<TemplateModel<FlowParam>>? _observedTemplates;
        private readonly HashSet<TemplateModel<FlowParam>> _templateSubscriptions = new();
        private readonly List<(INotifyPropertyChanged obj, PropertyChangedEventHandler handler)> _configSubscriptions = new();
        private Point _processDragStartPoint;
        private ProcessMeta? _draggedProcessMeta;
        private ScrollViewer? _processListScrollViewer;

        private readonly record struct CameraOverrideSnapshot(
            float ExposureTimeMs,
            string CalibrationTemplateName,
            string DeviceCode);

        public ProcessManagerWindow()
        {
            InitializeComponent();
            this.ApplyCaption();
            ((INotifyCollectionChanged)lvMetas.Items).CollectionChanged += Steps_CollectionChanged;
            Width = Math.Min(Width, SystemParameters.WorkArea.Width);
            Height = Math.Min(Height, SystemParameters.WorkArea.Height);
            Closing += Window_Closing;
        }

        private void PreProcessManager_Click(object sender, RoutedEventArgs e)
        {
            PreProcessManager.GetInstance().Edit();
        }

        private void ExportResultCode_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not ProcessManager manager || manager.SelectedConfigurationMeta is not { } meta) return;
            try
            {
                var group = ReferenceEquals(meta, manager.SelectedResultParserMeta) ? null : manager.ProcessMetas;
                var process = meta.GetProcessForExecution(group) ?? throw new InvalidOperationException(LocalizedText.Get("请选择一个处理类型。"));
                string code = process is CustomMTFProcess mtf
                    ? ProcessResultCodeExporter.GenerateCustomMtf([mtf.Config, .. OtherMtfScreens(manager, meta)])
                    : ProcessResultCodeExporter.Generate(process);
                new ProcessResultExportWindow(meta, code) { Owner = this }.ShowDialog();
            }
            catch (Exception ex) when (ex is InvalidOperationException or JsonException)
            {
                MessageBox.Show(this, ex.Message, LocalizedText.Get("导出解析"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private static IEnumerable<CustomMTFConfig> OtherMtfScreens(ProcessManager manager, ProcessMeta selected)
        {
            if (ReferenceEquals(selected, manager.SelectedResultParserMeta)) yield break;
            foreach (var step in manager.ProcessMetas)
                if (step.IsEnabled && step != selected && step.Process is CustomMTFProcess mtf)
                    yield return mtf.Config;
        }

        private void OpticalCalibration_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not ProcessManager manager || manager.ActiveGroup is not { } group) return;
            var editor = new Calibration.OpticalCalibrationWindow(manager.OpticalCalibrations, group.OpticalCalibrationId, group.OpticalCalibrationEnabled) { Owner = this };
            if (editor.ShowDialog() == true && !manager.TrySetOpticalCalibrations(group, editor.Profiles, editor.SelectedId, editor.CalibrationEnabled, out string error))
                MessageBox.Show(this, error, LocalizedText.Get("光机标定"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        internal void SelectProcessMeta(ProcessMeta meta)
        {
            if (DataContext is not ProcessManager manager || !manager.ProcessMetas.Contains(meta)) return;
            MainTabControl.SelectedIndex = 0;
            manager.SelectedResultParserMeta = null;
            manager.SelectedProcessMeta = meta;
            lvMetas.SelectedItem = meta;
            lvMetas.ScrollIntoView(meta);
            RefreshConfigPanels();
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (DataContext is ProcessManager manager && !FinishStepEdit(manager))
            {
                e.Cancel = true;
                return;
            }
            OtherSettings.CommitPendingEdits();
            CleanupEventHandlers();
        }

        private bool FinishStepEdit(ProcessManager manager)
        {
            if (manager.StepDraft is not { } draft) return true;
            if (draft.HasChanges)
            {
                MessageBoxResult answer = MessageBox.Show(this, LocalizedText.Get("是否保存当前步骤的修改？"), "ColorVision",
                    MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
                if (answer == MessageBoxResult.Cancel) return false;
                if (answer == MessageBoxResult.Yes)
                {
                    manager.SaveStepCommand.Execute(null);
                    return !manager.IsEditingStep;
                }
            }
            manager.CancelStepCommand.Execute(null);
            return true;
        }

        private void CleanupEventHandlers()
        {
            if (_observedTemplates != null)
            {
                _observedTemplates.CollectionChanged -= FlowTemplates_CollectionChanged;
                _observedTemplates = null;
            }
            foreach (var template in _templateSubscriptions)
                template.PropertyChanged -= FlowTemplate_PropertyChanged;
            _templateSubscriptions.Clear();

            if (_currentSelectedMeta != null)
            {
                _currentSelectedMeta.PropertyChanged -= SelectedMeta_PropertyChanged;
                _currentSelectedMeta = null;
            }

            if (_recipeImportManager != null)
            {
                _recipeImportManager.RecipeConfigImported -= ProcessManager_RecipeConfigImported;
                _recipeImportManager.ActiveGroupChanged -= ActiveGroup_Changed;
                _recipeImportManager.PropertyChanged -= ProcessManager_PropertyChanged;
                _recipeImportManager = null;
            }

            CleanupConfigSubscriptions();
        }

        private void CleanupConfigSubscriptions()
        {
            foreach (var (obj, handler) in _configSubscriptions)
            {
                obj.PropertyChanged -= handler;
            }
            _configSubscriptions.Clear();
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (DataContext is ProcessManager manager)
            {
                _recipeImportManager = manager;
                _recipeImportManager.RecipeConfigImported += ProcessManager_RecipeConfigImported;
                _recipeImportManager.ActiveGroupChanged += ActiveGroup_Changed;
                _recipeImportManager.PropertyChanged += ProcessManager_PropertyChanged;
                _observedTemplates = manager.templateModels;
                _observedTemplates.CollectionChanged += FlowTemplates_CollectionChanged;
                RefreshTemplateSubscriptions();
                ShowActiveGroup();
            }
            RefreshConfigPanels();
        }

        private void ProcessManager_RecipeConfigImported(object? sender, EventArgs e)
        {
            RefreshConfigPanels();
        }

        private void FlowTemplates_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshTemplateSubscriptions();

        private void RefreshTemplateSubscriptions()
        {
            foreach (var template in _templateSubscriptions)
                template.PropertyChanged -= FlowTemplate_PropertyChanged;
            _templateSubscriptions.Clear();
            if (_observedTemplates != null)
            {
                foreach (var template in _observedTemplates)
                {
                    _templateSubscriptions.Add(template);
                    template.PropertyChanged += FlowTemplate_PropertyChanged;
                }
            }
            RefreshFlowTemplateValidation();
        }

        private void FlowTemplate_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(TemplateBase.Key))
                RefreshFlowTemplateValidation();
        }

        private void RefreshFlowTemplateValidation()
        {
            if (_recipeImportManager == null) return;
            foreach (ProcessMeta meta in _recipeImportManager.ProcessGroups.SelectMany(group => group.ProcessMetas)
                         .Concat(_recipeImportManager.ResultParserMetas))
                meta.RefreshFlowTemplateValidation();
        }

        private void GroupPicker_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            // 切组会保存为下次运行的配置，收起时避免滚轮误切。
            if (!GroupPicker.IsDropDownOpen)
                e.Handled = true;
        }

        private void OpenMenu_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { ContextMenu: { } menu } button) return;
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }

        private void ActiveGroup_Changed(object? sender, EventArgs e) => Dispatcher.BeginInvoke(new Action(ShowActiveGroup));

        private void Steps_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (!IsLoaded || e.Action != NotifyCollectionChangedAction.Move || e.NewItems?[0] is not ProcessMeta moved) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ReferenceEquals(lvMetas.SelectedItem, moved))
                    lvMetas.ScrollIntoView(moved);
            }));
        }

        private void ShowActiveGroup()
        {
            if (!IsLoaded || DataContext is not ProcessManager manager || MainTabControl.SelectedIndex != 0) return;

            // 删除中间组后，下一组沿用原索引，需要按对象重新选中。
            if (manager.ActiveGroup is { } group)
            {
                GroupList.SelectedItem = group;
                GroupPicker.SelectedItem = group;
            }
            if (manager.SelectedProcessMeta == null || !manager.ProcessMetas.Contains(manager.SelectedProcessMeta))
                manager.SelectedProcessMeta = manager.ProcessMetas.FirstOrDefault();

            if (manager.SelectedProcessMeta is { } selected)
                lvMetas.ScrollIntoView(selected);
        }

        private void ProcessManager_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(ProcessManager.StepDraft)) return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsLoaded || DataContext is not ProcessManager manager || manager.SelectedProcessMeta is not { } step) return;
                lvMetas.ScrollIntoView(step);
                lvMetas.UpdateLayout();
                if (lvMetas.ItemContainerGenerator.ContainerFromItem(step) is not ListViewItem item) return;
                item.BringIntoView();
                if (manager.IsEditingStep && FindVisualChild<TextBox>(item) is { } name)
                {
                    name.Focus();
                    name.SelectAll();
                }
                else
                {
                    item.Focus();
                }
            }));
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (DataContext is not ProcessManager manager || MainTabControl.SelectedIndex != 0) return;
            if (manager.IsEditingStep)
            {
                // 展开的下拉项位于独立的 Popup 可视树，Enter / Esc 先交给下拉框。
                var source = e.OriginalSource as DependencyObject;
                if (FindVisualParent<ComboBoxItem>(source) != null || FindVisualParent<ComboBox>(source)?.IsDropDownOpen == true)
                    return;
                if (e.Key == Key.Escape)
                    manager.CancelStepCommand.Execute(null);
                else if (e.Key == Key.Enter && e.OriginalSource is not ButtonBase)
                    manager.SaveStepCommand.Execute(null);
                else
                    return;
                e.Handled = true;
            }
            else if (e.Key == Key.F2 && manager.SelectedProcessMeta is { } step)
            {
                manager.EditStepCommand.Execute(step);
                e.Handled = true;
            }
        }

        private void ProcessList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (DataContext is not ProcessManager { IsEditingStep: false } manager ||
                e.OriginalSource is not DependencyObject source || IsDragBlockedElement(source) ||
                FindVisualParent<ListViewItem>(source)?.Content is not ProcessMeta step) return;

            _draggedProcessMeta = null;
            manager.EditStepCommand.Execute(step);
            e.Handled = true;
        }

        private void CopyableTextBox_PreviewMouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is not TextBox textBox)
                return;

            textBox.Focus();
            textBox.SelectAll();
            e.Handled = true;
        }

        private void ListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(e.OriginalSource, lvMetas)) return;
            if (DataContext is ProcessManager manager && lvMetas.SelectedItem is ProcessMeta selectedMeta)
            {
                manager.SelectedProcessMeta = selectedMeta;
                manager.SelectedResultParserMeta = null;
                lvResultParsers.SelectedItem = null;
                lvMetas.ScrollIntoView(selectedMeta);
            }
            RefreshConfigPanels();
        }

        private void ProcessList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _draggedProcessMeta = null;
            if (DataContext is ProcessManager { IsEditingStep: true }) return;
            var source = e.OriginalSource as DependencyObject;
            if (FindVisualParent<ListViewItem>(source)?.Content is not ProcessMeta step) return;

            if (IsDragBlockedElement(source))
            {
                lvMetas.SelectedItem = step;
                return;
            }

            _processDragStartPoint = e.GetPosition(lvMetas);
            _draggedProcessMeta = step;
        }

        private void ProcessList_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || _draggedProcessMeta == null)
                return;

            Point currentPosition = e.GetPosition(lvMetas);
            Vector difference = _processDragStartPoint - currentPosition;
            if (Math.Abs(difference.X) <= SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(difference.Y) <= SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            ProcessMeta draggedMeta = _draggedProcessMeta;
            _draggedProcessMeta = null;
            DragDrop.DoDragDrop(lvMetas, new DataObject(ProcessMetaDragFormat, draggedMeta), DragDropEffects.Move);
        }

        private void ProcessList_DragOver(object sender, DragEventArgs e)
        {
            ProcessMeta? draggedMeta = e.Data.GetData(ProcessMetaDragFormat) as ProcessMeta;
            ProcessMeta? targetMeta = FindVisualParent<ListViewItem>(e.OriginalSource as DependencyObject)?.Content as ProcessMeta;
            e.Effects = draggedMeta != null && targetMeta != null && !ReferenceEquals(draggedMeta, targetMeta)
                ? DragDropEffects.Move
                : DragDropEffects.None;
            if (draggedMeta != null)
                AutoScrollProcessList(e.GetPosition(lvMetas));
            e.Handled = true;
        }

        private void ProcessList_Drop(object sender, DragEventArgs e)
        {
            if (DataContext is not ProcessManager manager)
                return;

            ProcessMeta? draggedMeta = e.Data.GetData(ProcessMetaDragFormat) as ProcessMeta;
            ListViewItem? targetItem = FindVisualParent<ListViewItem>(e.OriginalSource as DependencyObject);
            if (draggedMeta == null || targetItem?.Content is not ProcessMeta targetMeta || ReferenceEquals(draggedMeta, targetMeta))
                return;

            int sourceIndex = manager.ProcessMetas.IndexOf(draggedMeta);
            int targetIndex = manager.ProcessMetas.IndexOf(targetMeta);
            if (sourceIndex < 0 || targetIndex < 0)
                return;

            bool dropAfterTarget = e.GetPosition(targetItem).Y > targetItem.ActualHeight / 2;
            int destinationIndex = targetIndex;
            if (dropAfterTarget && sourceIndex > targetIndex)
                destinationIndex++;
            else if (!dropAfterTarget && sourceIndex < targetIndex)
                destinationIndex--;

            manager.ConfirmAndMoveMetaToIndex(draggedMeta, destinationIndex);

            e.Handled = true;
        }

        private void AutoScrollProcessList(Point position)
        {
            _processListScrollViewer ??= FindVisualChild<ScrollViewer>(lvMetas);
            if (_processListScrollViewer == null)
                return;

            const double scrollEdge = 24;
            if (position.Y < scrollEdge)
                _processListScrollViewer.LineUp();
            else if (position.Y > lvMetas.ActualHeight - scrollEdge)
                _processListScrollViewer.LineDown();
        }

        private static T? FindVisualParent<T>(DependencyObject? element) where T : DependencyObject
        {
            while (element != null)
            {
                if (element is T parent)
                    return parent;
                element = element is FrameworkContentElement content ? content.Parent : VisualTreeHelper.GetParent(element);
            }
            return null;
        }

        private static T? FindVisualChild<T>(DependencyObject element) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(element, i);
                if (child is T result)
                    return result;

                T? descendant = FindVisualChild<T>(child);
                if (descendant != null)
                    return descendant;
            }
            return null;
        }

        private static bool IsDragBlockedElement(DependencyObject? element)
        {
            while (element != null && element is not ListViewItem)
            {
                if (element is ButtonBase or TextBoxBase or Selector)
                    return true;
                element = element is FrameworkContentElement content ? content.Parent : VisualTreeHelper.GetParent(element);
            }
            return false;
        }

        private void ResultParserListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(e.OriginalSource, lvResultParsers)) return;
            if (DataContext is ProcessManager manager && lvResultParsers.SelectedItem is ProcessMeta selectedMeta)
            {
                _lastParser = selectedMeta;
                manager.SelectedResultParserMeta = selectedMeta;
                manager.SelectedProcessMeta = null;
                lvResultParsers.ScrollIntoView(selectedMeta);
            }
            RefreshConfigPanels();
        }

        private void ResultParserListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is DependencyObject source && FindVisualParent<ListViewItem>(source)?.Content is ProcessMeta meta &&
                DataContext is ProcessManager manager && ReferenceEquals(meta, manager.SelectedResultParserMeta) &&
                manager.UpdateResultParserCommand.CanExecute(null))
            {
                manager.UpdateResultParserCommand.Execute(null);
                e.Handled = true;
            }
        }

        private void MainTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsInitialized || !ReferenceEquals(e.OriginalSource, sender))
                return;

            OtherSettings?.CommitPendingEdits();
            if (DataContext is ProcessManager manager)
            {
                if (MainTabControl.SelectedIndex == 0)
                {
                    manager.SelectedResultParserMeta = null;
                    if (manager.SelectedProcessMeta == null && _lastStep != null && manager.ProcessMetas.Contains(_lastStep))
                        manager.SelectedProcessMeta = _lastStep;
                    ShowActiveGroup();
                }
                else if (FinishStepEdit(manager))
                {
                    _lastStep = manager.SelectedProcessMeta ?? _lastStep;
                    manager.SelectedProcessMeta = null;
                    if (ResultParserTab.IsSelected)
                    {
                        manager.SelectedResultParserMeta ??= _lastParser != null && manager.ResultParserMetas.Contains(_lastParser)
                            ? _lastParser : manager.ResultParserMetas.FirstOrDefault();
                    }
                    else
                    {
                        manager.SelectedResultParserMeta = null;
                    }
                }
                else
                {
                    MainTabControl.SelectedIndex = 0;
                    return;
                }
            }

            RefreshConfigPanels();
        }

        private void RefreshConfigPanels()
        {
            if (!IsInitialized)
                return;

            RecipePanel.Children.Clear();
            ProcessPanel.Children.Clear();
            PictureSwitchPanel.Children.Clear();
            ResultRecipePanel.Children.Clear();
            ResultProcessPanel.Children.Clear();

            CleanupConfigSubscriptions();

            var manager = DataContext as ProcessManager;
            var selectedMeta = manager?.SelectedConfigurationMeta;

            if (selectedMeta == null)
            {
                if (_currentSelectedMeta != null)
                {
                    _currentSelectedMeta.PropertyChanged -= SelectedMeta_PropertyChanged;
                    _currentSelectedMeta = null;
                }

                AddPlaceholderText(RecipePanel);
                AddPlaceholderText(ProcessPanel);
                AddPlaceholderText(PictureSwitchPanel);
                AddPlaceholderText(ResultRecipePanel, "请选择一个解析映射");
                AddPlaceholderText(ResultProcessPanel, "请选择一个解析映射");
                RefreshCameraOverridePanel(null);
                return;
            }

            if (_currentSelectedMeta != null && _currentSelectedMeta != selectedMeta)
            {
                _currentSelectedMeta.PropertyChanged -= SelectedMeta_PropertyChanged;
            }

            if (_currentSelectedMeta != selectedMeta)
            {
                _currentSelectedMeta = selectedMeta;
                _currentSelectedMeta.PropertyChanged += SelectedMeta_PropertyChanged;
            }

            bool isResultParser = ReferenceEquals(selectedMeta, manager?.SelectedResultParserMeta);
            RefreshCameraOverridePanel(isResultParser ? null : selectedMeta);
            StackPanel processPanel = isResultParser ? ResultProcessPanel : ProcessPanel;
            StackPanel recipePanel = isResultParser ? ResultRecipePanel : RecipePanel;

            if (isResultParser)
            {
                AddPlaceholderText(ProcessPanel);
                AddPlaceholderText(RecipePanel);
                AddPlaceholderText(PictureSwitchPanel);
            }
            else
            {
                AddPlaceholderText(ResultProcessPanel, "请选择一个解析映射");
                AddPlaceholderText(ResultRecipePanel, "请选择一个解析映射");
            }

            if (selectedMeta.Process is CustomMTFProcess mtf)
            {
                void Edit(object sender, RoutedEventArgs e)
                {
                    var editor = new CustomMTFWindow(mtf.Config, OtherMtfScreens(manager!, selectedMeta)) { Owner = this };
                    if (editor.ShowDialog() != true) return;
                    mtf.Config = editor.Draft;
                    selectedMeta.ConfigJson = JsonConvert.SerializeObject(mtf.Config);
                    RefreshConfigPanels();
                }
                foreach (var panel in new[] { processPanel, recipePanel })
                {
                    var edit = new Button
                    {
                        Content = "编辑视场与点位", HorizontalAlignment = HorizontalAlignment.Left,
                        Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 8, 0, 12)
                    };
                    edit.Click += Edit;
                    panel.Children.Add(edit);
                    var config = mtf.Config;
                    panel.Children.Add(new TextBlock
                    {
                        Text = $"{config.OutputKey}   ·   {config.Direction}   ·   {config.ResultClassName}",
                        FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
                    });
                    foreach (var field in config.Fields)
                    {
                        string names = string.Join("  ", field.Points(config.Direction).Select(p => p.Position));
                        panel.Children.Add(new TextBlock
                        {
                            Text = $"{field.Label}   {names}      ({field.Min:G}, {field.Max:G})",
                            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0)
                        });
                    }
                }
                if (!isResultParser)
                    AddPictureSwitchConfigToPanel(selectedMeta.PictureSwitchConfig, PictureSwitchPanel);
                return;
            }

            var recipeConfig = selectedMeta.Process?.GetRecipeConfig();
            if (recipeConfig != null)
            {
                AddConfigToPanel(recipeConfig, recipePanel, selectedMeta, ConfigType.Recipe);
            }
            else
            {
                AddNoConfigText(recipePanel, "无Recipe配置");
            }

            var processConfig = selectedMeta.Process?.GetProcessConfig();
            if (processConfig != null)
            {
                AddConfigToPanel(processConfig, processPanel, selectedMeta, ConfigType.Process);
            }
            else
            {
                AddNoConfigText(processPanel, "无Process配置");
            }

            var tabs = isResultParser ? ParserTabs : StepTabs;
            if (tabs.SelectedIndex == 0 && recipeConfig == null && processConfig != null)
                tabs.SelectedIndex = 1;
            else if (tabs.SelectedIndex == 1 && processConfig == null && recipeConfig != null)
                tabs.SelectedIndex = 0;
            if (!isResultParser)
                AddPictureSwitchConfigToPanel(selectedMeta.PictureSwitchConfig, PictureSwitchPanel);
        }

        private void CameraOverrideCheckBox_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not ProcessManager manager || manager.SelectedProcessMeta is not ProcessMeta meta)
                return;

            if (CameraOverrideCheckBox.IsChecked == true)
            {
                var config = new FlowCameraParameterOverrideConfig { IsEnabled = true };
                string? status = null;
                if (TryReadCameraOverrideSnapshot(meta, out CameraOverrideSnapshot snapshot, out string reason))
                {
                    config.ExposureTimeMs = snapshot.ExposureTimeMs;
                    config.CalibrationTemplateName = snapshot.CalibrationTemplateName;
                    config.SetEditorDeviceCode(snapshot.DeviceCode);
                }
                else
                {
                    status = reason;
                }

                meta.FlowCameraParameterOverrideConfig = config;
                UpdateCameraOverrideControls(meta, status);
            }
            else
            {
                meta.FlowCameraParameterOverrideConfig = new FlowCameraParameterOverrideConfig();
                UpdateCameraOverrideControls(meta, null);
            }
        }

        private void RefreshCameraOverridePanel(ProcessMeta? meta)
        {
            string? status = null;
            if (meta?.FlowCameraParameterOverrideConfig.IsEnabled == true)
            {
                if (TryReadCameraOverrideSnapshot(meta, out CameraOverrideSnapshot snapshot, out string reason))
                    meta.FlowCameraParameterOverrideConfig.SetEditorDeviceCode(snapshot.DeviceCode);
                else
                    status = reason;
            }

            UpdateCameraOverrideControls(meta, status);
        }

        private void UpdateCameraOverrideControls(ProcessMeta? meta, string? status)
        {
            if (!IsInitialized)
                return;

            bool isEnabled = meta?.FlowCameraParameterOverrideConfig.IsEnabled == true;
            CameraOverrideCheckBox.IsEnabled = meta != null;
            CameraOverrideCheckBox.Visibility = meta != null ? Visibility.Visible : Visibility.Collapsed;
            CameraOverrideCheckBox.IsChecked = isEnabled;
            CameraOverridePanel.Visibility = isEnabled ? Visibility.Visible : Visibility.Collapsed;
            CameraOverrideEditorPanel.Children.Clear();
            CameraOverrideStatusText.Text = status ?? string.Empty;
            CameraOverrideStatusText.Visibility = string.IsNullOrEmpty(status) ? Visibility.Collapsed : Visibility.Visible;

            if (!isEnabled || status != null || meta == null)
                return;

            FlowCameraParameterOverrideConfig config = meta.FlowCameraParameterOverrideConfig;
            CameraOverrideEditorPanel.Children.Add(
                PropertyEditorHelper.GenProperties(config, nameof(FlowCameraParameterOverrideConfig.ExposureTimeMs)));
            CameraOverrideEditorPanel.Children.Add(
                PropertyEditorHelper.GenProperties(config, nameof(FlowCameraParameterOverrideConfig.CalibrationTemplateName)));
        }

        private bool TryReadCameraOverrideSnapshot(
            ProcessMeta meta,
            out CameraOverrideSnapshot snapshot,
            out string reason)
        {
            snapshot = default;
            ProcessManager? manager = DataContext as ProcessManager;
            var template = manager?.templateModels.FirstOrDefault(item =>
                string.Equals(item.Key, meta.FlowTemplate, StringComparison.OrdinalIgnoreCase));
            if (template == null)
            {
                reason = "未找到流程模板";
                return false;
            }

            try
            {
                using STNodeCanvasSnapshot canvas = STNodeEditor.ReadCanvasSnapshot(
                    Convert.FromBase64String(template.Value.DataBase64));
                BaseStartNode? startNode = canvas.Nodes
                    .OfType<BaseStartNode>()
                    .FirstOrDefault(node => !string.IsNullOrEmpty(node.NodeName));
                if (!FlowCameraParameterOverrideService.TryFindSingleCameraNode(
                    canvas.Nodes,
                    startNode?.NodeName,
                    canvas.GetConnectedOutputNodes,
                    out STNode? cameraNode,
                    out reason))
                {
                    return false;
                }

                if (cameraNode is LVCameraNode lvCamera)
                {
                    snapshot = new CameraOverrideSnapshot(
                        lvCamera.ExpTime,
                        lvCamera.CaliTempName ?? string.Empty,
                        lvCamera.DeviceCode ?? string.Empty);
                }
                else if (cameraNode is LocalCameraNode localCamera)
                {
                    snapshot = new CameraOverrideSnapshot(
                        localCamera.ExpTime,
                        localCamera.CalibTempName,
                        localCamera.DeviceCode ?? string.Empty);
                }
                else
                {
                    reason = "未找到相机取图节点";
                    return false;
                }

                reason = string.Empty;
                return true;
            }
            catch
            {
                reason = "流程模板读取失败";
                return false;
            }
        }

        private void AddPlaceholderText(StackPanel panel, string message = "请选择一个处理项")
        {
            var placeholder = new TextBlock
            {
                Text = message,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 20, 0, 0)
            };
            placeholder.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
            panel.Children.Add(placeholder);
        }

        private void AddNoConfigText(StackPanel panel, string message)
        {
            AddPlaceholderText(panel, message);
        }

        private enum ConfigType
        {
            Recipe,
            Process
        }

        private void SelectedMeta_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ProcessMeta.Process))
            {
                RefreshConfigPanels();
            }
            else if (e.PropertyName == nameof(ProcessMeta.FlowTemplate) && sender is ProcessMeta meta &&
                     ReferenceEquals(meta, (DataContext as ProcessManager)?.SelectedProcessMeta))
            {
                RefreshCameraOverridePanel(meta);
            }
        }

        private void AddConfigToPanel(object config, StackPanel panel, ProcessMeta meta, ConfigType configType)
        {
            // Generate property editor controls
            var layout = new PropertyEditorAdvancedOptions(_ => false) { UseIntegratedCategoryLayout = true };
            var configPanel = PropertyEditorHelper.GenPropertyEditorControl(config, advancedOptions: layout);

            // Subscribe to config changes to persist (recursively for nested objects)
            Action saveAction = configType switch
            {
                ConfigType.Recipe => () =>
                {
                    if (DataContext is ProcessManager manager && !manager.TrySaveProcessGroups())
                    {
                        MessageBox.Show(
                            this,
                            LocalizedText.Format($"Recipe 已修改，但保存 {ProcessManager.GroupPersistFileName} 失败。请检查磁盘空间和文件权限后重试。"),
                            "ColorVision",
                            MessageBoxButton.OK,
                            MessageBoxImage.Error);
                    }
                },
                ConfigType.Process => () => { meta.ConfigJson = JsonConvert.SerializeObject(config); },
                _ => () => { }
            };

            SubscribeRecursively(config, saveAction);

            panel.Children.Add(configPanel);
        }

        private void AddPictureSwitchConfigToPanel(PictureSwitchConfig config, StackPanel panel)
        {
            panel.Children.Add(CreateCheckBox("启用切图", config, nameof(PictureSwitchConfig.IsEnabled)));

            var modeBox = new ComboBox
            {
                IsEnabled = false,
                Margin = new Thickness(0, 0, 0, 8)
            };
            modeBox.Items.Add("雷鸟");
            modeBox.SelectedIndex = 0;
            panel.Children.Add(CreateLabeledControl("模式", modeBox));

            var presetBox = new ComboBox
            {
                ItemsSource = PictureSwitchConfig.Presets,
                DisplayMemberPath = nameof(PictureSwitchPreset.DisplayText),
                Margin = new Thickness(0, 0, 0, 8)
            };
            presetBox.SelectedItem = PictureSwitchConfig.Presets.FirstOrDefault(p => string.Equals(p.Command, config.SendCommand, StringComparison.OrdinalIgnoreCase));
            presetBox.SelectionChanged += (s, e) =>
            {
                if (presetBox.SelectedItem is PictureSwitchPreset preset)
                    config.SendCommand = preset.Command;
            };
            panel.Children.Add(CreateLabeledControl("预设切图", presetBox));

            panel.Children.Add(CreateTextBoxRow("发送值", config, nameof(PictureSwitchConfig.SendCommand)));
            panel.Children.Add(CreateTextBoxRow("返回值", config, nameof(PictureSwitchConfig.ExpectedResponse)));
            panel.Children.Add(CreateTextBoxRow("超时(ms)", config, nameof(PictureSwitchConfig.TimeoutMs)));
            panel.Children.Add(CreateTextBoxRow("成功后延时(ms)", config, nameof(PictureSwitchConfig.SuccessDelayMs)));
        }

        private static CheckBox CreateCheckBox(string content, object source, string propertyName)
        {
            var checkBox = new CheckBox
            {
                Content = content,
                Margin = new Thickness(0, 0, 0, 8),
                VerticalAlignment = VerticalAlignment.Center
            };
            checkBox.SetBinding(CheckBox.IsCheckedProperty, new Binding(propertyName)
            {
                Source = source,
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });
            return checkBox;
        }

        private static FrameworkElement CreateTextBoxRow(string label, object source, string propertyName)
        {
            var textBox = new TextBox
            {
                Margin = new Thickness(0, 0, 0, 8)
            };
            textBox.SetBinding(TextBox.TextProperty, new Binding(propertyName)
            {
                Source = source,
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });

            return CreateLabeledControl(label, textBox);
        }

        private static FrameworkElement CreateLabeledControl(string label, FrameworkElement control)
        {
            var grid = new Grid
            {
                Margin = new Thickness(0, 0, 0, 2)
            };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var labelBlock = new TextBlock
            {
                Text = label,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 8)
            };

            Grid.SetColumn(labelBlock, 0);
            Grid.SetColumn(control, 1);
            grid.Children.Add(labelBlock);
            grid.Children.Add(control);
            return grid;
        }

        /// <summary>
        /// Recursively subscribes to PropertyChanged on the object and all its nested INotifyPropertyChanged properties.
        /// This ensures that changes to nested objects (e.g., RecipeBase.Min/Max) also trigger the save action.
        /// </summary>
        private void SubscribeRecursively(object config, Action onChanged)
        {
            if (config is INotifyPropertyChanged notifyObj)
            {
                if (_configSubscriptions.Any(subscription => ReferenceEquals(subscription.obj, notifyObj)))
                    return;

                PropertyChangedEventHandler handler = (s, e) => onChanged();
                notifyObj.PropertyChanged += handler;
                _configSubscriptions.Add((notifyObj, handler));

                foreach (var prop in config.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (prop.CanRead && typeof(INotifyPropertyChanged).IsAssignableFrom(prop.PropertyType))
                    {
                        var nestedObj = prop.GetValue(config);
                        if (nestedObj != null)
                        {
                            SubscribeRecursively(nestedObj, onChanged);
                        }
                    }
                }
            }
        }
    }
}
