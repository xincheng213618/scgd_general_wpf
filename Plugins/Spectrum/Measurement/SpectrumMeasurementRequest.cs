using cvColorVision;
using Newtonsoft.Json;
using Spectrum.Configs;

namespace Spectrum;

internal sealed record EqeInput(bool Enabled, float Voltage, float CurrentMA);

internal readonly struct AutoIntegrationSettings(IntTimeConfig config)
{
    public int IntLimitTime { get; } = config.IntLimitTime;
    public float AutoIntTimeB { get; } = config.AutoIntTimeB;
    public bool IsOldVersion { get; } = config.IsOldVersion;
    public double MaxPercent { get; } = config.MaxPercent;
    public int Max { get; } = config.Max;
}

/// <summary>One admitted measurement. Public properties retain the stored InputParametersJson names.</summary>
internal sealed class SpectrumMeasurementRequest(SpectrometerManager device, EqeInput? electrical = null)
{
    public Guid ConnectionId { get; } = device.Session.Id;
    public string SerialNumber { get; } = device.SerialNumber;
    public string HardwareModel { get; } = device.HardwareModel;
    public float RequestedIntTime { get; } = device.IntTime;
    public int Average { get; } = device.Average;
    public int FilterBW { get; } = device.GetDataConfig.FilterBW;
    public SpectrumSmoothingMethod SmoothingMethod { get; } = device.GetDataConfig.SmoothingMethod;
    public bool EnableAutodark { get; } = device.EnableAutodark;
    public AutoDarkControlMode ControlMode { get; } = device.AutodarkParam.ControlMode;
    public bool? ReverseShutter { get; } = device.EnableAutodark && device.AutodarkParam.ControlMode == AutoDarkControlMode.Shutter
        && device.ShutterController.IsConnected ? device.ShutterController.Config.ReverseShutter : null;
    public int FilterWheelDarkPosition { get; } = device.AutodarkParam.FilterWheelDarkPosition;
    public bool EnableAdaptiveAutoDark { get; } = device.EnableAdaptiveAutoDark;
    public bool EnableAutoIntegration { get; } = device.EnableAutoIntegration;
    public AutoIntegrationSettings AutoIntegration { get; } = new(device.IntTimeConfig);
    public bool IsSyncFrequencyEnabled { get; } = device.GetDataConfig.IsSyncFrequencyEnabled;
    public double Syncfreq { get; } = device.GetDataConfig.Syncfreq;
    public int SyncfreqFactor { get; } = device.GetDataConfig.SyncfreqFactor;
    public float SetWL1 { get; } = device.GetDataConfig.SetWL1;
    public float SetWL2 { get; } = device.GetDataConfig.SetWL2;

    internal SpectrumCalibrationSnapshot? Calibration { get; } = device.Calibration.Loaded;
    public string? CalibrationGroup => Calibration?.GroupName;
    public string? WavelengthFile => Calibration?.WavelengthPath;
    public string? WavelengthSha256 => Calibration?.WavelengthSha256;
    public string? MagnitudeFile => Calibration?.MagnitudePath;
    public string? MagnitudeSha256 => Calibration?.MagnitudeSha256;

    internal EqeInput Electrical { get; } = electrical ?? new(false, 0, 0);
    public bool EqeEnabled => Electrical.Enabled;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public SmuMeasurementPoint? Smu { get; } = electrical?.Enabled == true ? device.SmuController.GetMeasurementPoint() : null;
    public bool UseSmu => Smu != null;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public float? EqeVoltage => EqeEnabled ? Electrical.Voltage : null;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public float? EqeCurrentMA => EqeEnabled ? Electrical.CurrentMA : null;

    internal (float? Voltage, float? CurrentMA, string Source) ResolveElectrical(SmuMeasurementSnapshot? reading)
    {
        if (!EqeEnabled) return (null, null, "None");
        if (UseSmu && reading is { } actual) return (actual.Voltage, actual.CurrentMA, "Smu");
        return (EqeVoltage, EqeCurrentMA, UseSmu ? "ManualFallback" : "Manual");
    }
}
