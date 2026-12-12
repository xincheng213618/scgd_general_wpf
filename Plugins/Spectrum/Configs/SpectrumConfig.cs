using ColorVision.Common.MVVM;
using ColorVision.UI;
using Newtonsoft.Json;
using Spectrum.PropertyEditor;
using System.ComponentModel;

namespace Spectrum.Configs
{
    public class ShutterConfig : ViewModelBase
    {
        [DisplayName("Serial"), PropertyEditorType(typeof(TextSerialPortPropertiesEditor))]
        public string SzComName { get => _Addr; set { _Addr = value; OnPropertyChanged(); } }
        private string _Addr = "COM1";

        [DisplayName("BaudRate"), PropertyEditorType(typeof(TextBaudRatePropertiesEditor))]
        public int BaudRate { get => _BaudRate; set { _BaudRate = value; OnPropertyChanged(); } }
        private int _BaudRate = 9600;

        [DisplayName("反接"), Description("默认 a 遮光、b 通光。反接后交换两者，请复测并重新校零。")]
        public bool ReverseShutter { get => reverseShutter; set { reverseShutter = value; OnPropertyChanged(); } }
        private bool reverseShutter;

        [DisplayName("DelayMs")]
        public int DelayTime { get => _DelayTime; set { _DelayTime = value; OnPropertyChanged(); } }
        private int _DelayTime = 1000;
    }

    public class SpectrumConfig : ViewModelBase, IConfig
    {
        public static SpectrumConfig Instance => ConfigService.Instance.GetRequiredService<SpectrumConfig>();



        public SpectrometerType SpectrometerType
        {
            get => _SpectrometerType;
            set { if (SetProperty(ref _SpectrometerType, value)) OnPropertyChanged(nameof(IsGaolitongUsb)); }
        }
        private SpectrometerType _SpectrometerType = SpectrometerType.CMvSpectra;

        public bool IsComPort
        {
            get => _IsComPort;
            set { if (SetProperty(ref _IsComPort, value)) OnPropertyChanged(nameof(IsGaolitongUsb)); }
        }
        private bool _IsComPort;

        [JsonIgnore]
        public bool IsGaolitongUsb => SpectrometerType == SpectrometerType.Gaolitong && !IsComPort;

        public string GaolitongUsbSerialNumber
        {
            get => gaolitongUsbSerialNumber;
            set => SetProperty(ref gaolitongUsbSerialNumber, value ?? string.Empty);
        }
        private string gaolitongUsbSerialNumber = string.Empty;

        public string SzComName { get => _szComName; set { _szComName = value; OnPropertyChanged(); } }
        private string _szComName = "COM1";

        public int BaudRate { get => _BaudRate; set { _BaudRate = value; OnPropertyChanged(); } }
        private int _BaudRate = 9600;



        public ShutterConfig ShutterConfig { get => _ShutterConfig; set { _ShutterConfig = value ?? new(); OnPropertyChanged(); } }
        private ShutterConfig _ShutterConfig = new ShutterConfig();

        public FilterWheelConfig FilterWheelConfig { get => _FilterWheelConfig; set { _FilterWheelConfig = value; OnPropertyChanged(); } }
        private FilterWheelConfig _FilterWheelConfig = new FilterWheelConfig();
    }
}
