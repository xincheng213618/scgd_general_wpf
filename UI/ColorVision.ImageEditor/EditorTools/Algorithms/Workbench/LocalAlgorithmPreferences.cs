using ColorVision.Algorithms;
using ColorVision.Common.MVVM;
using ColorVision.Core;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Algorithms.Mtf;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.FindCross;
using ColorVision.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;

namespace ColorVision.ImageEditor.EditorTools.Algorithms;

/// <summary>Only the parameters of confirmed manual operations are shared. Editors always work on copies.</summary>
[ConfigSection("LocalAlgorithms")]
internal sealed class LocalAlgorithmPreferences : ViewModelBase
{
    [JsonProperty] private Dictionary<string, JObject> Parameters { get; set => SetProperty(ref field, value ?? []); } = new(StringComparer.Ordinal);

    internal static LocalAlgorithmPreferences Current => ImageViewPreferences.GetGlobal<LocalAlgorithmPreferences>();

    // One parameter contract per tool. Distinguish commands that share a contract (e.g. erode/dilate).
    internal JObject? Saved(Type type, string? command = null) => Parameters.GetValueOrDefault(command ?? type.Name);

    internal T Create<T>(T? previous = null) where T : class, new() => (T)Restore(new T(), Saved(typeof(T)), previous);

    // Camera calibration, image geometry and customer-specific interpretation stay with the local draft.
    internal static JObject Snapshot(object options) => options switch
    {
        FindCrossImageViewOptions p => JObject.FromObject(new { p.ExpectedAngleDegrees, p.AngleToleranceDegrees, p.ShowResultDialog }),
        GhostMeasurementParameters p => JObject.FromObject(new { p.Channel, p.DecodeExponent, p.RelativeThreshold, p.MinimumArea }),
        RingGhostMeasurementParameters p => JObject.FromObject(new { p.Channel, p.DecodeExponent }),
        RgbCrossRegistrationParameters p => JObject.Parse(RgbCrossConfigurationDraft.SerializeParameters(p)),
        WhiteFrameChromaticAberrationParameters p => JObject.FromObject(new { p.MinimumContrast }),
        ImageProfileParameters p => JObject.FromObject(new
        {
            p.SampleSpacingPixels, p.Interpolation, p.BoundaryMode, p.IncludeLuminance, p.IncludeAlpha, p.MaximumSamples
        }),
        _ => JObject.FromObject(options)
    };

    internal static object Restore(object defaults, JObject? saved, object? previous = null)
    {
        if (saved == null && previous == null) return defaults;
        try
        {
            var merged = JObject.FromObject(previous ?? defaults);
            foreach (var property in Snapshot(defaults).Properties())
                merged[property.Name] = saved?[property.Name] ?? property.Value;
            object? options = merged.ToObject(defaults.GetType());
            if (options is IAlgorithmParameters parameters && !parameters.Validate().IsValid) return previous ?? defaults;
            if (options is GridDistortionOptions grid && !grid.TryValidate(out _)) return defaults;
            if (options is StripeMtfParameters mtf) mtf.Validate();
            if (options is SfrAnalysisOptions sfr) sfr.Validate();
            if (options is BmwSfrRoiSettings bmw) bmw.Validate();
            return options ?? defaults;
        }
        catch (Exception error) when (error is JsonException or ArgumentException) { return previous ?? defaults; }
    }

    internal void Commit(object options, string? command = null)
    {
        if (options is NoAlgorithmParameters || options is IAlgorithmParameters parameters && !parameters.Validate().IsValid)
            return;
        var next = Snapshot(options);
        if (JToken.DeepEquals(next, Saved(options.GetType(), command))) return;
        Parameters[command ?? options.GetType().Name] = next;
        OnPropertyChanged(nameof(Parameters));
    }
}
