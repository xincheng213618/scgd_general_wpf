using ColorVision.Common.MVVM;
using System.Runtime.CompilerServices;

namespace Spectrum.Configs
{
    public class SmuDisplayConfig : ViewModelBase
    {
        private sealed class SourceSettings(double measureValue, double limitValue)
        {
            public double MeasureValue = measureValue;
            public double LimitValue = limitValue;
        }

        private sealed class ChannelState
        {
            public readonly SourceSettings VoltageSource = new(5, 100);
            public readonly SourceSettings CurrentSource = new(100, 5);
            public double? Voltage;
            public double? Current;

            public SourceSettings GetSourceSettings(bool isSourceV) => isSourceV ? VoltageSource : CurrentSource;
        }

        private readonly ChannelState _channelA = new();
        private readonly ChannelState _channelB = new();
        private bool _isSourceV = true;
        private bool _isChannelA = true;

        public bool IsSourceV
        {
            get => _isSourceV;
            set
            {
                if (_isSourceV == value) return;
                _isSourceV = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(MeasureVal));
                OnPropertyChanged(nameof(LimitVal));
                OnPropertyChanged(nameof(AMeasureVal));
                OnPropertyChanged(nameof(ALimitVal));
                OnPropertyChanged(nameof(BMeasureVal));
                OnPropertyChanged(nameof(BLimitVal));
            }
        }

        public bool IsChannelA
        {
            get => _isChannelA;
            set
            {
                if (_isChannelA == value) return;
                _isChannelA = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(MeasureVal));
                OnPropertyChanged(nameof(LimitVal));
                OnPropertyChanged(nameof(V));
                OnPropertyChanged(nameof(I));
            }
        }

        public double MeasureVal
        {
            get => IsChannelA ? AMeasureVal : BMeasureVal;
            set { if (IsChannelA) AMeasureVal = value; else BMeasureVal = value; }
        }

        public double LimitVal
        {
            get => IsChannelA ? ALimitVal : BLimitVal;
            set { if (IsChannelA) ALimitVal = value; else BLimitVal = value; }
        }

        public double? V
        {
            get => IsChannelA ? AV : BV;
            set { if (IsChannelA) AV = value; else BV = value; }
        }

        public double? I
        {
            get => IsChannelA ? AI : BI;
            set { if (IsChannelA) AI = value; else BI = value; }
        }

        private SourceSettings ASource => _channelA.GetSourceSettings(IsSourceV);
        private SourceSettings BSource => _channelB.GetSourceSettings(IsSourceV);

        public double AMeasureVal { get => ASource.MeasureValue; set => SetChannelValue(ref ASource.MeasureValue, value, IsChannelA, nameof(MeasureVal)); }
        public double ALimitVal { get => ASource.LimitValue; set => SetChannelValue(ref ASource.LimitValue, value, IsChannelA, nameof(LimitVal)); }
        public double BMeasureVal { get => BSource.MeasureValue; set => SetChannelValue(ref BSource.MeasureValue, value, !IsChannelA, nameof(MeasureVal)); }
        public double BLimitVal { get => BSource.LimitValue; set => SetChannelValue(ref BSource.LimitValue, value, !IsChannelA, nameof(LimitVal)); }

        public double? AV { get => _channelA.Voltage; set => SetChannelValue(ref _channelA.Voltage, value, IsChannelA, nameof(V)); }
        public double? AI { get => _channelA.Current; set => SetChannelValue(ref _channelA.Current, value, IsChannelA, nameof(I)); }
        public double? BV { get => _channelB.Voltage; set => SetChannelValue(ref _channelB.Voltage, value, !IsChannelA, nameof(V)); }
        public double? BI { get => _channelB.Current; set => SetChannelValue(ref _channelB.Current, value, !IsChannelA, nameof(I)); }

        internal SmuMeasurementPoint GetMeasurementPoint()
        {
            bool channelA = IsChannelA, sourceV = IsSourceV;
            var source = (channelA ? _channelA : _channelB).GetSourceSettings(sourceV);
            return new(channelA, sourceV, source.MeasureValue, source.LimitValue);
        }

        internal void ApplyReading(bool channelA, SmuMeasurementSnapshot reading)
        {
            if (channelA) { AV = reading.Voltage; AI = reading.CurrentMA; }
            else { BV = reading.Voltage; BI = reading.CurrentMA; }
        }

        public void ClearOutput()
        {
            V = null;
            I = null;
        }

        public void ClearReadings()
        {
            AV = null;
            AI = null;
            BV = null;
            BI = null;
        }

        private void SetChannelValue<T>(ref T storage, T value, bool isSelected, string selectedProperty, [CallerMemberName] string propertyName = "")
        {
            if (EqualityComparer<T>.Default.Equals(storage, value)) return;
            SetProperty(ref storage, value, propertyName);
            if (isSelected) OnPropertyChanged(selectedProperty);
        }
    }
}
