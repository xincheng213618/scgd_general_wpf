using ColorVision.Common.MVVM;
using ColorVision.Engine.Properties;
using ColorVision.Engine.Utilities;
using Newtonsoft.Json;
using System;
using System.ComponentModel;

namespace ColorVision.Engine.Services.PhyCameras.Configs;

public sealed class CameraParameterRange : ViewModelBase
{
    private float _minimum;
    private float _maximum;
    private float _default;

    public float Minimum { get => _minimum; set => SetProperty(ref _minimum, value); }
    public float Maximum { get => _maximum; set => SetProperty(ref _maximum, value); }
    public float Default { get => _default; set => SetProperty(ref _default, value); }

    internal bool IsValid(float minimumAllowed) => HasValidBounds(minimumAllowed)
        && float.IsFinite(Default) && Default >= Minimum && Default <= Maximum;

    internal CameraParameterRange Resolve(float minimumAllowed, CameraParameterRange fallback)
    {
        if (IsValid(minimumAllowed)) return this;

        var bounds = HasValidBounds(minimumAllowed) ? this : fallback;
        float defaultValue = float.IsFinite(Default) ? Default : fallback.Default;
        return new CameraParameterRange
        {
            Minimum = bounds.Minimum,
            Maximum = bounds.Maximum,
            Default = Math.Clamp(defaultValue, bounds.Minimum, bounds.Maximum)
        };
    }

    private bool HasValidBounds(float minimumAllowed) => float.IsFinite(Minimum) && float.IsFinite(Maximum)
        && Minimum >= minimumAllowed && Maximum >= Minimum;
}

[LocalizedDisplayName(nameof(Resources.SectionParamLimits))]
public sealed class CameraParameterLimit : ViewModelBase
{
    private CameraParameterRange _gain = CreateDefaultGain();
    private CameraParameterRange _exposure = CreateDefaultExposure();

    [JsonIgnore, LocalizedCategory(nameof(Resources.SectionParamLimits)), LocalizedDisplayName(nameof(Resources.Gain))]
    [PropertyEditorType(typeof(CameraParameterRangeEditor))]
    public CameraParameterRange Gain { get => _gain; set => SetProperty(ref _gain, value); }

    [JsonIgnore, LocalizedCategory(nameof(Resources.SectionParamLimits)), LocalizedDisplayName(nameof(Resources.ExpTime))]
    [PropertyEditorType(typeof(CameraParameterRangeEditor))]
    public CameraParameterRange Exposure { get => _exposure; set => SetProperty(ref _exposure, value); }

    // Keep the persisted flat keys for existing resources and external camera service readers.
    [Browsable(false)]
    public float GainMin { get => Gain.Minimum; set { Gain.Minimum = value; OnPropertyChanged(); } }

    [Browsable(false)]
    public float GainMax { get => Gain.Maximum; set { Gain.Maximum = value; OnPropertyChanged(); } }

    [Browsable(false)]
    public float GainDefault { get => Gain.Default; set { Gain.Default = value; OnPropertyChanged(); } }

    [Browsable(false)]
    public float ExpMin { get => Exposure.Minimum; set { Exposure.Minimum = value; OnPropertyChanged(); } }

    [Browsable(false)]
    public float ExpMax { get => Exposure.Maximum; set { Exposure.Maximum = value; OnPropertyChanged(); } }

    [Browsable(false)]
    public float ExpDefalut { get => Exposure.Default; set { Exposure.Default = value; OnPropertyChanged(); } }

    public bool TryValidate(out string message)
    {
        if (!Gain.IsValid(0))
        {
            message = EngineLocalization.Get("CameraParameter_GainRangeError");
            return false;
        }

        if (!Exposure.IsValid(float.Epsilon))
        {
            message = EngineLocalization.Get("CameraParameter_ExposureRangeError");
            return false;
        }

        message = string.Empty;
        return true;
    }

    internal CameraParameterRange GetEffectiveGain() => Gain.Resolve(0, CreateDefaultGain());

    internal CameraParameterRange GetEffectiveExposure() => Exposure.Resolve(float.Epsilon, CreateDefaultExposure());

    internal static CameraParameterRange CreateDefaultGain() => new() { Minimum = 0, Maximum = 100, Default = 10 };

    private static CameraParameterRange CreateDefaultExposure() => new() { Minimum = 1, Maximum = 60000, Default = 100 };
}
