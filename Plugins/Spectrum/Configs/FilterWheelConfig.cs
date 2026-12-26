using ColorVision.Common.MVVM;
using Newtonsoft.Json;
using Spectrum.PropertyEditor;
using System.Collections.ObjectModel;
using System.ComponentModel;

namespace Spectrum.Configs
{
    /// <summary>
    /// Mapping of a single filter wheel hole position to a name (e.g., ND0, ND10, etc.)
    /// and an optional calibration group name for auto-switching.
    /// </summary>
    public class FilterWheelHoleMap : ViewModelBase
    {
        public int HoleIndex { get => _HoleIndex; set { _HoleIndex = value; OnPropertyChanged(); } }
        private int _HoleIndex;

        public string HoleName { get => _HoleName; set { _HoleName = value; OnPropertyChanged(); } }
        private string _HoleName = string.Empty;

        /// <summary>
        /// The calibration group name to auto-switch to when this position is selected.
        /// Empty means no auto-switch.
        /// </summary>
        public string CalibrationGroupName { get => _CalibrationGroupName; set { _CalibrationGroupName = value; OnPropertyChanged(); } }
        private string _CalibrationGroupName = string.Empty;

        public FilterWheelHoleMap Clone() => new() { HoleIndex = HoleIndex, HoleName = HoleName, CalibrationGroupName = CalibrationGroupName };
    }

    public enum FilterWheelPorts
    {
        [Description("1")] One = 1,
        [Description("2")] Two = 2,
        [Description("3")] Three = 3,
        [Description("4")] Four = 4,
        [Description("5")] Five = 5,
        [Description("6")] Six = 6,
        [Description("12")] Twelve = 12
    }

    public class FilterWheelConfig : OpticalSerialConfig
    {
        // The calibration file is stored separately from the serial settings. A rename
        // or a change of COM port must not change the identity of a configured wheel.
        [Browsable(false), JsonProperty]
        public Guid Id { get; private set; } = Guid.NewGuid();

        [DisplayName("滤色轮名称")]
        public string Name
        {
            get => string.IsNullOrWhiteSpace(name) ? DisplayText.Get("滤色轮 1") : name;
            set => SetProperty(ref name, value?.Trim() ?? string.Empty);
        }
        private string name = string.Empty;

        public FilterWheelConfig()
        {
            HoleMapping ??= new ObservableCollection<FilterWheelHoleMap>
            {
                new FilterWheelHoleMap { HoleIndex = 0, HoleName = "ND0" },
                new FilterWheelHoleMap { HoleIndex = 1, HoleName = "ND10" },
                new FilterWheelHoleMap { HoleIndex = 2, HoleName = "ND100" },
                new FilterWheelHoleMap { HoleIndex = 3, HoleName = "ND1000" },
                new FilterWheelHoleMap { HoleIndex = 4, HoleName = "Empty" },
            };
        }

        [Browsable(false)]
        public bool ShowWheelAnimation
        {
            get => showWheelAnimation;
            set => SetProperty(ref showWheelAnimation, value);
        }
        private bool showWheelAnimation;

        [DisplayName("FilterWheelCount")]
        public FilterWheelPorts Ports
        {
            get => ports;
            set
            {
                if (SetProperty(ref ports, Enum.IsDefined(value) ? value : FilterWheelPorts.Six))
                    NotifyPositionsChanged();
            }
        }
        // Hardware capacity and configured ND slots are independent. Slot 5 is
        // addressable on a six-port wheel, but is not listed until explicitly mapped.
        private FilterWheelPorts ports = FilterWheelPorts.Six;

        internal bool IsValidPosition(int position) => position >= 0 && position < (int)Ports;
        internal bool IsMappedPosition(int position) =>
            IsValidPosition(position) && HoleMapping?.Any(h => h.HoleIndex == position) == true;

        // Only explicit mappings can be bound to a calibration group or used to block light.
        [JsonIgnore, Browsable(false)]
        public IEnumerable<KeyValuePair<int, string>> MappedPositions => Positions.Where(p => IsMappedPosition(p.Key));

        // Old mappings may be sparse, or contain names for a second wheel. Keep them intact.
        [JsonIgnore, Browsable(false)]
        public IEnumerable<KeyValuePair<int, string>> Positions
        {
            get
            {
                for (int index = 0; index < (int)Ports; index++)
                {
                    string? name = GetHoleName(index);
                    yield return new(index, string.IsNullOrWhiteSpace(name) ? index.ToString() : $"{index}: {name}");
                }
            }
        }

        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        [PropertyEditorType(typeof(FilterWheelHoleMappingPropertiesEditor))]
        public ObservableCollection<FilterWheelHoleMap> HoleMapping
        {
            get => _HoleMapping;
            set { _HoleMapping = value; OnPropertyChanged(); NotifyPositionsChanged(); }
        }
        private ObservableCollection<FilterWheelHoleMap> _HoleMapping = null!;

        private void NotifyPositionsChanged()
        {
            OnPropertyChanged(nameof(Positions));
            OnPropertyChanged(nameof(MappedPositions));
        }

        /// <summary>
        /// Gets the hole name for a given position index.
        /// </summary>
        public string? GetHoleName(int position)
        {
            var hole = HoleMapping?.FirstOrDefault(h => h.HoleIndex == position);
            return hole?.HoleName;
        }

        /// <summary>
        /// Gets the calibration group name mapped to a given position index.
        /// </summary>
        public string? GetCalibrationGroupName(int position)
        {
            var hole = HoleMapping?.FirstOrDefault(h => h.HoleIndex == position);
            return hole?.CalibrationGroupName;
        }
    }
}
