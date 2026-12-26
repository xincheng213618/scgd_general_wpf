using ColorVision.Common.MVVM;
using ColorVision.UI;
using System.ComponentModel;
using System.Windows.Media;

namespace ColorVision.ImageEditor.Settings
{
    [ConfigSection("scaling")]
    public class DefaultBitmapScalingConfig : ViewModelBase
    {
        public static DefaultBitmapScalingConfig Current => ImageViewPreferences.GetGlobal<DefaultBitmapScalingConfig>();

        [DisplayName("默认图像缩放模式")]
        public BitmapScalingMode DefaultBitmapScalingMode
        {
            get => _defaultBitmapScalingMode;
            set
            {
                _defaultBitmapScalingMode = value;
                OnPropertyChanged();
            }
        }
        private BitmapScalingMode _defaultBitmapScalingMode = BitmapScalingMode.HighQuality;
    }
}
