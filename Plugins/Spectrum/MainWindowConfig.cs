using ColorVision.UI;
using ColorVision.UI.Menus;
using ColorVision.UI.Sorts;
using Newtonsoft.Json;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;

namespace Spectrum
{
    public sealed class SpectrumLogConfig : RealtimeLogViewConfig, IConfig
    {
        public static SpectrumLogConfig Instance => ConfigService.Instance.GetRequiredService<SpectrumLogConfig>();
    }

    public class MainWindowConfig : WindowConfig,IConfig,IFullScreenState
    {
        public static MainWindowConfig Instance => ConfigService.Instance.GetRequiredService<MainWindowConfig>();

        [Browsable(false)]
        public ObservableCollection<GridViewColumnVisibility> GridViewColumnVisibilitys { get; set; } = new ObservableCollection<GridViewColumnVisibility>();

        [ConfigSetting(Order = 1)]
        [DisplayName("界面显示日志")]
        public bool LogControlVisibility { get => _LogControlVisibility; set { _LogControlVisibility  =value;OnPropertyChanged(); } }
        private bool _LogControlVisibility = true;

        // Keep the existing three serialized settings, but read and apply them as a single value.
        private EqeInput electrical = new(false, 5f, 20f);
        internal EqeInput Electrical => Volatile.Read(ref electrical);

        public bool EqeEnabled
        {
            get => Electrical.Enabled;
            set { UpdateElectrical(input => input with { Enabled = value }); OnPropertyChanged(); }
        }

        public float EqeVoltage
        {
            get => Electrical.Voltage;
            set { UpdateElectrical(input => input with { Voltage = value }); OnPropertyChanged(); }
        }

        public float EqeCurrentMA
        {
            get => Electrical.CurrentMA;
            set { UpdateElectrical(input => input with { CurrentMA = value }); OnPropertyChanged(); }
        }

        private void UpdateElectrical(Func<EqeInput, EqeInput> update)
        {
            EqeInput current;
            do { current = Electrical; }
            while (!ReferenceEquals(Interlocked.CompareExchange(ref electrical, update(current), current), current));
        }

        internal void ApplySmuReading(EqeInput requested, Configs.SmuMeasurementSnapshot reading)
        {
            // A manual edit during capture belongs to the next measurement, even if edited back.
            EqeInput updated = new(true, reading.Voltage, reading.CurrentMA);
            if (!ReferenceEquals(Interlocked.CompareExchange(ref electrical, updated, requested), requested)) return;
            OnPropertyChanged(nameof(EqeVoltage));
            OnPropertyChanged(nameof(EqeCurrentMA));
        }

        [JsonIgnore]
        public bool IsFull { get => _IsFull; set { _IsFull = value; OnPropertyChanged(); } }
        private bool _IsFull;
    }
    public class ExportMenuViewMax : MenuItemBase
    {
        public override string OwnerGuid => MenuItemConstants.View;
        public override string Header => ColorVision.ImageEditor.Properties.Resources.FullScreen;

        public override void Execute()
        {
            MainWindowConfig.Instance.IsFull = !MainWindowConfig.Instance.IsFull;
            MenuManager.GetInstance().RefreshMenuItemsByGuid(OwnerGuid);
        }
        public override bool? IsChecked => MainWindowConfig.Instance.IsFull ? true : null;
    }
}
