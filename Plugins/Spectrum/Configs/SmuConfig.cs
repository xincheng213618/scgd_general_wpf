using ColorVision.Common.MVVM;
using ColorVision.UI;
using cvColorVision;
using System.ComponentModel;
using System.Globalization;

namespace Spectrum.Configs
{
    public class SmuConfig : ViewModelBase, IConfig
    {
        public static SmuConfig Instance => ConfigService.Instance.GetRequiredService<SmuConfig>();

        [DisplayName("设备名称")]
        public string DevName { get => _DevName; set { _DevName = value; OnPropertyChanged(); } }
        private string _DevName = "192.168.100.100";

        [DisplayName("网络连接")]
        public bool IsNet { get => _IsNet; set { _IsNet = value; OnPropertyChanged(); } }
        private bool _IsNet = true;

        [DisplayName("源表类型")]
        public Pss_Type DevType { get => _DevType; set { _DevType = value; OnPropertyChanged(); OnPropertyChanged(nameof(Nplc)); } }
        private Pss_Type _DevType = Pss_Type.Keithley_2400;

        public int BaudRate { get => baudRate; set { baudRate = value; OnPropertyChanged(); } }
        private int baudRate = 9600;

        public double Nplc { get => nplc ?? DefaultNplc(DevType); set { nplc = value; OnPropertyChanged(); } }
        private double? nplc;

        [DisplayName("延迟时间(ms)")]
        public double DelayTime { get => _DelayTime; set { _DelayTime = value; OnPropertyChanged(); } }
        private double _DelayTime;

        [DisplayName("四线制")]
        public bool Is4Wire { get => _Is4Wire; set { _Is4Wire = value; OnPropertyChanged(); } }
        private bool _Is4Wire;

        [DisplayName("前接口")]
        public bool IsFront { get => _IsFront; set { _IsFront = value; OnPropertyChanged(); } }
        private bool _IsFront = true;

        internal static bool SupportsNplc(Pss_Type type) => type is Pss_Type.Keithley_2400 or Pss_Type.Keithley_2600;

        internal static double DefaultNplc(Pss_Type type) => type == Pss_Type.Keithley_2600 ? 1 : 0.01;

        internal static IReadOnlyList<int> GetBaudRates(Pss_Type type) => type switch
        {
            Pss_Type.Keithley_2400 => [300, 600, 1200, 2400, 4800, 9600, 19200, 38400, 57600],
            Pss_Type.Keithley_2600 => [300, 600, 1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200],
            _ => [9600]
        };

        internal static string ValidateConnectionSettings(Pss_Type type, bool isNet, string? address, int baudRate, double delayTime, double nplc)
        {
            if (!PassSx.IsSupportedDeviceType(type)) throw new ArgumentException(DisplayText.Get("连接参数无效，请核对设备类型和连接设置。"));
            if (!double.IsFinite(delayTime) || delayTime < 0) throw new ArgumentException(DisplayText.Get("源表延时必须是非负有限值。"));
            if (SupportsNplc(type))
            {
                double minimum = type == Pss_Type.Keithley_2600 ? 0.001 : 0.01;
                if (!double.IsFinite(nplc) || nplc < minimum || nplc > 10)
                    throw new ArgumentException(DisplayText.Format($"源表积分时间（NPLC）必须在 {minimum:G}～10 之间。"));
            }

            string normalized = address?.Trim() ?? string.Empty;
            if (type == Pss_Type.Vxi11Protocol && !isNet)
                throw new ArgumentException(DisplayText.Get("VXI-11 源表需要使用网口。"));
            if (isNet)
            {
                string[] parts = normalized.Split('.');
                if (parts.Length != 4 || Array.Exists(parts, part => !byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
                    throw new ArgumentException(DisplayText.Get("请输入有效的源表 IPv4 地址，例如 192.168.100.100。"));
                return normalized;
            }

            if (!normalized.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(normalized[3..], NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 256)
                throw new ArgumentException(DisplayText.Get("请选择或输入有效的串口，例如 COM3。"));
            if (!GetBaudRates(type).Contains(baudRate))
                throw new ArgumentException(DisplayText.Get("请选择当前源表支持的串口波特率。"));
            return $"COM{port}";
        }

        internal static void ValidatePoint(Pss_Type type, bool sourceVoltage, double source, double limit)
        {
            if (!double.IsFinite(source) || !double.IsFinite(limit) || limit == 0)
                throw new ArgumentException(DisplayText.Get("源值和保护限值必须是有限值，保护限值不能为 0。"));

            double voltage = Math.Abs(sourceVoltage ? source : limit);
            double current = Math.Abs(sourceVoltage ? limit : source) / 1000;
            bool withinLimits = type switch
            {
                Pss_Type.Keithley_2400 => voltage <= 200 && current <= (voltage > 20 ? 0.1 : 1),
                Pss_Type.Keithley_2600 => voltage <= 40 && current <= (voltage > 6 ? 1 : 3),
                Pss_Type.Precise_S100 => voltage <= 30 && current <= 1,
                _ => true
            };
            if (!withinLimits) throw new ArgumentException(DisplayText.Get("源值或保护限值超过当前源表的客户端限制。"));
        }
    }
}
