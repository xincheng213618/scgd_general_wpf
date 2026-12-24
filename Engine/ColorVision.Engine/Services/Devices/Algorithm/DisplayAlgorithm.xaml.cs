#pragma warning disable CA1816,CS8603
using ColorVision.Engine.Templates.Jsons.DetectScreenDefects;
using ColorVision.Engine.Templates.Jsons.FindCross;
using ColorVision.Engine.Templates.Jsons.FOV2;
using ColorVision.Engine.Templates.Jsons.Ghost2;
using ColorVision.Engine.Templates.Jsons.KB;
using ColorVision.Engine.Templates.Jsons.LedCheck2;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.UI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ColorVision.Engine.Services.Devices.Algorithm
{
    public class DisplayAlgorithmConfig : IDisplayConfigBase
    {
        public string LastSelectTemplate { get => _lastSelectTemplate; set { _lastSelectTemplate = value; OnPropertyChanged(); } }
        private string _lastSelectTemplate = "POI";

        public string LastSelectGroup { get => _lastSelectGroup; set { _lastSelectGroup = value; OnPropertyChanged(); } }
        private string _lastSelectGroup = "All";
    }

    /// <summary>
    /// DisplayAlgorithm.xaml 的交互逻辑
    /// </summary>
    public partial class DisplayAlgorithm : UserControl, IDisPlayControl, IDisposable
    {
        private static readonly HashSet<Type> HiddenDevicePanelAlgorithms =
        [
            typeof(AlgorithmFOV2), typeof(AlgorithmMTF2), typeof(AlgorithmGhost2), typeof(AlgorithmKB),
            typeof(AlgorithmFindCross), typeof(AlgorithmLedCheck2), typeof(AlgorithmDetectScreenDefects)
        ];

        private bool _isInitialized;
        private bool _isDisposed;

        public DeviceAlgorithm Device { get; set; }
        public MQTTAlgorithm Service => Device.DService;
        public string DisPlayName => Device.Config.Name;
        public string PersistenceKey => Device.Config.Code;

        private readonly Dictionary<Type, (FrameworkElement Parameters, Button Calculate)> _panelEditors = new();

        public DisplayAlgorithm(DeviceAlgorithm device)
        {
            Device = device;
            InitializeComponent();
        }

        public static FrameworkElement? FindChildByName(DependencyObject parent, string name)
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                if (child is FrameworkElement element)
                {
                    if (element.Name == name)
                    {
                        return element;
                    }

                    FrameworkElement? result = FindChildByName(element, name);
                    if (result != null)
                    {
                        return result;
                    }
                }
            }
            return null;
        }

        private void UserControl_Initialized(object sender, EventArgs e)
        {
            if (_isInitialized || _isDisposed)
                return;

            _isInitialized = true;
            DataContext = Device;
            var choices = DisplayAlgorithmManager.GetInstance().AlgorithmMetas
                .Where(meta => !HiddenDevicePanelAlgorithms.Contains(meta.Type))
                .ToArray();

            CB_Algorithms.ItemsSource = choices;
            CB_Algorithms.SelectionChanged += CB_Algorithms_SelectionChanged;
            CB_Algorithms.SelectedItem = choices.FirstOrDefault(meta => meta.Name == Device.DisplayConfig.LastSelectTemplate)
                ?? choices.FirstOrDefault();

            this.AddViewConfig(Device.ViewRegistration, DisPlayName);
            this.ApplyChangedSelectedColor(DisPlayBorder);

            UpdateUI(Device.DService.DeviceStatus);
            Device.DService.DeviceStatusChanged += DService_DeviceStatusChanged;
        }

        private void CB_Algorithms_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isDisposed || CB_Algorithms.SelectedItem is not DisplayAlgorithmMeta meta)
            {
                return;
            }

            if (!_panelEditors.TryGetValue(meta.Type, out var editor))
            {
                var algorithm = DisplayAlgorithmManager.GetInstance().CreateAlgorithm(meta.Type, Device);
                var parameters = new DisplayAlgorithmConfigurationBuilder { ShowTemplateLabels = false }.Build(algorithm.Configuration);
                // Each in-flight command tracks its own button, even while another algorithm is selected.
                var calculate = new Button { Content = Properties.Resources.Calculate };
                calculate.Click += (_, _) => DisplayAlgorithmControl.Calculate(algorithm, calculate);
                editor = (parameters, calculate);
                _panelEditors.Add(meta.Type, editor);
            }

            Device.DisplayConfig.LastSelectTemplate = meta.Name;
            PanelParameters.Content = editor.Parameters;
            CalculateAction.Content = editor.Calculate;
        }

        private void UpdateUI(DeviceStatusType status)
        {
            static void SetVisibility(UIElement element, Visibility visibility)
            {
                if (element.Visibility != visibility)
                {
                    element.Visibility = visibility;
                }
            }

            SetVisibility(ButtonUnauthorized, Visibility.Collapsed);
            SetVisibility(TextBlockUnknow, Visibility.Collapsed);
            SetVisibility(StackPanelContent, Visibility.Collapsed);

            switch (status)
            {
                case DeviceStatusType.Unauthorized:
                    SetVisibility(ButtonUnauthorized, Visibility.Visible);
                    break;
                case DeviceStatusType.Unknown:
                    SetVisibility(TextBlockUnknow, Visibility.Visible);
                    break;
                default:
                    SetVisibility(StackPanelContent, Visibility.Visible);
                    break;
            }
        }

        private void DService_DeviceStatusChanged(object? sender, DeviceStatusType e)
        {
            if (_isDisposed)
                return;

            UpdateUI(e);
        }

        public event RoutedEventHandler? Selected;
        public event RoutedEventHandler? Unselected;
        public event EventHandler? SelectChanged;

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                _isSelected = value;
                SelectChanged?.Invoke(this, new RoutedEventArgs());
                if (value)
                {
                    Selected?.Invoke(this, new RoutedEventArgs());
                }
                else
                {
                    Unselected?.Invoke(this, new RoutedEventArgs());
                }
            }
        }
        private bool _isSelected;

        public void Dispose()
        {
            if (_isDisposed)
                return;

            _isDisposed = true;
            Device.DService.DeviceStatusChanged -= DService_DeviceStatusChanged;
            CB_Algorithms.SelectionChanged -= CB_Algorithms_SelectionChanged;

            CB_Algorithms.ItemsSource = null;
            CalculateAction.Content = null;
            PanelParameters.Content = null;
            _panelEditors.Clear();
            DataContext = null;
            GC.SuppressFinalize(this);
        }
    }
}
