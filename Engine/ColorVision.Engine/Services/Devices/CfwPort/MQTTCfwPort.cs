using ColorVision.Engine.Messages;
using System.Collections.Generic;
using ColorVision.Database;
using ColorVision.Engine.MQTT;
using System;
using Newtonsoft.Json.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ColorVision.Engine.Services.Devices.CfwPort.Local;

namespace ColorVision.Engine.Services.Devices.CfwPort
{
    public class MQTTCfwPort : MQTTDeviceService<ConfigCfwPort>
    {
        private volatile bool disposed;
        internal bool IsDisposed => disposed;
        internal DeviceCfwPort? Device { get; init; }
        public override DeviceStatusType DeviceStatus
        {
            get => Device?.CfwBackend.Status ?? base.DeviceStatus;
            set { if (Device == null) base.DeviceStatus = value; else Device.CfwBackend.ObserveService(value); }
        }
        internal void RefreshBackendStatus()
        {
            var device = Device!;
            var status = device.CfwBackend.Status;
            if (!DeviceCfwPort.HasOpenConnection(status)) device.ClearConfirmedPort();
            base.DeviceStatus = status;
        }

        internal override MsgRecord PublishAsyncClient(MsgSend message, double timeout = 30000)
        {
            if (Device == null) return base.PublishAsyncClient(message, timeout);
            bool local;
            lock (CfwPortBackendState.Sync)
            {
                local = Device.CfwBackend.OpensLocally;
                if (!local)
                {
                    var config = LocalCfwPortConnection.From(Config);
                    if (message.EventName != "Close") Device.EnsureOtherCfwBackends(false, config);
                    Device.CfwBackend.Begin(false, message.EventName, config.PortName);
                }
            }
            if (local)
            {
                var ownership = message.EventName == "Open" ? Device.CapturePortCommandOwnership(this) : null;
                var localRecord = Device.RunLocalCfwCommand(message);
                if (ownership != null) TrackPortCommand(localRecord, null, ownership);
                return localRecord;
            }
            try
            {
                var record = base.PublishAsyncClient(message, timeout);
                CompleteAfterTerminalState(record, state =>
                {
                    Device.CfwBackend.End(false);
                    if (state == MsgRecordState.Success && message.EventName is "Open" or "Close")
                        DeviceStatus = message.EventName == "Close" ? DeviceStatusType.Closed : DeviceStatusType.Opened;
                });
                return record;
            }
            catch { Device.CfwBackend.End(false); throw; }
        }

        private readonly object commandGate = new();
        private CalibrationReservation? reservation;
        private (LocalCfwPortConnection Connection, MsgRecord Record)? localOpening;
        private int pendingCommands;

        internal async Task<int?> ExecuteLocalAsync(string operation, LocalCfwPortConnection config, int? port, CancellationToken token, bool autoConnect = true)
        {
            lock (commandGate)
            {
                if (reservation is { AllowsCommand: false })
                    throw new InvalidOperationException("滤色轮正在用于相机切位、光谱采集或校零，请等待完成。");
                pendingCommands++;
            }
            try { return await Device!.ExecuteLocalCfwAsync(operation, config, port, autoConnect, token).ConfigureAwait(false); }
            finally { lock (commandGate) pendingCommands--; }
        }

        internal IDisposable ReserveForCalibration(bool allowThreadCommands = true)
        {
            CalibrationReservation lease;
            MsgRecord? opening;
            lock (commandGate)
            {
                if (reservation != null || pendingCommands != 0)
                    throw new InvalidOperationException("滤色轮正在执行其他操作，请稍后重试。");
                // Spectrum sends commands on its owning thread. A camera lease performs I/O directly
                // from SDK callbacks, so even the reserving thread must not submit ordinary commands.
                lease = reservation = new CalibrationReservation(this, allowThreadCommands ? Environment.CurrentManagedThreadId : null);
                opening = localOpening?.Record;
            }
            if (opening == null) return lease;

            // Keep the lease while the initial position is confirmed. Never wait under a lock
            // or depend on the WPF dispatcher to finish the local serial operation.
            try
            {
                if (opening.WorkerCompletion!.GetAwaiter().GetResult() != MsgRecordState.Success)
                    throw new InvalidOperationException($"本地滤色轮连接失败：{opening.MsgReturn?.Message}", (opening as LocalCfwPortRecord)?.OpenFailure);
                ObjectDisposedException.ThrowIf(disposed, this);
                return lease;
            }
            catch { lease.Dispose(); throw; }
        }

        private sealed class CalibrationReservation(MQTTCfwPort owner, int? commandThread) : IDisposable
        {
            internal bool AllowsCommand => commandThread == Environment.CurrentManagedThreadId;

            public void Dispose()
            {
                lock (owner.commandGate)
                    if (ReferenceEquals(owner.reservation, this)) owner.reservation = null;
            }
        }

        private MsgRecord SendCommand(MsgSend msg, CalibrationRoute? route = null, Func<bool>? ownsConnection = null)
        {
            bool available;
            lock (commandGate)
            {
                available = reservation?.AllowsCommand ?? (route == null);
                if (available) pendingCommands++;
            }
            if (!available)
                return new MsgRecord(msg.CompleteWithoutDispatcher) { MsgSend = msg, MsgReturn = new MsgReturn { Code = -1, Message = "滤色轮正在用于相机切位、光谱采集或校零，请等待完成。" }, MsgRecordState = MsgRecordState.Fail };
            MsgRecord record;
            try { record = route == null ? PublishAsyncClient(msg) : PublishCalibrationCommand(msg, route, ownsConnection); }
            catch { lock (commandGate) pendingCommands--; throw; }
            CompleteAfterTerminalState(record, _ => { lock (commandGate) pendingCommands--; });
            return record;
        }

        private static void CompleteAfterTerminalState(MsgRecord record, Action<MsgRecordState> onTerminal)
        {
            if (record.WorkerCompletion != null)
            {
                record.BeforeWorkerCompletion(onTerminal);
                return;
            }

            int completed = 0;
            void Complete(object? sender, MsgRecordState state)
            {
                if (state is not (MsgRecordState.Success or MsgRecordState.Fail or MsgRecordState.Timeout)
                    || Interlocked.Exchange(ref completed, 1) != 0) return;
                record.MsgRecordStateChanged -= Complete;
                onTerminal(state);
            }
            record.MsgRecordStateChanged += Complete;
            Complete(record, record.MsgRecordState);
        }

        public MQTTCfwPort(ConfigCfwPort config) : this(config, MQTTControl.GetInstance())
        {
        }

        internal MQTTCfwPort(ConfigCfwPort config, MQTTControl mqttControl) : base(config, mqttControl)
        {
            MsgReturnReceived += ProcessingReceived;
            DeviceStatus = DeviceStatusType.Closed;
        }

        private void ProcessingReceived(MsgReturn msg)
        {
            if (!string.IsNullOrEmpty(msg.DeviceCode) && msg.DeviceCode != DeviceCode) return;
            if (msg.Code == 0)
            {
                switch (msg.EventName)
                {
                    case "Open":
                        DeviceStatus = DeviceStatusType.Opened;
                        break;
                    case "SetPort":
                        break;
                    case "GetPort":
                        break;
                    case "Close":
                        DeviceStatus = DeviceStatusType.Closed;
                        break;
                    default:
                        break;
                }
            }
            // A failed move/read/close is not proof that the service released its serial handle.
        }

        public MsgRecord Clsoe()
        {

            MsgSend msg = new MsgSend()
            {
                EventName = "Close",
            };

            return SendCommand(msg);
        }


        public MsgRecord Open() => TryOpenLocal(atStartup: false) ?? SendCommand(new MsgSend { EventName = "Open" });

        internal MsgRecord? TryOpenLocal(bool atStartup)
        {
            // Only a standalone local Open can be shared. Moves, closes and calibration commands
            // retain the normal command gate, and startup never falls back to an MQTT request.
            lock (CfwPortBackendState.Sync)
            {
                if (disposed || Device == null || !Device.CfwBackend.OpensLocally || (atStartup && Device.CfwBackend.LocalOwned))
                    return null;
                lock (commandGate)
                {
                    if (reservation != null || pendingCommands != 0) return null;
                    var connection = Device.LocalConnection;
                    if (localOpening is { } pending)
                    {
                        if (pending.Connection != connection) throw new InvalidOperationException("滤色轮配置已改变，请关闭连接后重新连接。");
                        return pending.Record;
                    }
                    var record = PublishAsyncClient(new MsgSend { EventName = "Open", CompleteWithoutDispatcher = true });
                    localOpening = (connection, record);
                    record.BeforeWorkerCompletion(_ => { lock (commandGate) localOpening = null; });
                    return record;
                }
            }
        }

        public MsgRecord SetPort(int port)
        {

            MsgSend msg = new()
            {
                EventName = "SetPort",
                Params = new Dictionary<string, object>() { { "PortNum", port } }
            };

            var ownership = Device?.CapturePortCommandOwnership(this);
            MsgRecord record = SendCommand(msg);
            TrackPortCommand(record, port, ownership);
            return record;
        }

        internal sealed record CalibrationRoute(MQTTCfwPort Service, DeviceCfwPort? Device, DeviceConfigurationTarget? DeviceTarget,
            MySqlConnectedEndpoint? Database, LocalCfwPortConnection Connection, MqttServiceRoute MqttRoute);

        internal CalibrationRoute CaptureCalibrationRoute()
        {
            DeviceCfwPort? device = Device;
            var route = new CalibrationRoute(this, device, device?.CaptureConfigurationTarget(), device?.ResultDatabaseEndpoint,
                LocalCfwPortConnection.From(Config), CaptureMqttRoute(pinConnection: true));
            RequireCalibrationRoute(route);
            return route;
        }

        internal bool IsCalibrationRouteUsable(CalibrationRoute route) => !disposed && ReferenceEquals(route.Service, this)
            && ReferenceEquals(Device, route.Device) && IsMqttRouteUsable(route.MqttRoute)
            && (route.Device is not { } device || (ReferenceEquals(device.DService, this)
                && ReferenceEquals(device.ResultDatabaseEndpoint, route.Database) && route.DeviceTarget?.IsCurrent(device) == true));

        private void RequireCalibrationRoute(CalibrationRoute route)
        {
            if (!IsCalibrationRouteUsable(route)) throw new InvalidOperationException("原滤色轮服务已不可用，请检查光路。");
        }

        private MsgRecord PublishCalibrationCommand(MsgSend message, CalibrationRoute route, Func<bool>? ownsConnection)
        {
            RequireCalibrationRoute(route);
            if (route.Device is not { } owner) return PublishOnMqttRoute(message, route.MqttRoute);
            lock (CfwPortBackendState.Sync)
            {
                if (ownsConnection?.Invoke() == false) throw new InvalidOperationException("绑定的 ND 滤色轮服务连接已更改或关闭。");
                owner.EnsureOtherCfwBackends(false, route.Connection);
                owner.CfwBackend.Begin(false, message.EventName, route.Connection.PortName);
            }
            try
            {
                RequireCalibrationRoute(route);
                var record = PublishOnMqttRoute(message, route.MqttRoute, canDispatch: ownsConnection,
                    dispatchLock: ownsConnection == null ? null : CfwPortBackendState.Sync);
                CompleteAfterTerminalState(record, state =>
                {
                    owner.CfwBackend.End(false);
                    if (state == MsgRecordState.Success && message.EventName == "Open"
                        && IsCalibrationRouteUsable(route) && CaptureMqttRoute(pinConnection: true) == route.MqttRoute)
                        owner.CfwBackend.ObserveService(DeviceStatusType.Opened);
                });
                return record;
            }
            catch { owner.CfwBackend.End(false); throw; }
        }

        internal MsgRecord SendCalibrationCommand(string operation, int? port = null) =>
            SendCommand(CreateCalibrationMessage(operation, port));

        internal MsgRecord SendCalibrationCommand(CalibrationRoute route, string operation, int? port = null, Func<bool>? ownsConnection = null) =>
            SendCommand(CreateCalibrationMessage(operation, port), route, ownsConnection);

        private static MsgSend CreateCalibrationMessage(string operation, int? port)
        {
            var message = new MsgSend { EventName = operation, CompleteWithoutDispatcher = true };
            if (operation != "Open")
                message.Params = port.HasValue ? new Dictionary<string, object> { ["PortNum"] = port.Value } : new Dictionary<string, object>();
            return message;
        }

        internal static int? ReadPortReply(MsgRecord record, int? requestedPort)
        {
            if (record.MsgReturn?.Data is JObject data && data["Port"] is JValue { Type: JTokenType.Integer } value
                && value.Value<long>() is >= 0 and <= int.MaxValue)
                return value.Value<int>();
            return requestedPort;
        }

        private void TrackPortCommand(MsgRecord record, int? requestedPort, Func<bool>? ownership)
        {
            if (Device is not { } owner || ownership == null) return;
            int completed = 0;
            void Complete(object? sender, MsgRecordState state)
            {
                if (state is not (MsgRecordState.Success or MsgRecordState.Fail or MsgRecordState.Timeout)
                    || Interlocked.Exchange(ref completed, 1) != 0) return;
                record.MsgRecordStateChanged -= Complete;
                if (state != MsgRecordState.Success) return;

                void Apply()
                {
                    if (ownership() && ReadPortReply(record, requestedPort) is int port)
                        owner.UpdateConfirmedPort(port);
                }
                if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
                    dispatcher.BeginInvoke(Apply);
                else Apply();
            }
            record.MsgRecordStateChanged += Complete;
            Complete(record, record.MsgRecordState);
        }

        public MsgRecord GetPort()
        {

            MsgSend msg = new()
            {
                EventName = "GetPort",
                Params = new Dictionary<string, object>() { }
            };

            var ownership = Device?.CapturePortCommandOwnership(this);
            MsgRecord record = SendCommand(msg);
            TrackPortCommand(record, null, ownership);
            return record;
        }

        public override void Dispose()
        {
            disposed = true;
            base.Dispose();
        }

    }
}
