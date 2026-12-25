using ColorVision.UI;
using FlowEngineLib.Base;
using System;
using System.Linq;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

internal interface ILocalFocusNode : IFlowDeviceNode
{
    string AutoFocusJson { get; set; }
    string? LegacyFocusName { get; set; }
}

// Named templates belong to the recipe. Never import them into the camera shared by other nodes.
internal static class LocalFlowFocus
{
    internal static DeviceCamera? FindCamera(string code) => ServiceManager.Current?.DeviceServices.OfType<DeviceCamera>()
        .FirstOrDefault(camera => string.Equals(camera.Code, code, StringComparison.Ordinal));

    internal static void Import(ILocalFocusNode node, bool useLegacyIndex = false)
    {
        if (!string.IsNullOrEmpty(node.AutoFocusJson) || (!useLegacyIndex && string.IsNullOrWhiteSpace(node.LegacyFocusName))) return;
        var device = FindCamera(node.DeviceCode);
        if (device?.CameraBackend?.OpensLocally != true) return;
        var display = device.DisplayConfig;
        try
        {
            var parameters = LocalAutoFocusParameters.ReadLegacy(display, node.LegacyFocusName, out string key);
            if (parameters == null) return; // Templates may load later. Keep the reference and retry before execution.
            parameters.Build(device.PhyCamera?.Config.MotorConfig ?? device.Config.MotorConfig);
            if (parameters.RememberCopy(display, key, useLegacyIndex) && ConfigHandler.GetInstance().IsAutoSave)
                ConfigService.Instance.Save<DisplayConfigManager>();
            node.AutoFocusJson = parameters.ToJson();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // Keep the canvas editable. Resolve reports the error before the motor moves.
        }
    }

    internal static LocalAutoFocusSettings Resolve(DeviceCamera device, string? json, string? legacyName, bool fineOnly)
    {
        if (!device.CameraBackend.OpensLocally) throw new InvalidOperationException("自动聚焦需要已启用本地取图的相机。");
        if (string.IsNullOrEmpty(json) && string.IsNullOrWhiteSpace(legacyName)) return device.ResolveDeviceFocus(fineOnly, out _);
        var parameters = !string.IsNullOrEmpty(json) ? LocalAutoFocusParameters.FromJson(json)
            : LocalAutoFocusParameters.ReadLegacy(device.DisplayConfig, legacyName, out _) ?? throw new InvalidOperationException($"找不到自动对焦模板：{legacyName}");
        return parameters.Build(device.PhyCamera?.Config.MotorConfig ?? device.Config.MotorConfig, device.DisplayConfig) with { FineOnly = fineOnly };
    }
}
