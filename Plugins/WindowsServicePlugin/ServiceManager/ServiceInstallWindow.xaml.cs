using ColorVision.Themes;
using System.Diagnostics.CodeAnalysis;
using System.Windows;

namespace WindowsServicePlugin.ServiceManager
{
    /// <summary>
    /// ServiceInstallWindow.xaml 的交互逻辑
    /// </summary>
    [SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The window releases log capture in OnClosed.")]
    public partial class ServiceInstallWindow : Window
    {
        public ServiceInstallViewModel ViewModel { get; }
        private readonly CancellationTokenSource _localSearch = new();

        public ServiceInstallWindow()
        {
            InitializeComponent();
            this.ApplyCaption();
            ViewModel = new ServiceInstallViewModel();
            ViewModel.InstallationCompleted += ViewModel_InstallationCompleted;
            DataContext = ViewModel;
            OperationLog.StartCapture();
            Loaded += LoadLocalPackages;
        }

        private void ViewModel_InstallationCompleted(object? sender, EventArgs e) => Close();

        private async void LoadLocalPackages(object sender, RoutedEventArgs e)
        {
            Loaded -= LoadLocalPackages;
            await ViewModel.LoadLocalPackagesAsync(_localSearch.Token);
        }

        protected override void OnClosed(EventArgs e)
        {
            _localSearch.Cancel();
            _localSearch.Dispose();
            ViewModel.InstallationCompleted -= ViewModel_InstallationCompleted;
            OperationLog.Dispose();
            base.OnClosed(e);
        }
    }
}
