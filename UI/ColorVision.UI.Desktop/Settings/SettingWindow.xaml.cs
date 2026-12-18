using ColorVision.Themes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ColorVision.UI.Desktop.Settings
{
    /// <summary>
    /// SettingWindow.xaml 的交互逻辑
    /// </summary>
    public partial class SettingWindow
    {
        private SettingWindowController? _controller;
        private readonly IEnumerable<ConfigSettingMetadata>? _settingsOverride;
        private readonly ConfigSettingManager? _manager;
        private long _displayedRevision;
        internal SettingChangeAudit? ChangeAudit { get; private set; }

        public SettingWindow() : this(null) { }

        internal SettingWindow(IEnumerable<ConfigSettingMetadata>? settings, ConfigSettingManager? manager = null)
        {
            _settingsOverride = settings;
            _manager = manager;
            InitializeComponent();
            this.ApplyCaption();
            if (_settingsOverride == null)
            {
                Loaded += OnLoaded;
                Unloaded += OnUnloaded;
                Closed += (_, _) => ConfigService.ConfigurationsChanged -= OnConfigurationsChanged;
            }
        }

        private void Window_Initialized(object sender, EventArgs e)
        {
            _controller = new SettingWindowController(SearchTextBox, NavigationListBox, SettingsContentPanel, CurrentGroupTitle, CurrentGroupDescription);
            _displayedRevision = ConfigService.Revision;
            _controller.LoadConfigSettings(_settingsOverride ?? _manager?.GetAllSettings());
        }

        internal void BeginChangeAudit() => ChangeAudit = _controller?.CaptureSettings();

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            ConfigService.ConfigurationsChanged -= OnConfigurationsChanged;
            ConfigService.ConfigurationsChanged += OnConfigurationsChanged;
            RefreshConfiguration();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e) =>
            ConfigService.ConfigurationsChanged -= OnConfigurationsChanged;

        private void OnConfigurationsChanged(object? sender, EventArgs e)
        {
            if (!Dispatcher.HasShutdownStarted)
                _ = Dispatcher.InvokeAsync(RefreshConfiguration, DispatcherPriority.DataBind);
        }

        private void RefreshConfiguration()
        {
            long revision = ConfigService.Revision;
            if (!IsLoaded || _controller == null || revision == _displayedRevision) return;
            _controller.LoadConfigSettings(_manager?.GetAllSettings());
            _displayedRevision = revision;
            if (ChangeAudit != null) BeginChangeAudit();
        }

        private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _controller?.RefreshNavigationAndContent();
            SettingsScrollViewer?.ScrollToTop();
        }

        private void NavigationListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (NavigationListBox.SelectedItem is NavigationEntry navigationEntry)
            {
                _controller?.SelectGroup(navigationEntry.Group);
                SettingsScrollViewer.ScrollToTop();
            }
        }

        public bool NavigateToSetting(string settingId)
        {
            FrameworkElement? target = _controller?.NavigateToSetting(settingId);
            if (target == null) return false;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (IsVisible && target.IsVisible) target.BringIntoView();
            }));
            return true;
        }
    }
}
