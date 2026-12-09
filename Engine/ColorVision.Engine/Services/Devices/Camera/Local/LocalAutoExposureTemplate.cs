using ColorVision.Engine.Services.Devices.Camera.Templates.AutoExpTimeParam;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;

namespace ColorVision.Engine.Services.Devices.Camera.Local
{
    internal static class LocalAutoExposureTemplate
    {
        internal static string BuildFlowConfiguration(string? templateName, DisplayCameraConfig display)
        {
            if (string.IsNullOrWhiteSpace(templateName))
                return LocalCameraAutoExposure.BuildDeviceConfiguration(display);

            var template = TemplateAutoExpTime.Params.FirstOrDefault(item => item.Key == templateName)?.Value
                ?? throw new InvalidOperationException($"找不到 V1 自动曝光模板：{templateName}。请重新选择曝光模板。");
            return BuildConfiguration(template);
        }

        // Snapshot template values before the asynchronous camera command starts.
        internal static string BuildConfiguration(AutoExpTimeParam template) => LocalCameraAutoExposure.NormalizeConfiguration(new JObject
        {
            ["autoExpFlag"] = template.autoExpFlag, ["autoExpTimeBegin"] = template.autoExpTimeBegin,
            ["autoExpSyncFreq"] = template.autoExpSyncFreq, ["autoExpSaturation"] = template.autoExpSaturation,
            ["autoExpSatMaxAD"] = template.autoExpSatMaxAD, ["autoExpMaxPecentage"] = template.autoExpMaxPecentage,
            ["autoExpSatDev"] = template.autoExpSatDev, ["maxExpTime"] = template.maxExpTime,
            ["minExpTime"] = template.minExpTime, ["burstThreshold"] = template.burstThreshold
        });
    }
}
