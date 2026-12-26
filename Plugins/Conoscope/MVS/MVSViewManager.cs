#pragma warning disable CA1707,CA1712,CA1822
using ColorVision.Common.MVVM;
using ColorVision.UI;
using Newtonsoft.Json;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;

namespace Conoscope.MVS
{
    public enum PixelType
    {
        PixelType_Gvsp_BayerGB8 = 0x0108000a,
        PixelType_Gvsp_RGB8_Packed = 0x02180014
    }

    public class MVSViewWindowConfig : ViewModelBase, IConfig
    {
        private static readonly double[] DefaultGratingDiameters = [3d, 2d, 1d, 0.5d];

        public static MVSViewWindowConfig Instance => ConfigService.Instance.GetRequiredService<MVSViewWindowConfig>();

        public MVSViewWindowConfig()
        {
            _GratingDiametersMillimeters = new ObservableCollection<double>(DefaultGratingDiameters);
            _SelectedGratingDiameterMillimeters = DefaultGratingDiameters[0];
        }

        public PixelType PixelType { get => _PixelType; set { _PixelType = value; OnPropertyChanged(); } }
        private PixelType _PixelType = PixelType.PixelType_Gvsp_BayerGB8;

        public bool IsCoverBayer { get => _IsCoverBayer; set { _IsCoverBayer = value; OnPropertyChanged(); } }
        private bool _IsCoverBayer = true;

        public double Exposure { get => _Exposure; set { _Exposure = value; OnPropertyChanged(); } }
        private double _Exposure;

        public double MaxExposure { get => _MaxExposure; set { _MaxExposure = value; OnPropertyChanged(); } }
        private double _MaxExposure = 2499;

        public bool OnlyShowCs200Devices { get => _OnlyShowCs200Devices; set { if (_OnlyShowCs200Devices == value) return; _OnlyShowCs200Devices = value; OnPropertyChanged(); } }
        private bool _OnlyShowCs200Devices = true;

        public double SelectedGratingDiameterMillimeters { get => _SelectedGratingDiameterMillimeters; set { _SelectedGratingDiameterMillimeters = value; OnPropertyChanged(); } }
        private double _SelectedGratingDiameterMillimeters;

        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        public ObservableCollection<double> GratingDiametersMillimeters
        {
            get => _GratingDiametersMillimeters;
            set
            {
                _GratingDiametersMillimeters = value ?? new ObservableCollection<double>();
                NormalizeGratingDiameters();
                OnPropertyChanged();
            }
        }
        private ObservableCollection<double> _GratingDiametersMillimeters;

        public void EnsureSelectedGratingDiameter()
        {
            double selected = FindDiameter(SelectedGratingDiameterMillimeters);
            if (selected <= 0)
                selected = _GratingDiametersMillimeters.FirstOrDefault();

            if (selected != SelectedGratingDiameterMillimeters)
                SelectedGratingDiameterMillimeters = selected;
        }

        public bool TryAddGratingDiameter(double diameterMillimeters)
        {
            diameterMillimeters = NormalizeGratingDiameter(diameterMillimeters);
            if (!double.IsFinite(diameterMillimeters) || diameterMillimeters <= 0)
            {
                return false;
            }

            double matchedDiameter = FindDiameter(diameterMillimeters);
            if (matchedDiameter > 0)
            {
                SelectedGratingDiameterMillimeters = matchedDiameter;
                return true;
            }

            int index = _GratingDiametersMillimeters.TakeWhile(value => value > diameterMillimeters).Count();
            _GratingDiametersMillimeters.Insert(index, diameterMillimeters);
            OnPropertyChanged(nameof(GratingDiametersMillimeters));
            SelectedGratingDiameterMillimeters = diameterMillimeters;
            return true;
        }

        public bool RemoveGratingDiameter(double diameterMillimeters)
        {
            double matchedDiameter = FindDiameter(diameterMillimeters);
            if (matchedDiameter <= 0)
            {
                return false;
            }

            _GratingDiametersMillimeters.Remove(matchedDiameter);
            OnPropertyChanged(nameof(GratingDiametersMillimeters));
            EnsureSelectedGratingDiameter();
            return true;
        }

        private void NormalizeGratingDiameters()
        {
            _GratingDiametersMillimeters = new ObservableCollection<double>(
                _GratingDiametersMillimeters
                    .Select(NormalizeGratingDiameter)
                    .Where(value => double.IsFinite(value) && value > 0)
                    .Distinct()
                    .OrderByDescending(value => value));

            EnsureSelectedGratingDiameter();
        }

        private static double NormalizeGratingDiameter(double diameterMillimeters)
        {
            return Math.Round(diameterMillimeters, 4);
        }

        private double FindDiameter(double diameter)
        {
            // Prefer the actual row. Adjacent four-decimal presets can be less
            // than 0.0001 apart in binary floating point. Keep legacy tolerance
            // only for non-canonical selections loaded from configuration.
            if (_GratingDiametersMillimeters.Contains(diameter))
                return diameter;

            return diameter == NormalizeGratingDiameter(diameter)
                ? 0
                : _GratingDiametersMillimeters.FirstOrDefault(value => Math.Abs(value - diameter) < 0.0001);
        }
    }

    public class MVSViewManager : ViewModelBase
    {
        private static readonly Lazy<MVSViewManager> Instance = new(() => new MVSViewManager());
        public static MVSViewManager GetInstance() => Instance.Value;

        public MVSViewWindowConfig Config { get; set; }
        public RelayCommand EditMVSViewConfigCommand { get; set; }
        public bool IsOpen { get; set; }
        public Core.ConoscopeModelProfile CurrentModelProfile => Core.ConoscopeManager.Instance.Config.CurrentModelProfile;
        public Array PixelTypes { get; } = Enum.GetValues<PixelType>();

        public int Count { get => _Count; set { _Count = value; OnPropertyChanged(); } }
        private int _Count;

        public MVSViewManager()
        {
            Config = MVSViewWindowConfig.Instance;
            Config.EnsureSelectedGratingDiameter();
            EditMVSViewConfigCommand = new RelayCommand(_ => EditMVSViewConfig());
            Core.ConoscopeManager.Instance.Config.ModelTypeChanged += ConoscopeConfig_ModelTypeChanged;
        }

        private void ConoscopeConfig_ModelTypeChanged(object? sender, Core.ConoscopeModelType e)
        {
            OnPropertyChanged(nameof(CurrentModelProfile));
        }

        public void EditMVSViewConfig()
        {
            new MVSGratingSettingsWindow(this) { Owner = Application.Current.GetActiveWindow() }.ShowDialog();
        }

    }
}
