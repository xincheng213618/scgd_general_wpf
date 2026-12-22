using System.Collections.Generic;
using System.Linq;
using ColorVision.Common.MVVM;
using System.Collections.ObjectModel;
using System.ComponentModel;
using ColorVision.Engine.Services.Types;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.Engine.Services.PhyCameras.Group
{
    public sealed class CalibrationControlRow : ViewModelBase
    {
        internal CalibrationControlRow(CalibrationSlotDefinition slot, CalibrationBase calibration, IEnumerable<CalibrationResource> resources)
        {
            SlotKey = slot.Key;
            Calibration = calibration;
            Resources = resources.Where(resource => resource.SysResourceModel.Type == (int)slot.ServiceType).ToList();
            Title = CalibrationSlotPresentation.GetTitle(slot.Key);
            RefreshStatus();
        }

        public string SlotKey { get; }
        public string Title { get; }
        public CalibrationBase Calibration { get; }
        public List<CalibrationResource> Resources { get; }
        public bool HasLeadingSeparator { get => hasLeadingSeparator; internal set => SetProperty(ref hasLeadingSeparator, value); }
        private bool hasLeadingSeparator;
        public CalibrationResource? Resource => Resources.FirstOrDefault(resource => resource.Name == Calibration.FilePath);
        public string FileReference
        {
            get => Calibration.FilePath;
            set
            {
                if (Calibration.FilePath == value) return;
                Calibration.FilePath = value;
                Calibration.Id = Resource?.Id ?? 0;
                OnPropertyChanged();
                RefreshStatus();
            }
        }
        public string FileStatus => string.IsNullOrWhiteSpace(FileReference) ? "未配置" : Calibration.IsExitFile ? "本机存在" : "本机缺失";
        public void RefreshStatus()
        {
            Calibration.IsExitFile = Resource?.IsValid ?? false;
            OnPropertyChanged(nameof(Resource));
            OnPropertyChanged(nameof(FileStatus));
        }
    }

    /// <summary>
    /// 用于缓存校正参数的选中状态，在校正组切换时恢复上一次的选中状态
    /// </summary>
    sealed class TempCache
    {
        public string Cache { get; set; }
        private readonly Dictionary<string, bool> selectionStates = new();

        /// <summary>
        /// 从 CalibrationParam 中快照当前选中状态
        /// </summary>
        public void SaveFrom(CalibrationParam param)
        {
            Cache = param.CalibrationMode;
            selectionStates.Clear();
            foreach (var slot in CalibrationSlotDefinitions.AllSlots)
            {
                selectionStates[slot.Key] = slot.ParamGetter(param).IsSelected;
            }
        }

        /// <summary>
        /// 将缓存的选中状态恢复到 CalibrationParam
        /// </summary>
        public void RestoreTo(CalibrationParam param)
        {
            foreach (var slot in CalibrationSlotDefinitions.AllSlots)
            {
                if (selectionStates.TryGetValue(slot.Key, out var isSelected))
                {
                    slot.ParamGetter(param).IsSelected = isSelected;
                }
            }
        }
    }

    public partial class CalibrationControl : UserControl
    {
        private bool updatingImagingCheckBox;

        public CalibrationParam CalibrationParam { get => _CalibrationParam; set { _CalibrationParam = value;} }
        private CalibrationParam _CalibrationParam;

        public PhyCamera PhyCamera { get; set; }

        public CalibrationControl(PhyCamera calibrationService)
        {
            PhyCamera = calibrationService;

            InitializeComponent();
            CalibrationParam = new CalibrationParam();
            DataContext = CalibrationParam;
        }

        public Dictionary<string, List<ZipCalibrationItem>> CalibrationModeList { get; set; }

        public CalibrationControl(PhyCamera calibrationService, CalibrationParam calibrationParam)
        {
            PhyCamera = calibrationService;
            InitializeComponent();
            CalibrationParam = calibrationParam;
            DataContext = CalibrationParam;
        }

        public ObservableCollection<GroupResource> groupResources { get; set; } = new ObservableCollection<GroupResource>();
        public ObservableCollection<CalibrationControlRow> NormalRows { get; } = new();
        public ObservableCollection<CalibrationControlRow> ColorRows { get; } = new();
        TempCache TempCache { get; set; } = new TempCache();

        /// <summary>
        /// 从 GroupResource 同步校正文件的存在状态到 CalibrationParam
        /// </summary>
        private static void SyncFileExistence(CalibrationParam param, GroupResource groupResource)
        {
            foreach (var slot in CalibrationSlotDefinitions.AllSlots)
            {
                slot.ParamGetter(param).IsExitFile = slot.GroupGetter(groupResource)?.IsValid ?? false;
            }
        }

        /// <summary>
        /// 清空所有校正文件路径
        /// </summary>
        private static void ClearAllFilePaths(CalibrationParam param)
        {
            foreach (var slot in CalibrationSlotDefinitions.AllSlots)
            {
                slot.ParamGetter(param).FilePath = string.Empty;
            }
        }

        /// <summary>
        /// 从 GroupResource 同步校正文件路径和 ID 到 CalibrationParam
        /// </summary>
        private static void SyncFilePathsAndIds(CalibrationParam param, GroupResource groupResource)
        {
            foreach (var slot in CalibrationSlotDefinitions.AllSlots)
            {
                SetCalibrationFile(slot.ParamGetter(param), slot.GroupGetter(groupResource));
            }
        }

        /// <summary>
        /// 将单个 CalibrationResource 的文件名和 ID 赋值到 CalibrationBase
        /// </summary>
        private static void SetCalibrationFile(CalibrationBase calibBase, CalibrationResource resource)
        {
            calibBase.FilePath = resource?.Name ?? string.Empty;
            calibBase.Id = resource?.Id ?? 0;
        }

        public void Initializedsss(CalibrationParam calibrationParam)
        {
            ComboBoxList.SelectionChanged -= ComboBox_SelectionChanged;

            TempCache.SaveFrom(calibrationParam);
            CalibrationParam = calibrationParam;
            DataContext = CalibrationParam;
            ComboBoxList.SetCurrentValue(ComboBox.TextProperty, TempCache.Cache ?? string.Empty);
            if (string.IsNullOrWhiteSpace(TempCache.Cache) && groupResources.Count > 0)
            {
                ComboBoxList.SelectedIndex = 0;
                ApplyGroup(groupResources[0]);
            }
            else
            {
                var groupResource = ComboBoxList.SelectedItem as GroupResource;
                if (groupResource != null)
                    SyncFileExistence(CalibrationParam, groupResource);
                RefreshRows(groupResource);
            }

            ComboBoxList.SelectionChanged += ComboBox_SelectionChanged;
        }


        private void UserControl_Initialized(object sender, System.EventArgs e)
        {
            void UpdateDefaultStyle()   
            {
                string selectedName = CalibrationParam?.CalibrationMode;
                ComboBoxList.SelectionChanged -= ComboBox_SelectionChanged;
                groupResources.Clear();
                ComboBoxList.ItemsSource = groupResources;
                foreach (var item in PhyCamera.VisualChildren)
                {
                    if (item is GroupResource groupResource)
                    {
                        groupResource.SetCalibrationResource();
                        groupResources.Add(groupResource);
                    }
                }
                if (CalibrationParam != null)
                {
                    ComboBoxList.SelectedItem = groupResources.FirstOrDefault(group => group.Name == selectedName);
                    ComboBoxList.SelectionChanged += ComboBox_SelectionChanged;
                    RefreshRows(ComboBoxList.SelectedItem as GroupResource);
                }
            }

            PhyCamera.VisualChildren.CollectionChanged += (s, e) => UpdateDefaultStyle();
            UpdateDefaultStyle();
        }

        private void TextBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                Common.NativeMethods.Keyboard.PressKey(0x09);
            }
        }



        private void ComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ComboBoxList.SelectedItem is GroupResource groupResource)
                ApplyGroup(groupResource);
            else
            {
                ClearAllFilePaths(CalibrationParam);
                RefreshRows(null);
            }
        }

        private void ApplyGroup(GroupResource groupResource)
        {
            SyncFileExistence(CalibrationParam, groupResource);
            SyncFilePathsAndIds(CalibrationParam, groupResource);
            if (groupResource.Name == TempCache.Cache)
                TempCache.RestoreTo(CalibrationParam);
            else
            {
                foreach (var slot in CalibrationSlotDefinitions.AllSlots)
                {
                    var calibration = slot.ParamGetter(CalibrationParam);
                    if (calibration.IsSelected)
                        calibration.IsSelected = false;
                }
                UpdateImagingSelection(select: true);
            }
            RefreshRows(groupResource);
        }

        private IEnumerable<CalibrationBase> GetConfiguredImagingCalibrations() => CalibrationSlotDefinitions.NormalSlots
            .Select(slot => slot.ParamGetter(CalibrationParam))
            .Where(calibration => !string.IsNullOrWhiteSpace(calibration.FilePath));

        private void UpdateImagingSelection(bool? select)
        {
            foreach (var calibration in GetConfiguredImagingCalibrations())
            {
                bool selected = select ?? !calibration.IsSelected;
                if (calibration.IsSelected != selected)
                    calibration.IsSelected = selected;
            }
        }

        private void ToggleImagingSelection(object sender, System.Windows.RoutedEventArgs e)
        {
            if (!updatingImagingCheckBox && ComboBoxList.SelectedItem is GroupResource)
                UpdateImagingSelection(select: !GetConfiguredImagingCalibrations().All(calibration => calibration.IsSelected));
        }

        private void InvertSelection_Click(object sender, System.Windows.RoutedEventArgs e)
        {
            if (ComboBoxList.SelectedItem is GroupResource)
                UpdateImagingSelection(select: null);
        }

        private void RefreshRows(GroupResource? groupResource)
        {
            foreach (var row in NormalRows)
            {
                PropertyChangedEventManager.RemoveHandler(row.Calibration, ImagingSelectionChanged, nameof(CalibrationBase.IsSelected));
                PropertyChangedEventManager.RemoveHandler(row.Calibration, ImagingSelectionChanged, nameof(CalibrationBase.FilePath));
            }
            NormalRows.Clear();
            ColorRows.Clear();

            if (groupResource == null)
            {
                RefreshImagingSelection();
                return;
            }

            foreach (var slot in CalibrationSlotDefinitions.NormalSlotsFor(CalibrationParam.Normal))
            {
                var calibration = slot.ParamGetter(CalibrationParam);
                if (string.IsNullOrWhiteSpace(calibration.FilePath))
                    continue;
                NormalRows.Add(new CalibrationControlRow(slot, calibration, PhyCamera.VisualChildren.OfType<CalibrationResource>())
                {
                    HasLeadingSeparator = NormalRows.Count > 0,
                });
                PropertyChangedEventManager.AddHandler(calibration, ImagingSelectionChanged, nameof(CalibrationBase.IsSelected));
                PropertyChangedEventManager.AddHandler(calibration, ImagingSelectionChanged, nameof(CalibrationBase.FilePath));
            }

            foreach (var slot in CalibrationSlotDefinitions.ColorSlots.OrderBy(slot => slot.ServiceType is ServiceTypes.Luminance or ServiceTypes.LumFourColor ? 0 : 1))
            {
                var calibration = slot.ParamGetter(CalibrationParam);
                if (!string.IsNullOrWhiteSpace(calibration.FilePath))
                    ColorRows.Add(new CalibrationControlRow(slot, calibration, PhyCamera.VisualChildren.OfType<CalibrationResource>())
                    {
                        HasLeadingSeparator = ColorRows.Count > 0,
                    });
            }
            RefreshImagingSelection();
        }

        private void ImagingSelectionChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(CalibrationBase.IsSelected))
                UpdateImagingOrder();
            RefreshImagingSelection();
        }

        private void RefreshImagingSelection()
        {
            CalibrationBase[] configured = ComboBoxList.SelectedItem is GroupResource ? GetConfiguredImagingCalibrations().ToArray() : [];
            int selected = configured.Count(calibration => calibration.IsSelected);
            SelectAllCheckBox.IsEnabled = configured.Length > 0;
            InvertSelectionButton.IsEnabled = configured.Length > 0;
            updatingImagingCheckBox = true;
            try
            {
                SelectAllCheckBox.IsChecked = selected == 0 ? false : selected == configured.Length ? true : null;
            }
            finally
            {
                updatingImagingCheckBox = false;
            }
        }

        private void UpdateImagingOrder()
        {
            int index = 0;
            foreach (var slot in CalibrationSlotDefinitions.NormalSlotsFor(CalibrationParam.Normal))
            {
                var row = NormalRows.FirstOrDefault(item => item.SlotKey == slot.Key);
                if (row == null) continue;
                int current = NormalRows.IndexOf(row);
                if (current != index) NormalRows.Move(current, index);
                row.HasLeadingSeparator = index > 0;
                index++;
            }
        }

        private void OpenCalibrationItem_Click(object sender, System.Windows.RoutedEventArgs e)
        {
            if ((sender as System.Windows.FrameworkElement)?.DataContext is CalibrationControlRow row)
                row.Resource?.Open();
        }

        private void EditCalibrationItem_Click(object sender, System.Windows.RoutedEventArgs e)
        {
            if ((sender as System.Windows.FrameworkElement)?.DataContext is CalibrationControlRow row)
                row.Resource?.Edit();
        }

        internal event System.Action<int>? TemplateUpdated;

        private void RefreshCalibrationGroups_Click(object sender, System.Windows.RoutedEventArgs e)
        {
            GroupResource.RefreshSavedOptics(PhyCamera);
            RefreshCalibrationGroups();
        }

        private void RefreshCalibrationGroups()
        {
            foreach (var group in groupResources)
                group.SetCalibrationResource();

            for (int i = 0; i < PhyCamera.CalibrationParams.Count; i++)
            {
                var param = PhyCamera.CalibrationParams[i].Value;
                var group = groupResources.FirstOrDefault(g => g.Name == param.CalibrationMode);
                if (group == null) continue;

                bool changed = false;
                foreach (var slot in CalibrationSlotDefinitions.AllSlots)
                {
                    var calibration = slot.ParamGetter(param);
                    var resource = slot.GroupGetter(group);
                    if (!string.IsNullOrWhiteSpace(calibration.FilePath) || string.IsNullOrWhiteSpace(resource?.Name))
                        continue;

                    SetCalibrationFile(calibration, resource);
                    if (!CalibrationSlotDefinitions.ColorSlots.Contains(slot) || param.Color.CalibrationType == cvColorVision.CalibrationType.Empty_Num)
                        calibration.IsSelected = true;
                    changed = true;
                }
                if (changed) TemplateUpdated?.Invoke(i);
            }

            RefreshRows(ComboBoxList.SelectedItem as GroupResource);
        }

        private void OpenCalibrationManager_Click(object sender, System.Windows.RoutedEventArgs e)
        {
            CalibrationEdit calibrationEdit = new(PhyCamera, ComboBoxList.SelectedIndex)
            {
                Owner = System.Windows.Window.GetWindow(this),
            };
            calibrationEdit.ShowDialog();
            RefreshCalibrationGroups();
        }

    }


}
