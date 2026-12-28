using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Calibration;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.PG;
using ColorVision.Engine.Services.Devices.Sensor;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Text = ColorVision.Engine.EngineLocalization;

namespace ColorVision.Engine.Backup;

public sealed class DeviceRuntimeBackupProvider : IWorkstationBackupProvider
{
    public string Id => "device-runtime";
    public int Order => 40;
    public string Title => Text.Get("设备运行设置");
    public string Description => Text.Get("整份替换设备运行设置，包括本地模式、自动连接和运行参数。");

    private static readonly Dictionary<Type, string[]> Sections = new()
    {
        [typeof(DisplayConfigManager)] = [nameof(DisplayConfigManager.Object)]
    };

    // The saved map does not carry CLR type names. The first field in each list
    // is the backend's mode flag. Only this explicit list can enter a package.
    private sealed record Profile(string Kind, Type Model, string[] Fields, string[]? LegacyKeys = null)
    {
        // Legacy keys are evidence for identification only. Only Fields can be exported or restored.
        public HashSet<string> RecognizedKeys { get; } = Model.GetProperties().Select(p => p.Name)
            .Concat(LegacyKeys ?? []).ToHashSet(StringComparer.Ordinal);
    }
    private static readonly Profile[] Profiles =
    [
        new("camera", typeof(DisplayCameraConfig), ["UseLocalCamera", "LocalAutoConnect", "UseHikMvs", "HikCaptureBayerMode",
            "HikOutputBgr", "SaveLocalCaptureFiles", "UseMotorReadbackForVid", "UseUniqueAutoFocusPosition",
            "FocusFitMode", "FocusFitSigmaSteps", "FitScoreTolerancePercent", "SaveLocalAutoFocusChart", "TakePictureDelay",
            "LocalAutoExposureConfig", "LocalAutoExposureJson", "LocalAutoFocusJson", "UseLocalAutoFocus",
            "LocalAutoFocusCopies", "LocalAutoFocusOriginalName",
            "OpenTime", "CloseTime", "LocalVideoOpenTime", "RealtimeFocus", "AvgCount", "Gain", "FlipMode",
            "ExpTime", "ExpTimeR", "ExpTimeG", "ExpTimeB", "Saturation", "SaturationR", "SaturationG", "SaturationB"]),
        new("calibration", typeof(DisplayCalibrationConfig), ["UseLocalCalibration", "ExpTimeR", "ExpTimeG", "ExpTimeB", "IsAdvancedExposure"]),
        // Older spectrum settings persisted PortNum. Both spectrum and wheel positions must be read from hardware.
        // Spectrum persists its manual inputs as V/I. The SMU readings behind V/I are transient.
        new("spectrum", typeof(DisplaySpectrumConfig), ["UseLocalSpectrum", "LocalAutoConnect", "IsLuminousFluxMode", "V", "I",
            "Divisor", "IsAutoIntTime", "IsWithND", "IsAutoDark", "IsShutter", "IntTime", "MaxIntTime", "AveNum", "MaxAveNum"],
            LegacyKeys: ["PortNum"]),
        new("smu", typeof(DisplaySMUConfig), ["UseLocalSmu", "LocalAutoConnect", "IsUseLimitSigned", "IsSourceV",
            "Channel", "ChannelA", "ChannelB", "LocalSettings"]),
        new("sensor", typeof(DisplaySensorConfig), ["UseLocalSensor", "ConnectTimeout"]),
        new("pg", typeof(DisplayPGConfig), ["UseLocalPG", "ConnectTimeout", "CommandTimeout"]),
        new("filter-wheel", typeof(DisplayCfwPortConfig), ["UseLocalCfwPort", "LocalAutoConnect"])
    ];

    private static readonly HashSet<string> KnownProperties = Profiles.SelectMany(p => p.RecognizedKeys)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static Profile? Identify(string code, JObject values)
    {
        // Legacy entries can lack the mode flag. Use the intersection of known
        // properties, including local-only clues such as sensor serial settings.
        var names = values.Properties().Select(p => p.Name).Where(KnownProperties.Contains).ToArray();
        if (names.Length == 0) return null;
        var matches = Profiles.Where(p => names.All(p.RecognizedKeys.Contains)).ToArray();
        if (matches.Length == 0) throw new InvalidDataException(Text.Format($"设备 {code} 的运行设置存在冲突，无法确定设备类型。"));
        return matches.Length == 1 ? matches[0] : null;
    }

    // Channel objects mix operator settings with the latest measurement. Only
    // transfer the source values and limits, never the measured V/I on either channel.
    private static JObject ChannelSettings(JObject channel)
    {
        var result = new JObject();
        foreach (var source in channel.Properties().Where(p => p.Name is "VoltageSource" or "CurrentSource"))
        {
            if (source.Value is not JObject values)
                throw new InvalidDataException(Text.Get("设备运行配置格式无效。"));
            var selected = new JObject(values.Properties().Where(p => p.Name is "MeasureVal" or "LmtVal"));
            if (selected.HasValues) result.Add(source.Name, selected);
        }
        return result;
    }

    private static Device? Capture(JProperty entry)
    {
        if (entry.Value is not JObject values || Identify(entry.Name, values) is not { } profile) return null;
        var patch = new JObject();
        foreach (string field in profile.Fields)
        {
            if (!values.TryGetValue(field, out var value)) continue;
            if (field is "ChannelA" or "ChannelB" && value is JObject channel)
            {
                var selected = ChannelSettings(channel);
                if (selected.HasValues) patch.Add(field, selected);
            }
            else patch.Add(field, value.DeepClone());
        }
        return patch.HasValues ? new Device(entry.Name, profile, patch) : null;
    }

    private static JObject ReadDevices(ConfigHandler.SectionTransfer settings)
    {
        var data = settings.Capture(Sections, [], out _);
        var devices = data[ConfigSectionNames.GetSectionName(typeof(DisplayConfigManager))]?[nameof(DisplayConfigManager.Object)];
        return devices == null ? new JObject() : devices as JObject ?? throw new InvalidDataException(Text.Get("设备运行配置格式无效。"));
    }

    public string? GetExportIssue(ConfigHandler.SectionTransfer settings) =>
        ReadDevices(settings).Properties().Any(p => Capture(p) != null)
            ? null : Text.Get("没有已保存且可识别的设备运行设置。");

    public async Task<string> ExportAsync(WorkstationBackupRequest request)
    {
        var source = ReadDevices(request.Settings);
        var devices = new JObject();
        foreach (var entry in source.Properties())
        {
            if (Capture(entry) is { } device)
                devices.Add(device.Code, new JObject { ["kind"] = device.Profile.Kind, ["settings"] = device.Settings });
        }

        string json = devices.ToString(Formatting.None);
        var verified = Validate(BackupJson.ParseObject(json));
        await File.WriteAllTextAsync(request.Destination, json);
        string summary = Summary(verified);
        if (devices.Count != source.Count)
            summary += Text.Format($" · 跳过 {source.Count - devices.Count} 个空白或未支持的设备项");
        return summary;
    }

    private sealed record Device(string Code, Profile Profile, JObject Settings);

    private static string Summary(List<Device> devices) =>
        Text.Format($"{devices.Count} 个设备 · {devices.Count(d => d.Settings.Value<bool?>("LocalAutoConnect") == true)} 个自动连接");

    private static List<Device> Validate(JObject data)
    {
        if (!data.HasValues) throw new InvalidDataException(Text.Get("设备运行配置格式无效。"));
        var result = new List<Device>();
        var serializer = BackupJson.Serializer();
        foreach (var entry in data.Properties())
        {
            if (string.IsNullOrWhiteSpace(entry.Name) || entry.Name.Any(char.IsControl) || entry.Value is not JObject item ||
                item.Count != 2 || item["settings"] is not JObject { HasValues: true } patch || item["kind"]?.Type != JTokenType.String ||
                Profiles.SingleOrDefault(p => p.Kind == item.Value<string>("kind")) is not { } profile)
                throw new InvalidDataException(Text.Get("设备编号、类型或运行设置无效。"));
            foreach (var field in patch.Properties())
            {
                if (!profile.Fields.Contains(field.Name, StringComparer.Ordinal) ||
                    profile.Model.GetProperty(field.Name) is not { } member)
                    throw new InvalidDataException(Text.Format($"不支持设备字段 {entry.Name}.{field.Name}。"));
                Type type = member.PropertyType;
                if (!IsValidShape(type, field.Value.Type) ||
                    (field.Value is JObject channel && type == typeof(SMUChannelDisplayConfig) &&
                     (!channel.HasValues || !JToken.DeepEquals(channel, ChannelSettings(channel)) ||
                      channel.Descendants().OfType<JValue>().Any(v => v.Type is not (JTokenType.Float or JTokenType.Integer)))))
                    throw new InvalidDataException(Text.Format($"设备字段值无效：{entry.Name}.{field.Name}"));
                object? value = field.Value.ToObject(type, serializer);
                if (value == null ||
                    (value is Enum mode && !Enum.IsDefined(type, mode)) ||
                    (value is double number && !double.IsFinite(number)) || (value is float single && !float.IsFinite(single)))
                    throw new InvalidDataException(Text.Format($"设备字段值无效：{entry.Name}.{field.Name}"));
            }
            if (profile.Model == typeof(DisplayCameraConfig)) ValidateCamera(patch);
            result.Add(new Device(entry.Name, profile, patch));
        }
        return result;
    }

    private static void ValidateCamera(JObject patch)
    {
        if (patch.Value<string>("LocalAutoExposureJson") is { Length: > 0 } exposure)
        {
            if (BackupJson.ParseObject(exposure)["expTimeCfg"] is not JObject settings)
                throw new InvalidDataException(Text.Get("本地自动曝光参数无效。"));
            _ = LocalCameraAutoExposure.NormalizeConfiguration(settings);
        }
        if (patch.Value<string>("LocalAutoFocusJson") is { Length: > 0 } focus) ValidateFocus(focus);
        var copies = patch["LocalAutoFocusCopies"] as JObject;
        if (patch.Value<string>("LocalAutoFocusOriginalName") is { Length: > 0 } original && copies?[original] == null)
            throw new InvalidDataException(Text.Get("Focus_Edit_Invalid"));
        if (copies != null)
        {
            foreach (var copy in copies.Properties())
            {
                if (string.IsNullOrWhiteSpace(copy.Name) || copy.Value.Type != JTokenType.String)
                    throw new InvalidDataException(Text.Get("Focus_Edit_Invalid"));
                ValidateFocus(copy.Value.Value<string>()!);
            }
        }

        static void ValidateFocus(string json)
        {
            _ = BackupJson.ParseObject(json);
            _ = LocalAutoFocusParameters.FromJson(json);
        }
    }

    private static bool IsValidShape(Type type, JTokenType token)
    {
        if (type == typeof(bool)) return token == JTokenType.Boolean;
        if (type == typeof(string)) return token == JTokenType.String;
        if (type == typeof(double) || type == typeof(float)) return token is JTokenType.Integer or JTokenType.Float;
        if (type.IsEnum) return token is JTokenType.Integer or JTokenType.String;
        return type.IsPrimitive ? token == JTokenType.Integer : token == JTokenType.Object;
    }

    public void PrepareRestore(string payloadPath, WorkstationRestorePlan plan)
    {
        var devices = Validate(BackupJson.Read<JObject>(payloadPath));
        var replacement = new JObject();
        plan.Describe(Text.Get("设备运行设置将整份替换。本机独有的设备项和字段会被清除，重启前请核对自动连接。"));
        plan.Describe(Summary(devices));
        foreach (var device in devices)
        {
            replacement.Add(device.Code, device.Settings);
            var detail = new List<string> { device.Code, device.Profile.Kind };
            if (device.Settings.Value<bool?>(device.Profile.Fields[0]) is bool local)
                detail.Add(local ? Text.Get("本地模式") : Text.Get("服务模式"));
            if (device.Settings.Value<bool?>("LocalAutoConnect") is bool connect)
                detail.Add(connect ? Text.Get("本地自动连接已开启") : Text.Get("本地自动连接已关闭"));
            plan.Describe(string.Join(" · ", detail));
        }
        plan.Describe(Text.Get("请核对设备编号、端口、校正和自动连接。运行设置不会创建设备资源。"));
        if (devices.Any(d => d.Profile.Model == typeof(DisplaySMUConfig)))
            plan.Describe(Text.Get("使用源表前请核对通道、源值、接线和保护限值。"));
        if (devices.Any(d => d.Settings["LocalAutoFocusCopies"]?.HasValues == true ||
            !string.IsNullOrEmpty(d.Settings.Value<string>("LocalAutoFocusJson"))))
            plan.Describe(Text.Get("自动对焦参数已包含在内。请先核对本机电机行程及搜索范围。"));
        plan.Settings.StageReplacement(new DisplayConfigManager { Object = replacement });
    }
}
