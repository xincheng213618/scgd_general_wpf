using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.CfwPort.Local;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace ColorVision.Engine.Services.Devices.Spectrum.Local;

/// <summary>Configuration and actuator identities selected before a local spectrum command runs.</summary>
internal sealed class LocalSpectrumOpticalScope
{
    private readonly bool includesNd;
    private readonly bool includesShutter;
    private readonly Func<bool> ownsDevice;
    private readonly Func<bool> ownsNd;
    private readonly Func<bool> ownsShutter;
    private readonly IReadOnlyList<DeviceCfwPort> directNdPeers;

    internal ConfigSpectrum Configuration { get; }
    internal DeviceConfigurationTarget ConfigurationTarget { get; }
    internal LocalSpectrumWheelBinding? Nd { get; }
    internal LocalSpectrumWheelBinding? Shutter { get; }
    internal DeviceCfwPort? NdDevice => Nd?.Device;
    internal LocalCfwPortConnection? DirectNdConnection { get; }
    internal bool SharesNdShutter => Nd != null && ReferenceEquals(Nd, Shutter);
    internal LocalSpectrumDualWheel? DualWheel { get; }
    internal bool IsDeviceCurrent => ownsDevice();
    internal bool IsNdCurrent => ownsNd() && (Nd?.IsCurrent ?? true);
    internal bool IsShutterCurrent => ownsShutter() && (Shutter?.IsCurrent ?? true);
    internal bool IsCurrent => (!includesNd || IsNdCurrent) && (!includesShutter || IsShutterCurrent);

    private LocalSpectrumOpticalScope(DeviceSpectrum owner, ConfigSpectrum config, bool includeNd, bool includeShutter)
    {
        Configuration = config;
        ConfigurationTarget = owner.CaptureConfigurationTarget();
        includesNd = includeNd;
        includesShutter = includeShutter && config.IsShutterEnable;
        ConfigSpectrum live = owner.Config;
        var resource = owner.SysResourceModel;
        int resourceId = resource.Id;
        bool temporary = resourceId is 0 or -1;
        int? parentId = resource.Pid;
        var endpoint = owner.ResultDatabaseEndpoint;
        SysResourceDao? CurrentLocalDao() => temporary ? owner.LocalConfigurationResourceDao ?? SysResourceDao.Instance : LocalDao(owner);
        SysResourceDao? localDao = CurrentLocalDao();
        ServiceManager? manager = ServiceManager.Current;
        DeviceService[] members = (includesNd || includesShutter) && manager != null ? manager.DeviceServices.ToArray() : [];
        bool managed = manager?.DeviceServices.Contains(owner) == true;
        ownsDevice = () => owner.IsConfigurationTargetCurrent(ConfigurationTarget) && ReferenceEquals(owner.Config, live)
            && parentId == owner.SysResourceModel.Pid && (resourceId <= 0 || ReferenceEquals(owner.ResultDatabaseEndpoint, endpoint))
            && ((temporary && Nd == null && Shutter == null) || ReferenceEquals(CurrentLocalDao(), localDao))
            && string.Equals(live.Code, config.Code, StringComparison.Ordinal)
            && string.Equals(live.SN, config.SN, StringComparison.OrdinalIgnoreCase)
            && live.SpectrometerType == config.SpectrometerType && live.ComPort == config.ComPort && live.BaudRate == config.BaudRate
            && (!managed || (ReferenceEquals(ServiceManager.Current, manager) && manager!.DeviceServices.Contains(owner)));

        NDConfig ndConfig = config.NDConfig;
        string? ndCode = ndConfig.NDBindDeviceCode;
        bool ndAvailable = ndConfig.HasConfiguredWheel;
        bool ndBound = ndConfig.IsBingNDDevice;
        int ndDarkPort = ndConfig.DarkNDPort;
        LocalCfwPortConnection? directConnection = includesNd && ndAvailable && !ndBound ? LocalSpectrumNd.GetDirectConnection(ndConfig) : null;
        ownsNd = () => IsDeviceCurrent && live.NDConfig.HasConfiguredWheel == ndAvailable && live.NDConfig.IsBingNDDevice == ndBound
            && string.Equals(live.NDConfig.NDBindDeviceCode, ndCode, StringComparison.Ordinal)
            && (!ndAvailable || (live.NDConfig.DarkNDPort == ndDarkPort
                && (directConnection == null || (live.NDConfig.LocalNDPortCount == directConnection.Ports
                    && LocalSpectrumNd.GetDirectConnection(live.NDConfig) == directConnection))));

        ShutterConfig shutterConfig = config.ShutterCfg;
        var shutterSettings = ReadShutterSettings(shutterConfig);
        bool reverseLocalShutter = shutterConfig.ReverseLocalShutter;
        ownsShutter = () => IsDeviceCurrent && live.IsShutterEnable && ReadShutterSettings(live.ShutterCfg) == shutterSettings
            && (shutterConfig.UseFilterWheel || owner.DisplayConfig.ReverseLocalShutter == reverseLocalShutter);

        DeviceCfwPort[] wheels = members.OfType<DeviceCfwPort>().ToArray();
        bool SameHierarchy(DeviceCfwPort wheel) => resourceId > 0
            ? wheel.SysResourceModel.Id > 0 && endpoint != null && ReferenceEquals(wheel.ResultDatabaseEndpoint, endpoint)
            : localDao != null && ReferenceEquals(LocalDao(wheel), localDao);
        if (includesNd && ndBound && ndAvailable)
            Nd = new LocalSpectrumWheelBinding(FindWheel(wheels.Where(SameHierarchy), ndCode), manager!, openLocallyWhenIdle: true);
        if (includesShutter && shutterConfig.UseFilterWheel)
        {
            var wheel = FindWheel(wheels.Where(SameHierarchy), shutterConfig.FilterWheelDeviceCode);
            Shutter = ReferenceEquals(NdDevice, wheel) ? Nd : new LocalSpectrumWheelBinding(wheel, manager!, openLocallyWhenIdle: false);
            if (SharesNdShutter && Shutter is { UsesLocal: true } && wheel.DisplayConfig.WheelCount == 2)
                DualWheel = new LocalSpectrumDualWheel(Shutter, config);
        }
        if (directConnection != null)
        {
            DirectNdConnection = directConnection;
            directNdPeers = wheels.Where(wheel => UsesPort(wheel, directConnection.PortName)).ToArray();
        }
        else directNdPeers = [];
        if (Nd != null) RequireNdCurrent();
        if (Shutter != null) RequireShutterCurrent();
    }

    internal static LocalSpectrumOpticalScope Capture(DeviceSpectrum owner, ConfigSpectrum config, bool includeNd = true, bool includeShutter = true)
        => new(owner, config, includeNd, includeShutter);

    internal void EnsureCurrent()
    {
        if (!IsCurrent) throw new InvalidOperationException("光谱仪或绑定滤色轮已更改，请重新选择设备后重试。");
    }

    internal void RequireNdCurrent()
    {
        if (!IsNdCurrent) throw new InvalidOperationException("光谱仪或绑定的 ND 滤色轮已更改，请重新选择设备后重试。");
    }

    internal void RequireShutterCurrent()
    {
        if (!IsShutterCurrent) throw new InvalidOperationException("光谱仪或校零滤色轮已更改，请重新选择设备后重试。");
    }

    internal void EnsureDirectNdAvailable()
    {
        RequireNdCurrent();
        if (DirectNdConnection is { } connection)
        {
            // Check claims under the CFW backend lock used by the caller before opening the direct session.
            var currentPeers = ServiceManager.Current?.DeviceServices.OfType<DeviceCfwPort>() ?? [];
            foreach (DeviceCfwPort wheel in directNdPeers.Concat(currentPeers).Distinct())
                if (UsesPort(wheel, connection.PortName)) wheel.CfwBackend.EnsureAvailable(true);
        }
    }

    internal static DeviceCfwPort FindWheel(IEnumerable<DeviceCfwPort> wheels, string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new InvalidOperationException("请选择绑定的滤色轮设备。");
        DeviceCfwPort[] matches = wheels.Where(wheel => string.Equals(wheel.Code, code, StringComparison.Ordinal)).Take(2).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException(matches.Length == 0
                ? $"当前设备配置中找不到绑定的滤色轮 {code}。"
                : $"当前设备配置中有多个滤色轮使用编码 {code}，请使用唯一的设备编码。");
        return matches[0];
    }

    internal static SysResourceDao? LocalDao(DeviceService device) => SysResourceDao.IsLocalId(device.SysResourceModel.Id)
        ? device.LocalConfigurationResourceDao ?? SysResourceDao.Instance : null;

    internal static bool UsesPort(DeviceCfwPort wheel, string port) => string.Equals(
        wheel.LocalSession.Endpoint ?? wheel.CfwBackend.Endpoint ?? LocalCfwPortConnection.From(wheel.Config).PortName,
        port, StringComparison.OrdinalIgnoreCase);

    private static (bool, string, int, int, string, int, int) ReadShutterSettings(ShutterConfig config)
        => (config.UseFilterWheel, config.FilterWheelDeviceCode, config.MeasurementPort, config.DarkPort,
            config.Addr, config.BaudRate, config.DelayTime);
}

// NOW reports the last addressed wheel. The shutter's two holes identify the light path;
// only confirmations from the other wheel on this open connection identify the ND calibration.
internal sealed class LocalSpectrumDualWheel
{
    private readonly LocalSpectrumWheelBinding binding;
    private readonly int ndStart, ndEnd;
    internal int MeasurementPort { get; }

    internal LocalSpectrumDualWheel(LocalSpectrumWheelBinding binding, ConfigSpectrum config)
    {
        this.binding = binding;
        int total = binding.Connection.Ports;
        int split = binding.Device.DisplayConfig.SecondWheelStart;
        MeasurementPort = config.ShutterCfg.MeasurementPort;
        int dark = config.NDConfig.DarkNDPort >= 0 ? config.NDConfig.DarkNDPort : config.ShutterCfg.DarkPort;
        bool Valid(int port) => port >= 0 && port < total && binding.Holes.Count(hole => hole.Index == port) == 1;
        if (split <= 0 || split >= total || !Valid(MeasurementPort) || !Valid(dark) || MeasurementPort == dark
            || (MeasurementPort < split) != (dark < split))
            throw new InvalidOperationException("双轮光谱测量位和校零位必须是同一光路轮上的两个不同孔位，请检查孔位映射和第二轮起始孔位。");
        (ndStart, ndEnd) = MeasurementPort < split ? (split, total) : (0, split);
    }

    internal bool IsNdPort(int port) => port >= ndStart && port < ndEnd;

    internal int? ConfirmedNdPort(int observed) => IsNdPort(observed) ? observed
        : binding.Device.LocalSession.LastConfirmedInRange(ndStart, ndEnd);

    // The selection is only a destination. Never treat it as a readback or default to the first group.
    internal int InitialNdTarget(ConfigSpectrum config, int[]? autoPorts)
    {
        int target;
        if (autoPorts != null && config.NDConfig.EnableResetND)
            target = autoPorts[0];
        else
        {
            var groups = config.CalibrationGroups.Where(group =>
                string.Equals(group.GroupName, config.ActiveCalibrationGroupName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (string.IsNullOrWhiteSpace(config.ActiveCalibrationGroupName) || groups.Length != 1)
                throw new InvalidOperationException("本次连接尚未确认 ND 轮档位，请选择唯一的光谱标定分组或手动切换 ND 档位。");
            target = groups[0].NDHoleIndex;
        }
        if (!IsNdPort(target) || binding.Holes.Count(hole => hole.Index == target) != 1)
            throw new InvalidOperationException("无法确定初始 ND 档位，请检查光谱标定分组关联的 ND 孔位和双轮映射，或手动切换 ND 档位。");
        if (autoPorts != null && !autoPorts.Contains(target))
            throw new InvalidOperationException($"初始 ND 孔位 {target} 未配置倍率。");
        return target;
    }
}

internal sealed class LocalSpectrumWheelBinding
{
    private readonly Func<bool> ownsWheel;
    private readonly bool openLocallyWhenIdle;
    internal DeviceCfwPort Device { get; }
    internal MQTTCfwPort Service { get; }
    internal LocalCfwPortConnection Connection { get; }
    internal bool UsesLocal { get; }
    internal MQTTCfwPort.CalibrationRoute? RemoteRoute { get; }
    internal IReadOnlyList<(int Index, string Name)> Holes { get; }
    internal bool IsCurrent => ownsWheel()
        && (openLocallyWhenIdle
            ? UsesLocal || Device.CfwBackend.HasOpenServiceConnection(Connection.PortName)
            : Device.CfwBackend.OpensLocally == UsesLocal)
        && (RemoteRoute is not { } route || Service.IsCalibrationRouteUsable(route));

    internal LocalSpectrumWheelBinding(DeviceCfwPort device, ServiceManager manager, bool openLocallyWhenIdle)
    {
        Device = device;
        this.openLocallyWhenIdle = openLocallyWhenIdle;
        Service = device.DService;
        DeviceConfigurationTarget target = device.CaptureConfigurationTarget();
        var config = device.Config;
        var localDao = LocalSpectrumOpticalScope.LocalDao(device);
        string serial = config.SN;
        string sendTopic = Service.SendTopic;
        string subscribeTopic = Service.SubscribeTopic;
        int? parentId = device.SysResourceModel.Pid;
        Connection = device.LocalConnection;
        var layout = (device.DisplayConfig.WheelCount, device.DisplayConfig.SecondWheelStart);
        UsesLocal = openLocallyWhenIdle
            ? !device.CfwBackend.HasOpenServiceConnection(Connection.PortName)
            : device.CfwBackend.OpensLocally;
        ownsWheel = () => !Service.IsDisposed && ReferenceEquals(device.DService, Service) && target.IsCurrent(device)
            && ReferenceEquals(LocalSpectrumOpticalScope.LocalDao(device), localDao)
            && parentId == device.SysResourceModel.Pid && ReferenceEquals(device.Config, config)
            && device.LocalConnection == Connection && string.Equals(config.SN, serial, StringComparison.OrdinalIgnoreCase)
            && (device.DisplayConfig.WheelCount, device.DisplayConfig.SecondWheelStart) == layout
            && string.Equals(Service.SendTopic, sendTopic, StringComparison.Ordinal)
            && string.Equals(Service.SubscribeTopic, subscribeTopic, StringComparison.Ordinal)
            && ReferenceEquals(ServiceManager.Current, manager) && manager.DeviceServices.Contains(device);
        Holes = device.FilterWheelConfig.HoleMapping.Select(hole => (hole.HoleIndex, hole.HoleName)).ToArray();
        if (!UsesLocal) RemoteRoute = Service.CaptureCalibrationRoute();
    }

    internal int? ExecuteLocal(string command, int? port, bool autoConnect)
    {
        if (Service.IsDisposed || !ReferenceEquals(Device.DService, Service)
            || (!autoConnect && !string.Equals(Device.LocalSession.Endpoint, Connection.PortName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("原滤色轮本地连接已不可用。");
        return Service.ExecuteLocalAsync(command, Connection, port, CancellationToken.None, autoConnect).GetAwaiter().GetResult();
    }
}
