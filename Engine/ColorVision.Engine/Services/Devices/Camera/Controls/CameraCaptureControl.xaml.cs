using System;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.Services.Devices.Camera.Controls
{
    // Input and presentation only. The owning camera card coordinates operations.
    public partial class CameraCaptureControl : UserControl
    {
        public CameraCaptureControl() => InitializeComponent();

        internal event Action? SavedMotorPositionsChanged;

        private void PositionModeChanged(object sender, RoutedEventArgs e)
        {
            bool absolute = CheckBoxIsAbs.IsChecked == true;
            TextPos.Visibility = absolute ? Visibility.Collapsed : Visibility.Visible;
            AbsolutePositionPanel.Visibility = absolute ? Visibility.Visible : Visibility.Collapsed;
            if (absolute) UpdateSaveButton(AbsolutePositionBox.Text);
        }

        private void AbsolutePosition_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (e.OriginalSource is not TextBox editor) return;
            string text = editor.Text;
            // With autocomplete off, WPF keeps the old selection after typing and ignores a second click on it.
            if (AbsolutePositionBox.SelectedItem is int selected && text != selected.ToString())
            {
                int caret = editor.CaretIndex;
                AbsolutePositionBox.SelectedIndex = -1;
                AbsolutePositionBox.Text = text;
                editor.CaretIndex = caret;
            }
            UpdateSaveButton(text);
        }

        private void UpdateSaveButton(string text) =>
            SavePositionButton.IsEnabled = int.TryParse(text, out int position) && !AbsolutePositionBox.Items.Contains(position);

        private void SavePosition_Click(object sender, RoutedEventArgs e)
        {
            if (AbsolutePositionBox.ItemsSource is not ObservableCollection<int> positions ||
                !int.TryParse(AbsolutePositionBox.Text, out int position) || positions.Contains(position)) return;

            positions.Insert(0, position);
            AbsolutePositionBox.SelectedItem = position;
            UpdateSaveButton(AbsolutePositionBox.Text);
            SavedMotorPositionsChanged?.Invoke();
        }

        private void DeletePosition_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (sender is not Button { DataContext: int position } ||
                AbsolutePositionBox.ItemsSource is not ObservableCollection<int> positions) return;

            // Removing the selected item must not clear or replace the pending move target.
            string target = AbsolutePositionBox.Text;
            if (!positions.Remove(position)) return;
            AbsolutePositionBox.Text = target;
            UpdateSaveButton(target);
            SavedMotorPositionsChanged?.Invoke();
        }

        internal bool IsHardwareFocusRoiTestSelected => HardwareFocusRoiTestCheckBox.IsEnabled && HardwareFocusRoiTestCheckBox.IsChecked == true;

        internal void SetFocusOperationState(bool operating, bool busy, Button? activeFocus, bool canStop, bool stopping,
            bool? motorPowerEnabled = null, bool hardwareFocusRoiSupported = false, bool motorConnected = true)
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
            MotorPowerButton.IsEnabled = motorConnected && !busy;
            ReadPositionButton.IsEnabled = motorConnected && !busy;
            if (motorPowerEnabled is bool powered)
            {
                MotorPowerButton.Content = EngineLocalization.Get(powered ? "CameraPanel_MotorDisablePower" : "CameraPanel_MotorEnablePower");
                MotorPowerButton.ToolTip = EngineLocalization.Get(powered ? "CameraPanel_MotorDisablePowerHint" : "CameraPanel_MotorEnablePowerHint");
            }
            bool motionEnabled = motorConnected && motorPowerEnabled != false;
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
