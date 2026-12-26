using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.PG;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.SMU.Configs;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;

namespace ColorVision.Engine.Services;

internal sealed class DeviceCreationDraft
{
    private static readonly JsonSerializerSettings CopySettings = new() { ObjectCreationHandling = ObjectCreationHandling.Replace };
    private readonly JObject original;

    internal DeviceCreationDraft(IDeviceServiceFactory factory)
    {
        Factory = factory;
        Config = factory.CreateConfig(new DeviceServiceCreateContext(string.Empty, string.Empty));
        if (Config is ConfigSMU) SmuDisplay = new DisplaySMUConfig();
        original = JObject.FromObject(Config);
    }

    internal IDeviceServiceFactory Factory { get; }
    internal DeviceServiceConfig Config { get; }
    internal DisplaySMUConfig? SmuDisplay { get; }

    internal void InitializeCameraLicense(string serial)
    {
        if (!string.IsNullOrWhiteSpace(Config.SN)) return;
        Config.SN = serial;
        original[nameof(DeviceServiceConfig.SN)] = serial;
    }

    internal JObject CaptureChanges()
    {
        var changes = JObject.FromObject(Config);
        changes.Remove(nameof(BaseConfig.Name));
        changes.Remove(nameof(BaseConfig.Code));
        foreach (var entry in original)
            if (JToken.DeepEquals(entry.Value, changes[entry.Key])) changes.Remove(entry.Key);
        // A manually chosen value can equal the original driver's default but differ from the new driver's.
        if (Config is ConfigSMU { SupportsNplc: true } smu && changes.ContainsKey(nameof(ConfigSMU.DevType)))
            changes[nameof(ConfigSMU.Nplc)] = smu.Nplc;
        return changes;
    }

    internal static void Apply(DeviceServiceConfig config, JObject changes)
    {
        JsonConvert.PopulateObject(changes.ToString(Formatting.None), config, CopySettings);

        // The wizard allows an unconnected device. Validate connections once an endpoint is supplied or auto-connect is enabled.
        string error;
        switch (config)
        {
            case ConfigPG pg when !string.IsNullOrWhiteSpace(pg.Addr) || pg.Port != 0 || pg.IsAutoOpen:
                if (!new PGConfigurationDraft(pg).TryApply(pg, out error))
                    throw new DeviceCreationValidationException(error);
                break;
            case ConfigSMU smu:
                if (changes.ContainsKey(nameof(ConfigSMU.Nplc)))
                {
                    try { ConfigSMU.ValidateNplc(smu.DevType, smu.Nplc); }
                    catch (ArgumentException exception) { throw new DeviceCreationValidationException(exception.Message); }
                }
                if (smu.IsAutoStart && string.Equals(smu.DevName, smu.Code, StringComparison.Ordinal))
                    throw new DeviceCreationValidationException(EngineLocalization.Get("请填写源表连接地址。"));
                if (changes.ContainsKey(nameof(DeviceServiceConfig.Id)) || smu.IsAutoStart)
                {
                    var display = new DisplaySMUConfig();
                    if (!new SmuConfigurationDraft(smu, display).TryApply(smu, display, out error))
                        throw new DeviceCreationValidationException(error);
                }
                break;
            case ConfigSpectrum spectrum when changes.ContainsKey(nameof(ConfigSpectrum.ComPort)) || changes.ContainsKey(nameof(ConfigSpectrum.BaudRate)):
                var spectrumDraft = new SpectrumConfigurationDraft(spectrum);
                if (!spectrumDraft.Prepare(out error))
                    throw new DeviceCreationValidationException(error);
                spectrum.ComPort = spectrumDraft.Config.ComPort;
                break;
        }
    }
}

internal sealed class DeviceCreationValidationException(string message) : InvalidOperationException(message);
