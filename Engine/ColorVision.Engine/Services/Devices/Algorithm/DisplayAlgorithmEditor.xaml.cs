using ColorVision.Engine.Templates.Jsons.KB;
using ColorVision.ImageEditor;
using log4net;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace ColorVision.Engine.Services.Devices.Algorithm
{
    internal partial class DisplayAlgorithmEditor : UserControl, IServiceWorkbenchEditor
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(DisplayAlgorithmEditor));
        private readonly DisplayAlgorithmMeta _meta;
        private readonly string _imageFilePath;
        private DeviceAlgorithm? _currentDevice;
        private IDisplayAlgorithm? _algorithm;
        private FrameworkElement? _view;
        private readonly Func<string, bool>? _isCurrent;
        private MQTTAlgorithm? _service;
        private bool _disposed;

        public FrameworkElement View => this;
        public bool IsCurrent => !_disposed && (_isCurrent?.Invoke(_imageFilePath) ?? true)
            && (_currentDevice == null || (!_currentDevice.IsDisposed && _currentDevice.DService == _service));
        private bool WaitingForService => _meta.Type != typeof(AlgorithmKB) && _service?.DeviceStatus == DeviceStatusType.Unknown;
        public bool CanRun => IsCurrent && _algorithm != null && _service != null
            && !WaitingForService && _service.DeviceStatus != DeviceStatusType.Unauthorized;
        public event EventHandler? CanRunChanged;

        public DisplayAlgorithmEditor(
            DisplayAlgorithmMeta meta,
            IEnumerable<DeviceAlgorithm> devices,
            string? imageFilePath, Func<string, bool>? isCurrent = null)
        {
            ArgumentNullException.ThrowIfNull(meta);
            ArgumentNullException.ThrowIfNull(devices);

            _meta = meta;
            _imageFilePath = imageFilePath ?? string.Empty;

            InitializeComponent();

            _isCurrent = isCurrent;
            if (isCurrent != null)
            {
                Margin = new Thickness(5, 0, 3, 0);
                FrameBorder.BorderThickness = FrameBorder.Padding = new Thickness(0);
                VerticalAlignment = VerticalAlignment.Top;
                StatusOverlay.Background = null;
                ContentScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
                ContentScroll.MaxHeight = double.PositiveInfinity;
            }
            List<DeviceAlgorithm> deviceList = devices.ToList();
            DeviceSelector.ItemsSource = deviceList;
            var preferred = DisplayAlgorithmPreferences.Current.PreferredDevice(meta.Name, deviceList);
            DevicePanel.Visibility = deviceList.Count > 1 || (preferred == null && deviceList.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
            DeviceSelector.SelectedItem = preferred;
            if (preferred == null)
            {
                ShowStatus(CreateStatusText(deviceList.Count == 0 ? Properties.Resources.NoAlgorithmServiceAvailable : Properties.Resources.SelectAlgorithmService));
            }
        }

        private void DeviceSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_disposed) return;
            ReleaseView();

            if (DeviceSelector.SelectedItem is not DeviceAlgorithm device)
            {
                ShowStatus(CreateStatusText(Properties.Resources.SelectAlgorithmService));
                return;
            }

            _currentDevice = device;
            _service = device.DService;
            _service.DeviceStatusChanged += DService_DeviceStatusChanged;
            RefreshAlgorithmContent();
        }

        private void DService_DeviceStatusChanged(object? sender, DeviceStatusType e)
        {
            if (Dispatcher.HasShutdownStarted)
            {
                return;
            }

            if (Dispatcher.CheckAccess())
            {
                RefreshAlgorithmContent();
            }
            else
            {
                Dispatcher.BeginInvoke(RefreshAlgorithmContent);
            }
        }

        private void RefreshAlgorithmContent()
        {
            if (_disposed) return;
            if (_currentDevice == null)
            {
                AlgorithmContent.Content = null;
                HideStatus();
                return;
            }

            if (_currentDevice.DService.DeviceStatus == DeviceStatusType.Unauthorized)
            {
                ShowStatus(CreateUnauthorizedButton(_currentDevice));
                return;
            }

            if (WaitingForService)
            {
                ShowStatus(CreateStatusText(Properties.Resources.UnknownStatus));
                return;
            }

            if (_view != null)
            {
                AlgorithmContent.Content = _view;
                HideStatus();
                return;
            }

            try
            {
                DisplayAlgorithmManager manager = DisplayAlgorithmManager.GetInstance();
                _algorithm = manager.CreateAlgorithm(_meta.Type, _currentDevice, _imageFilePath);
                _view = _isCurrent == null ? manager.CreateView(_algorithm)
                    : new DisplayAlgorithmConfigurationBuilder().Build(_algorithm.Configuration, includeImagePath: false);
                AlgorithmContent.Content = _view;
                HideStatus();
            }
            catch (Exception ex)
            {
                _algorithm = null;
                _view = null;
                log.Error($"Could not create display algorithm window content for {_meta.Type.FullName}.", ex);
                AlgorithmContent.Content = null;
                ShowStatus(CreateStatusText(ex.Message));
            }
        }

        private void ShowStatus(object? content)
        {
            StatusContent.Content = content;
            bool isVisible = content != null;
            StatusOverlay.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
            if (_isCurrent != null) ContentScroll.Visibility = isVisible ? Visibility.Collapsed : Visibility.Visible;
            AlgorithmContent.IsEnabled = !isVisible;
            CanRunChanged?.Invoke(this, EventArgs.Empty);
        }

        private void HideStatus()
        {
            ShowStatus(null);
        }

        private static TextBlock CreateStatusText(string message)
        {
            return new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4)
            };
        }

        private static Button CreateUnauthorizedButton(DeviceAlgorithm device)
        {
            var button = new Button
            {
                Command = device.EditCommand,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(4)
            };
            button.SetBinding(ContentControl.ContentProperty, new Binding(nameof(DeviceService.LicenseFailureText)) { Source = device });
            return button;
        }

        public async Task RunAsync(AnalysisWorkbenchReport report, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!CanRun || _algorithm == null || _currentDevice == null) return;
            if (!File.Exists(_imageFilePath))
                throw new FileNotFoundException(string.Format(Properties.Resources.LocalImage_FileNotFound, _imageFilePath));

            var config = _algorithm.Configuration;
            if (config is SingleTemplateDisplayAlgorithmConfig selection && !selection.Template.IsSelectionValid())
                throw new InvalidOperationException(selection.MissingTemplate ?? selection.Template.ValidationMessage);

            config.ImageFilePath = _imageFilePath;
            var device = _currentDevice;
            var code = device.Code;
            var endpoint = device.ResultDatabaseEndpoint;
            var record = DisplayAlgorithmControl.Submit(_algorithm);
            if (record == null) throw new InvalidOperationException(EngineLocalization.Get("未提交计算，请检查参数。"));
            var result = await ServiceWorkbenchResult.ReadAsync(record, code, endpoint, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (IsCurrent && _currentDevice == device && device.Code == code && device.ResultDatabaseEndpoint == endpoint)
                report(result.Text, result.Warning, metrics: result.Metrics);
        }

        private void ReleaseView()
        {
            if (_service != null) _service.DeviceStatusChanged -= DService_DeviceStatusChanged;
            _service = null;
            _currentDevice = null;
            AlgorithmContent.Content = null;
            if (_view is IDisposable disposable)
            {
                disposable.Dispose();
            }

            _algorithm = null;
            _view = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseView();
            StatusContent.Content = null;
        }
    }
}
