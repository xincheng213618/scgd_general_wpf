using ColorVision.Common.MVVM;
using ColorVision.Engine.MQTT;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Terminal;
using ColorVision.Engine.Services.Types;
using FlowEngineLib;
using log4net;
using MQTTMessageLib;
using MQTTMessageLib.RC;
using MQTTnet;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace ColorVision.Engine.Services.RC
{
    public enum CVServiceType
    {
        Client = 0,
        Camera,
        PG,
        Spectrum,
        SMU,
        Sensor,
        FileServer,
        Algorithm,
        FilterWheel,
        Calibration,
        Motor,
        FocusRing,
        Flow,
        Archived,
        ThirdPartyAlgorithms,
        ThirdPartyAlgorithms32,
        PowerControl,
        LightingControl,
    }

    /// <summary>
    /// 注册服务
    /// </summary>
    public class MqttRCService : ViewModelBase, IDisposable
    {
        private sealed record RcMessage(string? EventName, JToken? Data);

        private static readonly JsonSerializerSettings MessageSettings = new() { DateParseHandling = DateParseHandling.None };
        private static readonly ILog log = LogManager.GetLogger(typeof(MqttRCService));
        private static MqttRCService? _instance;
        private static readonly object _locker = new();
        public static MqttRCService GetInstance() { lock (_locker) { return _instance ??= new MqttRCService(); } }

        public const string RCNodeName = "RC_local";
        public const string AppId = "app1";
        public const string AppSecret = "123456";

        private const string NodeType = "client";
        private const string ClientDeviceCode = "dev.client.127.0.0.1";
        private const string RCTopicPrefix = "MQTTRCService";
        private const string RCRegTopic = $"{RCTopicPrefix}/Regist/{RCNodeName}";
        private const string RCHeartbeatTopic = $"{RCTopicPrefix}/Heartbeat/{RCNodeName}";
        private const string RCPublicTopic = $"{RCTopicPrefix}/Public/{RCNodeName}";
        private const string RCAdminTopic = $"{RCTopicPrefix}/Admin/{RCNodeName}";
        private readonly string NodeName = $"{NodeType}.{Guid.NewGuid()}";
        private readonly string ServiceName = Guid.NewGuid().ToString();
        public MQTTControl MQTTControl { get; }
        public string SubscribeTopic { get; }

        private readonly object _tokenLock = new();
        private NodeToken? Token;
        private DateTime TokenReceivedTime = DateTime.MinValue;
        private readonly object _reconnectLock = new object();
        private readonly PendingServiceUpdateBuffer _pendingServiceUpdates = new();
        private readonly Func<CancellationToken, Task> _waitForReconnectRegistration;
        private DateTime LastRegistTime = DateTime.MinValue;
        private static readonly TimeSpan AutoRegistInterval = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan RegistrationResponseTimeout = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan ReconnectRegistrationDelay = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan MaxServerSilence = TimeSpan.FromSeconds(10);
        private const int KeepAliveDueTimeMilliseconds = 1000;
        private const int KeepAlivePeriodMilliseconds = 2000;
        private CancellationTokenSource? _reconnectRegistrationCancellation;
        private long _transportGeneration;
        private int _disposed;

        public event EventHandler? RCServiceConnectChanged;
        public event EventHandler? ServiceTokensUpdated;

        public bool IsConnect => Volatile.Read(ref _isConnect) != 0;
        private int _isConnect;

        public List<MQTTServiceInfo> ServiceTokens
        {
            get => Volatile.Read(ref _serviceTokens);
            private set => Volatile.Write(ref _serviceTokens, value);
        }
        private List<MQTTServiceInfo> _serviceTokens = new();

        private readonly Timer? _keepAliveTimer;

        public MqttRCService() : this(MQTTControl.GetInstance(),
            static cancellation => Task.Delay(ReconnectRegistrationDelay, cancellation), startKeepAlive: true)
        {
        }

        internal MqttRCService(MQTTControl mqttControl, Func<CancellationToken, Task> waitForReconnectRegistration, bool startKeepAlive)
        {
            MQTTControl = mqttControl;
            _waitForReconnectRegistration = waitForReconnectRegistration;
            SubscribeTopic = $"{RCTopicPrefix}/Node/{NodeName}/{RCNodeName}";
            MQTTControl.SubscribeCache(SubscribeTopic);
            MQTTControl.SubscribeCache($"SysRes/config/Resp/{RCNodeName}");
            MQTTControl.ApplicationMessageReceivedAsync += MqttClient_ApplicationMessageReceivedAsync;
            MQTTControl.MQTTConnectChanged += MQTTControl_MQTTConnectChanged;
            if (startKeepAlive)
                _keepAliveTimer = new Timer(_ => KeepLive(), null, KeepAliveDueTimeMilliseconds, KeepAlivePeriodMilliseconds);
        }

        private void MQTTControl_MQTTConnectChanged(object? sender, EventArgs e)
        {
            CancellationTokenSource? cancellation = null;
            bool connectionChanged = false;
            long generation;
            lock (_reconnectLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                generation = ++_transportGeneration;
                CancelScheduledReRegistrationLocked();
                if (MQTTControl.IsConnect)
                    _reconnectRegistrationCancellation = cancellation = new();
                else
                {
                    _pendingServiceUpdates.Clear();
                    connectionChanged = ResetRegistrationState();
                }
            }

            if (connectionChanged)
                NotifyConnectionStateChanged();
            if (cancellation != null)
                _ = ReRegisterAfterConnectionAsync(generation, cancellation);
        }

        private async Task ReRegisterAfterConnectionAsync(long generation, CancellationTokenSource cancellation)
        {
            try
            {
                await _waitForReconnectRegistration(cancellation.Token);
                RegistCore(force: true, transportGeneration: generation);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                log.Error(ex);
            }
            finally
            {
                lock (_reconnectLock)
                {
                    if (ReferenceEquals(_reconnectRegistrationCancellation, cancellation))
                        _reconnectRegistrationCancellation = null;
                }
                cancellation.Dispose();
            }
        }

        private void CancelScheduledReRegistrationLocked()
        {
            // The worker releases ownership under the same lock before disposing its source.
            CancellationTokenSource? cancellation = _reconnectRegistrationCancellation;
            _reconnectRegistrationCancellation = null;
            cancellation?.Cancel();
        }

        private bool IsCurrentTransportLocked(long generation) =>
            generation == _transportGeneration && MQTTControl.IsConnect && Volatile.Read(ref _disposed) == 0;

        private Task MqttClient_ApplicationMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs arg)
        {
            if (arg.ApplicationMessage.Topic != SubscribeTopic)
                return Task.CompletedTask;

            long transportGeneration;
            lock (_reconnectLock)
            {
                transportGeneration = _transportGeneration;
                if (!IsCurrentTransportLocked(transportGeneration))
                    return Task.CompletedTask;
                LastAliveTime = DateTime.Now;
            }

            string payload = Encoding.UTF8.GetString(arg.ApplicationMessage.Payload);
            try
            {
                var message = JsonConvert.DeserializeObject<RcMessage>(payload, MessageSettings);
                switch (message?.EventName)
                {
                    case MQTTNodeServiceEventEnum.Event_Regist:
                        QueryServices();
                        break;
                    case MQTTNodeServiceEventEnum.Event_Startup:
                        var serializer = JsonSerializer.CreateDefault();
                        serializer.NullValueHandling = NullValueHandling.Ignore;
                        serializer.Error += (_, args) => args.ErrorContext.Handled = true;
                        if (message.Data?.ToObject<MQTTServiceNode>(serializer)?.Token is { } token && AcceptStartup(transportGeneration, token))
                            QueryServices();
                        break;
                    case MQTTNodeServiceEventEnum.Event_QueryServices:
                        if (message.Data?.ToObject<Dictionary<CVServiceType, List<MQTTNodeService>>>() is { } services)
                            Application.Current?.Dispatcher.BeginInvoke(() => ApplyReceivedServices(transportGeneration, services));
                        break;
                    case MQTTNodeServiceEventEnum.Event_QueryServiceStatus:
                        if (message.Data?.ToObject<List<MQTTNodeServiceStatus>>() is { } statuses)
                            Application.Current?.Dispatcher.BeginInvoke(() => ApplyReceivedServiceStatus(transportGeneration, statuses));
                        break;
                    case MQTTNodeServiceEventEnum.Event_NotRegist:
                        RegistCore(force: true, transportGeneration: transportGeneration);
                        break;
                }
            }
            catch (Exception ex)
            {
                log.Error(ex);
            }
            return Task.CompletedTask;
        }

        private bool AcceptStartup(long generation, NodeToken token)
        {
            bool connectionChanged;
            lock (_reconnectLock)
            {
                if (!IsCurrentTransportLocked(generation))
                    return false;

                SetToken(token);
                connectionChanged = Interlocked.Exchange(ref _isConnect, 1) == 0;
            }

            if (connectionChanged)
                NotifyConnectionStateChanged();
            return true;
        }

        private void ApplyReceivedServices(long generation, Dictionary<CVServiceType, List<MQTTNodeService>> services)
        {
            List<MQTTServiceInfo> tokens = CreateServiceTokenSnapshot(services);
            lock (_reconnectLock)
            {
                if (!IsCurrentTransportLocked(generation))
                    return;

                ServiceTokens = tokens;
                _pendingServiceUpdates.StoreServices(services);
            }

            ApplyPendingServiceUpdates(ServiceManager.Current);
            ServiceTokensUpdated?.Invoke(this, EventArgs.Empty);
        }

        private void ApplyReceivedServiceStatus(long generation, List<MQTTNodeServiceStatus> statuses)
        {
            lock (_reconnectLock)
            {
                if (!IsCurrentTransportLocked(generation))
                    return;

                _pendingServiceUpdates.StoreStatuses(statuses);
            }

            ApplyPendingServiceUpdates(ServiceManager.Current);
        }

        internal static void ApplyServiceStatus(ServiceManager serviceManager, List<MQTTNodeServiceStatus> services)
        {
            foreach (var serviceTerminal in serviceManager.TerminalServices)
            {
                var remoteDevices = services.FirstOrDefault(service => service?.ServiceCode == serviceTerminal.Code)?.DeviceList;
                if (remoteDevices == null) continue;
                foreach (var device in serviceTerminal.VisualChildren.OfType<DeviceService>())
                {
                    if (device.GetConfig() is not DeviceServiceConfig config) continue;
                    string? status = remoteDevices.FirstOrDefault(remote => remote?.Code == config.Code)?.Status;
                    if (Enum.TryParse(status, out DeviceStatusType parsed) && Enum.IsDefined(parsed)
                        && device.GetMQTTService() is { } mqttService)
                    {
                        mqttService.DeviceStatus = parsed;
                        device.RefreshLicenseFailure(mqttService, parsed);
                    }
                }
            }
        }

        internal static List<MQTTServiceInfo> CreateServiceTokenSnapshot(Dictionary<CVServiceType, List<MQTTNodeService>> services)
        {
            List<MQTTServiceInfo> tokens = new();
            foreach (var itemService in services.Values)
            {
                if (itemService == null) continue;
                foreach (var nodeService in itemService)
                {
                    if (string.IsNullOrEmpty(nodeService?.ServiceCode)) continue;
                    MQTTServiceInfo serviceInfo = new()
                    {
                        ServiceType = nodeService.ServiceType,
                        ServiceCode = nodeService.ServiceCode,
                        PublishTopic = nodeService.UpChannel,
                        SubscribeTopic = nodeService.DownChannel,
                        Token = nodeService.ServiceToken,
                    };
                    if (nodeService.Devices != null)
                    {
                        foreach (var dev in nodeService.Devices)
                        {
                            if (!string.IsNullOrEmpty(dev.Value?.Code))
                                serviceInfo.AddDevice(dev.Key, dev.Value.Code);
                        }
                    }
                    tokens.Add(serviceInfo);
                }
            }
            return tokens;
        }

        internal void ApplyPendingServiceUpdates(ServiceManager? serviceManager)
        {
            if (serviceManager?.HasLoadedDirectory != true) return;
            long generation;
            PendingServiceUpdates updates;
            lock (_reconnectLock)
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                generation = _transportGeneration;
                updates = _pendingServiceUpdates.Take();
            }

            bool IsCurrent() => generation == Volatile.Read(ref _transportGeneration) && Volatile.Read(ref _disposed) == 0;

            if (updates.Services != null && IsCurrent())
            {
                ApplyServices(serviceManager, updates.Services);
            }
            if (updates.Statuses != null && IsCurrent())
            {
                ApplyServiceStatus(serviceManager, updates.Statuses);
            }
        }

        internal static void ApplyServices(ServiceManager serviceManager, Dictionary<CVServiceType, List<MQTTNodeService>> data)
        {
            foreach (var itemService in data)
            {
                if (itemService.Value == null || !Enum.TryParse(Enum.GetName(itemService.Key), out ServiceTypes cvSType)) continue;
                var serviceKind = serviceManager.TypeServices.FirstOrDefault(serviceKind => cvSType == serviceKind.ServiceTypes);
                if (serviceKind == null) { continue; }
                foreach (var serviceTerminal in serviceKind.VisualChildren.Cast<TerminalService>())
                {
                    var nodeService = itemService.Value.FirstOrDefault(nodeService => nodeService?.ServiceCode == serviceTerminal.Code);
                    if (nodeService == null) { continue; }
                    serviceTerminal.Config.SendTopic = nodeService.UpChannel;
                    serviceTerminal.Config.SubscribeTopic = nodeService.DownChannel;
                    serviceTerminal.MQTTServiceTerminalBase.ServiceToken = nodeService.ServiceToken;

                    foreach (var baseChannel in serviceTerminal.VisualChildren.Cast<DeviceService>())
                    {
                        if ( baseChannel.GetConfig() is DeviceServiceConfig baseDeviceConfig)
                        {
                            baseDeviceConfig.ServiceToken = nodeService.ServiceToken;
                            baseDeviceConfig.SendTopic = nodeService.UpChannel;
                            baseDeviceConfig.SubscribeTopic = nodeService.DownChannel;
                            baseChannel.GetMQTTService()?.SubscribeCache();
                        }
                    }
                }
            }
        }
        private void SetToken(NodeToken? token)
        {
            lock (_tokenLock)
            {
                Token = token;
                TokenReceivedTime = token == null ? DateTime.MinValue : DateTime.Now;
            }
        }

        private NodeToken? GetToken(out DateTime tokenReceivedTime)
        {
            lock (_tokenLock)
            {
                tokenReceivedTime = TokenReceivedTime;
                return Token;
            }
        }

        private NodeToken? GetUsableToken()
        {
            NodeToken? token = GetToken(out DateTime receivedAt);
            if (token == null || !IsTokenExpiredOrExpiring(token, receivedAt))
                return token;

            SetDisconnectedState();
            RegistCore(force: false);
            return null;
        }

        private static bool IsTokenExpiredOrExpiring(NodeToken token, DateTime tokenReceivedTime)
        {
            if (token.Expires <= 0 || tokenReceivedTime == DateTime.MinValue)
                return false;

            int refreshAheadSeconds = Math.Min(60, Math.Max(1, token.Expires / 10));
            DateTime refreshAt = tokenReceivedTime.AddSeconds(token.Expires).Subtract(TimeSpan.FromSeconds(refreshAheadSeconds));
            return DateTime.Now >= refreshAt;
        }

        public bool Regist() => RegistCore(force: true);

        private bool RegistCore(bool force, long? transportGeneration = null)
        {
            bool connectionChanged;
            lock (_reconnectLock)
            {
                if (Volatile.Read(ref _disposed) != 0 ||
                    (transportGeneration is { } generation && !IsCurrentTransportLocked(generation)))
                    return false;

                DateTime now = DateTime.Now;
                if (!force && now - LastRegistTime < AutoRegistInterval)
                    return false;

                LastRegistTime = now;
                connectionChanged = ResetRegistrationState();
            }

            if (connectionChanged)
                NotifyConnectionStateChanged();

            Publish(RCRegTopic, new MQTTNodeServiceRegist(NodeName, AppId, AppSecret, SubscribeTopic, NodeType));
            return true;
        }

        private void SetDisconnectedState()
        {
            bool connectionChanged;
            lock (_reconnectLock)
                connectionChanged = ResetRegistrationState();
            if (connectionChanged)
                NotifyConnectionStateChanged();
        }

        private bool ResetRegistrationState()
        {
            SetToken(null);
            ServiceTokens = new();
            return Interlocked.Exchange(ref _isConnect, 0) != 0;
        }

        private void NotifyConnectionStateChanged()
        {
            void NotifyChanged()
            {
                OnPropertyChanged(nameof(IsConnect));
                RCServiceConnectChanged?.Invoke(this, EventArgs.Empty);
            }

            if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
                dispatcher.BeginInvoke(NotifyChanged);
            else
                NotifyChanged();
        }

        public async Task<bool> Connect()
        {
            Regist();
            if (IsConnect)
                return true;

            TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnConnectionChanged(object? sender, EventArgs e)
            {
                if (IsConnect)
                    completion.TrySetResult(true);
            }

            RCServiceConnectChanged += OnConnectionChanged;
            try
            {
                return IsConnect || await completion.Task.WaitAsync(RegistrationResponseTimeout);
            }
            catch (TimeoutException)
            {
                return false;
            }
            finally
            {
                RCServiceConnectChanged -= OnConnectionChanged;
            }
        }

        private void Publish(string topic, MQTTNodeServiceHeader request) =>
            _ = MQTTControl.PublishAsyncClient(topic, JsonConvert.SerializeObject(request), false);

        public void QueryServices()
        {
            if (GetUsableToken() is { } token)
                Publish(RCPublicTopic, new MQTTRCServicesQueryRequest(NodeName, null, token.AccessToken));
        }

        public void QueryServiceStatus()
        {
            if (GetUsableToken() is { } token)
                Publish(RCPublicTopic, new MQTTRCServiceStatusQueryRequest(NodeName, null, token.AccessToken));
        }

        private DateTime LastAliveTime = DateTime.MinValue;

        public void KeepLive()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            if (DateTime.Now - LastAliveTime > MaxServerSilence)
            {
                RegistCore(force: false);
                return;
            }

            if (!IsConnect || GetUsableToken() is not { } token)
                return;

            Publish(RCHeartbeatTopic, new MQTTServiceHeartbeat(NodeName, "", "", NodeType, ServiceName,
                [new DeviceHeartbeat(ClientDeviceCode, DeviceStatusType.Opened.ToString())],
                token.AccessToken, KeepAlivePeriodMilliseconds * 3 / 2));
            QueryServiceStatus();
        }

        public void RestartServices(string? nodeType = null, string? svrCode = null)
        {
            log.Info($"RestartServices {nodeType} {svrCode}");
            if (GetUsableToken() is { } token)
                Publish(RCAdminTopic, new MQTTRCServicesRestartRequest(AppId, NodeName, nodeType ?? "", token.AccessToken, svrCode ?? ""));
        }

        public void RestartServices(string nodeType, string svrCode, string devCode)
        {
            _ = TryRestartServices(nodeType, svrCode, devCode);
        }

        internal bool TryRestartServices(string nodeType, string svrCode, string devCode, Func<bool>? ownsRequest = null) =>
            TryReloadServiceDevices(nodeType, svrCode, [devCode], ownsRequest);

        internal bool TryReloadServiceDevices(string nodeType, string serviceCode, IReadOnlyList<string> deviceCodes,
            Func<bool>? ownsRequest = null)
        {
            // The RC protocol falls back to a broader restart if the target is incomplete.
            string[] targets = deviceCodes.Distinct(StringComparer.Ordinal).ToArray();
            if (string.IsNullOrWhiteSpace(nodeType) || string.IsNullOrWhiteSpace(serviceCode)
                || targets.Length == 0 || targets.Any(string.IsNullOrWhiteSpace))
            {
                log.Warn("RC device reload rejected because its target is incomplete.");
                return false;
            }

            log.Info($"ReloadServiceDevices {nodeType} {serviceCode} Count:{targets.Length}");

            MqttClientOptions? options;
            long generation;
            lock (_reconnectLock)
            {
                options = MQTTControl.MQTTClient.Options;
                generation = _transportGeneration;
            }

            if (options == null || !IsConnect || GetUsableToken() is not { } token || !CanDispatch())
            {
                log.Warn($"RC device reload rejected before dispatch. Service:{serviceCode}");
                return false;
            }

            _ = PublishReloadsAsync(options);
            return true;

            bool CanDispatch()
            {
                if (ownsRequest?.Invoke() == false) return false;
                lock (_reconnectLock)
                {
                    if (!ReferenceEquals(options, MQTTControl.MQTTClient.Options)
                        || !IsCurrentTransportLocked(generation) || !IsConnect) return false;

                    NodeToken? current = GetToken(out DateTime receivedAt);
                    return current != null && string.Equals(current.AccessToken, token.AccessToken, StringComparison.Ordinal)
                        && !IsTokenExpiredOrExpiring(current, receivedAt);
                }
            }

            async Task PublishReloadsAsync(MqttClientOptions connectionOptions)
            {
                try
                {
                    bool sent = false;
                    foreach (string deviceCode in targets)
                    {
                        MQTTRCServicesRestartRequest request = new(AppId, NodeName, nodeType, token.AccessToken, serviceCode, deviceCode);
                        if (!await MQTTControl.TryPublishOnConnectionAsync(connectionOptions, RCAdminTopic,
                            JsonConvert.SerializeObject(request), CanDispatch).ConfigureAwait(false))
                        {
                            log.Warn($"RC device reload source changed before dispatch. Service:{serviceCode}, Device:{deviceCode}");
                            break;
                        }
                        sent = true;
                    }

                    if (!sent) return;
                    await Task.Delay(2000).ConfigureAwait(false);
                    MQTTRCServicesQueryRequest query = new(NodeName, null, token.AccessToken);
                    await MQTTControl.TryPublishOnConnectionAsync(connectionOptions, RCPublicTopic,
                        JsonConvert.SerializeObject(query), CanDispatch).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    log.Warn($"RC device reload or directory refresh failed. Service:{serviceCode}", ex);
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            _keepAliveTimer?.Dispose();
            lock (_reconnectLock)
            {
                CancelScheduledReRegistrationLocked();
                _pendingServiceUpdates.Clear();
            }
            MQTTControl.ApplicationMessageReceivedAsync -= MqttClient_ApplicationMessageReceivedAsync;
            MQTTControl.MQTTConnectChanged -= MQTTControl_MQTTConnectChanged;
            GC.SuppressFinalize(this);
        }
    }
}
