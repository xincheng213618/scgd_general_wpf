using ColorVision.Common.Utilities;
using ColorVision.Engine.Services.Devices;
using ColorVision.UI;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.Engine.Services;

internal enum DeviceConfigurationAuditMode { Disabled, Plaintext, Redacted }

internal sealed class DeviceConfigurationAudit(object displayConfig, IReadOnlyList<string> properties)
{
    // Code only. Plaintext includes credentials in application logs and any feedback containing them.
    internal static DeviceConfigurationAuditMode Mode { get; set; } = DeviceConfigurationAuditMode.Disabled;
    private static readonly ILog Log = LogManager.GetLogger(typeof(DeviceConfigurationAudit));
    private static bool IsRecording => Mode != DeviceConfigurationAuditMode.Disabled && Log.IsInfoEnabled;
    private readonly JObject? before = ReadDisplaySettings(displayConfig, properties);

    internal void SaveDisplaySettings(string deviceCode, IConfigService configService)
    {
        if (configService is ConfigHandler handler)
        {
            if (handler.TrySave(configService.GetRequiredService<DisplayConfigManager>(), out _)) LogDisplayChanges(deviceCode);
        }
        else configService.Save<DisplayConfigManager>();
    }

    internal void LogDisplayChanges(string deviceCode)
    {
        if (before != null && ReadDisplaySettings(displayConfig, properties) is { } after)
            LogChanges(deviceCode, "DisplayConfig", displayConfig.GetType().Name, before, after);
    }

    // Capture the row used by the write, not the potentially stale editor. Invoke only after commit.
    internal static Action? PrepareSave(DeviceService device, SysResourceModel row, string? value, string source,
        string? code = null, string? name = null)
    {
        if (!IsRecording || device.ConfigurationIdentity is not DeviceServiceConfig config) return null;
        var (id, oldCode, oldName, previous) = (row.Id, row.Code, row.Name, row.Value);
        code ??= oldCode;
        name ??= oldName;
        if (previous == value && oldCode == code && oldName == name) return null;

        string section = config.GetType().Name;
        bool cachedJsonMatched = string.Equals(device.SysResourceModel.Value, previous, StringComparison.Ordinal);
        return () =>
        {
            if (!IsRecording) return;
            try
            {
                LogChanges(code, source, section, ReadStored(previous, oldCode, oldName), ReadStored(value, code, name), id, cachedJsonMatched);
            }
            catch (Exception ex)
            {
                // A diagnostic failure cannot turn a committed write into a failed save.
                Log.Warn($"Cannot audit saved device configuration. ResourceId={id}, Source={source}, Error={ex.GetType().Name}.");
            }
        };
    }

    private static JObject ReadStored(string? json, string? code, string? name)
    {
        // Preserve retired/unknown fields and ISO-looking command strings without applying model defaults.
        var settings = string.IsNullOrWhiteSpace(json) ? new JObject()
            : JsonConvert.DeserializeObject<JObject>(json, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None }) ?? new JObject();
        settings[nameof(BaseConfig.Code)] = code;
        settings[nameof(BaseConfig.Name)] = name;
        return settings;
    }

    private static JObject? ReadDisplaySettings(object config, IReadOnlyList<string> properties)
    {
        if (!IsRecording) return null;
        try
        {
            var settings = new JObject();
            foreach (string property in properties)
            {
                object? value = config.GetType().GetProperty(property)!.GetValue(config);
                settings[property] = value == null ? JValue.CreateNull() : JToken.FromObject(value);
            }
            return settings;
        }
        catch (Exception ex)
        {
            Log.Debug($"Cannot snapshot device settings ({ex.GetType().Name}).");
            return null;
        }
    }

    private static void LogChanges(string? deviceCode, string source, string section, JObject before, JObject after,
        int? resourceId = null, bool? cachedJsonMatched = null)
    {
        var mode = Mode;
        if (mode == DeviceConfigurationAuditMode.Disabled) return;
        var changes = new JArray();
        CompareObject(before, after);
        if (changes.Count == 0) return;
        Log.Info(new JObject
        {
            ["Event"] = "SettingsChanged",
            ["DeviceCode"] = deviceCode,
            ["ResourceId"] = resourceId,
            ["CachedJsonMatched"] = cachedJsonMatched,
            ["Source"] = source,
            ["Changes"] = changes
        }.ToString(Formatting.None));

        void CompareObject(JObject left, JObject right)
        {
            foreach (string name in left.Properties().Concat(right.Properties()).Select(p => p.Name).Distinct())
                Compare(name, left[name], right[name]);
        }

        void Compare(string name, JToken? left, JToken? right)
        {
            if (JToken.DeepEquals(left, right)) return;
            if (mode == DeviceConfigurationAuditMode.Plaintext)
            {
                if (left is JObject oldObject && right is JObject newObject)
                {
                    CompareObject(oldObject, newObject);
                    return;
                }
                // Keep both complete arrays for insertions/removals so the original order is recoverable.
                if (left is JArray oldArray && right is JArray newArray && oldArray.Count == newArray.Count)
                {
                    for (int i = 0; i < oldArray.Count; i++) Compare(name, oldArray[i], newArray[i]);
                    return;
                }
            }

            string path = (right ?? left)!.Path;
            changes.Add(new JObject
            {
                ["Setting"] = path.StartsWith('[') ? section + path : $"{section}.{path}",
                ["Operation"] = left == null ? "Added" : right == null ? "Removed" : "Modified",
                ["PreviousValue"] = ForLog(name, left, mode),
                ["Value"] = ForLog(name, right, mode)
            });
        }
    }

    private static JToken ForLog(string name, JToken? value, DeviceConfigurationAuditMode mode) =>
        mode == DeviceConfigurationAuditMode.Redacted &&
            (SensitivePropertyNames.IsSensitive(name)
                || value?.Type is not (null or JTokenType.Null or JTokenType.Boolean or JTokenType.Integer or JTokenType.Float))
            ? new JValue("[REDACTED]")
            : value?.DeepClone() ?? JValue.CreateNull();
}
