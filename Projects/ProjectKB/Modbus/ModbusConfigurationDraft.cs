using System.Collections.ObjectModel;

namespace ProjectKB.Modbus;

internal sealed class ModbusConfigurationDraft
{
    internal ModbusConfigurationDraft(ModbusSetting settings)
    {
        Profiles = new ObservableCollection<ModbusConfig> { Copy(settings.ModbusConfig) };
        foreach (ModbusConfig profile in settings.ModbusConfigs)
            Profiles.Add(Copy(profile));
    }

    internal ObservableCollection<ModbusConfig> Profiles { get; }

    internal ModbusTarget Apply(ModbusSetting settings, ModbusConfig selected)
    {
        var active = Copy(selected);
        if (string.IsNullOrEmpty(active.Name))
            active.Name = $"{active.Host}_{active.Port}";

        settings.ModbusConfig = active;
        settings.ModbusConfigs = new ObservableCollection<ModbusConfig>(Profiles
            .Where(profile => !ReferenceEquals(profile, selected)).Select(Copy));
        return ModbusTarget.Capture(active);
    }

    internal static ModbusConfig Copy(ModbusConfig config) => new()
    {
        Name = config.Name,
        Host = config.Host,
        Port = config.Port,
        RegisterAddress = config.RegisterAddress,
        UserName = config.UserName,
        UserPwd = config.UserPwd,
    };
}
