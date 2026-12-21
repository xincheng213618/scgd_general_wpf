using ColorVision.Common.MVVM;
using ColorVision.Core;
using ColorVision.ImageEditor.Properties;
using ColorVision.ImageEditor.Settings;
using ColorVision.UI;
using System;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Windows.Media;

namespace ColorVision.ImageEditor.Presentation.PseudoColor
{
    [ConfigSection("PseudoColor")]
    internal sealed class PseudoColorPreferences : ViewModelBase
    {
        [Display(Name = nameof(Resources.ColormapTypes), ResourceType = typeof(Resources))]
        public ColormapTypes ColormapTypes
        {
            get => _colormapTypes;
            set
            {
                if (_colormapTypes != value && Enum.IsDefined(value))
                    SetProperty(ref _colormapTypes, value);
            }
        }
        private ColormapTypes _colormapTypes = ColormapTypes.COLORMAP_JET;
    }

    public class PseudoColorState : ViewModelBase
    {
        private PseudoColorPreferences _palette = new();
        private ImageView? _view;

        public PseudoColorState() => _palette.PropertyChanged += PaletteChanged;

        internal void BindPreferences(ImageView view)
        {
            _view = view;
            view.ConfigurationCodeChanged += ConfigurationChanged;
            ConfigurationChanged(view, EventArgs.Empty);
        }

        internal void UnbindPreferences()
        {
            if (_view != null) _view.ConfigurationCodeChanged -= ConfigurationChanged;
            _view = null;
            _palette.PropertyChanged -= PaletteChanged;
        }

        private void ConfigurationChanged(object? sender, EventArgs e)
        {
            var previous = _palette.ColormapTypes;
            _palette.PropertyChanged -= PaletteChanged;
            _palette = _view!.Preferences.Profile<PseudoColorPreferences>();
            _palette.PropertyChanged += PaletteChanged;
            if (_palette.ColormapTypes != previous) OnPropertyChanged(nameof(ColormapTypes));
        }

        private void PaletteChanged(object? sender, PropertyChangedEventArgs e) => OnPropertyChanged(nameof(ColormapTypes));

        [DisplayName("启用伪彩色")]
        public bool IsEnabled
        {
            get => _isEnabled;
            set
            {
                _isEnabled = value;
                OnPropertyChanged();
            }
        }
        private bool _isEnabled;

        [Display(Name = nameof(SettingsText.PseudoAutoRange), Description = nameof(SettingsText.PseudoAutoRangeDescription), ResourceType = typeof(SettingsText))]
        public bool IsAutoSetRange
        {
            get => _isAutoSetRange;
            set
            {
                _isAutoSetRange = value;
                OnPropertyChanged();
            }
        }
        private bool _isAutoSetRange = true;

        [Display(Name = nameof(Resources.ColormapTypes), ResourceType = typeof(Resources))]
        public ColormapTypes ColormapTypes
        {
            get => _palette.ColormapTypes;
            set => _palette.ColormapTypes = value;
        }

        [Browsable(false)]
        public uint DataMin
        {
            get => _dataMin;
            set
            {
                _dataMin = value;
                OnPropertyChanged();
            }
        }
        private uint _dataMin;

        [Browsable(false)]
        public uint DataMax
        {
            get => _dataMax;
            set
            {
                _dataMax = value;
                OnPropertyChanged();
            }
        }
        private uint _dataMax;

        [Browsable(false)]
        public double SliderMinimum
        {
            get => _sliderMinimum;
            set
            {
                _sliderMinimum = value;
                OnPropertyChanged();
            }
        }
        private double _sliderMinimum;

        [Browsable(false)]
        public double SliderMaximum
        {
            get => _sliderMaximum;
            set
            {
                _sliderMaximum = value;
                OnPropertyChanged();
            }
        }
        private double _sliderMaximum = 255;

        [DisplayName("最小值")]
        public double SliderValueStart
        {
            get => _sliderValueStart;
            set
            {
                _sliderValueStart = value;
                OnPropertyChanged();
            }
        }
        private double _sliderValueStart;

        [DisplayName("最大值")]
        public double SliderValueEnd
        {
            get => _sliderValueEnd;
            set
            {
                _sliderValueEnd = value;
                OnPropertyChanged();
            }
        }
        private double _sliderValueEnd = 255;

        [Browsable(false)]
        public double SliderSmallChange
        {
            get => _sliderSmallChange;
            set
            {
                _sliderSmallChange = value;
                OnPropertyChanged();
            }
        }
        private double _sliderSmallChange = 1;

        [Browsable(false)]
        public double SliderLargeChange
        {
            get => _sliderLargeChange;
            set
            {
                _sliderLargeChange = value;
                OnPropertyChanged();
            }
        }
        private double _sliderLargeChange = 10;

        [Browsable(false)]
        public ImageSource? ColormapPreviewImage
        {
            get => _colormapPreviewImage;
            set
            {
                _colormapPreviewImage = value;
                OnPropertyChanged();
            }
        }
        private ImageSource? _colormapPreviewImage;

        internal void ResetImageRange()
        {
            DataMin = 0;
            DataMax = 0;
            SliderMinimum = 0;
            SliderMaximum = 255;
            SliderValueStart = 0;
            SliderValueEnd = 255;
        }
    }
}
