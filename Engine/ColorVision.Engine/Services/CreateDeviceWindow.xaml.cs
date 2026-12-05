using ColorVision.Engine.Services.Types;
using ColorVision.Themes;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ColorVision.Engine.Services;

public partial class CreateDeviceWindow : Window
{
    private readonly ServiceManager manager;
    private readonly DeviceCreationSession session;
    private TypeService? draftType;
    private DeviceCreationDraft? draft;

    internal CreateDeviceWindow(ServiceManager manager)
    {
        this.manager = manager;
        session = new DeviceCreationSession(manager);
        InitializeComponent();
        this.ApplyCaption();

        var choices = session.Types.Select(type => new DeviceTypeChoice(type, GetDeviceTypeName(type), session.CanCreate(type))).ToArray();
        DeviceTypesList.ItemsSource = choices;
        DeviceTypesList.SelectedItem = choices.FirstOrDefault(choice => choice.CanCreate && choice.Type.ServiceTypes == ServiceTypes.Camera)
            ?? choices.FirstOrDefault(choice => choice.CanCreate);
        if (choices.Length == 0)
            ShowStatus(EngineLocalization.Get("CreateDeviceNoTypes"));
        else if (!session.IsSourceCurrent)
            ShowStatus(EngineLocalization.Get("CreateDeviceSourceChanged"));
        else if (!choices.Any(choice => choice.CanCreate))
            ShowStatus(EngineLocalization.Get("CreateDeviceAccessDenied"));
    }

    internal DeviceService? CreatedDevice { get; private set; }

    internal static string GetDeviceTypeName(TypeService type)
    {
        string key = type.ServiceTypes switch
        {
            ServiceTypes.Algorithm => "CreateDeviceTypeAlgorithm",
            ServiceTypes.Calibration => nameof(Properties.Resources.Calibration),
            _ => $"ServiceType_{type.ServiceTypes}"
        };
        return Properties.Resources.ResourceManager.GetString(key, Properties.Resources.Culture) ?? type.Name;
    }

    internal static string SuggestDeviceName(ServiceTypes type, IEnumerable<string> existingNames)
    {
        var used = existingNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string prefix = type.ToString();
        string candidate = prefix;
        for (int suffix = 1; used.Contains(candidate); suffix++)
            candidate = prefix + suffix.ToString(CultureInfo.InvariantCulture);

        return candidate;
    }

    private void DeviceTypesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        NextButton.IsEnabled = DeviceTypesList.SelectedItem is DeviceTypeChoice { CanCreate: true };
    }

    private void NextButton_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceTypesList.SelectedItem is DeviceTypeChoice { CanCreate: true } choice)
            OpenConfiguration(choice);
    }

    private void DeviceTypeCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Content: DeviceTypeChoice { CanCreate: true } choice }) return;

        DeviceTypesList.SelectedItem = choice;
        OpenConfiguration(choice);
    }

    private void OpenConfiguration(DeviceTypeChoice choice)
    {
        if (!ReferenceEquals(draftType, choice.Type))
        {
            DeviceCreationDraft nextDraft;
            try
            {
                nextDraft = session.CreateDraft(choice.Type);
                DeviceCreationFields.Populate(ConfigurationFields, nextDraft.Config, session.ReadLicenseChoices(nextDraft));
            }
            catch (InvalidOperationException error)
            {
                ShowStatus(error.Message);
                return;
            }

            ServiceTypes type = choice.Type.ServiceTypes;
            DeviceNameBox.Text = SuggestDeviceName(type, manager.DeviceServices.Select(device => device.Name));
            SelectedTypeText.Text = choice.DisplayName;
            DeviceSettings.Visibility = ConfigurationFields.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            DeviceConfigurationPage.ScrollToTop();
            draftType = choice.Type;
            draft = nextDraft;
        }

        ShowConfigurationPage(true);
        DeviceNameBox.Focus();
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        ShowConfigurationPage(false);
        if (DeviceTypesList.ItemContainerGenerator.ContainerFromItem(DeviceTypesList.SelectedItem) is ListBoxItem item)
            item.Focus();
        else
            DeviceTypesList.Focus();
    }

    private void ShowConfigurationPage(bool show)
    {
        var typeVisibility = show ? Visibility.Collapsed : Visibility.Visible;
        var configurationVisibility = show ? Visibility.Visible : Visibility.Collapsed;
        DeviceTypePage.Visibility = typeVisibility;
        NextButton.Visibility = typeVisibility;
        DeviceConfigurationPage.Visibility = configurationVisibility;
        BackButton.Visibility = configurationVisibility;
        CreateButton.Visibility = configurationVisibility;
        NextButton.IsDefault = !show;
        CreateButton.IsDefault = show;
        StatusText.Visibility = Visibility.Collapsed;
    }

    private void CreateButton_Click(object sender, RoutedEventArgs e)
    {
        if (draftType == null || draft == null) return;

        string name = DeviceNameBox.Text.Trim();
        if (name.Length == 0)
        {
            ShowStatus(string.Format(CultureInfo.CurrentCulture, Properties.Resources.FieldCannotBeBlank, Properties.Resources.DeviceName));
            DeviceNameBox.Focus();
            return;
        }

        Keyboard.ClearFocus();
        if (!TryCommitSettings(ConfigurationFields))
        {
            ShowStatus(EngineLocalization.Get("CreateDeviceInvalidSetting"));
            return;
        }

        if (!session.TryCreate(draftType, name, out var device, out var message, draft))
        {
            ShowStatus(message ?? EngineLocalization.Get("CreateDeviceSaveFailed"));
            return;
        }

        CreatedDevice = device;
        if (message != null)
            MessageBox.Show(this, message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        DialogResult = true;
    }

    private static bool TryCommitSettings(DependencyObject element)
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

    private void ShowStatus(string message)
    {
        StatusText.Text = message;
        StatusText.Visibility = Visibility.Visible;
    }

    private sealed record DeviceTypeChoice(TypeService Type, string DisplayName, bool CanCreate);
}
