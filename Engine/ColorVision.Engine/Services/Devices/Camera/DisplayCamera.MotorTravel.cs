using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Templates.AutoFocus;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Utilities;
using ColorVision.Themes.Controls;
using ColorVision.UI;
using System;
using System.Windows;

namespace ColorVision.Engine.Services.Devices.Camera;

public partial class DisplayCamera
{
    private void ShowMotorTravelConfigurationPrompt(string failure, DeviceCamera.LocalMotorTravelLimit range)
    {
        var physical = Device.PhyCamera;
        Window? owner = Window.GetWindow(this);
        if (!(physical?.CanConfigure ?? Device.CanConfigure))
        {
            MessageBox1.Show(owner, failure, "ColorVision");
            return;
        }

        string title = Properties.Resources.MotorConfig;
        string message = failure + "\n\n" + EngineLocalization.Format($"当前配置的电机行程 [{range.Minimum}, {range.Maximum}]。");
        if (CameraTemplateSelection.TryResolveRequired(Capture.ComboxAutoFocus.SelectedItem, out AutoFocusParam template))
            message += "\n" + EngineLocalization.Format($"当前自动聚焦模板「{template.Name}」的搜索区间 [{template.MinPosition}, {template.MaxPosition}]。");
        message += "\n\n" + EngineLocalization.Get("是否打开电机配置？请按设备实际行程填写，保存后关闭并重新连接相机。");
        if (MessageBox1.Show(owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        if (IsDisposed || !ReferenceEquals(Device.PhyCamera, physical)) return;
        try
        {
            if (physical != null)
                physical.EditConfiguration(PhysicalCameraModelSelection.FindDiscoveredModel(physical.Code), owner, selectMotorSettings: true);
            else if (Device.CanConfigure)
                EditLogicalMotorTravel(owner, Device.Config.MotorConfig);
        }
        catch (Exception error)
        {
            MQTTServiceBase.log.Error("打开或保存相机电机配置失败。", error);
            MessageBox1.Show(owner, error.Message, title);
        }
    }

    private void EditLogicalMotorTravel(Window? owner, MotorConfig motor)
    {
        var target = Device.CaptureConfigurationTarget();
        var original = (motor.MinPosition, motor.MaxPosition);
        var draft = new MotorTravelDraft { Minimum = original.MinPosition, Maximum = original.MaxPosition };
        var editor = new PropertyEditorWindow(draft)
        {
            Owner = owner,
            WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
        };
        editor.Submitting += (_, args) =>
        {
            if ((draft.Minimum, draft.Maximum) == original) return;
            if (!LocalMotorSettings.IsValidTravel(motor.eFOCUSCOMMUN, draft.Minimum, draft.Maximum))
            {
                args.Cancel = true;
                args.ErrorMessage = EngineLocalization.Get("FocusAnalysis_InvalidTravel");
                return;
            }
            if (Device.PhyCamera != null || !ReferenceEquals(Device.Config.MotorConfig, motor)
                || (motor.MinPosition, motor.MaxPosition) != original)
            {
                args.Cancel = true;
                args.ErrorMessage = EngineLocalization.Get("相机或电机配置已更改，请重新打开配置。");
                return;
            }

            try
            {
                Device.CommitConfiguration(() =>
                {
                    motor.MinPosition = draft.Minimum;
                    motor.MaxPosition = draft.Maximum;
                }, target);
            }
            catch (Exception error)
            {
                motor.MinPosition = original.MinPosition;
                motor.MaxPosition = original.MaxPosition;
                MQTTServiceBase.log.Error("保存相机电机行程失败。", error);
                args.Cancel = true;
                args.ErrorMessage = error.Message;
            }
        };
        editor.ShowDialog();
    }

    [LocalizedDisplayName(nameof(Properties.Resources.MotorConfig))]
    private sealed class MotorTravelDraft
    {
        [LocalizedDisplayName(nameof(Properties.Resources.MotorMoveRangeLowerLimit))]
        public int Minimum { get; set; }

        [LocalizedDisplayName(nameof(Properties.Resources.MotorMoveRangeupperLimit))]
        public int Maximum { get; set; }
    }
}
