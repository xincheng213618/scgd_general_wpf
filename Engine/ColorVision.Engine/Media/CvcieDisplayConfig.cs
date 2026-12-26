using ColorVision.Common.MVVM;
using ColorVision.UI;
using ColorVision.ImageEditor;
using System;
using System.ComponentModel;

namespace ColorVision.Engine.Media
{
    public enum CvcieBrightnessMode
    {
        [Description("自动适配")]
        Auto,
        [Description("固定参考白亮度")]
        ReferenceWhite,
    }

    [ConfigSection("CvcieDisplay")]
    public sealed class CvcieDisplayConfig : ViewModelBase
    {
        public static CvcieDisplayConfig Current => ImageViewPreferences.GetGlobal<CvcieDisplayConfig>();

        [Category("CVCIE 显示"), DisplayName("启用真彩显示")]
        [Description("启用后，支持真彩的 CVCIE 和 CVRAW 默认显示真彩 sRGB。换图时沿用手动选择的原图或真彩，查看 R/G/B、X/Y/Z 单通道只影响当前图。关闭图像后恢复默认设置。转换失败时回退原图或 Y 灰度。")]
        public bool EnableTrueColor { get; set => SetProperty(ref field, value); }

        [Category("CVCIE 显示"), DisplayName("真彩亮度映射")]
        [Description("自动适配对整幅图使用同一个亮度系数；固定参考白亮度用于跨图比较。")]
        public CvcieBrightnessMode BrightnessMode
        {
            get => _brightnessMode;
            set { _brightnessMode = Enum.IsDefined(value) ? value : CvcieBrightnessMode.Auto; OnPropertyChanged(); }
        }
        private CvcieBrightnessMode _brightnessMode;

        [Category("CVCIE 显示"), DisplayName("参考白亮度")]
        [Description("与 CVCIE 的 Y 使用相同单位（通常为 cd/m²）。此亮度的 D65 白映射到 sRGB 白；必须大于 0。")]
        [PropertyVisibility(nameof(BrightnessMode), CvcieBrightnessMode.ReferenceWhite)]
        public double ReferenceWhiteLuminance
        {
            get => _referenceWhiteLuminance;
            set
            {
                if (!double.IsFinite(value) || value <= 0) return;
                _referenceWhiteLuminance = value;
                OnPropertyChanged();
            }
        }
        private double _referenceWhiteLuminance = 65535;
    }
}
