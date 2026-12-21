using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.POI;
using System;
using ColorVision.UI;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace ColorVision.Engine.Media
{
    [ConfigSection("CvcieProbe")]
    public sealed class CvcieMouseProbeOptions : ViewModelBase
    {
        public PoiMeasurementPoint CreateMeasurementPoint(int x, int y)
        {
            int diameter = Math.Max(1, checked((int)Math.Round(Radius * 2, MidpointRounding.AwayFromZero)));
            return MagnigifierType switch
            {
                MagnigifierType.Circle => new(x, y, diameter, diameter, PoiMeasurementShape.Circle),
                MagnigifierType.Rect => new(x, y, RectWidth, RectHeight, PoiMeasurementShape.Rect),
                MagnigifierType.Ellipse => new(x, y, RectWidth, RectHeight, PoiMeasurementShape.Ellipse),
                _ => throw new InvalidOperationException($"不支持的取样形状：{MagnigifierType}。")
            };
        }

        [Display(Name = "Engine_PG_SampleShape", ResourceType = typeof(Properties.Resources))]
        public MagnigifierType MagnigifierType
        {
            get => _magnigifierType;
            set
            {
                if (!Enum.IsDefined(value)) return;
                _magnigifierType = value;
                OnPropertyChanged();
            }
        }
        private MagnigifierType _magnigifierType = MagnigifierType.Circle;

        [DisplayName("圆半径（px）")]
        [PropertyVisibility(nameof(MagnigifierType), MagnigifierType.Circle)]
        public double Radius { get => _radius; set { if (!double.IsFinite(value) || value < 0.5 || value > 1000000) return; _radius = value; OnPropertyChanged(); } }
        private double _radius = 100;

        [DisplayName("区域宽度（px）")]
        public int RectWidth { get => _rectWidth; set { if (value < 1 || value > 2000000) return; _rectWidth = value; OnPropertyChanged(); } }
        private int _rectWidth = 120;

        [DisplayName("区域高度（px）")]
        public int RectHeight { get => _rectHeight; set { if (value < 1 || value > 2000000) return; _rectHeight = value; OnPropertyChanged(); } }
        private int _rectHeight = 120;
    }
}
