using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.Services.Devices.Camera.Controls
{
    // Input and presentation only. The owning camera card coordinates operations.
    public partial class CameraCaptureControl : UserControl
    {
        public CameraCaptureControl() => InitializeComponent();

        internal bool IsHardwareFocusRoiTestSelected => HardwareFocusRoiTestCheckBox.IsEnabled && HardwareFocusRoiTestCheckBox.IsChecked == true;

        internal void SetFocusOperationState(bool operating, bool busy, Button? activeFocus, bool canStop, bool stopping,
            bool? motorPowerEnabled = null, bool hardwareFocusRoiSupported = false)
        {
            IsEnabled = !operating || activeFocus != null;
            ExposurePanel.IsEnabled = !operating;
            AcquisitionParameters.IsEnabled = !operating;
            CaptureActionsPanel.IsEnabled = !operating;
            MotorPanel.IsEnabled = !busy || activeFocus != null;
            MotorMovementPanel.IsEnabled = !busy;
            EditFocusButton.IsEnabled = !busy;
            ComboxAutoFocus.IsEnabled = !busy;
            MotorPowerButton.Visibility = motorPowerEnabled.HasValue ? Visibility.Visible : Visibility.Collapsed;
            MotorPowerButton.IsEnabled = !busy;
            if (motorPowerEnabled is bool powered)
            {
                MotorPowerButton.Content = EngineLocalization.Get(powered ? "CameraPanel_MotorDisablePower" : "CameraPanel_MotorEnablePower");
                MotorPowerButton.ToolTip = EngineLocalization.Get(powered ? "CameraPanel_MotorDisablePowerHint" : "CameraPanel_MotorEnablePowerHint");
            }
            bool motionEnabled = motorPowerEnabled != false;
            MoveButton.IsEnabled = motionEnabled;
            MoveToVidButton.IsEnabled = motionEnabled;
            JogLeftButton.IsEnabled = motionEnabled;
            JogRightButton.IsEnabled = motionEnabled;
            ApertureButton.IsEnabled = motionEnabled;
            HomeButton.IsEnabled = motionEnabled;
            HardwareFocusRoiTestCheckBox.Visibility = hardwareFocusRoiSupported ? Visibility.Visible : Visibility.Collapsed;
            HardwareFocusRoiTestCheckBox.IsEnabled = hardwareFocusRoiSupported && motionEnabled && !busy;
            if (!hardwareFocusRoiSupported) HardwareFocusRoiTestCheckBox.IsChecked = false;
            AutoFocusButton.IsEnabled = motionEnabled && !busy || ReferenceEquals(activeFocus, AutoFocusButton) && canStop;
            FineFocusButton.IsEnabled = motionEnabled && !busy || ReferenceEquals(activeFocus, FineFocusButton) && canStop;
            if (activeFocus == null) return;
            activeFocus.Content = EngineLocalization.Get(stopping ? "CameraPanel_AutoFocusStopping" : "CameraPanel_StopAutoFocus");
            activeFocus.ToolTip = EngineLocalization.Get("CameraPanel_StopAutoFocusHint");
        }

        internal void ResetFocusButton(Button button)
        {
            bool fine = ReferenceEquals(button, FineFocusButton);
            button.Content = fine ? EngineLocalization.Get("CameraPanel_FineFocus") : Properties.Resources.AutoFocus;
            button.ToolTip = fine ? EngineLocalization.Get("CameraPanel_FineFocusHint") : null;
        }
    }
}
