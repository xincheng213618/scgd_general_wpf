using System;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.Services.Devices.Camera.Controls
{
    // Input and presentation only. The owning camera card coordinates operations.
    public partial class CameraCaptureControl : UserControl
    {
        public CameraCaptureControl()
        {
            InitializeComponent();
            CurrentPositionBox.TextChanged += (_, _) => UpdateSaveButtons();
        }

        internal event Action? SavedMotorPositionsChanged;
        private ObservableCollection<int>? savedPositions;

        internal void BindMotorPositions(DisplayCameraConfig display)
        {
            PositionError.Visibility = Visibility.Collapsed;
            if (ReferenceEquals(savedPositions, display.SavedMotorPositions)) return;
            if (savedPositions != null)
            {
                AbsolutePositionBox.SelectedIndex = -1;
                AbsolutePositionBox.Text = "0";
            }
            savedPositions = display.SavedMotorPositions;
            AbsolutePositionBox.ItemsSource = savedPositions;
            UpdateSaveButtons();
        }

        private bool TrySavePositions(Action rollback)
        {
            try
            {
                SavedMotorPositionsChanged?.Invoke();
                PositionError.Visibility = Visibility.Collapsed;
                return true;
            }
            catch (Exception error)
            {
                rollback();
                ShowPositionError(error.Message);
                return false;
            }
        }

        internal void ShowPositionError(string message)
        {
            PositionError.Text = message;
            PositionError.Visibility = Visibility.Visible;
        }

        internal bool TryGetMoveTarget(out int target) =>
            int.TryParse(CheckBoxIsAbs.IsChecked == true ? AbsolutePositionBox.Text : TextPos.Text, out target);

        private void PositionModeChanged(object sender, RoutedEventArgs e)
        {
            bool absolute = CheckBoxIsAbs.IsChecked == true;
            TextPos.Visibility = absolute ? Visibility.Collapsed : Visibility.Visible;
            AbsolutePositionPanel.Visibility = absolute ? Visibility.Visible : Visibility.Collapsed;
            if (absolute) UpdateSaveButtons();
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
            PositionError.Visibility = Visibility.Collapsed;
            UpdateSaveButtons(text);
        }

        private bool CanSavePosition(string text, out int position) =>
            int.TryParse(text, out position) && savedPositions != null && !savedPositions.Contains(position);

        private void UpdateSaveButtons(string? input = null)
        {
            SavePositionButton.IsEnabled = CanSavePosition(input ?? AbsolutePositionBox.Text, out _);
            SaveCurrentPositionButton.IsEnabled = CanSavePosition(CurrentPositionBox.Text, out _);
        }

        private void SavePosition_Click(object sender, RoutedEventArgs e)
        {
            bool current = ReferenceEquals(sender, SaveCurrentPositionButton);
            string text = current ? CurrentPositionBox.Text : AbsolutePositionBox.Text;
            if (savedPositions == null || !CanSavePosition(text, out int position)) return;

            savedPositions.Insert(0, position);
            if (!TrySavePositions(() => savedPositions.Remove(position))) return;
            // Bookmarking the readout must not replace a pending target or change relative mode.
            if (!current) AbsolutePositionBox.SelectedItem = position;
            UpdateSaveButtons();
        }

        private void DeletePosition_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (savedPositions == null || sender is not Button { DataContext: int position }) return;
            int index = savedPositions.IndexOf(position);
            if (index < 0) return;
            object? selected = AbsolutePositionBox.SelectedItem;
            string previous = AbsolutePositionBox.Text;
            savedPositions.RemoveAt(index);
            if (!TrySavePositions(() =>
            {
                savedPositions.Insert(index, position);
                AbsolutePositionBox.SelectedItem = selected;
                AbsolutePositionBox.Text = previous;
            })) return;
            // Removing the selected item must not clear the pending move target.
            AbsolutePositionBox.Text = previous;
            UpdateSaveButtons();
        }

        internal bool IsHardwareFocusRoiTestSelected => HardwareFocusRoiTestCheckBox.IsEnabled && HardwareFocusRoiTestCheckBox.IsChecked == true;

        internal void ApplyState(CameraPanelState state, DisplayCameraConfig display, bool threeExposures, bool showAutoExposureND)
        {
            bool previewing = state.Mode == CameraPanelMode.Preview;
            Visibility = state.ShowParameters ? Visibility.Visible : Visibility.Collapsed;
            CaptureOnlyPanel.Visibility = state.Mode == CameraPanelMode.Capture ? Visibility.Visible : Visibility.Collapsed;
            TakePhotoButton.IsEnabled = state.CanCapture;
            AutoExposureButton.IsEnabled = state.CanCapture;
            ReadFilterButton.IsEnabled = !state.Busy;
            ChangeFilterButton.IsEnabled = !state.Busy;
            AutoExposureND.Visibility = showAutoExposureND ? Visibility.Visible : Visibility.Collapsed;

            bool rgb = !previewing && threeExposures;
            SingleExposure.Visibility = rgb ? Visibility.Collapsed : Visibility.Visible;
            RgbExposure.Visibility = rgb ? Visibility.Visible : Visibility.Collapsed;
            GainPanel.IsEnabled = previewing || !display.IsGainControlledByCalibrationGroup;
            GainPanel.ToolTip = !display.IsGainControlledByCalibrationGroup ? null
                : previewing ? EngineLocalization.Get("预览增益；测量使用校正组增益") : display.GainSourceHint;
        }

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
            EditVidRangeButton.IsEnabled = !busy;
            VidRangeStrategy.IsEnabled = !busy;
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
            VidRangeFocusButton.IsEnabled = motionEnabled && !busy || ReferenceEquals(activeFocus, VidRangeFocusButton) && canStop;
            if (activeFocus == null) return;
            activeFocus.Content = EngineLocalization.Get(stopping ? "CameraPanel_AutoFocusStopping" : "CameraPanel_StopAutoFocus");
            activeFocus.ToolTip = EngineLocalization.Get("CameraPanel_StopAutoFocusHint");
        }

        internal void ResetFocusButton(Button button)
        {
            if (ReferenceEquals(button, VidRangeFocusButton))
            {
                button.Content = EngineLocalization.Get("VidRange_Title");
                button.ToolTip = EngineLocalization.Get("VidRange_Hint");
                return;
            }
            bool fine = ReferenceEquals(button, FineFocusButton);
            button.Content = fine ? EngineLocalization.Get("CameraPanel_FineFocus") : Properties.Resources.AutoFocus;
            button.ToolTip = fine ? EngineLocalization.Get("CameraPanel_FineFocusHint") : null;
        }
    }
}
