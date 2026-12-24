using ColorVision.Database;
using ColorVision.Engine.Services.Devices.Camera.Templates.AutoExpTimeParam;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;

namespace ColorVision.Engine.Services.Devices.Camera.Local
{
    internal static class LocalAutoExposureTemplate
    {
        internal const string Kind = "camera.auto-exposure";
        internal const int SchemaVersion = 1;
        internal static LocalTemplateStore Store { get; } = new(LocalTemplateStore.DefaultDatabasePath);

        internal static LocalTemplateDocument[] List() =>
            Store.List(Kind).Where(item => item.SchemaVersion == SchemaVersion).ToArray();

        internal static string BuildManualConfiguration(DisplayCameraConfig display)
        {
            if (!string.IsNullOrWhiteSpace(display.LocalAutoExposureJson) || List().FirstOrDefault() is not { } first)
                return LocalCameraAutoExposure.BuildDeviceConfiguration(display);

            if (string.IsNullOrWhiteSpace(first.Payload))
                throw new InvalidOperationException($"本地自动曝光模板“{first.Name}”为空。");
            return LocalCameraAutoExposure.BuildConfiguration(first.Payload, display.LocalAutoExposureConfig);
        }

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
