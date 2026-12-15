using ColorVision.Engine.Messages;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Themes;
using log4net;
using System;
using System.ComponentModel;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using CameraResources = ColorVision.Engine.Properties.Resources;

namespace ColorVision.Engine.Services.Devices.Camera;

internal partial class VidMotorSpeedWindow : Window
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(VidMotorSpeedWindow));
    private readonly DeviceCamera device;
    private readonly DeviceCamera.MotorSettingsTarget? databaseTarget;
    private VidMotorSpeedSnapshot? snapshot;
    private VidMotorSpeedParameters? pendingDatabaseSave;
    private bool busy;
    private bool applying;
    private bool closed;

    internal VidMotorSpeedWindow(DeviceCamera device)
    {
        this.device = device ?? throw new ArgumentNullException(nameof(device));
        databaseTarget = device.CaptureMotorSettingsTarget() is { Controller: cvColorVision.FOCUS_COMMUN.VID_SERIAL } target ? target : null;
        InitializeComponent();
        this.ApplyCaption();
    }

    private async void Read_Click(object sender, RoutedEventArgs e)
    {
        if (busy || closed) return;
        snapshot = null;
        RetryReadButton.Visibility = Visibility.Collapsed;
        SetBusy(true, EngineLocalization.Get("CameraMotor_ReadSpeedParameters"));
        try
        {
            MsgRecord record = device.RunLocalCommand("ReadMotorSpeed", () =>
            {
                RequireConfigurationAccess();
                return device.LocalCameraSession.ReadVidMotorSpeedParameters();
            });
            MsgRecordState result = await record.LegacyNotificationCompletion;
            if (closed) return;
            if (result != MsgRecordState.Success || record.MsgReturn.Data is not VidMotorSpeedSnapshot readback)
            {
                ShowReadFailure(record.MsgReturn.Message);
                return;
            }

            snapshot = readback;
            PortText.Text = readback.Port;
            PortText.Visibility = Visibility.Visible;
            Populate(readback.Current);
            SetStatus(string.Empty);
        }
        catch (Exception error)
        {
            Log.Warn("Could not read local VID motor speed parameters.", error);
            if (!closed) ShowReadFailure(error.Message);
        }
        finally
        {
            if (!closed) SetBusy(false);
        }
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (busy || closed) return;
        if (!device.CanConfigure)
        {
            SetStatus(EngineLocalization.Get("CameraMotor_SpeedPermissionDenied"));
            return;
        }
        if (pendingDatabaseSave is { } unsaved)
        {
            SaveDatabase(unsaved);
            return;
        }
        if (snapshot is not { } current || !TryReadInputs(out var requested)) return;

        bool save = SaveToDatabase.IsChecked == true;
        if (requested == current.Current)
        {
            if (save) SaveDatabase(requested);
            else DialogResult = true;
            return;
        }

        try
        {
            bool approved = VidMotorSpeedPrompt.Confirm(this, current.Port, current.Current, requested, out TimeSpan elapsed);
            applying = true;
            SetBusy(true, approved ? EngineLocalization.Get("CameraMotor_WriteSpeedParameters") : string.Empty);
            MsgRecord record = device.RunLocalCommand("SetMotorSpeed", () =>
            {
                if (approved) RequireConfigurationAccess();
                device.LocalCameraSession.CompleteVidMotorSpeedChange(current, requested, approved, elapsed);
                return null;
            });
            if (await record.LegacyNotificationCompletion != MsgRecordState.Success)
            {
                await ShowWriteFailureAsync(record.MsgReturn.Message);
                return;
            }
            if (!approved) return;

            if (save) SaveDatabase(requested);
            else
            {
                applying = false;
                DialogResult = true;
            }
        }
        catch (Exception error)
        {
            Log.Warn("Could not complete local VID motor speed changes.", error);
            if (!closed) await ShowWriteFailureAsync(error.Message);
        }
        finally
        {
            applying = false;
            if (!closed) SetBusy(false);
        }
    }

    private void SaveDatabase(VidMotorSpeedParameters parameters)
    {
        if (databaseTarget is not { } target) return;
        try
        {
            device.SaveVidMotorSpeedParameters(target, parameters);
            applying = false;
            DialogResult = true;
        }
        catch (Exception error)
        {
            Log.Warn("Could not persist the confirmed VID motor speed parameters.", error);
            pendingDatabaseSave = parameters;
            ApplyButton.Content = EngineLocalization.Get("CameraMotor_RetrySaveSpeed");
            SetBusy(false, FormatStatus("CameraMotor_SpeedDatabaseSaveFailed", error.Message));
        }
    }

    private void ShowReadFailure(string message)
    {
        SetStatus(FormatStatus("CameraMotor_SpeedReadFailed", message));
        RetryReadButton.Visibility = Visibility.Visible;
    }

    private async Task ShowWriteFailureAsync(string message)
    {
        snapshot = null;
        string status = FormatStatus("CameraMotor_SpeedWriteFailed", message);
        SetStatus(status);
        bool canReadAgain = await Task.Run(() => device.CanConfigure && device.LocalCameraSession.CanEditVidMotorSpeedParameters);
        if (closed) return;
        if (canReadAgain) RetryReadButton.Visibility = Visibility.Visible;
        else if (device.CanConfigure)
            SetStatus(status + Environment.NewLine + EngineLocalization.Get("CameraMotor_SpeedReconnect"));
    }

    private void RequireConfigurationAccess()
    {
        if (!device.CanConfigure)
            throw new UnauthorizedAccessException(EngineLocalization.Get("CameraMotor_SpeedPermissionDenied"));
    }

    private void SetBusy(bool value, string? status = null)
    {
        busy = value;
        ParameterEditor.IsEnabled = !busy && snapshot != null && pendingDatabaseSave == null;
        SaveToDatabase.IsEnabled = ParameterEditor.IsEnabled && databaseTarget != null;
        ApplyButton.IsEnabled = !busy && (snapshot != null || pendingDatabaseSave != null);
        RetryReadButton.IsEnabled = !busy;
        CancelButton.IsEnabled = !applying;
        if (status != null) SetStatus(status);
    }

    private void SetStatus(string status)
    {
        StatusText.Text = status;
        StatusText.Visibility = status.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string FormatStatus(string key, string argument) =>
        string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get(key), argument);

    private void Populate(VidMotorSpeedParameters current)
    {
        RunSpeedBox.Text = current.RunSpeed.ToString(CultureInfo.CurrentCulture);
        RunAccelerationBox.Text = current.RunAcceleration.ToString(CultureInfo.CurrentCulture);
        DecelerationBox.Text = current.Deceleration.ToString(CultureInfo.CurrentCulture);
        HomeAccelerationBox.Text = current.HomeAcceleration.ToString(CultureInfo.CurrentCulture);
        HomeHighSpeedBox.Text = current.HomeHighSpeed.ToString(CultureInfo.CurrentCulture);
        HomeLowSpeedBox.Text = current.HomeLowSpeed.ToString(CultureInfo.CurrentCulture);
    }

    private bool TryReadInputs(out VidMotorSpeedParameters parameters)
    {
        parameters = default;
        if (!TryReadValue(RunSpeedBox, nameof(CameraResources.MotorSteadySpeed), out int runSpeed)
            || !TryReadValue(RunAccelerationBox, nameof(CameraResources.MotorAcceleration), out int runAcceleration)
            || !TryReadValue(DecelerationBox, nameof(CameraResources.MotorDeceleration), out int deceleration)
            || !TryReadValue(HomeAccelerationBox, nameof(CameraResources.HomingAcceleration), out int homeAcceleration)
            || !TryReadValue(HomeHighSpeedBox, nameof(CameraResources.HighSpeedHoming), out int homeHighSpeed)
            || !TryReadValue(HomeLowSpeedBox, nameof(CameraResources.LowSpeedHoming), out int homeLowSpeed)) return false;
        parameters = new(runSpeed, runAcceleration, deceleration, homeAcceleration, homeHighSpeed, homeLowSpeed);
        return true;
    }

    private bool TryReadValue(TextBox input, string label, out int value)
    {
        if (int.TryParse(input.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out value) && value > 0)
            return true;
        SetStatus(FormatStatus("CameraMotor_InvalidSpeedValue", EngineLocalization.Get(label)));
        input.Focus();
        input.SelectAll();
        return false;
    }

    private void Window_Closing(object? sender, CancelEventArgs e) => e.Cancel = applying;

    private void Window_Closed(object? sender, EventArgs e) => closed = true;
}
