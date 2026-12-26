using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Services.Devices.Calibration;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.LightingController;
using ColorVision.Engine.Services.Devices.Motor;
using ColorVision.Engine.Services.Devices.PG;
using ColorVision.Engine.Services.Devices.Sensor;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using ColorVision.Engine.Services.PhySpectrums;
using ColorVision.UI;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Resources = ColorVision.Engine.Properties.Resources;

namespace ColorVision.Engine.Services;

internal static class DeviceCreationFields
{
    internal static void Populate(Panel panel, DeviceServiceConfig config, IReadOnlyList<DeviceCreationLicenseChoice> licenseChoices)
    {
        panel.Children.Clear();
        switch (config)
        {
            case ConfigCamera camera:
                AddCameraPicker(panel, camera.CameraCode, item => !IsBound(item.DeviceCamera), code => camera.CameraCode = code);
                AddLabeledField(panel, camera, nameof(ConfigCamera.IsAutoOpen), EngineLocalization.Get("ServiceAutoConnect"));
                break;
            case ConfigCalibration calibration:
                AddCameraPicker(panel, calibration.CameraCode, _ => true, code => calibration.CameraCode = code);
                break;
            case ConfigPG pg:
                AddTextField(panel, pg, nameof(ConfigPG.Category), EngineLocalization.Get("PG 类型"));
                AddLabeledField(panel, pg, nameof(ConfigPG.IsNet), EngineLocalization.Get("网口"));
                AddFields(panel, pg, nameof(ConfigPG.Addr), nameof(ConfigPG.Port));
                AddLabeledField(panel, pg, nameof(ConfigPG.IsAutoOpen), Resources.DeviceAutoConnect);
                break;
            case ConfigSpectrum spectrum:
                AddFields(panel, spectrum, nameof(ConfigSpectrum.SpectrometerType));
                AddSpectrumPicker(panel, spectrum);
                AddTextField(panel, new SpectrumSerialField(spectrum), nameof(SpectrumSerialField.Port), Resources.SpectrumComPort);
                AddFields(panel, spectrum, nameof(ConfigSpectrum.BaudRate), nameof(ConfigSpectrum.IsAutoOpen),
                    nameof(ConfigSpectrum.BeginIntegralTime), nameof(ConfigSpectrum.MaxIntegralTime));
                break;
            case ConfigSensor sensor:
                AddTextField(panel, sensor, nameof(ConfigSensor.Category), Resources.传感器类型);
                AddLabeledField(panel, sensor, nameof(ConfigSensor.IsNet), EngineLocalization.Get("网口"));
                var address = AddTextField(panel, sensor, nameof(ConfigSensor.Addr));
                BindSensorLabel(address, sensor, Resources.SzComName, EngineLocalization.Get("IP / 主机名"));
                var port = AddTextField(panel, sensor, nameof(ConfigSensor.Port));
                BindSensorLabel(port, sensor, Resources.BaudRate, Resources.Port);
                AddLabeledField(panel, sensor, nameof(ConfigSensor.IsAutoOpen), Resources.DeviceAutoConnect);
                break;
            case ConfigCfwPort wheel:
                AddTextField(panel, wheel, nameof(ConfigCfwPort.SzComName));
                AddFields(panel, wheel, nameof(ConfigCfwPort.BaudRate), nameof(ConfigCfwPort.Ports), nameof(ConfigCfwPort.IsAutoOpen),
                    nameof(ConfigCfwPort.Delay), nameof(ConfigCfwPort.Timeout), nameof(ConfigCfwPort.RetryCount));
                break;
            case ConfigMotor motor:
                AddTextField(panel, motor.MotorConfig, nameof(MotorConfigBase.SzComName));
                AddFields(panel, motor.MotorConfig, nameof(MotorConfigBase.BaudRate), nameof(MotorConfigBase.DwTimeOut));
                break;
            case ConfigLightingController light:
                AddTextField(panel, light, nameof(ConfigLightingController.SzComName));
                AddFields(panel, light, nameof(ConfigLightingController.BaudRate), nameof(ConfigLightingController.Ports),
                    nameof(ConfigLightingController.IsAutoOpen), nameof(ConfigLightingController.Timeout), nameof(ConfigLightingController.RetryCount));
                break;
        }

        if (config is ConfigAlgorithm or ConfigPG or ConfigSensor or ConfigCfwPort or ConfigMotor or ConfigLightingController)
            AddCameraLicensePicker(panel, config, licenseChoices);
    }

    private static void AddCameraPicker(Panel panel, string? currentCode, Func<PhyCamera, bool> available, Action<string?> selected)
    {
        var choices = new List<CameraChoice> { new(null, Resources.NotConfigured) };
        if (PhyCameraManager.Current is { } manager)
        {
            bool useLocal = SysResourceDao.Instance.UseLocal;
            choices.AddRange(manager.PhyCameras.Where(camera => !string.IsNullOrWhiteSpace(camera.Code)
                && !camera.SysResourceModel.IsDelete && SysResourceDao.IsLocalId(camera.Id) == useLocal
                && available(camera)).Select(camera => new CameraChoice(camera.Code, $"{camera.DeviceModeDisplayText} ({camera.Code})")));
        }

        var selector = new ComboBox { ItemsSource = choices, DisplayMemberPath = nameof(CameraChoice.DisplayName),
            MinWidth = PropertyEditorHelper.ControlMinWidth, MaxDropDownHeight = 240, Margin = new Thickness(5, 0, 0, 0) };
        selector.SetResourceReference(FrameworkElement.StyleProperty, "ComboBox.Small");
        AutomationProperties.SetName(selector, Resources.PhysicalCamera);
        selector.SelectedItem = choices.FirstOrDefault(choice => string.Equals(choice.Code, currentCode, StringComparison.OrdinalIgnoreCase)) ?? choices[0];
        selector.SelectionChanged += (_, _) => selected((selector.SelectedItem as CameraChoice)?.Code);

        var label = new TextBlock { Text = Resources.PhysicalCamera, MinWidth = PropertyEditorHelper.LabelMinWidth,
            VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "GlobalTextBrush");
        var row = new DockPanel();
        row.Children.Add(label);
        row.Children.Add(selector);
        AddRow(panel, row);
    }

    private static bool IsBound(DeviceService? device) => device is { IsConfigurationRetired: false };

    internal static void AddCameraLicensePicker(Panel panel, DeviceServiceConfig config, IReadOnlyList<DeviceCreationLicenseChoice> licenses)
    {
        var physicalCameras = PhyCameraManager.Current?.PhyCameras;
        bool useLocal = SysResourceDao.Instance.UseLocal;
        var choices = licenses.Select(license =>
        {
            var camera = physicalCameras?.FirstOrDefault(item => SysResourceDao.IsLocalId(item.Id) == useLocal
                && !item.SysResourceModel.IsDelete && string.Equals(item.Code, license.Serial, StringComparison.OrdinalIgnoreCase));
            string model = camera is { Name.Length: > 0 } ? $"{camera.Name} · {license.DeviceModel}" : license.DeviceModel;
            string expiry = license.ExpiresAt.ToLocalTime().ToString("d", CultureInfo.CurrentCulture);
            string status = string.Format(CultureInfo.CurrentCulture, Resources.LicenseExpiryValidUntil, expiry);
            return new SerialChoice(license.Serial, model, status, Brushes.SeaGreen);
        });
        AddSerialPicker(panel, config, config is ConfigAlgorithm ? Resources.PhysicalCamera : Resources.SerialNumber, choices, allowBlank: false);
    }

    private static void AddSpectrumPicker(Panel panel, ConfigSpectrum config)
    {
        IReadOnlyList<PhySpectrum> spectrums;
        var resources = SysResourceDao.Instance;
        bool useLocal = resources.UseLocal;
        var endpoint = useLocal ? null : WorkstationConfiguration.ConnectedEndpoint;
        try
        {
            spectrums = useLocal
                ? PhySpectrumStore.Merge(resources.GetLocal(), new PhyLicenseDao(resources.LocalResourceStore).GetLocal(), [])
                : endpoint is { IsCurrent: true } ? PhySpectrumStore.Load(useLocal: false, endpoint) : [];
            if (!ReferenceEquals(resources, SysResourceDao.Instance) || (!useLocal && endpoint?.IsCurrent != true)) spectrums = [];
        }
        catch (Exception error)
        {
            log4net.LogManager.GetLogger(typeof(DeviceCreationFields)).Warn("Could not read the physical spectrum catalog for device creation.", error);
            spectrums = [];
        }
        var choices = spectrums.Where(spectrum => spectrum.IsRegistered)
            .Select(spectrum => new SerialChoice(spectrum.SN, spectrum.DisplayModel, spectrum.LicenseStatus, spectrum.LicenseBrush));
        AddSerialPicker(panel, config, Resources.SpectrumSN, choices, allowBlank: true);
    }

    private static void AddSerialPicker(Panel panel, DeviceServiceConfig config, string fieldName, IEnumerable<SerialChoice> available, bool allowBlank)
    {
        var choices = available.ToList();
        bool hasChoices = choices.Count != 0;
        if (allowBlank || !hasChoices) choices.Insert(0, new SerialChoice(string.Empty, Resources.NotConfigured, string.Empty, Brushes.Gray));

        var itemTemplate = TextSNPropertiesEditor.CreateDeviceSnItemTemplate(nameof(SerialChoice.Model), nameof(SerialChoice.Serial),
            nameof(SerialChoice.Status), nameof(SerialChoice.StatusBrush), statusForegroundPath: nameof(SerialChoice.StatusBrush));
        var selector = new ComboBox
        {
            ItemsSource = choices,
            DisplayMemberPath = nameof(SerialChoice.DisplayValue),
            SelectedValuePath = nameof(SerialChoice.Serial),
            ItemContainerStyle = TextSNPropertiesEditor.CreateCameraSnItemContainerStyle(itemTemplate),
            IsEditable = false,
            IsEnabled = hasChoices,
            MinWidth = PropertyEditorHelper.ControlMinWidth,
            MaxDropDownHeight = 240,
            Margin = new Thickness(5, 0, 0, 0)
        };
        selector.SetResourceReference(FrameworkElement.StyleProperty, "ComboBox.Small");
        AutomationProperties.SetName(selector, fieldName);
        var current = choices.FirstOrDefault(choice => string.Equals(choice.Serial, config.SN, StringComparison.OrdinalIgnoreCase));
        selector.SelectedItem = current ?? choices[0];
        if (current == null && !allowBlank && hasChoices) config.SN = choices[0].Serial;
        selector.SelectionChanged += (_, _) =>
        {
            if (selector.SelectedItem is SerialChoice choice) config.SN = choice.Serial;
        };

        var label = new TextBlock { Text = fieldName, MinWidth = PropertyEditorHelper.LabelMinWidth };
        label.SetResourceReference(TextBlock.ForegroundProperty, "GlobalTextBrush");
        var row = new DockPanel();
        row.Children.Add(label);
        row.Children.Add(selector);
        AddRow(panel, row);
    }

    private static void AddFields(Panel panel, object model, params string[] names)
    {
        foreach (string name in names)
            AddRow(panel, PropertyEditorHelper.GenProperties(model, name, Resources.ResourceManager));
    }

    private static DockPanel AddTextField(Panel panel, object model, string name, string? label = null)
    {
        var property = model.GetType().GetProperty(name)!;
        PropertyEditorHelper.GetResourceManager(model, Resources.ResourceManager);
        // Use a plain text editor for service ports and identifiers. Serial selectors may probe the local workstation.
        var row = PropertyEditorHelper.GetOrCreateEditor<TextboxPropertiesEditor>().GenProperties(property, model);
        PropertyEditorHelper.ApplyVisibilityBinding(row, property, model);
        if (label != null) SetLabel(row, label);
        AddRow(panel, row);
        return row;
    }

    private static void AddLabeledField(Panel panel, object model, string name, string label)
    {
        var row = PropertyEditorHelper.GenProperties(model, name, Resources.ResourceManager);
        SetLabel(row, label);
        AddRow(panel, row);
    }

    private static void SetLabel(DockPanel row, string text)
    {
        var label = row.Children.OfType<TextBlock>().First();
        label.Text = text;
        foreach (var editor in row.Children.OfType<Control>())
            AutomationProperties.SetName(editor, text);
    }

    private static void BindSensorLabel(DockPanel row, ConfigSensor sensor, string serial, string network)
    {
        var binding = new Binding(nameof(ConfigSensor.IsNet)) { Source = sensor, Converter = new NetworkLabel(serial, network) };
        row.Children.OfType<TextBlock>().First().SetBinding(TextBlock.TextProperty, binding);
        foreach (var editor in row.Children.OfType<Control>())
            editor.SetBinding(AutomationProperties.NameProperty, binding);
    }

    internal static bool TryCommitSettings(DependencyObject element)
    {
        if (element is UIElement { Visibility: not Visibility.Visible } or UIElement { IsEnabled: false }) return true;

        switch (element)
        {
            case TextBox textBox:
                textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
                break;
            case ComboBox { IsEditable: true } comboBox:
                comboBox.GetBindingExpression(ComboBox.TextProperty)?.UpdateSource();
                break;
        }

        if (Validation.GetHasError(element))
        {
            if (element is FrameworkElement field)
            {
                field.BringIntoView();
                field.Focus();
            }
            return false;
        }

        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
        {
            if (!TryCommitSettings(VisualTreeHelper.GetChild(element, index))) return false;
        }
        return true;
    }

    private static void AddRow(Panel panel, DockPanel row)
    {
        row.MinHeight = 32;
        row.Margin = new Thickness(0, 0, 0, 6);
        foreach (var label in row.Children.OfType<TextBlock>())
            label.VerticalAlignment = VerticalAlignment.Center;
        panel.Children.Add(row);
    }

    private sealed record CameraChoice(string? Code, string DisplayName);

    private sealed record SerialChoice(string Serial, string Model, string Status, Brush StatusBrush)
    {
        public string DisplayValue => Serial.Length == 0 ? Resources.NotConfigured : Serial;
    }

    private sealed class NetworkLabel(string serial, string network) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is true ? network : serial;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }

    private sealed class SpectrumSerialField(ConfigSpectrum config)
    {
        public string Port
        {
            get => string.IsNullOrWhiteSpace(config.ComPort) || config.ComPort == "0" ? string.Empty : config.ComPortView;
            set => config.ComPortView = string.IsNullOrWhiteSpace(value) ? "0" : value.Trim();
        }
    }
}
