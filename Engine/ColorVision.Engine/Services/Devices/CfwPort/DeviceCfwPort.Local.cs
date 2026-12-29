using ColorVision.Engine.Messages;
using ColorVision.Engine.Services.Devices.CfwPort.Local;
using Newtonsoft.Json.Linq;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace ColorVision.Engine.Services.Devices.CfwPort;

// Local serial commands have no MQTT timer. Calibration owns the port until the command completes.
internal sealed class LocalCfwPortRecord(bool completeWithoutDispatcher) : MsgRecord(completeWithoutDispatcher)
{
    internal LocalCfwPortOpenException? OpenFailure { get; set; }
}

// The SDK can invoke callbacks on a different thread. Never wait for another callback or
// release the physical port while the final callback is still reading its confirmation.
internal sealed class LocalCameraWheelLease(Func<int?, int> execute, Action release) : IDisposable
{
    private const int Ready = 0, Running = 1, Disposed = 2;
    private int state;

    internal int Execute(int? target)
    {
        int previous = Interlocked.CompareExchange(ref state, Running, Ready);
        ObjectDisposedException.ThrowIf(previous == Disposed, this);
        if (previous != Ready) throw new InvalidOperationException("相机滤色轮正在执行其他命令。");
        try { return execute(target); }
        finally
        {
            if (Interlocked.CompareExchange(ref state, Ready, Running) == Disposed) release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref state, Disposed) == Ready) release();
    }
}

public partial class DeviceCfwPort : ILocalAutoConnect
{
    internal LocalCfwPortSession LocalSession { get; }
    internal LocalCfwPortConnection LocalConnection => LocalCfwPortConnection.From(Config);
    internal CfwPortBackendState CfwBackend { get; private set; } = null!;
    private volatile bool localDisposed;

    MsgRecord? ILocalAutoConnect.TryConnectAtStartup()
    {
        if (localDisposed || !DisplayConfig.UseLocalCfwPort || !DisplayConfig.LocalAutoConnect) return null;
        var service = DService;
        return ReferenceEquals(service.Device, this) ? service.TryOpenLocal(atStartup: true) : null;
    }

    internal LocalCameraWheelLease ReserveLocalCameraCapture(Action? ensureBinding = null)
    {
        ObjectDisposedException.ThrowIf(localDisposed, this);
        var service = DService;
        var reservation = service.ReserveForCalibration(allowThreadCommands: false);
        try
        {
            var connection = LocalConnection;
            void EnsureDirectControl()
            {
                ensureBinding?.Invoke();
                if (localDisposed || service.IsDisposed || !ReferenceEquals(service, DService) || LocalConnection != connection)
                    throw new InvalidOperationException("本地滤色轮或连接配置已更改，请重新连接相机。");
                if (!DisplayConfig.UseLocalCfwPort)
                    throw new InvalidOperationException("相机直接控制滤色轮时，请在滤色轮配置中开启“使用本地滤色轮”。");
            }

            if (!CfwBackend.LocalOwned)
            {
                EnsureDirectControl();
                // Keep the reservation, but never hold the shared backend lock during the serial probe.
                ExecuteLocalCfwAsync("Open", connection, null, false, CancellationToken.None).GetAwaiter().GetResult();
            }
            lock (CfwPortBackendState.Sync)
            {
                CfwBackend.EnsureAvailable(true);
                EnsureDirectControl();
                if (!CfwBackend.LocalOwned || CfwBackend.Status != DeviceStatusType.Opened)
                    throw new InvalidOperationException("本地滤色轮尚未就绪，请稍后重试。");
                return LocalSession.ReserveCameraCapture(connection, reservation);
            }
        }
        catch { reservation.Dispose(); throw; }
    }

    internal Func<bool> CapturePortCommandOwnership(MQTTCfwPort service)
    {
        var target = CaptureConfigurationTarget();
        var config = Config;
        var connection = LocalConnection;
        var endpoint = ResultDatabaseEndpoint;
        string? serialNumber = config.SN;
        string sendTopic = service.SendTopic;
        string subscribeTopic = service.SubscribeTopic;
        var manager = ServiceManager.Current;
        bool managed = manager?.DeviceServices.Any(device => ReferenceEquals(device, this)) == true;
        return () => !localDisposed && !service.IsDisposed && ReferenceEquals(DService, service) && target.IsCurrent(this)
            && ReferenceEquals(ResultDatabaseEndpoint, endpoint)
            && ReferenceEquals(Config, config) && LocalConnection == connection
            && string.Equals(config.SN, serialNumber, StringComparison.Ordinal)
            && string.Equals(service.SendTopic, sendTopic, StringComparison.Ordinal)
            && string.Equals(service.SubscribeTopic, subscribeTopic, StringComparison.Ordinal)
            && (!managed || (ReferenceEquals(ServiceManager.Current, manager)
                && manager!.DeviceServices.Any(device => ReferenceEquals(device, this))));
    }

    private void InitializeLocalCfwPort()
    {
        CfwBackend = new(DisplayConfig.UseLocalCfwPort);
        CfwBackend.Changed += RefreshLocalCfwStatus;
        LocalSession.StatusChanged += CfwBackend.SetLocalStatus;
        LocalSession.CameraPositionConfirmed += OnCameraPositionConfirmed;
        DisplayConfig.PropertyChanged += LocalCfwPreferenceChanged;
        LocalCfwPortFlowExecution.Register();
    }

    private void OnCameraPositionConfirmed(int port)
    {
        // A transient RGB position must not overwrite the operator's ND selection or save settings on every frame.
        void Update()
        {
            if (!localDisposed && CfwBackend.LocalOwned) RecordPosition(port);
        }
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess()) dispatcher.BeginInvoke(Update);
        else Update();
    }

    private void LocalCfwPreferenceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(DisplayCfwPortConfig.UseLocalCfwPort))
            CfwBackend.SetPreference(DisplayConfig.UseLocalCfwPort);
        if (args.PropertyName is nameof(DisplayCfwPortConfig.WheelCount) or nameof(DisplayCfwPortConfig.SecondWheelStart))
        {
            RecentPositions = default;
            if (ConfirmedPort is int port) RememberWheelPosition(port);
        }
    }

    private void RefreshLocalCfwStatus()
    {
        void Refresh()
        {
            if (localDisposed) return;
            DService?.RefreshBackendStatus();
        }
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess()) dispatcher.BeginInvoke(Refresh);
        else Refresh();
    }

    internal void EnsureOtherCfwBackends(bool local, LocalCfwPortConnection config)
    {
        if (!local) LocalCfwPortSession.EnsureNotLocallyOwned(config.PortName);
        foreach (var other in ServiceManager.Current?.DeviceServices.OfType<DeviceCfwPort>() ?? Enumerable.Empty<DeviceCfwPort>())
        {
            if (ReferenceEquals(other, this) || !string.Equals(other.LocalSession.Endpoint ?? other.CfwBackend.Endpoint ?? LocalCfwPortConnection.From(other.Config).PortName, config.PortName, StringComparison.OrdinalIgnoreCase)) continue;
            other.CfwBackend.EnsureAvailable(local);
            if (local && other.CfwBackend.LocalOwned) throw new InvalidOperationException("另一个本地滤色轮正在使用此串口。");
        }
    }

    internal async Task<int?> ExecuteLocalCfwAsync(string operation, LocalCfwPortConnection config, int? port, bool autoConnect, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(localDisposed, this);
        lock (CfwPortBackendState.Sync)
        {
            if (operation != "Close") EnsureOtherCfwBackends(true, config);
            CfwBackend.Begin(true, operation, config.PortName);
        }
        try { return await LocalSession.ExecuteAsync(operation, config, port, autoConnect, token).ConfigureAwait(false); }
        finally { CfwBackend.End(true); }
    }

    internal async Task<(string Reply, int? Port)> RunLocalDiagnosticAsync(string command)
    {
        ObjectDisposedException.ThrowIf(localDisposed, this);
        var service = DService;
        var config = LocalConnection;
        var ownsCommand = CapturePortCommandOwnership(service);
        using var reservation = service.ReserveForCalibration(allowThreadCommands: false);
        lock (CfwPortBackendState.Sync)
        {
            if (!CfwBackend.LocalOwned || CfwBackend.Status != DeviceStatusType.Opened || !ownsCommand())
                throw new InvalidOperationException("请先连接本地滤色轮。");
            EnsureOtherCfwBackends(true, config);
            CfwBackend.EnsureAvailable(true);
        }

        if (command == "RESET") ClearConfirmedPort();
        var elapsed = Stopwatch.StartNew();
        try
        {
            var result = await LocalSession.DiagnoseAsync(command, config);
            if (result.Port is int actual) UpdateConfirmedPort(actual, ownsCommand);
            MQTTServiceBase.log.Info($"本地滤色轮 {config.PortName} {command} 耗时 {elapsed.ElapsedMilliseconds} ms，{(result.Port is int port ? $"NOW={port}" : result.Reply)}");
            return result;
        }
        catch (Exception error)
        {
            MQTTServiceBase.log.Error($"本地滤色轮 {config.PortName} {command} 失败", error);
            throw;
        }
    }

    internal MsgRecord RunLocalCfwCommand(MsgSend message)
    {
        message.MsgID ??= Guid.NewGuid().ToString();
        message.DeviceCode ??= Code;
        var record = new LocalCfwPortRecord(message.CompleteWithoutDispatcher)
        {
            MsgID = message.MsgID, MsgSend = message, SendTime = DateTime.Now, MsgRecordState = MsgRecordState.Sended
        };
        var config = LocalConnection;
        async Task Run()
        {
            var elapsed = Stopwatch.StartNew();
            int? port = null;
            Exception? failure = null;
            try
            {
                int? requested = message.Params == null ? null : JObject.FromObject(message.Params).Value<int?>("PortNum");
                port = await ExecuteLocalCfwAsync(message.EventName, config, requested, false, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure = ex;
                record.OpenFailure = ex as LocalCfwPortOpenException;
            }
            string timing = $"本地滤色轮 {config.PortName} {message.EventName} 耗时 {elapsed.ElapsedMilliseconds} ms";
            if (failure == null) MQTTServiceBase.log.Info($"{timing}，孔位 {port?.ToString() ?? "—"}。");
            else MQTTServiceBase.log.Error(timing, failure);
            var response = new MsgReturn
            {
                MsgID = record.MsgID, DeviceCode = message.DeviceCode, EventName = message.EventName,
                Code = failure == null ? 0 : -1, Message = failure?.Message ?? "ok",
                Data = port.HasValue ? new JObject { ["Port"] = port.Value } : new JObject()
            };
            void NotifyDevice() { if (!localDisposed) SetMsgRecordChanged(record); }
            void Finish() { record.CompleteWithResponse(response); NotifyDevice(); }
            var dispatcher = Application.Current?.Dispatcher;
            if (message.CompleteWithoutDispatcher)
            {
                record.CompleteWithResponse(response);
                if (dispatcher != null) _ = dispatcher.InvokeAsync(NotifyDevice);
                else NotifyDevice();
            }
            else if (dispatcher != null) await dispatcher.InvokeAsync(Finish);
            else Finish();
        }
        _ = Run(); // Enter the session before returning, preserving Open/Close ordering.
        return record;
    }

    internal int? ConfirmedPort { get; private set; }
    // The shared controller reports one position at a time. These observations are for display only.
    private (int? First, int? Second) recentPositions;
    internal (int? First, int? Second) RecentPositions
    {
        get => recentPositions;
        private set { if (recentPositions != value) SetProperty(ref recentPositions, value); }
    }

    private void RememberWheelPosition(int port)
    {
        if (!DisplayConfig.UsesTwoWheels(Config.Ports) || port < 0 || port >= Config.Ports) return;
        if (!FilterWheelConfig.HoleMapping.Any(hole => hole.HoleIndex == port)) return;
        RecentPositions = port < DisplayConfig.SecondWheelStart
            ? (port, RecentPositions.Second)
            : (RecentPositions.First, port);
    }

    // A dark capture may switch one wheel and restore the other. Do not persist intermediate positions.
    internal void ObserveSpectrumPosition(int port, Func<bool> ownsPort)
    {
        void Update()
        {
            if (!localDisposed && HasOpenConnection(DService.DeviceStatus) && ownsPort()) RememberWheelPosition(port);
        }
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess()) dispatcher.BeginInvoke(Update);
        else Update();
    }

    private void RecordPosition(int port)
    {
        if (!HasOpenConnection(DService.DeviceStatus)) return;
        RememberWheelPosition(port);
        if (ConfirmedPort == port) return;
        ConfirmedPort = port;
        OnPropertyChanged(nameof(ConfirmedPort));
    }

    internal static bool HasOpenConnection(DeviceStatusType status) =>
        status is DeviceStatusType.Opened or DeviceStatusType.LiveOpened or DeviceStatusType.Free or DeviceStatusType.Busy;

    internal void ClearConfirmedPort()
    {
        RecentPositions = default;
        if (!ConfirmedPort.HasValue) return;
        ConfirmedPort = null;
        OnPropertyChanged(nameof(ConfirmedPort));
    }

    internal void UpdateConfirmedPort(int port, Func<bool>? ownsPort = null)
    {
        void Update()
        {
            if (localDisposed || ownsPort?.Invoke() == false) return;
            DisplayConfig.PortNum = port;
            RecordPosition(port);
        }
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess()) dispatcher.BeginInvoke(Update);
        else Update();
    }

    protected override void OnConfigChanged()
    {
        RecentPositions = default;
        base.OnConfigChanged();
        DisplayConfigManager.Instance.Configs[Config.Code] = DisplayConfig;
    }

    public override void RestartRCService()
    {
        if (CfwBackend.OpensLocally || DisplayConfig.UseLocalCfwPort) return;
        base.RestartRCService();
    }

    private void DisposeLocalCfwPort()
    {
        if (localDisposed) return;
        localDisposed = true;
        DisplayConfig.PropertyChanged -= LocalCfwPreferenceChanged;
        CfwBackend.Changed -= RefreshLocalCfwStatus;
        LocalSession.StatusChanged -= CfwBackend.SetLocalStatus;
        LocalSession.CameraPositionConfirmed -= OnCameraPositionConfirmed;
        _ = LocalSession.DisposeAsync().AsTask().ContinueWith(task => { if (task.Exception != null) MQTTServiceBase.log.Error(task.Exception); }, TaskScheduler.Default);
        DService.Dispose();
    }
}
