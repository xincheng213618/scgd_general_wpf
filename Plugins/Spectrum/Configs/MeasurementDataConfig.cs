using ColorVision.Common.MVVM;
using ColorVision.UI;
using cvColorVision;
using Newtonsoft.Json;
using System.ComponentModel;

namespace Spectrum
{
    public enum AutoDarkControlMode
    {
        Shutter,
        FilterWheel
    }

    [DisplayName("EmissionSP100设置")]
    public class SetEmissionSP100Config : ViewModelBase, IConfig
    {
        public static SetEmissionSP100Config Instance => ConfigService.Instance.GetRequiredService<SetEmissionSP100Config>();

        public bool IsEnabled { get => _IsEnabled; set { _IsEnabled = value; OnPropertyChanged(); } }
        private bool _IsEnabled = true;

        public int nStartPos { get => _nStartPos; set { _nStartPos = value; OnPropertyChanged(); } }
        private int _nStartPos = 1691;

        public int nEndPos { get => _nEndPos; set { _nEndPos = value; OnPropertyChanged(); } }
        private int _nEndPos = 2048;

        public double dMeanThreshold { get => _dMeanThreshold; set { _dMeanThreshold = value; OnPropertyChanged(); } }
        private double _dMeanThreshold = 80;
    }
    [DisplayName("自动积分时间配置")]
    public class IntTimeConfig : ViewModelBase, IConfig
    {
        [DisplayName("积分时间上限Ms")]
        public int IntLimitTime { get => _IntLimitTime; set { _IntLimitTime = value; OnPropertyChanged(); } }
        private int _IntLimitTime = 6000;

        [DisplayName("自动积分时间起始")]
        public float AutoIntTimeB { get => _AutoIntTimeB; set { _AutoIntTimeB = value; OnPropertyChanged(); } }
        private float _AutoIntTimeB = 1;

        [DisplayName("自动积分阈值(%)")]
        public double MaxPercent { get => _MaxPercent; set { _MaxPercent = value; OnPropertyChanged(); Max = (int)(_MaxPercent * 655.35); } } // 655.35 = 65535 / 100, converts percentage to 16-bit ADC scale
        private double _MaxPercent = 76.3;

        [Browsable(false)]
        public int Max { get => _Max; set { _Max = value; OnPropertyChanged(); } }
        private int _Max = 50000;

        [DisplayName("旧版本模式")]
        public bool IsOldVersion { get => _IsOldVersion; set { _IsOldVersion = value; OnPropertyChanged(); } }
        private bool _IsOldVersion = false;
    }

    public class GetDataConfig : ViewModelBase, IConfig
    {
        [DisplayName("平滑算法")]
        [Description("默认均值滤波保持原有测量数据；SG 使用优化后的二阶算法，会改变光谱结果，尚未通过真实光谱数据验证。")]
        public SpectrumSmoothingMethod SmoothingMethod { get => _SmoothingMethod; set { _SmoothingMethod = value; OnPropertyChanged(); } }
        private SpectrumSmoothingMethod _SmoothingMethod = SpectrumSmoothingMethod.Mean;

        [DisplayName("是否开启同步频率")]
        public bool IsSyncFrequencyEnabled { get => _IsSyncFrequencyEnabled; set { _IsSyncFrequencyEnabled = value; OnPropertyChanged(); } }
        private bool _IsSyncFrequencyEnabled;

        [DisplayName("同步频率")]
        public double Syncfreq { get => _Syncfreq; set { _Syncfreq = value; OnPropertyChanged(); } }
        private double _Syncfreq = 1000;

        [DisplayName("同步频率系数")]
        public int SyncfreqFactor { get => _SyncfreqFactor; set { _SyncfreqFactor = value; OnPropertyChanged(); } }
        private int _SyncfreqFactor = 10;

        [DisplayName("滤波宽度")]
        [Description("原始采样点数。均值滤波沿用原规则：小于等于 2 时使用 5 点，支持偶数窗口；SG 必须使用 3～2047 的奇数，且不超过实际采样点数。")]
        public int FilterBW { get => _FilterBW; set { _FilterBW = value; OnPropertyChanged(); } }
        private int _FilterBW = 5;

        [DisplayName("起始波长")]
        [Description("本地采集范围 380–780 nm，按 0.1 nm 取值，包含起点和终点。")]
        public float SetWL1 { get => _SetWL1; set { _SetWL1 = value; OnPropertyChanged(); } }
        private float _SetWL1 = 380;

        [DisplayName("结束波长")]
        [Description("本地采集范围 380–780 nm，按 0.1 nm 取值，包含起点和终点。")]
        public float SetWL2 { get => _SetWL2; set { _SetWL2 = value; OnPropertyChanged(); } }
        private float _SetWL2 = 780;
    }

    [DisplayName("自动积分与数据采集配置")]
    public class MeasurementDataConfig : ViewModelBase
    {

        [DisplayName("自动积分时间配置")]
        public IntTimeConfig IntTimeConfig { get => _IntTimeConfig; set { _IntTimeConfig = value; OnPropertyChanged(); } }
        private IntTimeConfig _IntTimeConfig = new IntTimeConfig();

        [DisplayName("数据采集配置")]
        public GetDataConfig GetDataConfig { get => _GetDataConfig; set { _GetDataConfig = value; OnPropertyChanged(); } }
        private GetDataConfig _GetDataConfig = new GetDataConfig();
    }


    public class AutodarkParam : ViewModelBase,IConfig
    {
        [DisplayName("AutoDarkControlMode")]
        public AutoDarkControlMode ControlMode
        {
            get => _ControlMode;
            set { if (SetProperty(ref _ControlMode, value)) OnPropertyChanged(nameof(UseFilterWheel)); }
        }
        private AutoDarkControlMode _ControlMode = AutoDarkControlMode.Shutter;

        [JsonIgnore, Browsable(false)]
        public bool UseFilterWheel
        {
            get => ControlMode == AutoDarkControlMode.FilterWheel;
            set => ControlMode = value ? AutoDarkControlMode.FilterWheel : AutoDarkControlMode.Shutter;
        }

        [DisplayName("FilterWheelDarkPosition")]
        [PropertyVisibility(nameof(ControlMode), AutoDarkControlMode.FilterWheel)]
        public int FilterWheelDarkPosition
        {
            get => _FilterWheelDarkPosition;
            set { _FilterWheelDarkPosition = value; OnPropertyChanged(); }
        }
        private int _FilterWheelDarkPosition = -1;

        [DisplayName("起始时间(ms)")]
        public float fTimeStart { get => _fTimeStart; set { _fTimeStart = value; OnPropertyChanged(); OnPropertyChanged(nameof(nEndTime)); } }
        private float _fTimeStart = 50f;

        [DisplayName("步进(ms)")]
        public int nStepTime { get => _nStepTime; set { _nStepTime = value; OnPropertyChanged(); OnPropertyChanged(nameof(nEndTime)); } }
        private int _nStepTime = 100;

        [DisplayName("步数")]
        public int nStepCount { get => _nStepCount; set { _nStepCount = Math.Max(1, value); OnPropertyChanged(); OnPropertyChanged(nameof(nEndTime)); } }
        private int _nStepCount = 1;

        [DisplayName("结束时间(ms)")]
        [JsonIgnore]
        public int nEndTime { get => (int)Math.Round(fTimeStart + (long)nStepCount * nStepTime); set => RecalculateStepCount(value); }

        private void RecalculateStepCount(int _nEndTime)
        {
            if (nStepTime > 0)
            {
                double intervals = Math.Max(0, (_nEndTime - fTimeStart) / nStepTime);
                nStepCount = (int)Math.Round(intervals);
            }
            else
            {
                nStepCount = 1;
            }
        }

        /// <summary>
        /// Action delegate set by MainWindow to execute adaptive auto dark calibration
        /// </summary>
        [JsonIgnore]
        [Browsable(false)]
        public Action ExecuteAdaptiveAutoDark { get; set; }
    }
}
