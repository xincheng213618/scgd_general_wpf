using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Themes;
using ColorVision.UI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;


namespace ColorVision.Engine.Services.Devices.Camera
{
    /// <summary>
    /// EditCamera.xaml 的交互逻辑
    /// </summary>
    public partial class EditCamera : Window
    {
        private (string Name, string? CameraCode, bool IsAutoOpen) initialConnectionSettings;
        private readonly CameraAcquisitionSettingsDraft acquisitionDraft;
        private TextBox fitToleranceEditor = null!;
        private readonly DeviceConfigurationTarget openingTarget;

        public DeviceCamera DeviceCamera { get; set; }

        public MQTTCamera Service { get => DeviceCamera.DService; }

        public ConfigCamera EditConfig { get; set; }

        public EditCamera(DeviceCamera mQTTDeviceCamera)
        {
            DeviceCamera = mQTTDeviceCamera;
            openingTarget = mQTTDeviceCamera.CaptureConfigurationTarget();
            acquisitionDraft = new CameraAcquisitionSettingsDraft(DeviceCamera.DisplayConfig);
            InitializeComponent();
            this.ApplyCaption();
        }

        public List<PhyCamera> PhyCameras { get; set; } = new List<PhyCamera>();

        private void Window_Initialized(object sender, EventArgs e)
        {
            var phyCameraManager = PhyCameraManager.GetInstance();
            var deviceCamera = DeviceCamera;
            PhyCameras = phyCameraManager.PhyCameras
                .Where(p => p.DeviceCamera == null || p.DeviceCamera.Name == deviceCamera.Name)
                .ToList();

            CameraPhyID.ItemsSource = PhyCameras;

            CameraPhyID.SelectedItem = phyCameraManager.GetPhyCamera(deviceCamera.Config.CameraCode);
            TextSearch.SetTextPath(CameraPhyID, nameof(PhyCamera.Code));
            CameraPhyID.ItemTemplate = TextSNPropertiesEditor.CreateCameraSnItemTemplate();
            CameraPhyID.ItemContainerStyle = TextSNPropertiesEditor.CreateCameraSnItemContainerStyle(CameraPhyID.ItemTemplate);

            ConfigCamera config = deviceCamera.Config;
            EditConfig = new ConfigCamera { Name = config.Name, CameraCode = config.CameraCode, IsAutoOpen = config.IsAutoOpen };
            initialConnectionSettings = (EditConfig.Name, EditConfig.CameraCode, EditConfig.IsAutoOpen);
            DataContext = DeviceCamera;
            EditContent.DataContext = EditConfig;

            foreach (string name in CameraAcquisitionSettingsDraft.EditableProperties)
            {
                var field = PropertyEditorHelper.GenProperties(acquisitionDraft.Settings, name, Properties.Resources.ResourceManager);
                if (name == nameof(DisplayCameraConfig.FitScoreTolerancePercent))
                    fitToleranceEditor = field.Children.OfType<TextBox>().Single();
                field.Margin = new Thickness(0, 3, 0, 5);
                field.MinHeight = 28;
                AcquisitionFields.Children.Add(field);
            }
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            Keyboard.ClearFocus();
            fitToleranceEditor.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            if (Validation.GetHasError(fitToleranceEditor) || !LocalAutoFocusSettings.IsValidFitTolerance(acquisitionDraft.Settings.FitScoreTolerancePercent))
            {
                if (acquisitionDraft.Settings.UseLocalCamera)
                {
                    StatusText.Text = EngineLocalization.Get("Focus_Edit_InvalidFitTolerance");
                    StatusText.Visibility = Visibility.Visible;
                    fitToleranceEditor.Focus();
                    return;
                }
                acquisitionDraft.Settings.FitScoreTolerancePercent = DeviceCamera.DisplayConfig.FitScoreTolerancePercent;
            }
            try
            {
                DeviceCamera.DemandConfigurationAccess();
                if (!DeviceCamera.TryAdmitConfigurationEdit(openingTarget, this)) return;
                var settings = (EditConfig.Name, EditConfig.CameraCode, EditConfig.IsAutoOpen);
                if (settings != initialConnectionSettings)
                {
                    DeviceCamera.EnsurePhyCameraBindingCanChange(settings.CameraCode);
                    DeviceCamera.CommitConfiguration(() =>
                    {
                        ConfigCamera config = DeviceCamera.Config;
                        config.Name = settings.Name;
                        config.CameraCode = settings.CameraCode;
                        config.IsAutoOpen = settings.IsAutoOpen;
                    }, openingTarget);
                    initialConnectionSettings = settings;
                }
                DeviceCamera.SaveAcquisitionSettings(acquisitionDraft);
                DialogResult = true;
            }
            catch (Exception ex)
            {
                MQTTServiceBase.log.Error("保存相机配置失败。", ex);
                StatusText.Text = ex.Message;
                StatusText.Visibility = Visibility.Visible;
            }
        }

        private void CameraPhyID_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (EditConfig == null || sender is not ComboBox { SelectedItem: PhyCamera phyCamera }) return;

            EditConfig.CameraCode = phyCamera.Code;
        }
    }
}
