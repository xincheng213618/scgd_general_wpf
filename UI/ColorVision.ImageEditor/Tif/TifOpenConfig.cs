using ColorVision.Common.MVVM;
using ColorVision.ImageEditor.Properties;
using ColorVision.UI;

namespace ColorVision.ImageEditor.Tif
{
    [ConfigSection("Tiff")]
    public class TifOpenConfig : ViewModelBase
    {
        public static TifOpenConfig Current => ImageViewPreferences.GetGlobal<TifOpenConfig>();

        [LocalizedDisplayName(typeof(Resources), nameof(Properties.Resources.TifOpenConfig_ConvertToGray16_DisplayName))]
        [LocalizedDescription(typeof(Resources), nameof(Properties.Resources.TifOpenConfig_ConvertToGray16_Description))]
        public bool ConvertGray32FloatToGray16OnOpen
        {
            get => _convertGray32FloatToGray16OnOpen;
            set
            {
                _convertGray32FloatToGray16OnOpen = value;
                OnPropertyChanged();
            }
        }
        private bool _convertGray32FloatToGray16OnOpen = true;
    }
}
