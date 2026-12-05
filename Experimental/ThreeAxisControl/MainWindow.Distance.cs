using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ThreeAxisControl
{
    public partial class MainWindow
    {
        private bool showMicrometers;
        private string DistanceUnit => showMicrometers ? "µm" : "脉冲";

        private void RestoreDistanceSettings()
        {
            RestoreDistance(axes[0], settings.UiXMicrometersPerPulse);
            RestoreDistance(axes[1], settings.UiYMicrometersPerPulse);
            RestoreDistance(axes[2], settings.UiZMicrometersPerPulse);
            showMicrometers = settings.UseMicrometers;
            DistanceUnits.SelectedIndex = showMicrometers ? 1 : 0;
            RenderDistanceInputs();
        }

        private static void RestoreDistance(AxisRow axis, string storedScale)
        {
            axis.MicrometersPerPulse = AxisDistance.ParseScale(storedScale);
            axis.Scale.Text = axis.MicrometersPerPulse.HasValue ? AxisDistance.FormatScale(axis.MicrometersPerPulse.Value) : string.Empty;
            TryReadNumber(axis.Step.Text, int.MaxValue, out axis.StepPulses);
        }

        private void WireDistanceControls()
        {
            ConfigureDistance.Click += (_, __) => OpenDistanceSettings();
            DistanceUnits.SelectionChanged += (_, __) =>
            {
                foreach (var axis in axes)
                    RememberStep(axis);

                showMicrometers = DistanceUnits.SelectedIndex == 1;
                RenderDistanceInputs();
                UpdateControls();
                SaveSettings();
            };

            foreach (var axis in axes)
            {
                axis.Step.LostKeyboardFocus += (_, __) =>
                {
                    if (RememberStep(axis))
                        RenderStep(axis);

                    SaveSettings();
                };
                axis.Scale.LostKeyboardFocus += (_, __) => CommitScale(axis);
                foreach (var preset in axis.Presets.Children.OfType<RadioButton>())
                {
                    ToolTipService.SetShowOnDisabled(preset, true);
                    preset.Click += (_, __) => SelectPreset(axis, preset);
                }
            }
        }

        private void CommitScale(AxisRow axis)
        {
            RememberStep(axis);
            axis.MicrometersPerPulse = AxisDistance.ParseScale(axis.Scale.Text);
            if (axis.MicrometersPerPulse.HasValue)
                axis.Scale.Text = AxisDistance.FormatScale(axis.MicrometersPerPulse.Value);

            if (axis.MicrometersPerPulse.HasValue || string.IsNullOrWhiteSpace(axis.Scale.Text))
            {
                axis.Scale.ClearValue(Control.BorderBrushProperty);
                axis.Scale.ClearValue(ToolTipProperty);
            }
            else
            {
                axis.Scale.BorderBrush = attention;
                axis.Scale.ToolTip = "请输入有效的正数，例如 0.5。留空表示未设位移当量。";
            }

            RenderStep(axis);
            RenderCalibrationNotice();
            UpdateControls();
            SaveSettings();
        }

        private void SelectPreset(AxisRow axis, RadioButton preset)
        {
            if (!TryReadPreset(preset, axis.MicrometersPerPulse, out int pulses))
                return;

            axis.StepPulses = pulses;
            ContinuousMode.IsChecked = false;
            RenderStep(axis);
            SaveSettings();
        }

        private void RenderDistanceInputs()
        {
            string unit = DistanceUnit;
            PositionHeading.Text = $"位置（{unit}）";
            StepHeading.Text = $"步长（{unit}）";
            PresetHeading.Text = $"快捷（{unit}）";
            foreach (var axis in axes)
            {
                AutomationProperties.SetName(axis.Step, $"{axis.Name} 轴步长（{unit}）");
                RenderStep(axis);
            }

            RenderCalibrationNotice();
        }

        private void RenderCalibrationNotice()
        {
            var missing = axes.Where(axis => !axis.MicrometersPerPulse.HasValue).Select(axis => axis.Name).ToArray();
            CalibrationNotice.Visibility = missing.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
            if (missing.Length == 0)
                return;

            string axisNames = string.Join("、", missing);
            CalibrationNoticeText.Text = showMicrometers
                ? $"{axisNames} 轴缺少距离换算。填写 µm/脉冲后可使用这些轴的 µm 步长。"
                : $"切换到 µm 前，请填写 {axisNames} 轴的距离换算。当前快捷步长按脉冲使用。";
        }

        private void OpenDistanceSettings()
        {
            var axis = axes.FirstOrDefault(item => !item.MicrometersPerPulse.HasValue) ?? axes[0];
            MainTabs.SelectedItem = SettingsTab;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                axis.Scale.BringIntoView();
                axis.Scale.Focus();
                axis.Scale.SelectAll();
            }));
        }

        private void RenderStep(AxisRow axis)
        {
            decimal? scale = axis.MicrometersPerPulse;
            string pulses = axis.StepPulses.ToString(CultureInfo.InvariantCulture);
            axis.Step.Text = showMicrometers
                ? (scale.HasValue ? AxisDistance.FormatMicrometers(axis.StepPulses, scale.Value) : string.Empty)
                : pulses;
            axis.Step.ToolTip = scale.HasValue
                ? $"{AxisDistance.FormatMicrometers(axis.StepPulses, scale.Value)} µm（{pulses} 脉冲）"
                : showMicrometers ? "请在设备设置中填写此轴的位移当量。" : null;

            foreach (var preset in axis.Presets.Children.OfType<RadioButton>())
            {
                AutomationProperties.SetName(preset, $"{axis.Name} 轴快捷步长 {preset.Content} {DistanceUnit}");
                bool available = TryReadPreset(preset, scale, out int presetPulses);
                preset.IsEnabled = available;
                preset.IsChecked = available && presetPulses == axis.StepPulses;
                preset.ToolTip = PresetTooltip(scale, available, presetPulses);
            }
        }

        private string PresetTooltip(decimal? scale, bool available, int pulses)
        {
            if (!showMicrometers)
                return $"设为 {pulses} 脉冲";
            if (!scale.HasValue)
                return "请设置此轴的距离换算。";
            if (!available)
                return $"距离超出可设范围。该轴最小步长为 {AxisDistance.FormatScale(scale.Value)} µm（1 脉冲）。";

            return $"设为 {AxisDistance.FormatMicrometers(pulses, scale.Value)} µm（{pulses} 脉冲）";
        }

        private bool TryReadPreset(RadioButton preset, decimal? scale, out int pulses)
        {
            string text = (string)preset.Content;
            if (!showMicrometers)
                return TryReadNumber(text, int.MaxValue, out pulses);

            pulses = 0;
            return scale.HasValue && AxisDistance.TryConvertStep(text, scale.Value, out pulses);
        }

        private bool RememberStep(AxisRow axis)
        {
            if (!TryReadAxisStep(axis, out int pulses))
                return false;

            axis.StepPulses = pulses;
            return true;
        }

        private int ReadAxisStep(AxisRow axis)
        {
            if (!showMicrometers)
                return ReadNumber(axis.Step, $"{axis.Name} 轴步长");
            if (TryReadAxisStep(axis, out int pulses))
                return pulses;

            axis.Step.Focus();
            axis.Step.SelectAll();
            throw new ArgumentException($"{axis.Name} 轴步长须为有效的 µm 数值，且在该轴的脉冲范围内。");
        }

        private bool TryReadAxisStep(AxisRow axis, out int pulses)
        {
            if (!showMicrometers)
                return TryReadNumber(axis.Step.Text, int.MaxValue, out pulses);

            pulses = 0;
            return axis.MicrometersPerPulse.HasValue && AxisDistance.TryConvertStep(axis.Step.Text, axis.MicrometersPerPulse.Value, out pulses);
        }

        private void CaptureDistanceSettings()
        {
            foreach (var axis in axes)
                RememberStep(axis);

            settings.XStep = CaptureSetting(settings.XStep, axes[1].StepPulses.ToString(CultureInfo.InvariantCulture));
            settings.YStep = CaptureSetting(settings.YStep, axes[0].StepPulses.ToString(CultureInfo.InvariantCulture));
            settings.ZStep = CaptureSetting(settings.ZStep, axes[2].StepPulses.ToString(CultureInfo.InvariantCulture));
            settings.UiXMicrometersPerPulse = CaptureSetting(settings.UiXMicrometersPerPulse, ScaleForSave(axes[0]));
            settings.UiYMicrometersPerPulse = CaptureSetting(settings.UiYMicrometersPerPulse, ScaleForSave(axes[1]));
            settings.UiZMicrometersPerPulse = CaptureSetting(settings.UiZMicrometersPerPulse, ScaleForSave(axes[2]));
            settingsDirty |= settings.UseMicrometers != showMicrometers;
            settings.UseMicrometers = showMicrometers;
        }

        private static string ScaleForSave(AxisRow axis)
        {
            string input = axis.Scale.Text;
            if (string.IsNullOrWhiteSpace(input))
                return string.Empty;

            decimal? scale = AxisDistance.ParseScale(input);
            return scale.HasValue ? AxisDistance.FormatScale(scale.Value) : null;
        }

        private string AxisPositionText(int? pulses, decimal? scale)
        {
            if (showMicrometers && !scale.HasValue)
                return "未设当量";
            if (!pulses.HasValue)
                return "—";

            return showMicrometers ? AxisDistance.FormatMicrometers(pulses.Value, scale.Value)
                : pulses.Value.ToString("N0", CultureInfo.InvariantCulture);
        }

        private static string FormatTravel(int pulses, decimal? scale)
        {
            string raw = $"{pulses:+#;-#} 脉冲";
            if (!scale.HasValue)
                return raw;

            string sign = pulses > 0 ? "+" : string.Empty;
            return $"{raw}（{sign}{AxisDistance.FormatMicrometers(pulses, scale.Value)} µm）";
        }
    }
}
