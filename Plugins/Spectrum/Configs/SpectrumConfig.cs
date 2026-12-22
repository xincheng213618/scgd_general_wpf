using ColorVision.Common.MVVM;
using ColorVision.UI;
using log4net;
using Newtonsoft.Json;
using Spectrum.PropertyEditor;
using System.ComponentModel;
using System.Globalization;

namespace Spectrum.Configs
{
    internal readonly record struct OpticalPort(string Name, int BaudRate)
    {
        internal int Number => Name?.StartsWith("COM", StringComparison.OrdinalIgnoreCase) == true &&
            int.TryParse(Name.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out int port) ? port : 0;
    }

    public abstract class OpticalSerialConfig : ViewModelBase
    {
        [DisplayName("Serial"), PropertyEditorType(typeof(TextSerialPortPropertiesEditor))]
        public string SzComName
        {
            get => portName;
            set
            {
                if (SetProperty(ref portName, value?.Trim() ?? string.Empty))
                    OnPropertyChanged(nameof(AutoConnect));
            }
        }
        private string portName = "COM1";

        [DisplayName("BaudRate"), PropertyEditorType(typeof(TextBaudRatePropertiesEditor))]
        public int BaudRate { get => baudRate; set => SetProperty(ref baudRate, value); }
        private int baudRate = 9600;

        // Both devices used to persist COM1 even when the user never configured them.
        [DisplayName("随光谱仪连接")]
        public bool AutoConnect
        {
            get => autoConnect ?? Port.Number > 1;
            set => SetProperty(ref autoConnect, value);
        }
        private bool? autoConnect;

        public bool ShouldSerializeAutoConnect() => autoConnect.HasValue;

        internal OpticalPort Port => new(SzComName, BaudRate);
    }

    public class ShutterConfig : OpticalSerialConfig
    {
        [DisplayName("反接"), Description("默认 a 遮光、b 通光。反接后交换两者，请复测并重新校零。")]
        public bool ReverseShutter { get => reverseShutter; set { reverseShutter = value; OnPropertyChanged(); } }
        private bool reverseShutter;

        [DisplayName("DelayMs")]
        public int DelayTime { get => _DelayTime; set { _DelayTime = value; OnPropertyChanged(); } }
        private int _DelayTime = 1000;
    }

    public class SpectrumConfig : ViewModelBase, IConfig
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(SpectrumConfig));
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

        public FilterWheelConfig FilterWheelConfig { get => _FilterWheelConfig; set { _FilterWheelConfig = value ?? new(); OnPropertyChanged(); } }
        private FilterWheelConfig _FilterWheelConfig = new FilterWheelConfig();

        internal (OpticalPort? Shutter, OpticalPort? Wheel) GetWindowPorts(int spectrometerPort)
        {
            OpticalPort? ConfiguredPort(OpticalSerialConfig config)
            {
                var port = config.Port;
                if (!config.AutoConnect || port.Number <= 0 || port.BaudRate <= 0) return null;
                if (port.Number != spectrometerPort) return port;
                log.Warn($"串口 {port.Name} 已用于光谱仪，跳过该串口的自动连接");
                return null;
            }

            var shutter = ConfiguredPort(ShutterConfig);
            var wheel = ConfiguredPort(FilterWheelConfig);
            if (shutter is { } s && wheel?.Number == s.Number)
            {
                log.Warn($"快门、滤色轮配置了同一串口 {s.Name}，跳过自动连接");
                return (null, null);
            }
            return (shutter, wheel);
        }
    }
}
