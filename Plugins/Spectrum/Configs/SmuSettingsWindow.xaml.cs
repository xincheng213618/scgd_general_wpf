using ColorVision.Themes;
using ColorVision.UI;
using cvColorVision;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Spectrum.Configs;

public partial class SmuSettingsWindow : Window
{
    private readonly SmuController controller;
    private readonly SmuConfig target;
    private readonly Dictionary<Pss_Type, string> nplcEdits = new();
    private Pss_Type? displayedDriver;

    public SmuSettingsWindow(SmuController controller)
    {
        this.controller = controller;
        target = controller.Config;
        InitializeComponent();
        this.ApplyCaption();

        var drivers = new List<DriverChoice>
        {
            new(Pss_Type.Keithley_2400, "Keithley 2400 / 2450"),
            new(Pss_Type.Keithley_2600, "Keithley 2600")
        };
        if (HasPreciseDriver()) drivers.Add(new(Pss_Type.Precise_S100, "Precise S100"));
        if (PassSx.IsSupportedDeviceType(target.DevType) && drivers.All(driver => driver.Type != target.DevType))
            drivers.Add(new(target.DevType, DisplayText.Format($"{target.DevType}（原有配置）")));

        if (SmuConfig.SupportsNplc(target.DevType)) nplcEdits[target.DevType] = FormatNumber(target.Nplc);
        DriverBox.ItemsSource = drivers;
        DriverBox.DisplayMemberPath = nameof(DriverChoice.Label);
        DriverBox.SelectedItem = drivers.FirstOrDefault(driver => driver.Type == target.DevType);
        SerialMode.IsChecked = !target.IsNet;
        NetworkMode.IsChecked = target.IsNet;
        SerialPortBox.Text = target.IsNet ? string.Empty : target.DevName;
        IpAddress.Text = target.IsNet ? target.DevName : string.Empty;
        FourWireBox.IsChecked = target.Is4Wire;
        FrontTerminalsBox.IsChecked = target.IsFront;
        DelayBox.Text = FormatNumber(target.DelayTime);
        RefreshPorts();
        if (DriverBox.SelectedItem == null)
        {
            SaveButton.IsEnabled = false;
            NplcFields.Visibility = Visibility.Collapsed;
            FrontTerminalsBox.Visibility = Visibility.Collapsed;
        }
    }

    private void DriverBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DriverBox.SelectedItem is not DriverChoice driver) return;
        SaveButton.IsEnabled = true;
        ErrorText.Text = string.Empty;
        if (displayedDriver is { } previous && SmuConfig.SupportsNplc(previous))
            nplcEdits[previous] = NplcBox.Text;
        displayedDriver = driver.Type;

        var speeds = SmuConfig.GetBaudRates(driver.Type);
        int currentSpeed = BaudRateBox.SelectedItem is int selectedSpeed ? selectedSpeed : target.BaudRate;
        BaudRateBox.ItemsSource = speeds;
        BaudRateBox.SelectedItem = speeds.Contains(currentSpeed) ? currentSpeed : 9600;

        bool supportsNplc = SmuConfig.SupportsNplc(driver.Type);
        NplcFields.Visibility = supportsNplc ? Visibility.Visible : Visibility.Collapsed;
        NplcBox.Text = nplcEdits.TryGetValue(driver.Type, out string? text) ? text : FormatNumber(SmuConfig.DefaultNplc(driver.Type));
        FrontTerminalsBox.Visibility = driver.Type is Pss_Type.Keithley_2400 or Pss_Type.Precise_S100 ? Visibility.Visible : Visibility.Collapsed;
        SerialMode.IsEnabled = driver.Type != Pss_Type.Vxi11Protocol;
        DriverBox.ToolTip = driver.Type switch
        {
            Pss_Type.Keithley_2400 => DisplayText.Get("2450 使用 Keithley 2400 驱动时，请在仪器端选择 SCPI 2400 命令集并重启。"),
            Pss_Type.Vxi11Protocol => DisplayText.Get("VXI-11 源表需要使用网口。"),
            _ => null
        };
    }

    private static bool HasPreciseDriver()
    {
        const string driver = "PssSx00Dll_C.dll";
        string directory = AppContext.BaseDirectory;
        return File.Exists(Path.Combine(directory, driver))
            || File.Exists(Path.Combine(directory, "runtimes", "win-x64", "native", driver));
    }

    private void RefreshPorts_Click(object sender, RoutedEventArgs e) => RefreshPorts();

    private void RefreshPorts()
    {
        string text = SerialPortBox.Text;
        try
        {
            SerialPortBox.ItemsSource = SerialPort.GetPortNames().OrderBy(port => port, StringComparer.OrdinalIgnoreCase).ToArray();
            SerialPortBox.Text = text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorText.Text = DisplayText.Format($"无法读取串口列表，可手动输入。{ex.Message}");
        }
    }

    private void EditIpAddress_Click(object sender, RoutedEventArgs e) => SetIpEditing(IpAddress.IsReadOnly);

    private void SetIpEditing(bool editing)
    {
        IpAddress.IsReadOnly = !editing;
        IpEditButton.Content = DisplayText.Get(editing ? "确定" : "编辑");
        if (editing) IpAddress.FocusFirstSegment();
    }

    private void IpAddress_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || IpAddress.IsReadOnly) return;
        SetIpEditing(false);
        e.Handled = true;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!controller.CanEditConnectionSettings)
        {
            ErrorText.Text = Properties.Resources.SmuConnectionSettingsHint;
            return;
        }
        if (DriverBox.SelectedItem is not DriverChoice driver || BaudRateBox.SelectedItem is not int baudRate) return;
        if (!TryReadNumber(DelayBox.Text, out double delay))
        {
            ErrorText.Text = DisplayText.Get("请输入有效的测量延时。");
            DelayBox.Focus();
            return;
        }
        double nplc = target.Nplc;
        if (SmuConfig.SupportsNplc(driver.Type) && !TryReadNumber(NplcBox.Text, out nplc))
        {
            ErrorText.Text = DisplayText.Get("请输入有效的积分时间（NPLC）。");
            NplcBox.Focus();
            return;
        }

        bool isNet = NetworkMode.IsChecked == true;
        string address;
        try { address = SmuConfig.ValidateConnectionSettings(driver.Type, isNet, isNet ? IpAddress.Text : SerialPortBox.Text, baudRate, delay, nplc); }
        catch (ArgumentException ex)
        {
            ErrorText.Text = ex.Message;
            return;
        }

        var candidate = new SmuConfig
        {
            DevType = driver.Type, DevName = address, IsNet = isNet, BaudRate = baudRate,
            Is4Wire = FourWireBox.IsChecked == true,
            IsFront = FrontTerminalsBox.IsChecked == true, DelayTime = delay, Nplc = nplc
        };
        var saved = ConfigHandler.GetInstance().TrySaveAndPublish(candidate, () => Apply(candidate), out string error);
        if (saved != ConfigSavePublicationStatus.PersistedAndPublished)
        {
            ErrorText.Text = error;
            return;
        }
        DialogResult = true;
    }

    private void Apply(SmuConfig candidate)
    {
        target.DevType = candidate.DevType;
        target.DevName = candidate.DevName;
        target.IsNet = candidate.IsNet;
        target.BaudRate = candidate.BaudRate;
        target.Is4Wire = candidate.Is4Wire;
        target.IsFront = candidate.IsFront;
        target.DelayTime = candidate.DelayTime;
        target.Nplc = candidate.Nplc;
        if (candidate.DevType != Pss_Type.Keithley_2600) controller.DisplayConfig.IsChannelA = true;
    }

    private static string FormatNumber(double value) => value.ToString("G", CultureInfo.CurrentCulture);
    private static bool TryReadNumber(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) && double.IsFinite(value);

    private sealed record DriverChoice(Pss_Type Type, string Label);
}
