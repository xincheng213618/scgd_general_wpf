using ColorVision.Engine.Messages;
using ColorVision.Engine.Services.Devices.SMU.Dao;
using ColorVision.Engine.Services.Devices.SMU.Local;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ColorVision.Common.MVVM;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.UI;

namespace ColorVision.Engine.Services.Devices.SMU;

public partial class DeviceSMU : ILocalAutoConnect
{
    internal SmuBackendState SmuBackend { get; private set; } = null!;
    internal LocalSmuSession LocalSession { get; }
    private bool localDisposed;
    internal bool IsDisposed => localDisposed;

    MsgRecord? ILocalAutoConnect.TryConnectAtStartup()
    {
        if (IsDisposed || !DisplayConfig.UseLocalSmu || !DisplayConfig.LocalAutoConnect) return null;
        lock (SmuBackend.Sync)
        {
            if (!SmuBackend.CanSwitch || !SmuBackend.OpensLocally) return null;
            return RunLocalSmuCommand(new MsgSend { EventName = "Open" });
        }
    }

    private LocalSmuWindow? localWindow;
    internal event Action<LocalSmuCapture>? LocalResultAvailable;
    [CommandDisplay("本地源表", Order = -2, CategoryOrder = 0), Category("DeviceConnection")]
    [Description("CommandLocalSmuHint")]
    public RelayCommand OpenLocalSmuManagerCommand { get; private set; } = null!;
    public string LocalDeviceIdentity
    {
        get => localDeviceIdentity;
        private set { localDeviceIdentity = value; OnPropertyChanged(); OnPropertyChanged(nameof(LocalDeviceModel)); }
    }
    private string localDeviceIdentity = string.Empty;

    public string LocalDeviceModel
    {
        get
        {
            if (!LocalSession.IsOpen) return string.Empty;
            string[] fields = LocalDeviceIdentity.Split(',', 3, StringSplitOptions.TrimEntries);
            string model = fields.Length > 1 ? fields[1] : fields[0];
            return model.StartsWith("MODEL ", StringComparison.OrdinalIgnoreCase) ? model[6..].TrimStart() : model;
        }
    }

    private void InitializeLocalSmu()
    {
        OpenLocalSmuManagerCommand = new RelayCommand(_ => OpenLocalSmuWindow());
        ContextMenu.Items.Add(new System.Windows.Controls.MenuItem { Header = "本地源表", Command = OpenLocalSmuManagerCommand });
        SmuBackend = new SmuBackendState(DisplayConfig.UseLocalSmu);
        SmuBackend.Changed += RefreshSmuBackendStatus;
        LocalSession.StatusChanged += LocalSmuStatusChanged;
        DisplayConfig.PropertyChanged += LocalSmuPreferenceChanged;
        LocalSmuFlowExecution.Register();
    }
    public void OpenLocalSmuWindow(LocalSmuNode? node = null)
    {
        if (localWindow != null) { localWindow.AttachNode(node); localWindow.Activate(); return; }
        localWindow = new LocalSmuWindow(this);
        Window? owner = Application.Current?.GetActiveWindow();
        if (owner?.IsVisible == true) localWindow.Owner = owner;
        localWindow.AttachNode(node);
        localWindow.Closed += (_, _) => localWindow = null;
        localWindow.Show();
    }
    private void LocalSmuPreferenceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(DisplaySMUConfig.UseLocalSmu)) SmuBackend.SetPreference(DisplayConfig.UseLocalSmu);
    }
    protected override void OnConfigChanged()
    {
        base.OnConfigChanged();
        DisplayConfigManager.Instance.Configs[Config.Code] = DisplayConfig;
    }
    private void LocalSmuStatusChanged(DeviceStatusType status) => SmuBackend.SetLocalStatus(status);
    private void RefreshSmuBackendStatus()
    {
        void Refresh() { if (!localDisposed) { LocalDeviceIdentity = LocalSession.Idn; DService?.RefreshBackendStatus(); } }
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess()) dispatcher.BeginInvoke(Refresh);
        else Refresh();
    }
    internal void EnsureOtherSmuBackends(bool local, LocalSmuConnection config)
    {
        foreach (var other in ServiceManager.Current?.DeviceServices.OfType<DeviceSMU>() ?? Enumerable.Empty<DeviceSMU>())
        {
            if (ReferenceEquals(other, this) || (other.LocalSession.Endpoint ?? LocalSmuConnection.From(other.Config).Endpoint) != config.Endpoint) continue;
            if (local)
            {
                if (other.SmuBackend.LocalOwned) throw new InvalidOperationException("另一个本地源表正在使用此连接。");
                other.SmuBackend.EnsureLocalAvailable();
            }
            else other.SmuBackend.EnsureServiceAvailable();
        }
    }
    internal LocalSmuParameters ResolveLocalSmuParameters(string operation, JObject data)
    {
        bool scan = operation == "Scan";
        JObject? template = data["TemplateParam"] as JObject;
        if (template != null && data["DeviceParam"] is not JObject)
        {
            LocalSmuParameters Resolve()
            {
                int id = template.Value<int?>("ID") ?? -1;
                string? name = template.Value<string>("Name");
                var matches = TemplateSMUParam.Params.Where(item => id > 0 ? item.Id == id : item.Key == name).ToArray();
                if (matches.Length != 1) throw new InvalidOperationException($"未找到唯一的源表模板：{name ?? id.ToString()}");
                return LocalSmuParameters.FromTemplate(matches[0].Value, matches[0].Value.Channel, data.Value<bool>("IsCloseOutput"));
            }
            return Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess() ? dispatcher.Invoke(Resolve) : Resolve();
        }
        var parameters = (data["DeviceParam"] as JObject ?? data).ToObject<LocalSmuParameters>()!;
        return scan ? parameters with { IsCloseOutput = data.Value<bool>("IsCloseOutput") } : parameters;
    }

    internal async Task<LocalSmuCapture?> ExecuteLocalSmuAsync(string operation, LocalSmuConnection config, LocalSmuParameters parameters,
        bool autoConnect, bool checkLimits, CancellationToken token, object? flowOwner = null, Action<IReadOnlyList<LocalSmuPulsePoint>>? pulseProgress = null)
    {
        ObjectDisposedException.ThrowIf(localDisposed, this);
        lock (SmuBackend.Sync)
        {
            if (operation is not ("Close" or "CloseOutput")) EnsureOtherSmuBackends(true, config);
            SmuBackend.BeginLocalCommand();
        }
        try
        {
            if (operation == "Close") { await LocalSession.CloseAsync(flowOwner).ConfigureAwait(false); return null; }
            if (operation == "Reopen") await LocalSession.CloseAsync(flowOwner).ConfigureAwait(false);
            if (operation is "Open" or "Reopen" || (autoConnect && !LocalSession.IsOpen))
                await LocalSession.OpenAsync(config, token, flowOwner).ConfigureAwait(false);
            if (operation is "Open" or "Reopen") return null;
            if (operation == "CloseOutput")
            {
                if (parameters.AdvancedSettings is { } settings) await LocalSession.CloseAdvancedOutputAsync(settings, token, flowOwner).ConfigureAwait(false);
                else await LocalSession.CloseOutputAsync(parameters.Channel, token, flowOwner: flowOwner).ConfigureAwait(false);
                return null;
            }
            if (operation == "Advanced") return await LocalSession.CaptureAdvancedAsync(config,
                parameters.AdvancedSettings ?? throw new ArgumentException("缺少本地源表参数。"), checkLimits, token, flowOwner, pulseProgress).ConfigureAwait(false);
            if (operation is not ("GetData" or "StepData" or "Scan" or "SMU.MeasureResult")) throw new NotSupportedException($"本地源表暂不支持 {operation}。");
            return await LocalSession.CaptureAsync(config, parameters, operation == "Scan", operation != "GetData", checkLimits,
                read: operation == "SMU.MeasureResult", token: token, flowOwner: flowOwner).ConfigureAwait(false);
        }
        finally { SmuBackend.EndLocalCommand(); }
    }

    internal MsgRecord RunLocalSmuCommand(MsgSend message)
    {
        var resultDatabase = WorkstationConfiguration.ConnectedEndpoint;
        message.MsgID ??= Guid.NewGuid().ToString(); message.DeviceCode ??= Code;
        var record = new MsgRecord { MsgID = message.MsgID, SendTime = DateTime.Now, MsgSend = message, MsgRecordState = MsgRecordState.Sended };
        var config = LocalSmuConnection.From(Config);
        var data = message.Params == null ? new JObject() : JObject.FromObject(message.Params);
        if (message.EventName == "Open") config = config with { IsNet = data.Value<bool?>("IsNet") ?? config.IsNet, DeviceName = data.Value<string>("DevName")?.Trim() ?? config.DeviceName };
        config = config with { BaudRate = config.IsNet ? 9600 : (int)DisplayConfig.LocalBaudRate };
        bool checkLimits = DisplayConfig.IsUseLimitSigned;
        async Task Run()
        {
            LocalSmuCapture? capture = null;
            object? result = null;
            LocalSmuParameters? parameters = null;
            Exception? failure = null;
            int id = 0;
            try
            {
                parameters = ResolveLocalSmuParameters(message.EventName, data);
                capture = await ExecuteLocalSmuAsync(message.EventName, config, parameters, false, checkLimits, CancellationToken.None).ConfigureAwait(false);
                if (capture != null)
                {
                    id = await Task.Run(() => LocalSmuResultService.Save(capture, Code, resultDatabase)).ConfigureAwait(false);
                    result = LocalSmuResultService.Response(capture, id);
                }
            }
            catch (Exception ex) { failure = ex; MQTTServiceBase.log.Error(ex); }
            void Finish()
            {
                if (capture != null) PublishLocalSmu(capture, id);
                if (failure == null && message.EventName is "Close" or "CloseOutput")
                    ClearLocalSmuReadings(parameters!.Channel, message.EventName == "Close");
                record.ReciveTime = DateTime.Now;
                record.MsgReturn = new MsgReturn { MsgID = record.MsgID, EventName = message.EventName, DeviceCode = Code,
                    Code = failure == null ? 0 : -1, Message = failure?.Message ?? "ok", Data = result! };
                record.MsgRecordState = failure == null ? MsgRecordState.Success : MsgRecordState.Fail;
                if (!localDisposed) SetMsgRecordChanged(record);
            }
            if (Application.Current?.Dispatcher is { } dispatcher) await dispatcher.InvokeAsync(Finish);
            else Finish();
        }
        // Reserve/enter the session before returning so a queued Open cannot overtake Close.
        _ = Run();
        return record;
    }

    internal void PublishLocalSmu(LocalSmuCapture capture, int id)
    {
        var captureChannel = capture.Parameters.Channel;
        Func<bool> sourceStillCurrent = CaptureLocalReadoutSource(this, captureChannel, capture.Generation);

        void Update()
        {
            if (localDisposed) return;
            if (LocalSession.CanApplyReadout(captureChannel, capture.Generation)) LocalResultAvailable?.Invoke(capture);
            if (capture.HasMeasurements) PresentResult(() => LocalSmuResultService.CreateView(capture, Code, id));
            if (!sourceStillCurrent()) return;
            if (capture.HasMeasurements && (!capture.IsScan || capture.Parameters.SourceValues != null))
            {
                var channel = captureChannel == SMUChannelType.A ? DisplayConfig.ChannelA : DisplayConfig.ChannelB;
                channel.V = capture.V; channel.I = capture.I;
                if (captureChannel == DisplayConfig.Channel)
                {
                    DisplayConfig.V = capture.V; DisplayConfig.I = capture.I;
                    DService.SyncSpectrumReadings(this, captureChannel, capture.V, capture.I, sourceStillCurrent);
                }
            }
            if (!capture.HasMeasurements || capture.Parameters.IsCloseOutput)
                ClearLocalSmuReadings(captureChannel, false, capture.Generation);
        }
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess()) dispatcher.BeginInvoke(Update);
        else Update();
    }

    private static Func<bool> CaptureLocalReadoutSource(DeviceSMU owner, SMUChannelType channel, long generation)
    {
        var source = new WeakReference<DeviceSMU>(owner);
        return () => source.TryGetTarget(out var device) && !device.IsDisposed
            && device.LocalSession.CanApplyReadout(channel, generation);
    }

    internal void ClearLocalSmuReadings(SMUChannelType channel, bool all, long? expectedGeneration = null)
    {
        if (localDisposed) return;
        bool clearA = (all || channel == SMUChannelType.A) && LocalSession.CanApplyReadout(SMUChannelType.A, expectedGeneration);
        bool clearB = (all || channel == SMUChannelType.B) && LocalSession.CanApplyReadout(SMUChannelType.B, expectedGeneration);
        if (!clearA && !clearB) return;
        if (clearA) { DisplayConfig.ChannelA.V = null; DisplayConfig.ChannelA.I = null; }
        if (clearB) { DisplayConfig.ChannelB.V = null; DisplayConfig.ChannelB.I = null; }
        DisplayConfig.V = DisplayConfig.CurrentChannelConfig.V; DisplayConfig.I = DisplayConfig.CurrentChannelConfig.I;
    }
    public override void RestartRCService()
    {
        if (SmuBackend.OpensLocally) return;
        base.RestartRCService();
    }
    public override void Dispose()
    {
        if (localDisposed) return;
        localDisposed = true;
        _view.Dispose();
        localWindow?.Close();
        DisplayConfig.PropertyChanged -= LocalSmuPreferenceChanged;
        SmuBackend.Changed -= RefreshSmuBackendStatus;
        LocalSession.StatusChanged -= LocalSmuStatusChanged;
        _ = LocalSession.DisposeAsync().AsTask().ContinueWith(task => { if (task.Exception != null) MQTTServiceBase.log.Error(task.Exception); }, TaskScheduler.Default);
        DService.Dispose(); base.Dispose(); GC.SuppressFinalize(this);
    }
}
