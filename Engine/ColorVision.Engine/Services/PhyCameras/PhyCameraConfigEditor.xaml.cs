#pragma warning disable CA1822,CA1863
using ColorVision.Common.Utilities;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.UI;
using cvColorVision;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace ColorVision.Engine.Services.PhyCameras
{
    public partial class PhyCameraConfigEditor : UserControl
    {
        private bool _isInitializing = true;
        private CameraModel? _cameraModelAnchor;

        public ConfigPhyCamera EditConfig { get; private set; } = null!;

        public PhyCameraConfigEditor()
        {
            InitializeComponent();
        }

        public void Initialize(ConfigPhyCamera config) => Initialize(config, null);

        internal void Initialize(ConfigPhyCamera config, CameraModel? cameraModelAnchor)
        {
            ArgumentNullException.ThrowIfNull(config);
            _isInitializing = true;
            EditConfig = config;
            EditConfig.CFW.EnsureChannelCfgsForEdit();
            DataContext = this;
            SetCameraModelConstraint(cameraModelAnchor);
            InitializeComboSources();
            InitializeChannelOptions();
            RebuildGeneratedFields();
            UpdateChannelOptions(false);
            ConfigTabs.SelectedItem = EditConfig.CameraMode == CameraMode.CV_MODE ? CfwTab : CameraTab;
            _isInitializing = false;
        }

        public void SelectCameraParameters() => ConfigTabs.SelectedItem = CameraTab;

        internal void SelectMotorSettings() => ConfigTabs.SelectedItem = MotorTab;

        internal void SetCameraModelConstraint(CameraModel? cameraModelAnchor)
        {
            bool wasInitializing = _isInitializing;
            _isInitializing = true;
            try
            {
                _cameraModelAnchor = cameraModelAnchor is { } established && Enum.IsDefined(established) ? established : null;
                CameraModel selected = EditConfig.CameraModel;
                if (_cameraModelAnchor is { } anchor && !PhysicalCameraModelSelection.Allows(anchor, selected))
                    selected = anchor;
                ComboxCameraModel.ItemsSource = Enum.GetValues<CameraModel>()
                    .Where(model => PhysicalCameraModelSelection.Allows(_cameraModelAnchor, model))
                    .Select(model => new KeyValuePair<CameraModel, string>(model, model.ToDescription()))
                    .ToArray();
                EditConfig.CameraModel = selected;
                ComboxCameraModel.SetCurrentValue(ComboBox.SelectedValueProperty,
                    Enum.IsDefined(selected) ? selected : null);
            }
            finally { _isInitializing = wasInitializing; }
        }

        private void ComboxCameraModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isInitializing && ComboxCameraModel.SelectedItem is KeyValuePair<CameraModel, string> choice
                && PhysicalCameraModelSelection.Allows(_cameraModelAnchor, choice.Key))
                EditConfig.CameraModel = choice.Key;
        }

        private void InitializeComboSources()
        {
            var cameraModes = Enum.GetValues<CameraMode>();
            if (!cameraModes.Contains(EditConfig.CameraMode))
            {
                EditConfig.CameraMode = CameraMode.BV_MODE;
            }

            ComboxCameraMode.ItemsSource = cameraModes
                .Where(mode => mode != CameraMode.LVTOBV_MODE || mode == EditConfig.CameraMode)
                .Select(item => new KeyValuePair<CameraMode, string>(item, item.ToDescription()))
                .ToArray();
            ComboxCameraMode.SetCurrentValue(ComboBox.SelectedValueProperty, EditConfig.CameraMode);

            ComboxCameraImageBpp.ItemsSource = Enum.GetValues<ImageBpp>()
                .Select(item => new KeyValuePair<ImageBpp, string>(item, item.ToDescription()));
        }

        private void InitializeChannelOptions()
        {
            var imageChannelTypeList = new[]
            {
                new KeyValuePair<ImageChannelType, string>(ImageChannelType.Gray_X, Properties.Resources.ChannelR),
                new KeyValuePair<ImageChannelType, string>(ImageChannelType.Gray_Y, Properties.Resources.ChannelG),
                new KeyValuePair<ImageChannelType, string>(ImageChannelType.Gray_Z, Properties.Resources.ChannelB)
            };

            chType1.ItemsSource = imageChannelTypeList;
            chType2.ItemsSource = imageChannelTypeList;
            chType3.ItemsSource = imageChannelTypeList;
        }

        private void InitializeGeneratedFields()
        {
            AddGeneratedField(CfwConfigPanel, EditConfig.CFW, nameof(CFWPORT.IsUseCFW), Properties.Resources.LabelEnableCFW);
            AddGeneratedField(CfwConfigPanel, EditConfig.CFW, nameof(CFWPORT.IsBingNDDevice), Properties.Resources.LabelBindNDDevice, nameof(CFWPORT.IsUseCFW));
            AddGeneratedField(CfwConfigPanel, EditConfig.CFW, nameof(CFWPORT.NDBindDeviceCode), Properties.Resources.FilterWheel_NdDevice, nameof(CFWPORT.IsUseCFW));
            AddGeneratedField(CfwConfigPanel, EditConfig.CFW, nameof(CFWPORT.IsCOM), Properties.Resources.EnableSerialPort, nameof(CFWPORT.IsUseCFW));
            AddGeneratedField(CfwConfigPanel, EditConfig.CFW, nameof(CFWPORT.SzComName), Properties.Resources.Serial, nameof(CFWPORT.IsUseCFW));
            AddGeneratedField(CfwConfigPanel, EditConfig.CFW, nameof(CFWPORT.BaudRate), Properties.Resources.BaudRate, nameof(CFWPORT.IsUseCFW));
            AddGeneratedField(CfwConfigPanel, EditConfig.CFW, nameof(CFWPORT.CFWNum), Properties.Resources.LabelFilterWheelCount, nameof(CFWPORT.IsUseCFW));
            AddGeneratedField(CfwConfigPanel, EditConfig.CFW, nameof(CFWPORT.EnableResetND), Properties.Resources.FilterWheel_ResetNd, nameof(CFWPORT.IsUseCFW));
            AddGeneratedField(CfwConfigPanel, EditConfig.CFW, nameof(CFWPORT.IsNDPort), Properties.Resources.FilterWheel_NdPort, nameof(CFWPORT.IsUseCFW));
            AddGeneratedField(CfwConfigPanel, EditConfig.CFW, nameof(CFWPORT.NDMaxExpTime), Properties.Resources.FilterWheel_MaxExposure, nameof(CFWPORT.IsUseCFW));
            AddGeneratedField(CfwConfigPanel, EditConfig.CFW, nameof(CFWPORT.NDMinExpTime), Properties.Resources.FilterWheel_MinExposure, nameof(CFWPORT.IsUseCFW));
            AddGeneratedField(CfwConfigPanel, EditConfig.CFW, nameof(CFWPORT.NDRate), Properties.Resources.FilterWheel_Rate, nameof(CFWPORT.IsUseCFW));
            AddGeneratedField(CfwConfigPanel, EditConfig.CFW, nameof(CFWPORT.NDCaliNameGroups), Properties.Resources.FilterWheel_CalibrationGroups, nameof(CFWPORT.IsUseCFW));

            AddGeneratedPanel(CameraCfgPanel, EditConfig.CameraCfg, showCategoryHeader: false);
            AddGeneratedPanel(MotorConfigPanel, EditConfig.MotorConfig, showCategoryHeader: false);
            AddGeneratedPanel(CameraParameterLimitPanel, EditConfig.CameraParameterLimit);
        }

        private void RebuildGeneratedFields()
        {
            CfwConfigPanel.Children.Clear();
            CameraCfgPanel.Children.Clear();
            MotorConfigPanel.Children.Clear();
            CameraParameterLimitPanel.Children.Clear();
            InitializeGeneratedFields();
        }

        private void AddGeneratedField(Panel panel, object config, string propertyName, string? labelText = null, string? visibleWhenProperty = null)
        {
            try
            {
                var field = PropertyEditorHelper.GenProperties(config, propertyName);
                field.HorizontalAlignment = HorizontalAlignment.Stretch;
                field.VerticalAlignment = VerticalAlignment.Top;
                NormalizeGeneratedText(field);

                if (!string.IsNullOrWhiteSpace(labelText))
                {
                    var label = field.Children.OfType<TextBlock>().FirstOrDefault();
                    if (label != null)
                    {
                        label.Text = labelText;
                    }
                }

                if (string.IsNullOrWhiteSpace(visibleWhenProperty))
                {
                    panel.Children.Add(field);
                    return;
                }

                var host = new Border
                {
                    Child = field,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Top
                };
                BindBoolVisibility(host, config, visibleWhenProperty);
                panel.Children.Add(host);
            }
            catch
            {
            }
        }

        private void AddGeneratedPanel(Panel panel, object config, bool showCategoryHeader = true)
        {
            var options = config is MotorConfig
                ? new PropertyEditorAdvancedOptions(_ => false) { UseIntegratedCategoryLayout = false, PropertyLabelWidth = 136 }
                : null;
            var editor = PropertyEditorHelper.GenPropertyEditorControl(config, showCategoryHeader: showCategoryHeader, advancedOptions: options);
            NormalizeGeneratedEditor(editor);
            if (editor.Children.Count > 0)
            {
                panel.Children.Add(editor);
            }
        }

        private void BindBoolVisibility(FrameworkElement element, object source, string path)
        {
            var binding = new Binding(path)
            {
                Source = source,
                Mode = BindingMode.OneWay
            };

            if (TryFindResource("bool2VisibilityConverter") is IValueConverter converter)
            {
                binding.Converter = converter;
            }

            element.SetBinding(UIElement.VisibilityProperty, binding);
        }

        private static void NormalizeGeneratedEditor(StackPanel editor)
        {
            editor.HorizontalAlignment = HorizontalAlignment.Stretch;
            editor.VerticalAlignment = VerticalAlignment.Top;
            NormalizeGeneratedText(editor);

            foreach (var border in editor.Children.OfType<Border>())
            {
                border.HorizontalAlignment = HorizontalAlignment.Stretch;
                border.VerticalAlignment = VerticalAlignment.Top;
                if (border.Child is FrameworkElement child)
                {
                    child.HorizontalAlignment = HorizontalAlignment.Stretch;
                    child.VerticalAlignment = VerticalAlignment.Top;
                }
            }
        }

        private static void NormalizeGeneratedText(DependencyObject element)
        {
            if (element is Control control)
            {
                control.FontWeight = FontWeights.Normal;
            }

            if (element is TextBlock textBlock)
            {
                textBlock.FontWeight = FontWeights.Normal;
            }

            foreach (var child in LogicalTreeHelper.GetChildren(element))
            {
                if (child is DependencyObject dependencyObject)
                {
                    NormalizeGeneratedText(dependencyObject);
                }
            }
        }

        internal bool TryValidateCameraParameters(out string message)
        {
            if (!TryValidateCameraModel(_cameraModelAnchor, EditConfig.CameraModel, out message))
                return false;

            if (HasInvalidTextInput(CameraCfgPanel) || HasInvalidTextInput(CameraParameterLimitPanel))
            {
                message = EngineLocalization.Get("请检查相机参数中标出的输入值。");
                SelectCameraParameters();
                return false;
            }

            if (EditConfig.CameraParameterLimit.TryValidate(out message))
                return true;

            SelectCameraParameters();
            return false;
        }

        private static bool TryValidateCameraModel(CameraModel? anchor, CameraModel model, out string message)
        {
            bool allowed = PhysicalCameraModelSelection.Allows(anchor, model);
            message = allowed ? string.Empty : EngineLocalization.Get("PhysicalCamera_ModelFamilyMismatch");
            return allowed;
        }

        private static bool HasInvalidTextInput(DependencyObject element)
        {
            if (element is UIElement { Visibility: Visibility.Collapsed })
                return false;

            if (element is TextBox textBox)
            {
                if (textBox.IsKeyboardFocused)
                    textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();

                return Validation.GetHasError(textBox);
            }

            return LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>().Any(HasInvalidTextInput);
        }

        private void ComboxCameraMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing)
            {
                return;
            }

            UpdateChannelOptions(true);
        }

        private void UpdateChannelOptions(bool applyModeDefaults)
        {
            List<ImageChannel> channels = new() { EditConfig.Channel };
            if (applyModeDefaults)
            {
                EditConfig.CFW.IsUseCFW = EditConfig.CameraMode == CameraMode.CV_MODE;
            }

            ComboxCameraChannel.ItemsSource = channels
                .Select(item => new KeyValuePair<ImageChannel, string>(item, item.ToDescription()));
            ComboxCameraChannel.SetCurrentValue(ComboBox.SelectedValueProperty, EditConfig.Channel);
            ComboxCameraChannel.IsEnabled = false;
            ChannelField.Visibility = EditConfig.CameraMode == CameraMode.LV_MODE ? Visibility.Collapsed : Visibility.Visible;

            if (EditConfig.CameraMode == CameraMode.CV_MODE && applyModeDefaults)
            {
                ConfigTabs.SelectedItem = CfwTab;
            }

            if (EditConfig.CameraMode != CameraMode.CV_MODE && ConfigTabs.SelectedItem == CfwTab)
            {
                ConfigTabs.SelectedItem = CameraTab;
            }
        }

        private void ResetChannels_Click(object sender, RoutedEventArgs e)
        {
            EditConfig.CFW.ChannelCfgs.Clear();
            EditConfig.CFW.EnsureChannelCfgsForEdit();
        }

        public void OpenPropertyEditor(Window owner) => OpenPropertyEditor(owner, _ => _cameraModelAnchor);

        internal void OpenPropertyEditor(Window owner, Func<ConfigPhyCamera, CameraModel?> resolveCameraModelAnchor)
        {
            var originalCameraCfg = EditConfig.CameraCfg;
            var propertyEditorWindow = new PropertyEditorWindow(EditConfig, PropertyEditorEditMode.Transactional)
            {
                Owner = owner,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            propertyEditorWindow.Submitting += (s, e) =>
            {
                var draft = (ConfigPhyCamera)propertyEditorWindow.EditConfig;
                if (!TryValidateCameraModel(resolveCameraModelAnchor(draft), draft.CameraModel, out string message)
                    || !draft.CameraParameterLimit.TryValidate(out message))
                {
                    e.ErrorMessage = message;
                    e.Cancel = true;
                }
            };
            propertyEditorWindow.Submitted += (s, e) =>
            {
                // Submitting replaces CameraCfg with a copy of its browsable properties.
                var cameraCfg = EditConfig.CameraCfg;
                cameraCfg.Ob = originalCameraCfg.Ob;
                cameraCfg.ObR = originalCameraCfg.ObR;
                cameraCfg.ObT = originalCameraCfg.ObT;
                cameraCfg.ObB = originalCameraCfg.ObB;

                _isInitializing = true;
                EditConfig.CFW.EnsureChannelCfgsForEdit();
                SetCameraModelConstraint(resolveCameraModelAnchor(EditConfig));
                InitializeComboSources();
                UpdateChannelOptions(false);
                DataContext = null;
                DataContext = this;
                RebuildGeneratedFields();
                _isInitializing = false;
            };
            propertyEditorWindow.ShowDialog();
        }

    }
}
