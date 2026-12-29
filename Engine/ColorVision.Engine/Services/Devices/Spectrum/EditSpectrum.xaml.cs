using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using ColorVision.Engine.Services.Devices.Spectrum.Calibration;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using ColorVision.Engine.Services.PhySpectrums;
using ColorVision.Themes;
using ColorVision.UI;
using cvColorVision;
using log4net;
using Microsoft.Win32;
using ColorVision.UI.Authorizations;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace ColorVision.Engine.Services.Devices.Spectrum
{
    public partial class EditSpectrum : Window
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(EditSpectrum));
        private readonly ConfigSpectrum target;
        private readonly DisplaySpectrumConfig displayTarget;
        private readonly TextBox fluxDivisorInput;
        private readonly string authorizationResourceId;
        private readonly (DeviceSpectrum Device, DeviceConfigurationTarget Target)? openingDevice;
        internal DeviceConfigurationTarget? OpeningConfigurationTarget => openingDevice?.Target;
        private readonly bool useLocalStore = SysResourceDao.Instance.UseLocal;
        private readonly CancellationTokenSource cancellation = new();
        private readonly Dictionary<string, string> discoveries = new(StringComparer.OrdinalIgnoreCase);
        private IReadOnlyList<PhySpectrum> stored = Array.Empty<PhySpectrum>();
        private IReadOnlyList<PhySpectrum> choices = Array.Empty<PhySpectrum>();
        private bool isBusy;
        private bool closed;

        public SpectrumConfigurationDraft Draft { get; }
        public ConfigSpectrum EditConfig => Draft.Config;

        internal EditSpectrum(DeviceSpectrum device) : this(device.Config, device.DisplayConfig)
        {
            openingDevice = (device, device.CaptureConfigurationTarget());
        }

        public EditSpectrum(ConfigSpectrum config, DisplaySpectrumConfig displayConfig)
        {
            target = config;
            displayTarget = displayConfig;
            authorizationResourceId = config.Code;
            Draft = new SpectrumConfigurationDraft(config, displayConfig);
            InitializeComponent();
            this.ApplyCaption();
            DataContext = this;
            InitializeFields();
            var divisorField = AddField(ConnectionFields, Draft.DisplayConfig, nameof(DisplaySpectrumConfig.Divisor));
            fluxDivisorInput = divisorField.Children.OfType<TextBox>().Single();
            EditConfig.PropertyChanged += Config_PropertyChanged;
            RefreshChoices();
            Loaded += async (_, _) => await RunAsync(LoadChoicesAsync);
            Closed += (_, _) =>
            {
                closed = true;
                EditConfig.PropertyChanged -= Config_PropertyChanged;
                cancellation.Cancel();
                if (!isBusy) cancellation.Dispose();
            };
        }

        private void InitializeFields()
        {
            AddField(ConnectionFields, EditConfig, nameof(ConfigSpectrum.SpectrometerType));
            AddFields(ConnectionFields, Draft.DisplayConfig, nameof(DisplaySpectrumConfig.UseLocalSpectrum), nameof(DisplaySpectrumConfig.LocalAutoConnect));
            var serviceAutoConnect = AddField(ConnectionFields, EditConfig, nameof(ConfigSpectrum.IsAutoOpen));
            serviceAutoConnect.SetBinding(VisibilityProperty, new Binding(nameof(DisplaySpectrumConfig.UseLocalSpectrum))
            {
                Source = Draft.DisplayConfig, Converter = PropertyEditorHelper.Bool2VisibilityReConverter
            });
            AddField(ConnectionFields, Draft.DisplayConfig, nameof(DisplaySpectrumConfig.IsLuminousFluxMode));
            AddFields(SerialFields, Draft, nameof(SpectrumConfigurationDraft.SerialPortName));
            AddFields(SerialFields, EditConfig, nameof(ConfigSpectrum.BaudRate));
            AddFields(CalibrationFileFields, EditConfig, nameof(ConfigSpectrum.WavelengthFile), nameof(ConfigSpectrum.MaguideFile));
            AddGroup(CalibrationFields, Properties.Resources.EmissionSP100Set, EditConfig.SetEmissionSP100Config);
            AddFields(AcquisitionFields, EditConfig, nameof(ConfigSpectrum.Saturation), nameof(ConfigSpectrum.MaxIntegralTime),
                nameof(ConfigSpectrum.BeginIntegralTime), nameof(ConfigSpectrum.AutoTestTime));
            var acquisition = EditConfig.GetDataConfig;
            var smoothing = AddField(AcquisitionFields, acquisition, nameof(GetDataConfig.SmoothingMethod));
            smoothing.SetBinding(VisibilityProperty, new Binding(nameof(DisplaySpectrumConfig.UseLocalSpectrum))
            {
                Source = Draft.DisplayConfig, Converter = PropertyEditorHelper.Bool2VisibilityConverter
            });
            AddFields(AcquisitionFields, acquisition, nameof(GetDataConfig.FilterBW), nameof(GetDataConfig.SetWL1), nameof(GetDataConfig.SetWL2),
                nameof(GetDataConfig.IsSyncFrequencyEnabled), nameof(GetDataConfig.Syncfreq), nameof(GetDataConfig.SyncfreqFactor));
            AddFields(ShutterFields, EditConfig, nameof(ConfigSpectrum.IsShutterEnable));
            AddFields(ShutterModeFields, EditConfig.ShutterCfg, nameof(ShutterConfig.UseFilterWheel));
            AddFields(ShutterWheelFields, EditConfig.ShutterCfg, nameof(ShutterConfig.FilterWheelDeviceCode),
                nameof(ShutterConfig.MeasurementPort), nameof(ShutterConfig.DarkPort));
            AddFields(ShutterConnectionFields, EditConfig.ShutterCfg, nameof(ShutterConfig.Addr), nameof(ShutterConfig.BaudRate));
            AddFields(ServiceShutterCommandFields, EditConfig.ShutterCfg, nameof(ShutterConfig.OpenCmd), nameof(ShutterConfig.CloseCmd));
            AddFields(ShutterDelayFields, EditConfig.ShutterCfg, nameof(ShutterConfig.DelayTime));
        }

        private static void AddFields(Panel panel, object config, params string[] names)
        {
            foreach (string name in names)
                AddField(panel, config, name);
        }

        private static DockPanel AddField(Panel panel, object config, string name)
        {
            var field = PropertyEditorHelper.GenProperties(config, name, Properties.Resources.ResourceManager);
            field.Margin = new Thickness(0, 3, 0, 5);
            field.MinHeight = 28;
            panel.Children.Add(field);
            return field;
        }

        private void AddGroup(Panel panel, string title, object config)
        {
            panel.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("SectionTitleStyle"), Margin = new Thickness(0, 20, 0, 8) });
            panel.Children.Add(PropertyEditorHelper.GenPropertyEditorControl(config, showCategoryHeader: false));
        }

        private void Config_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ConfigSpectrum.SN)) RefreshLicense();
        }

        private async Task LoadChoicesAsync()
        {
            stored = await Task.Run(() => PhySpectrumStore.Load(useLocalStore), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            RefreshChoices();
        }

        private void RefreshChoices()
        {
            string sn = EditConfig.SN ?? string.Empty;
            var catalog = stored.ToDictionary(item => item.SN, StringComparer.OrdinalIgnoreCase);
            foreach (string serial in discoveries.Keys.Concat(string.IsNullOrWhiteSpace(sn) ? Array.Empty<string>() : new[] { sn.Trim() }))
                catalog.TryAdd(serial, new PhySpectrum { SN = serial });
            choices = catalog.Values.Select(item => new PhySpectrum
            {
                SN = item.SN, License = item.License, ResourceId = item.ResourceId,
                DiscoverySource = discoveries.GetValueOrDefault(item.SN) ?? string.Empty
            }).OrderByDescending(item => item.IsDiscovered).ThenBy(item => item.SN, StringComparer.OrdinalIgnoreCase).ToArray();
            SerialChoices.ItemsSource = choices;
            SerialChoices.SetCurrentValue(ComboBox.TextProperty, sn);
            EditConfig.SN = sn;
            RefreshLicense();
        }

        private void RefreshLicense()
        {
            string sn = EditConfig.SN?.Trim() ?? string.Empty;
            var selected = choices.FirstOrDefault(item => string.Equals(item.SN, sn, StringComparison.OrdinalIgnoreCase)) ?? new PhySpectrum { SN = sn };
            LicenseSummary.DataContext = selected;
            ImportButton.IsEnabled = !isBusy && sn.Length > 0;
        }

        private async Task RunAsync(Func<Task> action)
        {
            if (isBusy || closed) return;
            isBusy = true;
            EditorBody.IsEnabled = false;
            OkButton.IsEnabled = false;
            Progress.Visibility = Visibility.Visible;
            StatusText.Text = Properties.Resources.SpectrumWorking;
            try
            {
                await action();
                if (!closed && StatusText.Text == Properties.Resources.SpectrumWorking) StatusText.Text = string.Empty;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Error($"Spectrum configuration operation failed: {EditConfig.SN}", ex);
                if (!closed) StatusText.Text = ex.Message;
            }
            finally
            {
                isBusy = false;
                if (closed) cancellation.Dispose();
                else
                {
                    EditorBody.IsEnabled = true;
                    OkButton.IsEnabled = true;
                    Progress.Visibility = Visibility.Collapsed;
                    RefreshLicense();
                }
            }
        }

        private async void Search_Click(object sender, RoutedEventArgs e)
        {
            Keyboard.ClearFocus();
            if (!Draft.TryGetPort(out int port))
            {
                StatusText.Text = Properties.Resources.SpectrumEditorInvalidPort;
                return;
            }
            await RunAsync(async () =>
            {
                var results = await Task.Run(() => SpectrumDeviceDiscovery.Discover(port, Spectrometer.CM_Emission_GetAllSN), cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                discoveries.Clear();
                foreach (var result in results.Where(result => result.Error == null))
                    foreach (string sn in result.SerialNumbers)
                    {
                        string source = $"{result.Type} · {(result.ComPort == 0 ? "USB" : $"COM{result.ComPort}")}";
                        discoveries[sn] = discoveries.TryGetValue(sn, out string? previous) ? $"{previous}, {source}" : source;
                    }
                // Discovery is useful even without a configured project or a reachable database.
                RefreshChoices();
                DiscoveryDetails.Text = SpectrumDeviceDiscovery.FormatResults(results);
                DiscoveryExpander.Visibility = Visibility.Visible;
                StatusText.Text = string.Format(Properties.Resources.SpectrumScanComplete, discoveries.Count, results.Count(result => result.Error != null));
            });
            if (!closed && discoveries.Count > 0) SerialChoices.IsDropDownOpen = true;
        }

        private async void Import_Click(object sender, RoutedEventArgs e)
        {
            await RunAsync(async () =>
            {
                Keyboard.ClearFocus();
                SerialChoices.GetBindingExpression(ComboBox.TextProperty)?.UpdateSource();
                string sn = PhySpectrumStore.NormalizeSerial(SerialChoices.Text ?? string.Empty);
                EditConfig.SN = sn;
                Log.Info($"Spectrum license import requested: {sn}");
                var dialog = new OpenFileDialog { Filter = "License (*.zip;*.lic)|*.zip;*.lic", Title = $"{Properties.Resources.SpectrumImportLicense} · {sn}" };
                // Include the native file picker in the operation's error handling; the application
                // otherwise records Dispatcher exceptions silently and this click appears to do nothing.
                if (dialog.ShowDialog(this) == true) await ImportLicenseAsync(dialog.FileName, sn);
            });
        }

        internal async Task ImportLicenseAsync(string filePath, string sn)
        {
            LicenseModel license = await Task.Run(() => SpectrumLicenseUpdateService.ReadFile(filePath, sn), cancellation.Token);
            await Task.Run(() => PhySpectrumStore.SaveLicense(license, useLocalStore), cancellation.Token);
            Log.Info($"Spectrum license imported: {sn}, local={useLocalStore}, expiry={license.ExpiryDate:O}");
            await LoadChoicesAsync();
            StatusText.Text = $"{sn} · {Properties.Resources.UpdataSucess}";
        }

        private async void ManageLicenses_Click(object sender, RoutedEventArgs e)
        {
            if (!Draft.TryGetPort(out int port))
            {
                StatusText.Text = Properties.Resources.SpectrumEditorInvalidPort;
                return;
            }
            new PhySpectrumManagerWindow(EditConfig.SN, port) { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
            await RunAsync(LoadChoicesAsync);
        }

        private void ManageCalibrationGroups_Click(object sender, RoutedEventArgs e)
        {
            new SpectrumCalibrationGroupWindow(EditConfig, Draft.DisplayConfig.UseLocalSpectrum)
            {
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            }.ShowDialog();
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            Keyboard.ClearFocus();
            if (!TryApply(out string error))
            {
                ConnectionTab.IsSelected = true;
                StatusText.Text = error;
                return;
            }
            DialogResult = true;
        }

        internal bool TryApply(out string error)
        {
            if (!AccessControl.Evaluate("device.configure", PermissionMode.Administrator, authorizationResourceId).Allowed)
            {
                error = EngineLocalization.Get("当前权限不足，无法保存设备配置。");
                return false;
            }
            if (openingDevice is { } opening && !opening.Device.TryAdmitConfigurationEdit(opening.Target, this))
            {
                error = string.Empty;
                return false;
            }
            if (Draft.DisplayConfig.IsLuminousFluxMode)
            {
                var binding = fluxDivisorInput.GetBindingExpression(TextBox.TextProperty);
                if (binding?.IsDirty == true) binding.UpdateSource();
                if (Validation.GetHasError(fluxDivisorInput))
                {
                    error = EngineLocalization.Get(SpectrumConfigurationDraft.InvalidFluxDivisorKey);
                    return false;
                }
            }
            using IDisposable? applyScope = openingDevice?.Device.CalibrationGroupChangeGuard.EnterApply();
            return Draft.TryApply(target, out error, displayTarget);
        }
    }
}
