using ColorVision.Engine.Services.Devices.Camera.Diagnostics;
using ColorVision.Themes;
using ColorVision.UI;
using log4net;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.Engine.Services.PhyCameras
{
    public class StatusToTextConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return value switch
            {
                PhysicalCameraStatus.Opened => Properties.Resources.DeviceStatusOpened,
                PhysicalCameraStatus.Online => Properties.Resources.Online,
                PhysicalCameraStatus.Offline => Properties.Resources.offline,
                _ => Properties.Resources.DeviceStatusUnknown
            };
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }

    public class StatusToBrushConverter : IValueConverter
    {
        private static readonly SolidColorBrush OnlineBrush = CreateBrush("#FF2EAD4F");
        private static readonly SolidColorBrush OfflineBrush = CreateBrush("#FFE53935");
        private static readonly SolidColorBrush UnknownBrush = CreateBrush("#FF8A8F98");

        private static SolidColorBrush CreateBrush(string color)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            return brush;
        }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return value switch
            {
                PhysicalCameraStatus.Opened or PhysicalCameraStatus.Online => OnlineBrush,
                PhysicalCameraStatus.Offline => OfflineBrush,
                _ => UnknownBrush
            };
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }

    public class PhyCameraOnlineComparer : IComparer
    {
        public int Compare(object? x, object? y)
        {
            if (x is PhyCamera a && y is PhyCamera b)
            {
                bool aOnline = a.IsOnline;
                bool bOnline = b.IsOnline;

                if (aOnline && !bOnline) return -1;
                if (!aOnline && bOnline) return 1;
                return a.Id.CompareTo(b.Id);
            }
            return 0;
        }
    }

    public class PhyCameraManagerWindowConfig: WindowConfig
    {
        public static PhyCameraManagerWindowConfig Instance => ConfigService.Instance.GetRequiredService<PhyCameraManagerWindowConfig>();

        public bool AllowCreate { get => _AllowCreate; set { _AllowCreate = value; OnPropertyChanged(); } }
        private bool _AllowCreate;
    }

    /// <summary>
    /// Physical camera selection and status.
    /// </summary>
    public partial class PhyCameraManagerWindow : Window
    {
        private const int DeviceChangeMessage = 0x0219;
        private const int DeviceNodesChanged = 0x0007;
        private static readonly ILog log = LogManager.GetLogger(typeof(PhyCameraManagerWindow));

        private readonly CancellationTokenSource _statusScanCancellation = new();
        private readonly DispatcherTimer _deviceChangeTimer;
        private readonly string? _initialCameraCode;
        private HwndSource? _windowSource;
        private Task _pendingStatusScan = Task.CompletedTask;

        public static PhyCameraManagerWindowConfig Config  => ConfigService.Instance.GetRequiredService<PhyCameraManagerWindowConfig>();
        internal bool AutoRefreshCameraStatus { get; init; } = true;

        public PhyCameraManagerWindow() : this(initialCameraCode: null)
        {
        }

        internal PhyCameraManagerWindow(string? initialCameraCode)
        {
            _initialCameraCode = initialCameraCode;
            _deviceChangeTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            _deviceChangeTimer.Tick += DeviceChangeTimer_Tick;
            InitializeComponent();
            this.ApplyCaption();
        }

        private void Window_Initialized(object sender, EventArgs e)
        {
            var manager = PhyCameraManager.GetInstance();
            manager.LoadPhyCamera();
            DataContext = manager;
            manager.RefreshEmptyCamera();
            if (MvsDiagnosticsPaths.FindLogViewer(MvsDiagnosticsPaths.GetInstallationDirectories()) != null)
                MvsLogButton.Visibility = Visibility.Visible;
            ApplyOnlineSorting();
            manager.PhyCameras.CollectionChanged += OnPhyCamerasCollectionChanged;
            Closed += (s, args) => manager.PhyCameras.CollectionChanged -= OnPhyCamerasCollectionChanged;
            SelectRequestedCamera();
        }

        internal void SelectRequestedCamera()
        {
            var selected = SelectInitialCamera(PhyCameraManager.GetInstance().PhyCameras, _initialCameraCode);
            CameraList.SelectedItem = selected;
            if (selected != null) CameraList.ScrollIntoView(selected);
            else ShowSelectedCameraDetails();
        }

        internal static PhyCamera? SelectInitialCamera(IReadOnlyList<PhyCamera> cameras, string? cameraCode)
        {
            if (cameraCode == null)
                return cameras.FirstOrDefault(camera => camera.IsSelected) ?? cameras.FirstOrDefault();

            // Resolve against the refreshed directory. Never default to a different camera for a specific SN.
            PhyCamera[] matches = string.IsNullOrWhiteSpace(cameraCode) ? [] : cameras
                .Where(camera => string.Equals(camera.LicenseCameraCode, cameraCode, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            var selected = matches.Length == 1 ? matches[0] : null;
            foreach (var camera in cameras) camera.IsSelected = ReferenceEquals(camera, selected);
            return selected;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            if (!AutoRefreshCameraStatus) return;
            _windowSource = PresentationSource.FromVisual(this) as HwndSource;
            _windowSource?.AddHook(OnWindowMessage);
        }

        protected override void OnContentRendered(EventArgs e)
        {
            base.OnContentRendered(e);
            if (AutoRefreshCameraStatus)
                _pendingStatusScan = RefreshConfiguredCameraStatusAsync(usbOnly: false);
        }

        private IntPtr OnWindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == DeviceChangeMessage && wParam == (IntPtr)DeviceNodesChanged)
            {
                _deviceChangeTimer.Stop();
                _deviceChangeTimer.Start();
            }
            return IntPtr.Zero;
        }

        private void DeviceChangeTimer_Tick(object? sender, EventArgs e)
        {
            _deviceChangeTimer.Stop();
            if (_pendingStatusScan.IsCompleted)
                _pendingStatusScan = RefreshConfiguredCameraStatusAsync(usbOnly: true);
            else
                _deviceChangeTimer.Start();
        }

        private async Task RefreshConfiguredCameraStatusAsync(bool usbOnly)
        {
            CancellationToken cancellationToken = _statusScanCancellation.Token;
            try
            {
                await PhyCameraManager.GetInstance().RefreshConfiguredCameraStatusAsync(cancellationToken, usbOnly);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception error) { log.Warn("Configured physical camera refresh failed.", error); }
        }

        protected override void OnClosed(EventArgs e)
        {
            _deviceChangeTimer.Stop();
            _deviceChangeTimer.Tick -= DeviceChangeTimer_Tick;
            if (_windowSource is { IsDisposed: false }) _windowSource.RemoveHook(OnWindowMessage);
            _statusScanCancellation.Cancel();
            _statusScanCancellation.Dispose();
            base.OnClosed(e);
        }

        private void OnPhyCamerasCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (CameraList.SelectedItem == null) SelectRequestedCamera();
            else ShowSelectedCameraDetails();
        }

        private static void ApplyOnlineSorting()
        {
            var view = CollectionViewSource.GetDefaultView(PhyCameraManager.GetInstance().PhyCameras);
            if (view is ListCollectionView listView)
            {
                if (listView.CustomSort is PhyCameraOnlineComparer) return;
                listView.CustomSort = new PhyCameraOnlineComparer();
                listView.LiveSortingProperties.Add(nameof(PhyCamera.PhysicalPresence));
                listView.IsLiveSorting = true;
            }
        }

        private void CameraList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ShowSelectedCameraDetails();
        }

        private void ShowSelectedCameraDetails()
        {
            StackPanelShow.Children.Clear();
            EmptyState.Visibility = CameraList.SelectedItem is PhyCamera ? Visibility.Collapsed : Visibility.Visible;
            if (CameraList.SelectedItem is PhyCamera phyCamera)
            {
                StackPanelShow.Children.Add(phyCamera.GetDeviceInfo());
            }
        }
    }
}
