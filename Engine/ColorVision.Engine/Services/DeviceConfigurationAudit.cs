using ColorVision.Engine.Services.Devices;
using ColorVision.UI;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.Engine.Services;

internal sealed class DeviceConfigurationAudit(object displayConfig, IReadOnlyList<string> properties)
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(DeviceConfigurationAudit));
    private readonly JObject? before = ReadDisplaySettings(displayConfig, properties);

    internal void SaveDisplaySettings(string deviceCode, IConfigService configService)
    {
        if (configService is ConfigHandler handler)
        {
            if (handler.TrySave(configService.GetRequiredService<DisplayConfigManager>(), out _)) LogDisplayChanges(deviceCode);
        }
        else configService.Save<DisplayConfigManager>();
    }

    internal void LogDisplayChanges(string deviceCode) =>
        LogChanges(deviceCode, displayConfig.GetType().Name, before, ReadDisplaySettings(displayConfig, properties));

    internal static void LogSavedDeviceConfig(SysResourceModel resource, Type configType, string? previousValue, string previousName, string previousCode)
    {
        if (!Log.IsInfoEnabled || string.Equals(previousValue, resource.Value, StringComparison.Ordinal)) return;

        JObject? ReadConfig(string? json, string name, string code) => Snapshot(() =>
        {
            var config = (DeviceServiceConfig)Activator.CreateInstance(configType)!;
            if (!string.IsNullOrWhiteSpace(json)) JsonConvert.PopulateObject(json, config, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });
            config.Name = name;
            config.Code = code;
            return JObject.FromObject(config);
        });

        LogChanges(resource.Code, configType.Name, ReadConfig(previousValue, previousName, previousCode), ReadConfig(resource.Value, resource.Name, resource.Code));
    }

    private static JObject? ReadDisplaySettings(object config, IReadOnlyList<string> properties) => Snapshot(() =>
    {
        var settings = new JObject();
        foreach (string property in properties)
        {
            object? value = config.GetType().GetProperty(property)!.GetValue(config);
            settings[property] = value == null ? JValue.CreateNull() : JToken.FromObject(value);
        }
        return settings;
    });

    private static JObject? Snapshot(Func<JObject> read)
    {
        if (!Log.IsInfoEnabled) return null;
        try { return read(); }
        catch (Exception ex)
        {
            Log.Debug($"Cannot snapshot device settings ({ex.GetType().Name}).");
            return null;
        }
    }

    private static void LogChanges(string deviceCode, string section, JObject? before, JObject? after)
    {
        if (before == null || after == null) return;
        var changes = new JArray();
        foreach (string name in before.Properties().Concat(after.Properties()).Select(p => p.Name).Distinct())
        {
            if (JToken.DeepEquals(before[name], after[name])) continue;
            changes.Add(new JObject
            {
                ["Setting"] = $"{section}.{name}",
                ["PreviousValue"] = ForLog(name, before[name]),
                ["Value"] = ForLog(name, after[name])
            });
        }
        if (changes.Count == 0) return;
        Log.Info(new JObject
        {
            ["Event"] = "SettingsChanged",
            ["DeviceCode"] = deviceCode,
            ["Changes"] = changes
        }.ToString(Formatting.None));
    }

    private static JToken ForLog(string name, JToken? value) =>
        CopilotBusinessContextBuilder.IsSensitivePropertyName(name)
            || value?.Type is not (null or JTokenType.Null or JTokenType.Boolean or JTokenType.Integer or JTokenType.Float)
            ? new JValue("[REDACTED]")
            : value?.DeepClone() ?? JValue.CreateNull();
}
