using ColorVision.Engine.PropertyEditor;
using System.ComponentModel;
using ColorVision.Engine.Utilities;
using ColorVision.Engine.Properties;

namespace ColorVision.Engine.Services.Devices.CfwPort
{
    public class ConfigCfwPort: DeviceServiceConfig
    {
        [DisplayName("SN"), Description("选择相机或光谱仪许可证的 SN，用于服务模式授权。")]
        [PropertyEditorType(typeof(FilterWheelLicensePropertiesEditor))]
        public override string SN { get => base.SN; set => base.SN = value; }

        [LocalizedDisplayName(nameof(Resources.AutoConnect))]
        public bool IsAutoOpen { get => _IsAutoOpen; set { _IsAutoOpen = value; OnPropertyChanged(); } }
        private bool _IsAutoOpen;

        [LocalizedDisplayName(nameof(Resources.SzComName)), PropertyEditorType(typeof(TextSerialPortPropertiesEditor))]
        public string SzComName { get => _szComName; set { _szComName = value; OnPropertyChanged(); } }
        private string _szComName = "COM1";

        [LocalizedDisplayName(nameof(Resources.BaudRate)), PropertyEditorType(typeof(TextBaudRatePropertiesEditor))]
        public int BaudRate { get => _BaudRate; set { _BaudRate = value; OnPropertyChanged(); } }
        private int _BaudRate = 9600;

        [LocalizedDisplayName(nameof(Resources.Timeout))]
        public int Timeout { get => _Timeout; set { _Timeout = value; OnPropertyChanged(); } }
        private int _Timeout = 5000;

        [LocalizedDisplayName(nameof(Resources.RetryCount))]
        public int RetryCount { get => _RetryCount; set { _RetryCount = value; OnPropertyChanged(); } }
        private int _RetryCount = 1;

        [LocalizedDisplayName(nameof(Resources.FilterWheelCount))]
        public int Ports { get => _Ports; set { _Ports = value; OnPropertyChanged(); } } 
        private int _Ports = 6;


        [Browsable(false)] // Preserve existing hardware timing when editing other settings.
        public int Delay { get => _Delay; set { _Delay = value; OnPropertyChanged(); } }
        private int _Delay;

        [Browsable(false)] // Retained in device JSON for legacy consumers.
        public bool IsCVMode { get => _IsCVMode; set { _IsCVMode = value; OnPropertyChanged(); } }
        private bool _IsCVMode;

        [Browsable(false)]
        public bool EnableVSPHub { get => _EnableVSPHub; set { _EnableVSPHub = value; OnPropertyChanged(); } }
        private bool _EnableVSPHub;

        [Browsable(false)]
        public string VirtualPort1Name { get => _VirtualPort1Name; set { _VirtualPort1Name = value; OnPropertyChanged(); } }
        private string _VirtualPort1Name;

        [Browsable(false)]
        public string VirtualPort2Name { get => _VirtualPort2Name; set { _VirtualPort2Name = value; OnPropertyChanged(); } }
        private string _VirtualPort2Name;

    }
}
