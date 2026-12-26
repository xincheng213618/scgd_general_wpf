using ColorVision.UI;
using ColorVision.UI.Sorts;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using ColorVision.Engine.Utilities;
using ColorVision.Engine.Properties;

namespace ColorVision.Engine.Services.Devices.Spectrum.Views
{
    [LocalizedDisplayName("ResultView_SpectrumTitle")]
    public class ViewSpectrumConfig : ViewConfigBase, IConfig
    {
        public static ViewSpectrumConfig Instance => ConfigService.Instance.GetRequiredService<ViewSpectrumConfig>();

        [Browsable(false)]
        public ObservableCollection<GridViewColumnVisibility> GridViewColumnVisibilitys { get; set; } = new ObservableCollection<GridViewColumnVisibility>();

        [Browsable(false)]
        public bool IsShowListView { get => _IsShowListView; set { _IsShowListView = value; OnPropertyChanged(); } }
        private bool _IsShowListView = true;

        [LocalizedDisplayName("Engine_PG_ShowSpectrumFill"), Category("View")]
        [LocalizedDescription("Engine_PG_ShowSpectrumFill_Description")]
        public bool IsShowSpectrumFill { get => _IsShowSpectrumFill; set { _IsShowSpectrumFill = value; OnPropertyChanged(); } }
        private bool _IsShowSpectrumFill = true;

        [LocalizedDisplayName("Engine_PG_ShowColorRendering"), Category("View")]
        public bool IsShowColorRendering { get => _IsShowColorRendering; set { _IsShowColorRendering = value; OnPropertyChanged(); } }
        private bool _IsShowColorRendering = true;

        [LocalizedDisplayName("Spectrum_OverexposureThreshold"), Category("View"), DisplayFormat(DataFormatString = "G")]
        public double OverexposureThreshold { get => field; set { field = value; OnPropertyChanged(); } } = 90;

        [LocalizedDisplayName("Spectrum_UnderexposureThreshold"), Category("View"), DisplayFormat(DataFormatString = "G")]
        public double UnderexposureThreshold { get => field; set { field = value; OnPropertyChanged(); } } = 10;

        internal static bool AreExposureThresholdsValid(double lower, double upper)
            => lower >= 0 && lower < upper && upper <= 100;

        [Browsable(false)]
        public double Height { get => _Height; set { _Height = value; OnPropertyChanged(); } }
        private double _Height = 200;

        [Display(Name = nameof(Resources.Engine_PG_NegativeLuminanceGuard), GroupName = nameof(Resources.Spectrometer), ResourceType = typeof(Properties.Resources))]
        public bool EnableNegativeLuminanceGuard { get => _EnableNegativeLuminanceGuard; set { _EnableNegativeLuminanceGuard = value; OnPropertyChanged(); } }
        private bool _EnableNegativeLuminanceGuard = true;

        [Display(Name = nameof(Resources.Engine_PG_MinLuminanceValue), GroupName = nameof(Resources.Spectrometer), ResourceType = typeof(Properties.Resources))]
        public double MinLuminanceValue { get => _MinLuminanceValue; set { _MinLuminanceValue = value; OnPropertyChanged(); } }
        private double _MinLuminanceValue = 0.0001;
    }
}
