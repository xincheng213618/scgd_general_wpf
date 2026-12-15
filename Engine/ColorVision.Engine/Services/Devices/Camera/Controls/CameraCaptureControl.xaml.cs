using ColorVision.Engine.Services.Devices.Camera.Local;
using System;
using System.Collections;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace ColorVision.Engine.Services.Devices.Camera.Controls
{
    internal sealed record MotorPositionTemplate(string Name, int Position)
    {
        public override string ToString() => $"{Position} · {Name}";
    }

    // Input and presentation only. The owning camera card coordinates operations.
    public partial class CameraCaptureControl : UserControl
    {
        public CameraCaptureControl() => InitializeComponent();

        internal event Action? SavedMotorPositionsChanged;
        private DisplayCameraConfig? positions;
        private int? focusPosition;

        internal void BindMotorPositions(DisplayCameraConfig display)
        {
            SetFocusPosition(null);
            if (ReferenceEquals(positions, display)) return;
            if (positions != null)
            {
                AbsolutePositionBox.SelectedIndex = -1;
                AbsolutePositionBox.Text = "0";
            }
            positions = display;
            // Numeric bookmarks from earlier versions remain editable and keep their on-disk format.
            AbsolutePositionBox.ItemsSource = new CompositeCollection
            {
                new CollectionContainer { Collection = display.MotorPositionTemplates },
                new CollectionContainer { Collection = display.SavedMotorPositions }
            };
        }

        internal void SetFocusPosition(LocalAutoFocusResult? result)
        {
            focusPosition = result?.MotorPosition;
            FocusPositionPanel.Visibility = result == null ? Visibility.Collapsed : Visibility.Visible;
            PositionNaming.Visibility = PositionError.Visibility = Visibility.Collapsed;
            FocusPositionText.Text = result == null ? string.Empty : string.Format(CultureInfo.CurrentCulture,
                EngineLocalization.Get(result.ActualPosition.HasValue ? "CameraPanel_FocusReadback" : "CameraPanel_FocusTarget"), result.MotorPosition);
        }

        private void NamePosition_Click(object sender, RoutedEventArgs e)
        {
            if (focusPosition == null) return;
            PositionNameBox.Clear();
            PositionNaming.Visibility = Visibility.Visible;
            PositionError.Visibility = Visibility.Collapsed;
            PositionNameBox.Focus();
        }

        private void CancelPositionName_Click(object sender, RoutedEventArgs e) =>
            PositionNaming.Visibility = PositionError.Visibility = Visibility.Collapsed;

        private void SaveTemplate_Click(object sender, RoutedEventArgs e)
        {
            if (positions == null || focusPosition is not int value || PositionNaming.Visibility != Visibility.Visible) return;
            string name = PositionNameBox.Text.Trim();
            if (name.Length == 0 || positions.MotorPositionTemplates.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                ShowPositionError(EngineLocalization.Get(name.Length == 0 ? "Focus_Edit_EnterName" : "Focus_Edit_Duplicate"));
                PositionNameBox.Focus();
                return;
            }
            var template = new MotorPositionTemplate(name, value);
            positions.MotorPositionTemplates.Insert(0, template);
            if (!TrySavePositions(() => positions.MotorPositionTemplates.Remove(template))) return;
            PositionNaming.Visibility = Visibility.Collapsed;
            CheckBoxIsAbs.IsChecked = true;
            AbsolutePositionBox.SelectedItem = template;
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

        internal bool TryGetMoveTarget(out int target)
        {
            if (CheckBoxIsAbs.IsChecked != true) return int.TryParse(TextPos.Text, out target);
            if (AbsolutePositionBox.SelectedItem is MotorPositionTemplate selected && AbsolutePositionBox.Text == selected.ToString())
            {
                target = selected.Position;
                return true;
            }
            return int.TryParse(AbsolutePositionBox.Text, out target);
        }

        private void PositionModeChanged(object sender, RoutedEventArgs e)
        {
            bool absolute = CheckBoxIsAbs.IsChecked == true;
            TextPos.Visibility = absolute ? Visibility.Collapsed : Visibility.Visible;
            AbsolutePositionPanel.Visibility = absolute ? Visibility.Visible : Visibility.Collapsed;
            if (absolute) UpdateSaveButton(AbsolutePositionBox.Text);
        }

        private void AbsolutePosition_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Leave the editable coordinate as much room as possible on narrow camera cards.
            var template = AbsolutePositionBox.SelectedItem as MotorPositionTemplate;
            SavePositionButton.Visibility = template == null ? Visibility.Visible : Visibility.Collapsed;
            AbsolutePositionBox.ToolTip = template?.ToString() ?? EngineLocalization.Get("CameraPanel_PositionTemplateHint");
            if (PositionNaming.Visibility != Visibility.Visible) PositionError.Visibility = Visibility.Collapsed;
        }

        private void AbsolutePosition_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (e.OriginalSource is not TextBox editor) return;
            string text = editor.Text;
            // With autocomplete off, WPF keeps the old selection after typing and ignores a second click on it.
            if (AbsolutePositionBox.SelectedItem is { } selected && text != selected.ToString())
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
            if (positions == null || !int.TryParse(AbsolutePositionBox.Text, out int position) || positions.SavedMotorPositions.Contains(position)) return;

            positions.SavedMotorPositions.Insert(0, position);
            if (!TrySavePositions(() => positions.SavedMotorPositions.Remove(position))) return;
            AbsolutePositionBox.SelectedItem = position;
            UpdateSaveButton(AbsolutePositionBox.Text);
        }

        private void DeletePosition_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (sender is not Button { DataContext: { } item } || positions == null) return;

            // Removing the selected item must not clear or replace the pending move target.
            IList? list = item switch
            {
                MotorPositionTemplate => positions.MotorPositionTemplates,
                int => positions.SavedMotorPositions,
                _ => null
            };
            if (list == null) return;
            int index = list.IndexOf(item);
            if (index < 0) return;
            object? selected = AbsolutePositionBox.SelectedItem;
            string previous = AbsolutePositionBox.Text;
            string target = item is MotorPositionTemplate template && Equals(item, selected)
                ? template.Position.ToString(CultureInfo.CurrentCulture) : previous;
            list.RemoveAt(index);
            if (!TrySavePositions(() =>
            {
                list.Insert(index, item);
                AbsolutePositionBox.SelectedItem = selected;
                AbsolutePositionBox.Text = previous;
            })) return;
            AbsolutePositionBox.Text = target;
            UpdateSaveButton(target);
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
