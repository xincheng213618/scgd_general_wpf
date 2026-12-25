using ColorVision.Engine.Services.Devices.Camera.Templates.AutoFocus;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.UI;
using cvColorVision;
using Newtonsoft.Json;
using System;
using System.Linq;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

// Only the operator's parameters travel with a preset. Resolve the motor and its search method at run time.
[JsonObject(ItemRequired = Required.Always)]
internal sealed record LocalAutoFocusParameters(EvaFunc Evaluation, int Minimum, int Maximum, int InitialStep,
    double Swing, double Reduction, int StopStep, double MinimumScore, int Timeout,
    [property: JsonProperty(Required = Required.AllowNull)] int? MaxDiffStepOverride = null)
{
    // Older recipes inherit the camera preference. Explicit node and preset choices take priority.
    [JsonProperty(Required = Required.Default, NullValueHandling = NullValueHandling.Ignore)]
    public FocusFitMode? FitMode { get; init; }

    [JsonProperty(Required = Required.Default, NullValueHandling = NullValueHandling.Ignore)]
    public double? FitSigmaSteps { get; init; }

    [JsonProperty(Required = Required.Default, NullValueHandling = NullValueHandling.Ignore)]
    public double? FitScoreTolerancePercent { get; init; }

    internal static LocalAutoFocusParameters FromTemplate(AutoFocusParam template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return new(template.EvaFunc, template.MinPosition, template.MaxPosition, template.CurStep,
            template.Forwardparam, template.Curtailparam, template.StopStep, template.MinValue, template.nTimeout);
    }

    internal static LocalAutoFocusParameters FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException(EngineLocalization.Get("Focus_Edit_Missing"));
        try
        {
            return JsonConvert.DeserializeObject<LocalAutoFocusParameters>(json) ?? throw new JsonSerializationException();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(EngineLocalization.Get("Focus_Edit_Invalid"), ex);
        }
    }

    internal string ToJson() => JsonConvert.SerializeObject(this);

    internal static bool HasDeviceParameters(DisplayCameraConfig display) =>
        display.UseLocalAutoFocus || !string.IsNullOrEmpty(display.LocalAutoFocusJson);

    private static AutoFocusParam? LegacyTemplate(DisplayCameraConfig display) =>
        CameraTemplateSelection.TryResolveRequired<AutoFocusParam>(TemplateAutoFocus.Params.ElementAtOrDefault(display.AutoFocusTemplateIndex), out var template)
            ? template : null;

    internal static bool HasLegacySelection(DisplayCameraConfig display) =>
        !string.IsNullOrEmpty(display.LocalAutoFocusOriginalName) || LegacyTemplate(display) != null;

    // A flow can be opened again from its original, unmodified canvas. Prefer the per-camera copy even
    // when the shared template was edited, renamed or deleted since that first import.
    internal static LocalAutoFocusParameters? ReadLegacy(DisplayCameraConfig display, string? name, out string key)
    {
        bool byIndex = string.IsNullOrWhiteSpace(name);
        key = byIndex ? display.LocalAutoFocusOriginalName : name!;
        if (key.Length != 0 && display.LocalAutoFocusCopies.TryGetValue(key, out string? json)) return FromJson(json);
        if (byIndex && key.Length != 0) throw new InvalidOperationException(EngineLocalization.Get("Focus_Edit_Invalid"));
        var template = byIndex ? LegacyTemplate(display) : TemplateAutoFocus.Params
            .FirstOrDefault(item => string.Equals(item.Key, name, StringComparison.Ordinal))?.Value;
        if (!CameraTemplateSelection.TryResolveRequired<AutoFocusParam>(template, out _)) return null;
        key = template!.Name ?? string.Empty;
        return display.LocalAutoFocusCopies.TryGetValue(key, out json) ? FromJson(json) : FromTemplate(template);
    }

    internal bool RememberCopy(DisplayCameraConfig display, string key, bool byIndex)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        bool added = !display.LocalAutoFocusCopies.ContainsKey(key);
        if (added) display.LocalAutoFocusCopies = new(display.LocalAutoFocusCopies, StringComparer.Ordinal) { [key] = ToJson() };
        if (string.IsNullOrEmpty(display.LocalAutoFocusOriginalName) &&
            (byIndex || added && string.Equals(LegacyTemplate(display)?.Name, key, StringComparison.Ordinal)))
        {
            display.LocalAutoFocusOriginalName = key;
            return true;
        }
        return added;
    }

    internal static LocalAutoFocusParameters? ReadDevice(DisplayCameraConfig display)
    {
        if (HasDeviceParameters(display)) return FromJson(display.LocalAutoFocusJson);
        return ReadLegacy(display, null, out _);
    }

    internal static LocalAutoFocusSettings ResolveSelection(DisplayCameraConfig display, MotorConfig motor, Action persist, out string source)
    {
        source = "Source=Device";
        if (HasDeviceParameters(display)) return FromJson(display.LocalAutoFocusJson).Build(motor, display);

        var parameters = ReadLegacy(display, null, out string key) ?? throw new InvalidOperationException(EngineLocalization.Get("Focus_Edit_Missing"));
        var settings = parameters.Build(motor, display);
        var previous = (display.LocalAutoFocusCopies, display.LocalAutoFocusOriginalName);
        try
        {
            parameters.RememberCopy(display, key, byIndex: true);
            parameters.Apply(display, persist);
        }
        catch
        {
            (display.LocalAutoFocusCopies, display.LocalAutoFocusOriginalName) = previous;
            throw;
        }
        source = $"Source=Device CopiedFromTemplate Name={key}";
        return settings;
    }

    internal static void SaveDisplaySettings()
    {
        if (!ConfigHandler.GetInstance().TrySave(DisplayConfigManager.Instance, out string error))
            throw new InvalidOperationException(error);
    }

    internal void Apply(DisplayCameraConfig display, Action persist)
    {
        var previous = (display.LocalAutoFocusJson, display.UseLocalAutoFocus, display.FocusFitMode,
            display.FocusFitSigmaSteps, display.FitScoreTolerancePercent);
        try
        {
            // Keep the existing per-camera keys as the single source for recipes that inherit these values.
            display.FocusFitMode = FitMode ?? display.FocusFitMode;
            display.FocusFitSigmaSteps = FitSigmaSteps ?? display.FocusFitSigmaSteps;
            display.FitScoreTolerancePercent = FitScoreTolerancePercent ?? display.FitScoreTolerancePercent;
            display.LocalAutoFocusJson = (this with { FitMode = null, FitSigmaSteps = null, FitScoreTolerancePercent = null }).ToJson();
            display.UseLocalAutoFocus = true;
            persist();
        }
        catch
        {
            (display.LocalAutoFocusJson, display.UseLocalAutoFocus, display.FocusFitMode,
                display.FocusFitSigmaSteps, display.FitScoreTolerancePercent) = previous;
            throw;
        }
        display.NotifyLocalAutoFocusApplied();
    }

    internal LocalAutoFocusSettings Build(MotorConfig motor, DisplayCameraConfig? display = null)
    {
        var settings = new LocalAutoFocusSettings(Evaluation, motor.FindFuncModel, Minimum, Maximum, InitialStep,
            Swing, Reduction, StopStep, MinimumScore, Timeout)
        {
            EarlyStopRatio = motor.FocusEarlyStopRatio,
            EarlyStopCount = motor.FocusEarlyStopCount,
            FitMode = FitMode ?? display?.FocusFitMode ?? FocusFitMode.FullRangeQuadratic,
            FitSigmaSteps = FitSigmaSteps ?? display?.FocusFitSigmaSteps ?? LocalAutoFocusSettings.DefaultFitSigmaSteps,
            FitScoreTolerancePercent = FitScoreTolerancePercent ?? display?.FitScoreTolerancePercent ?? LocalAutoFocusSettings.DefaultFitScoreTolerancePercent,
            MaxDiffStepOverride = MaxDiffStepOverride
        };
        settings.Validate();
        return settings;
    }

    // ScanLegacy visits the lower endpoint, inserts a missed coarse peak, and never pads the last interval.
    // The first peak gives the shortest interval. The second gives the longest (clipped if needed).
    internal static (long Coarse, long MinFine, long MaxFine)? Estimate(LocalAutoFocusSettings settings)
    {
        if (settings.Method != FindFuncModel.FindMaxDiff || settings.FineOnly) return null;
        double pitch = settings.MaxDiffStep;
        // A fractional increment is truncated after adding the signed position. Avoid a misleading estimate
        // when the resulting stride depends on the sign or floating-point rounding of that position.
        long step = Math.Max(1, (long)pitch);
        long coarse = settings.InitialStep;
        long span = (long)settings.Maximum - settings.Minimum;
        long last = span / coarse;
        if (pitch != Math.Truncate(pitch) && (settings.Minimum < 0 || (long)(settings.Maximum + pitch) - settings.Maximum > step))
            return null;
        long Fine(long index)
        {
            long center = index * coarse;
            long start = Math.Max(0L, center - coarse), end = Math.Min(span, center + coarse);
            return (end - start) / step + 1 + ((center - start) % step == 0 ? 0 : 1);
        }
        return (last + 1, Fine(0), Fine(1));
    }
}
