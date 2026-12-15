using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.CfwPort.Local;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using System;
using System.Linq;

namespace ColorVision.Engine.Services.Devices.Spectrum.Local;

internal interface ILocalSpectrumNdOperation : IDisposable
{
    int GetPort();
    int SetPort(int port);
    int RestorePort(int port) => SetPort(port);
}

// ND belongs to the spectrum connection. A bound wheel can lend its existing service or local session;
// an unbound wheel is owned here and closed with the spectrum session.
internal sealed class LocalSpectrumNd(Func<NDConfig, ILocalSpectrumNdOperation>? acquire = null, LocalCfwPortSession? directSession = null)
{
    internal const string WheelNotConfigured = "请先绑定 ND 滤光轮，或配置直连 ND。";
    private readonly LocalCfwPortSession direct = directSession ?? new();

    internal ILocalSpectrumNdOperation Acquire(NDConfig config, LocalSpectrumOpticalScope? scope = null)
    {
        if (!config.HasConfiguredWheel) throw new InvalidOperationException(WheelNotConfigured);
        if (acquire != null) return acquire(config);
        scope?.RequireNdCurrent();
        if (config.IsBingNDDevice)
        {
            if (scope is not { Nd: { } binding })
                throw new InvalidOperationException($"未捕获绑定的 ND 滤光轮 {config.NDBindDeviceCode}，请重新选择设备。");
            return new BoundOperation(binding, scope);
        }
        var connection = scope?.DirectNdConnection ?? GetDirectConnection(config);
        lock (CfwPortBackendState.Sync)
        {
            scope?.EnsureDirectNdAvailable();
            direct.ExecuteAsync("Open", connection).GetAwaiter().GetResult();
        }
        return new DirectOperation(direct, connection, scope);
    }

    internal static LocalCfwPortConnection GetDirectConnection(NDConfig config)
        => LocalCfwPortConnection.From(new ConfigCfwPort { SzComName = config.SzComName, BaudRate = config.BaudRate, Ports = GetDirectPortCount(config) });

    internal static int GetDirectPortCount(NDConfig config) => config.LocalNDPortCount is int ports && ports is 6 or 12
        ? ports
        : throw new InvalidOperationException("请绑定 ND 滤光轮，或为直连滤光轮配置 6 或 12 个孔位。");

    internal void Disconnect() => direct.ExecuteAsync("Close", LocalCfwPortConnection.From(new ConfigCfwPort())).GetAwaiter().GetResult();

    private sealed class BoundOperation : ILocalSpectrumNdOperation
    {
        private readonly LocalSpectrumWheelBinding binding;
        private readonly LocalSpectrumOpticalScope scope;
        private readonly IDisposable reservation;
        internal BoundOperation(LocalSpectrumWheelBinding binding, LocalSpectrumOpticalScope scope)
        {
            this.binding = binding;
            this.scope = scope;
            reservation = binding.Service.ReserveForCalibration();
        }
        private int Execute(string operation, int? port, bool restore = false)
        {
            if (!restore) scope.RequireNdCurrent();
            bool OwnsConnection() => restore ? binding.IsCurrent : scope.IsNdCurrent;
            int position = binding.UsesLocal
                ? binding.ExecuteLocal(operation, port, autoConnect: !restore) ?? throw new InvalidOperationException("ND 未返回确认孔位。")
                : ExecuteRemote(port, OwnsConnection);
            if (binding.Device.DisplayConfig.UsesTwoWheels(binding.Connection.Ports)) binding.Device.ObserveSpectrumPosition(position, OwnsConnection);
            return position;
        }

        private int ExecuteRemote(int? port, Func<bool> ownsConnection)
        {
            if (port is int target && (target < 0 || target >= binding.Connection.Ports))
                throw new ArgumentOutOfRangeException(nameof(port), "滤色轮孔位超出配置范围。");
            var route = binding.RemoteRoute!;
            if (port.HasValue)
                LocalSpectrumFilterWheel.WaitForReply(binding.Service.SendCalibrationCommand(route, "SetPort", port, ownsConnection), "设置 ND 滤色轮孔位");

            var read = binding.Service.SendCalibrationCommand(route, "GetPort", ownsConnection: ownsConnection);
            LocalSpectrumFilterWheel.WaitForReply(read, "读取 ND 滤色轮孔位");
            if (!ownsConnection()) throw new InvalidOperationException("绑定的 ND 滤色轮服务连接已更改或关闭。");
            if (MQTTCfwPort.ReadPortReply(read, null) is not int actual || actual >= binding.Connection.Ports)
                throw new InvalidOperationException("ND 未返回有效的确认孔位。");
            if (port.HasValue && actual != port.Value)
                throw new InvalidOperationException($"ND 滤色轮未确认到达孔位 {port.Value}，实际孔位 {actual}。");
            return actual;
        }
        public int GetPort() => Execute("GetPort", null);
        public int SetPort(int port) => Execute("SetPort", port);
        public int RestorePort(int port) => Execute("SetPort", port, restore: true);
        public void Dispose() => reservation.Dispose();
    }

    private sealed class DirectOperation(LocalCfwPortSession session, LocalCfwPortConnection config, LocalSpectrumOpticalScope? scope) : ILocalSpectrumNdOperation
    {
        private int Execute(string operation, int? port, bool restore = false)
        {
            if (!restore) scope?.RequireNdCurrent();
            return session.ExecuteAsync(operation, config, port, autoConnect: false).GetAwaiter().GetResult()
                ?? throw new InvalidOperationException("ND 未返回确认孔位。");
        }
        public int GetPort() => Execute("GetPort", null);
        public int SetPort(int port) => Execute("SetPort", port);
        public int RestorePort(int port) => Execute("SetPort", port, restore: true);
        public void Dispose() { }
    }

    internal sealed record Calibration(int Port, string WavelengthFile, string MagnitudeFile, string? GroupName)
    {
        internal int WavelengthCount { get; init; }
    }

    internal static Calibration? ResolveCalibration(ConfigSpectrum config, int port, bool allowUnassociated = false)
    {
        if (port < 0) throw new InvalidOperationException("ND 返回了无效孔位。");
        var groups = config.CalibrationGroups.Where(group => group.NDHoleIndex == port).Take(2).ToArray();
        if (groups.Length > 1) throw new InvalidOperationException($"ND 孔位 {port} 关联了多个标定分组，请检查配置。");
        var group = groups.SingleOrDefault();
        if (group == null)
        {
            if (allowUnassociated) return null;
            throw new InvalidOperationException($"请为 ND 孔位 {port} 关联标定分组。");
        }
        string wave = LocalSpectrumSession.ResolvePath(group.WavelengthFile);
        string magnitude = LocalSpectrumSession.ResolvePath(group.MaguideFile);
        string? error = DeviceSpectrum.ValidateMeasurementCalibrationFiles(wave, magnitude, out int count);
        if (error != null) throw new InvalidOperationException(error);
        return new(port, wave, magnitude, group.GroupName) { WavelengthCount = count };
    }
}
