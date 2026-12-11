#pragma warning disable CA1822,CA1863
using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Themes;
using ColorVision.Themes.Controls;
using cvColorVision;
using System;
using System.Windows;

namespace ColorVision.Engine.Services.PhyCameras
{
    /// <summary>
    /// EditConfigPhyCamera.xaml 的交互逻辑
    /// </summary>
    public partial class EditConfigPhyCamera : Window
    {
        public PhyCamera PhyCamera { get; }
        public ConfigPhyCamera EditConfig { get; }

        public EditConfigPhyCamera(PhyCamera phyCamera)
            : this(phyCamera, PhysicalCameraModelSelection.FindDiscoveredModel(phyCamera?.Code))
        {
        }

        internal EditConfigPhyCamera(PhyCamera phyCamera, CameraModel? discoveredModel)
        {
            PhyCamera = phyCamera ?? throw new ArgumentNullException(nameof(phyCamera));
            EditConfig = PhyCamera.Config.Clone();
            EditConfig.CFW = PhyCamera.Config.CFW.CloneForEdit();

            InitializeComponent();
            this.ApplyCaption();
            DataContext = this;

            ConfigEditor.Initialize(EditConfig, discoveredModel);
        }

        internal void SelectMotorSettings() => ConfigEditor.SelectMotorSettings();

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            if (!PhyCamera.CanConfigure)
            {
                MessageBox1.Show(this, EngineLocalization.Get("当前权限不足，无法保存物理相机配置。"), "ColorVision");
                return;
            }
            if (!ConfigEditor.TryValidateCameraParameters(out string message))
            {
                MessageBox1.Show(this, message, Properties.Resources.TitleEditCameraConfig);
                return;
            }
            if (EditConfig.TryGetHkRoiAlignmentWarning(out string warning))
            {
                ConfigEditor.SelectCameraParameters();
                if (MessageBox1.Show(this, warning, Properties.Resources.TitleEditCameraConfig, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                {
                    return;
                }
            }

            EditConfig.CFW.NormalizeChannelCfgsForSave();
            PhyCamera.DemandConfigurationAccess();
            EditConfig.FileServerCfg = PhyCamera.Config.FileServerCfg;
            EditConfig.CopyTo(PhyCamera.Config);
            DialogResult = true;
            Close();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}
