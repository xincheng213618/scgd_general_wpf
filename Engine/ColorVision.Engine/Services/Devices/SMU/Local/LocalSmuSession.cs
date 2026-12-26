using ColorVision.Engine.Services.Devices.SMU.Dao;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.Engine.Services.Devices.SMU.Local;

internal sealed class LocalSmuSession : IAsyncDisposable
{
    private const double OverrangeReadingMagnitude = 1e36;
    private const int CommunicationLogCapacity = 256;
    private static readonly log4net.ILog log = log4net.LogManager.GetLogger(typeof(LocalSmuSession));
    private static readonly object OwnersSync = new();
    private static readonly Dictionary<string, LocalSmuSession> Owners = new(StringComparer.OrdinalIgnoreCase);
    private readonly object sync = new();
    private readonly object communicationSync = new();
    private readonly Queue<string> communication = new();
    private long communicationLogVersion;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ILocalSmuNative native;
    private readonly HashSet<SMUChannelType> outputChannels = [];
    private readonly Dictionary<SMUChannelType, long> outputGenerations = [];
    private readonly Dictionary<SMUChannelType, long> readoutGenerations = [];
    private long nextGeneration;
    private CancellationTokenSource lifetime = new();
    private Task? closing;
    private LocalSmuConnection? connection;
    private LocalSmuParameters? lastParameters;
    private int handle = -1;
    private bool disposed, quarantined;
    private LocalSmuFlowLease? flowLease;
    private DeviceStatusType status = DeviceStatusType.Closed;
    internal event Action<DeviceStatusType>? StatusChanged;
    internal DeviceStatusType Status { get { lock (sync) return status; } }
    internal bool IsOpen => Status is DeviceStatusType.Opened or DeviceStatusType.Busy;
    internal string? Endpoint { get { lock (sync) return connection?.Endpoint; } }
    internal string Idn { get; private set; } = string.Empty;
    internal int SweepCapabilities { get; private set; }
    internal int LocalFamily { get; private set; }
    internal long CommunicationLogVersion => Interlocked.Read(ref communicationLogVersion);
    private bool advancedMode;
    private bool legacyReadInvalidated;

    internal LocalSmuSession(ILocalSmuNative? native = null) => this.native = native ?? new LocalSmuNative();
    private void SetStatus(DeviceStatusType value) { lock (sync) status = value; StatusChanged?.Invoke(value); }

    internal void RecordCommunication(string text)
    {
        lock (communicationSync)
        {
            if (communication.Count == CommunicationLogCapacity) communication.Dequeue();
            communication.Enqueue($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {text}");
            Interlocked.Increment(ref communicationLogVersion);
        }
    }

    internal string GetCommunicationLog(out long version)
    {
        lock (communicationSync)
        {
            version = communicationLogVersion;
            return string.Join(Environment.NewLine, communication);
        }
    }

    private T WithCommunicationTrace<T>(Func<T> work)
    {
        using var trace = native.TraceCommunication(RecordCommunication);
        try { return work(); }
        catch (Exception ex) { RecordCommunication(ex.Message); throw; }
    }

    private void CloseWithCommunicationTrace() => WithCommunicationTrace(() => { CloseCore(); return true; });

    internal bool CanApplyReadout(SMUChannelType channel, long? expectedGeneration)
    {
        lock (sync)
        {
            if (!expectedGeneration.HasValue) return !readoutGenerations.ContainsKey(channel);
            return (status is DeviceStatusType.Opened or DeviceStatusType.Busy)
                && readoutGenerations.TryGetValue(channel, out long current) && current == expectedGeneration;
        }
    }

    private static void Check(int code, string operation)
    {
        if (code != 1) throw new InvalidOperationException($"{operation}失败，SDK 返回 {code}。");
    }

    internal Task OpenAsync(LocalSmuConnection config, CancellationToken token = default, object? flowOwner = null) => RunAsync(() => OpenCore(config), token, flowOwner);

    // Called only under the session gate; reserve the destination before releasing the old handle.
    private bool OpenCore(LocalSmuConnection config)
    {
        config.Validate();
        if (handle >= 0 && MatchesOpenSettings(config))
        {
            ApplyNplc(config);
            return true;
        }
        lock (OwnersSync)
        {
            if (Owners.TryGetValue(config.Endpoint, out var owner) && !ReferenceEquals(owner, this)) throw new InvalidOperationException("另一个本地源表正在使用此连接。");
            Owners[config.Endpoint] = this;
        }
        try
        {
            if (handle >= 0) CloseCore(retainedEndpoint: config.Endpoint);
        }
        catch
        {
            if (connection?.Endpoint != config.Endpoint) ReleaseEndpoint(config.Endpoint);
            throw;
        }
        // Each native open has its own connection identity, even when its settings are reused.
        lock (sync) connection = config with { };
        SetStatus(DeviceStatusType.Opening);
        string stage = "打开连接";
        try
        {
            handle = native.Open(config);
            if (handle < 0)
            {
                string hint = config.IsNet ? "请核对 IP 地址和网络连接。" : "请核对连接地址、串口占用和仪器面板波特率，修正后重新连接。";
                throw new InvalidOperationException($"SDK 返回 {handle}。{hint}");
            }
            stage = "设置接线";
            Check(native.SetWiring(handle, config.Is4Wire, config.IsFront), "设置源表接线");
            stage = "设置延时";
            Check(native.SetDelay(handle, config.DelayTime), "设置源表延时");
            var text = new StringBuilder(1024);
            int length = text.Capacity;
            stage = "读取仪器型号";
            Check(native.GetIdn(handle, text, ref length), "读取源表标识");
            Idn = text.ToString();
            stage = "设置积分时间";
            ApplyNplc(config);
            SweepCapabilities = native.GetSweepCapabilities(handle);
            LocalFamily = native.GetLocalFamily(handle);
            SetStatus(DeviceStatusType.Opened);
            return true;
        }
        catch (Exception failure)
        {
            string target = config.IsNet ? $"{config.DeviceType}，{config.DeviceName}，网络" : $"{config.DeviceType}，{config.DeviceName}，{config.BaudRate} baud";
            var reported = new InvalidOperationException($"本地源表连接失败（{target}）。\n失败阶段：{stage}。\n{failure.Message}", failure);
            try { CloseCore(); }
            catch (Exception cleanup) { throw new AggregateException($"{reported.Message}\n连接清理失败：{cleanup.Message}", reported, cleanup); }
            throw reported;
        }
    }

    internal Task<LocalSmuCapture> CaptureAsync(LocalSmuConnection config, LocalSmuParameters parameters, bool scan, bool step,
        bool checkLimits, bool read = false, CancellationToken token = default, object? flowOwner = null)
    {
        parameters = parameters with { SourceValues = parameters.SourceValues?.ToArray() };
        return RunAsync(() =>
        {
            config.Validate();
            if (!read) parameters.Validate(config.DeviceType, scan, checkLimits);
            EnsureConnection(config, reconnect: !read);
            if (read && advancedMode) throw new InvalidOperationException("当前使用本地高级模式，请从本地源表窗口执行测量；切换普通点测后可使用旧读取命令。");
            if (read && legacyReadInvalidated) throw new InvalidOperationException("上次普通采集未完成，请先成功执行一次普通测量，再读取结果。");
            if (read && lastParameters != null) parameters = lastParameters with { IsCloseOutput = false };
            if (read && !Enum.IsDefined(parameters.Channel)) throw new ArgumentException("源表通道无效。");
            SetStatus(DeviceStatusType.Busy);
            Exception? failure = null;
            LocalSmuCapture? capture = null;
            try
            {
                // Failed setup can leave the SDK source mode and the previous reading out of sync.
                if (!read) legacyReadInvalidated = true;
                SelectChannel(parameters.Channel);
                if (!read) Check(native.SetSource(handle, parameters.IsSourceV), "设置源类型");
                if (!read) ApplyNplc(config);
                // Apply each request's delay under the session lock; an override must not leak
                // into a later node or a manual measurement that inherits the device setting.
                if (!read) Check(native.SetDelay(handle, parameters.MeasureDelayMs ?? config.DelayTime), "设置源表测量延时");
                if (scan) log.Info($"本地源表扫描开始：{CaptureContext(config, parameters, scan, read)}");
                // A failing or canceled native call may already have enabled the selected output.
                long generation = BeginOutputOperation(parameters.Channel);
                var watch = Stopwatch.StartNew();
                double[] voltages = new double[scan ? parameters.Points : 1], currents = new double[scan ? parameters.Points : 1];
                if (scan) Check(parameters.IsListSweep
                    ? native.List(handle, parameters, parameters.SourceValues!, voltages, currents)
                    : native.Sweep(handle, parameters, voltages, currents), "源表扫描");
                else if (read) Check(native.Read(handle, ref voltages[0], ref currents[0]), "读取源表");
                else Check(native.Measure(handle, parameters, step, ref voltages[0], ref currents[0]), "源表测量");
                token.ThrowIfCancellationRequested();
                lock (sync) lifetime.Token.ThrowIfCancellationRequested();
                for (int index = 0; index < currents.Length; index++)
                {
                    currents[index] = ValidateAndConvertCurrent(voltages[index], currents[index], index);
                }
                capture = new LocalSmuCapture(parameters, voltages, currents, (int)Math.Min(watch.ElapsedMilliseconds, int.MaxValue), scan) { Generation = generation };
            }
            catch (Exception ex)
            {
                failure = ex is OperationCanceledException ? ex
                    : new InvalidOperationException($"{ex.Message}\n{CaptureContext(config, parameters, scan, read)}", ex);
            }
            try
            {
                if (failure != null || parameters.IsCloseOutput) CloseChannel(parameters.Channel);
            }
            catch (Exception cleanup)
            {
                SetStatus(DeviceStatusType.Unknown);
                throw failure == null ? cleanup : new AggregateException(failure, cleanup);
            }
            finally { if (Status == DeviceStatusType.Busy) SetStatus(DeviceStatusType.Opened); }
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            if (!read)
            {
                lastParameters = parameters;
                advancedMode = false;
                legacyReadInvalidated = false;
            }
            lock (sync) readoutGenerations[parameters.Channel] = capture!.Generation;
            return capture!;
            }, token, flowOwner);
    }

    private void ApplyNplc(LocalSmuConnection config)
    {
        if (config.DeviceType is cvColorVision.Pss_Type.Keithley_2400 or cvColorVision.Pss_Type.Keithley_2600)
            Check(native.SetNplc(handle, config.Nplc, config.DeviceType), "设置源表积分时间");
    }

    private static string CaptureContext(LocalSmuConnection config, LocalSmuParameters parameters, bool scan, bool read)
    {
        string transport = config.IsNet ? "网络" : $"串口 {config.BaudRate} baud";
        string sourceUnit = parameters.IsSourceV ? "V" : "mA";
        string limitUnit = parameters.IsSourceV ? "mA" : "V";
        string operation = read ? "读取" : scan ? parameters.IsListSweep ? "列表扫描" : "线性扫描" : "点测";
        string source = scan
            ? FormattableString.Invariant($"起点={parameters.BeginValue:G17} {sourceUnit}，终点={parameters.EndValue:G17} {sourceUnit}，点数={parameters.Points}")
            : FormattableString.Invariant($"源值={parameters.MeasureValue:G17} {sourceUnit}");
        string range = parameters.IsAutoRng ? "自动量程"
            : FormattableString.Invariant($"SDK 源量程={parameters.SrcRng:G17}，限量程={parameters.LmtRng:G17}");
        return FormattableString.Invariant($"{config.DeviceType}，{config.DeviceName}，{transport}，通道={parameters.Channel}，{operation}；{source}，保护={parameters.LimitValue:G17} {limitUnit}，延时={parameters.MeasureDelayMs ?? config.DelayTime:G17} ms，NPLC={config.Nplc:G17}，{range}。");
    }

    internal Task CloseOutputAsync(SMUChannelType channel, CancellationToken token = default, long? expectedGeneration = null, object? flowOwner = null) => RunAsync(() =>
    {
        if (handle < 0) throw new InvalidOperationException("请先打开本地源表。");
        // A discarded flow result must not switch off a later measurement on the same channel.
        if (expectedGeneration.HasValue && (!outputGenerations.TryGetValue(channel, out long current) || current != expectedGeneration)) return false;
        CloseOutputCore(channel);
        return true;
    }, token, flowOwner);

    internal Func<Task> CapturePostProcessCloseOutput(SMUChannelType channel, Func<bool> ownsDevice)
    {
        LocalSmuConnection? source;
        long generation;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (connection == null && status == DeviceStatusType.Closed && !quarantined)
                return () => Task.CompletedTask;
            source = connection;
            generation = outputGenerations.GetValueOrDefault(channel);
        }

        return () => RunAsync(() =>
        {
            if (!ownsDevice() || handle < 0 || source == null || !ReferenceEquals(connection, source)
                || outputGenerations.GetValueOrDefault(channel) != generation)
                throw new InvalidOperationException("本地源表的连接或通道输出已变更。");

            CloseOutputCore(channel);
            return true;
        }, CancellationToken.None);
    }

    private void CloseOutputCore(SMUChannelType channel)
    {
        try { CloseChannel(channel); }
        catch { SetStatus(DeviceStatusType.Unknown); throw; }
        SetStatus(DeviceStatusType.Opened);
    }

    internal Task<LocalSmuCapture> CaptureAdvancedAsync(LocalSmuConnection config, LocalSmuSettings settings, bool checkLimits,
        CancellationToken token = default, object? flowOwner = null, Action<IReadOnlyList<LocalSmuPulsePoint>>? pulseProgress = null)
    {
        settings = settings.Clone();
        config.Validate();
        settings.Validate(config.DeviceType, checkLimits);
        double[] sources = settings.SourceValues(), limits = settings.Limits(sources.Length);
        return RunAsync(() =>
        {
            EnsureConnection(config, reconnect: true);
            if (LocalFamily == 0) throw new NotSupportedException("当前 DLL 或仪器命令集不支持本地高级源表功能；请核对实际型号并更新 DLL。");
            settings.ValidateFamily(LocalFamily);
            SelectChannel(settings.Channel);
            SetStatus(DeviceStatusType.Busy);
            long generation = BeginOutputOperation(settings.Channel);
            try
            {
                double[] v = new double[sources.Length], i = new double[sources.Length], r = new double[sources.Length];
                int[] status = new int[sources.Length];
                var watch = Stopwatch.StartNew();
                advancedMode = true;
                bool measured = settings.Operation != SmuOperation.SourceOnly;
                bool includeTimestamps = measured && LocalFamily == 4 && settings.Waveform == SmuWaveform.Pulse;
                double[]? timestamps;
                using (includeTimestamps && pulseProgress != null ? native.ObservePulseReadback(points =>
                {
                    if (!token.IsCancellationRequested) pulseProgress(points);
                }) : null)
                    timestamps = native.ExecuteAdvanced(handle, settings, sources, limits, v, i, r, status, includeTimestamps);
                token.ThrowIfCancellationRequested();
                lock (sync) lifetime.Token.ThrowIfCancellationRequested();
                if (measured)
                    for (int index = 0; index < i.Length; index++) i[index] = ValidateAndConvertCurrent(v[index], i[index], index);
                if (timestamps != null) ValidateTimestamps(timestamps, sources.Length);
                var parameters = new LocalSmuParameters { Channel = settings.Channel, IsSourceV = settings.IsSourceV,
                    MeasureValue = sources[^1], LimitValue = settings.Limit, BeginValue = sources[0], EndValue = sources[^1],
                    SourceValues = sources, Points = sources.Length, IsCloseOutput = settings.CloseOutput, AdvancedSettings = settings };
                lastParameters = null;
                if (settings.CloseOutput) ConfirmOutputClosed(settings.Channel);
                var capture = new LocalSmuCapture(parameters, measured ? v : [], measured ? i : [],
                    (int)Math.Min(watch.ElapsedMilliseconds, int.MaxValue), measured && sources.Length > 1)
                { Generation = generation, Details = new(settings, sources,
                    measured ? r.Select(value => double.IsFinite(value) && Math.Abs(value) < 1e36 ? (double?)value : null).ToArray() : [],
                    measured ? status : [], settings.Waveform == SmuWaveform.DC ? "DC" : LocalFamily == 1 ? "2400-SDM-Approximate" : LocalFamily == 2 ? "2430-Pulse" : "2600-Timer")
                    { RelativeTimestampsSeconds = timestamps } };
                lock (sync) readoutGenerations[settings.Channel] = generation;
                return capture;
            }
            catch (Exception failure)
            {
                try { CloseChannel(settings.Channel); }
                catch (Exception cleanup)
                {
                    SetStatus(DeviceStatusType.Unknown);
                    throw new AggregateException("本地源表高级操作失败，关闭输出也失败。", failure, cleanup);
                }
                throw;
            }
            finally { if (Status == DeviceStatusType.Busy) SetStatus(DeviceStatusType.Opened); }
        }, token, flowOwner);
    }

    private static double ValidateAndConvertCurrent(double voltage, double amperes, int index)
    {
        if (!double.IsFinite(voltage) || !double.IsFinite(amperes))
            throw new InvalidOperationException($"源表返回了无效测量数据（第 {index + 1} 点）。");

        double milliamps = amperes * 1000;
        if (Math.Abs(voltage) >= OverrangeReadingMagnitude)
            throw new InvalidOperationException($"源表电压测量超量程（第 {index + 1} 点），请核对电压量程。");
        if (Math.Abs(amperes) >= OverrangeReadingMagnitude || !float.IsFinite((float)milliamps))
            throw new InvalidOperationException($"源表电流测量超量程（第 {index + 1} 点），请核对电流量程。");
        return milliamps;
    }

    private static void ValidateTimestamps(double[] timestamps, int expectedCount)
    {
        if (timestamps.Length != expectedCount || timestamps[0] != 0)
            throw new InvalidOperationException("源表返回的脉冲采样时间与测量点数不一致，或首点时间不为零。");
        for (int index = 0; index < timestamps.Length; index++)
            if (!double.IsFinite(timestamps[index]) || timestamps[index] >= OverrangeReadingMagnitude || (index > 0 && timestamps[index] < timestamps[index - 1]))
                throw new InvalidOperationException($"源表返回无效的脉冲采样时间（第 {index + 1} 点）。");
    }

    internal Task CloseAdvancedOutputAsync(LocalSmuSettings settings, CancellationToken token, object? owner)
    {
        settings = settings.Clone();
        return RunAsync(() =>
        {
            // Always close the existing handle, even after the saved connection settings change.
            if (handle < 0) throw new InvalidOperationException("请先打开本地源表。");
            if (!Enum.IsDefined(settings.Channel) || !Enum.IsDefined(settings.OffMode)) throw new ArgumentException("关闭输出的通道或状态无效。");
            SelectChannel(settings.Channel);
            try
            {
                Check(native.CloseAdvancedOutput(handle, (int)settings.Channel, (int)settings.OffMode), "设置关闭状态并关闭源表输出");
                ConfirmOutputClosed(settings.Channel);
                SetStatus(DeviceStatusType.Opened); return true;
            }
            catch { SetStatus(DeviceStatusType.Unknown); throw; }
        }, token, owner);
    }

    internal async Task<LocalSmuFlowLease> AcquireFlowLeaseAsync(object owner, Func<bool> failed, CancellationToken token = default)
    {
        LocalSmuFlowLease? created = null;
        try
        {
            return await RunAsync(() =>
            {
                lock (sync) return flowLease ??= created = new LocalSmuFlowLease(this, owner, failed);
            }, token, owner).ConfigureAwait(false);
        }
        catch
        {
            // Cancellation may win after the reservation was created but before its caller can register it.
            lock (sync) if (created != null && ReferenceEquals(flowLease, created)) flowLease = null;
            throw;
        }
    }

    internal Task ReleaseFlowLeaseAsync(LocalSmuFlowLease lease, bool failed) => RunAsync(() =>
    {
        lock (sync) if (!ReferenceEquals(flowLease, lease)) return false;
        try
        {
            List<Exception> failures = [];
            foreach (var channel in lease.Channels)
            {
                if (!(failed || channel.Value) || !outputChannels.Contains(channel.Key)) continue;
                try { CloseChannel(channel.Key); }
                catch (Exception ex) { failures.Add(ex); }
            }
            if (failures.Count != 0) throw new AggregateException("本地源表流程输出关闭失败。", failures);
            return true;
        }
        catch { SetStatus(DeviceStatusType.Unknown); throw; }
        finally { lock (sync) if (ReferenceEquals(flowLease, lease)) flowLease = null; }
    }, CancellationToken.None, lease.Owner);

    private void EnsureFlowOwner(object? owner)
    {
        if (flowLease != null && !ReferenceEquals(flowLease.Owner, owner))
            throw new InvalidOperationException("源表正在被流程使用，请等待流程结束后再操作。");
    }

    private bool MatchesOpenSettings(LocalSmuConnection config) => connection is { } opened
        && opened.IsNet == config.IsNet && opened.DeviceName == config.DeviceName
        && opened.DeviceType == config.DeviceType && (config.IsNet || opened.BaudRate == config.BaudRate)
        && opened.Is4Wire == config.Is4Wire && opened.IsFront == config.IsFront;

    private void EnsureConnection(LocalSmuConnection config, bool reconnect)
    {
        if (handle < 0) throw new InvalidOperationException("请先打开本地源表。");
        if (MatchesOpenSettings(config)) return;
        // A reconnect loses the instrument's previous reading; never reopen just to read that result.
        if (!reconnect) throw new InvalidOperationException("源表连接或接线配置已更改，请先执行一次测量以自动重连，再读取结果。");
        OpenCore(config);
    }
    private void SelectChannel(SMUChannelType channel)
    {
        if (!Enum.IsDefined(channel)) throw new ArgumentException("源表通道无效。");
        Check(native.SetChannel(handle, channel == SMUChannelType.A), "选择源表通道");
    }
    private long BeginOutputOperation(SMUChannelType channel)
    {
        outputChannels.Add(channel);
        long generation = ++nextGeneration;
        lock (sync) outputGenerations[channel] = generation;
        return generation;
    }

    private void CloseChannel(SMUChannelType channel)
    {
        SelectChannel(channel);
        Check(native.CloseOutput(handle), "关闭源表输出");
        ConfirmOutputClosed(channel);
    }

    private void ConfirmOutputClosed(SMUChannelType channel)
    {
        outputChannels.Remove(channel);
        lock (sync)
        {
            outputGenerations.Remove(channel);
            readoutGenerations.Remove(channel);
        }
    }

    private async Task<T> RunAsync<T>(Func<T> work, CancellationToken token, object? flowOwner = null)
    {
        CancellationTokenSource linked;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (closing is { IsCompleted: false }) throw new InvalidOperationException("源表正在关闭，请等待关闭完成。");
            if (quarantined) throw new InvalidOperationException("源表释放失败，请重启程序后再连接。");
            linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        }
        using (linked)
        {
            await gate.WaitAsync(linked.Token).ConfigureAwait(false);
            bool started = false;
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                lock (sync) EnsureFlowOwner(flowOwner);
                // Do not abandon a blocking native call: keep the handle and endpoint lease until it returns.
                started = true;
                T result = await Task.Run(() => WithCommunicationTrace(work), CancellationToken.None).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) when (started)
            {
                try { await Task.Run(CloseWithCommunicationTrace, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception cleanup) { throw new AggregateException("源表取消后的释放失败。", cleanup); }
                throw;
            }
            finally { gate.Release(); }
        }
    }

    internal Task CloseAsync(object? flowOwner = null, bool force = false)
    {
        lock (sync)
        {
            if (!force) EnsureFlowOwner(flowOwner);
            if (closing is { IsCompleted: false }) return closing;
            lifetime.Cancel();
            closing = CloseAfterWorkAsync();
            return closing;
        }
    }
    private async Task CloseAfterWorkAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { await Task.Run(CloseWithCommunicationTrace).ConfigureAwait(false); }
        finally
        {
            lock (sync) { lifetime.Dispose(); lifetime = new CancellationTokenSource(); }
            gate.Release();
        }
    }
    private void CloseCore(string? retainedEndpoint = null)
    {
        SetStatus(DeviceStatusType.Closing);
        List<Exception> failures = [];
        foreach (var channel in outputChannels.ToArray())
        {
            try { CloseChannel(channel); }
            catch (Exception ex) { failures.Add(ex); }
        }
        if (handle >= 0)
        {
            try { Check(native.Close(handle), "关闭源表连接"); handle = -1; }
            catch (Exception ex) { failures.Add(ex); }
        }
        if (failures.Count != 0)
        {
            quarantined = true;
            SetStatus(DeviceStatusType.Unknown);
            throw new AggregateException("源表输出或连接释放失败。", failures);
        }
        if (connection is { } opened && opened.Endpoint != retainedEndpoint) ReleaseEndpoint(opened.Endpoint);
        lock (sync) { connection = null; readoutGenerations.Clear(); }
        Idn = string.Empty;
        SweepCapabilities = 0;
        LocalFamily = 0;
        lastParameters = null;
        advancedMode = false;
        legacyReadInvalidated = false;
        SetStatus(DeviceStatusType.Closed);
    }

    private void ReleaseEndpoint(string endpoint)
    {
        lock (OwnersSync)
            if (Owners.TryGetValue(endpoint, out var owner) && ReferenceEquals(owner, this)) Owners.Remove(endpoint);
    }
    public async ValueTask DisposeAsync()
    {
        lock (sync) { if (disposed) return; disposed = true; }
        await CloseAsync(force: true).ConfigureAwait(false);
    }
}

// This lease belongs to the entire flow, so the source stays on while downstream instruments measure.
internal sealed class LocalSmuFlowLease(LocalSmuSession session, object owner, Func<bool> failed) : IDisposable
{
    private readonly object sync = new();
    private readonly Dictionary<SMUChannelType, bool> channels = [];
    private bool disposed;
    internal object Owner => owner;
    internal KeyValuePair<SMUChannelType, bool>[] Channels { get { lock (sync) return channels.ToArray(); } }

    internal void ConfigureChannel(SMUChannelType channel, bool closeOnFinish)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            channels[channel] = closeOnFinish || channels.GetValueOrDefault(channel);
        }
    }

    public void Dispose()
    {
        lock (sync) { if (disposed) return; disposed = true; }
        try { session.ReleaseFlowLeaseAsync(this, failed()).GetAwaiter().GetResult(); }
        catch (Exception ex) { MQTTServiceBase.log.Error("本地源表流程输出清理失败", ex); }
    }
}
