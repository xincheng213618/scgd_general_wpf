using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.Engine.Services.Devices.CfwPort.Local;

internal sealed record LocalCfwPortConnection(string PortName, int BaudRate, int Timeout, int RetryCount, int Ports, int Delay)
{
    internal static LocalCfwPortConnection From(ConfigCfwPort config) => new(config.SzComName?.Trim().ToUpperInvariant() ?? string.Empty,
        config.BaudRate, config.Timeout, config.RetryCount, config.Ports, config.Delay);

    internal void Validate()
    {
        if (!PortName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || !int.TryParse(PortName.AsSpan(3), out int number) || number <= 0)
            throw new ArgumentException("请选择有效的滤色轮串口，例如 COM12。");
        if (BaudRate <= 0 || Timeout <= 0 || RetryCount < 0 || Delay < 0 || Ports is not (6 or 12))
            throw new ArgumentException("滤色轮波特率和超时必须大于零，重试次数和延时不能为负数，孔位数量须为 6 或 12。");
    }
}

internal sealed class LocalCfwPortOpenException(LocalCfwPortConnection config, Exception error)
    : InvalidOperationException($"无法连接本地滤色轮 {config.PortName}（{config.BaudRate} baud）。{error.Message}", error);

internal sealed class LocalCfwPortSession(ILocalCfwPortTransport? transport = null) : IAsyncDisposable
{
    private static readonly Dictionary<string, LocalCfwPortSession> Owners = new(StringComparer.OrdinalIgnoreCase);
    internal static void EnsureNotLocallyOwned(string endpoint)
    {
        lock (Owners)
            if (Owners.ContainsKey(endpoint)) throw new InvalidOperationException("本地滤色轮或光谱 ND 正在使用此串口，请先关闭本地连接。");
    }
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ILocalCfwPortTransport transport = transport ?? new LocalCfwPortTransport();
    private volatile bool cameraCaptureActive;
    // Publish physical readbacks synchronously. A camera operation may need them before the UI processes its events.
    private readonly object historySync = new();
    private long[] confirmedOrder = [];
    private long sequence;
    internal event Action<int>? CameraPositionConfirmed;
    private LocalCfwPortConnection? connection;
    private volatile bool disposed;
    private bool quarantined;
    internal event Action<DeviceStatusType>? StatusChanged;
    internal string? Endpoint => connection?.PortName;

    internal int? LastConfirmedInRange(int startInclusive, int endExclusive)
    {
        lock (historySync)
        {
            if (disposed) return null;
            int? last = null;
            long newest = 0;
            int end = Math.Min(endExclusive, confirmedOrder.Length);
            for (int port = Math.Max(startInclusive, 0); port < end; port++)
            {
                if (confirmedOrder[port] <= newest) continue;
                newest = confirmedOrder[port];
                last = port;
            }
            return last;
        }
    }

    private void RecordConfirmation(int port)
    {
        lock (historySync) confirmedOrder[port] = ++sequence;
    }

    private void SetStatus(DeviceStatusType value)
    {
        foreach (var handler in StatusChanged?.GetInvocationList() ?? Array.Empty<Delegate>())
        {
            try { ((Action<DeviceStatusType>)handler)(value); }
            catch (Exception error) { MQTTServiceBase.log.Error("本地滤色轮状态订阅失败。", error); }
        }
    }

    internal async Task<int?> ExecuteAsync(string operation, LocalCfwPortConnection config, int? port = null, bool autoConnect = false, CancellationToken token = default)
    {
        int? result = await RunExclusiveAsync(() => ExecuteCore(operation, config, port, autoConnect, token), token).ConfigureAwait(false);
        if (operation != "Open") token.ThrowIfCancellationRequested();
        return result;
    }

    private async Task<T> RunExclusiveAsync<T>(Func<T> command, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (cameraCaptureActive) throw new InvalidOperationException("相机正在使用本地滤色轮，请等待采集完成。");
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            token.ThrowIfCancellationRequested();
            // Cancellation must never close the serial port while a blocking command still uses it.
            return await Task.Run(command, CancellationToken.None).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    internal Task<(string Reply, int? Port)> DiagnoseAsync(string command, LocalCfwPortConnection config) =>
        RunExclusiveAsync<(string, int?)>(() =>
        {
            RequireConnection(config);
            SetStatus(DeviceStatusType.Busy);
            try
            {
                if (command != "RESET") return (transport.Diagnostic(command, config.Timeout), null);

                // Both wheels can move. Never restore from a pre-reset observation, even if NOW times out.
                lock (historySync) Array.Clear(confirmedOrder);
                transport.Diagnostic(command, config.Timeout);
                int actual = ReadInitialPosition(config, CancellationToken.None, afterReset: true);
                RecordConfirmation(actual);
                return (string.Empty, actual);
            }
            finally { SetStatus(DeviceStatusType.Opened); }
        }, CancellationToken.None);

    private void RequireConnection(LocalCfwPortConnection config)
    {
        if (quarantined || connection == null) throw new InvalidOperationException("请先连接本地滤色轮。");
        if (connection != config) throw new InvalidOperationException("滤色轮配置已改变，请关闭连接后重新连接。");
    }

    private int? ExecuteCore(string operation, LocalCfwPortConnection config, int? port, bool autoConnect, CancellationToken token)
    {
        if (quarantined) throw new InvalidOperationException("滤色轮释放失败，请重启程序后再连接。");
        if (operation == "Close") { CloseCore(); return null; }
        if (operation is not ("Open" or "SetPort" or "GetPort")) throw new NotSupportedException($"本地滤色轮不支持 {operation}。");
        config.Validate();
        if (operation == "SetPort" && (!port.HasValue || port < 0 || port >= config.Ports)) throw new ArgumentOutOfRangeException(nameof(port), "滤色轮孔位超出配置范围。");
        if (operation == "Open") return OpenCore(config, token);
        if (autoConnect && connection == null) OpenCore(config, token);
        RequireConnection(config);

        SetStatus(DeviceStatusType.Busy);
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                int actual = -1;
                Exception? failure = null;
                string step = "切位";
                try
                {
                    if (operation == "SetPort")
                    {
                        transport.SetPort(port!.Value, config.Timeout);
                        if (config.Delay != 0) token.WaitHandle.WaitOne(config.Delay);
                        token.ThrowIfCancellationRequested();
                    }
                    step = "NOW 读位";
                    actual = transport.ReadPort(config.Timeout);
                }
                catch (Exception error) when (error is TimeoutException or IOException) { failure = error; }

                token.ThrowIfCancellationRequested();
                if (actual >= 0 && actual < config.Ports && (operation != "SetPort" || actual == port))
                {
                    RecordConfirmation(actual);
                    return actual;
                }
                if (attempt < config.RetryCount)
                {
                    if (failure is TimeoutException)
                        MQTTServiceBase.log.Warn($"本地滤色轮 {config.PortName} {step}超时（{config.Timeout} ms），准备重试 {attempt + 1}/{config.RetryCount}。");
                    continue;
                }

                string detail = failure is TimeoutException
                    ? $"{step}超时（{config.Timeout} ms）。"
                    : failure?.Message ?? $"实际孔位 {actual}。";
                string action = operation == "SetPort" ? $"定位到孔位 {port}" : "读位";
                throw new InvalidOperationException($"滤色轮 {config.PortName} {action}失败，{detail} 共尝试 {attempt + 1L} 次。", failure);
            }
        }
        finally { SetStatus(DeviceStatusType.Opened); }
    }

    private int? OpenCore(LocalCfwPortConnection config, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (connection != null)
        {
            if (connection == config) return null;
            throw new InvalidOperationException("滤色轮已连接，请先关闭再修改连接配置。");
        }
        lock (Owners)
        {
            if (Owners.TryGetValue(config.PortName, out var owner) && !ReferenceEquals(owner, this))
                throw new InvalidOperationException($"另一个本地滤色轮正在使用 {config.PortName}。");
            Owners[config.PortName] = this;
        }
        connection = config;
        SetStatus(DeviceStatusType.Opening);
        try
        {
            token.ThrowIfCancellationRequested();
            transport.Open(config);
            int port = ReadInitialPosition(config, token);
            lock (historySync)
            {
                confirmedOrder = new long[config.Ports];
                confirmedOrder[port] = sequence = 1;
            }
            SetStatus(DeviceStatusType.Opened);
            return port;
        }
        catch (Exception error)
        {
            CloseCore();
            token.ThrowIfCancellationRequested();
            if (error is OperationCanceledException) throw;
            throw new LocalCfwPortOpenException(config, error);
        }
    }

    // Hold the same gate across exposure, all channels and restoration. The service reservation
    // prevents new commands from entering; the gate also protects against closing the serial handle.
    internal LocalCameraWheelLease ReserveCameraCapture(LocalCfwPortConnection config, IDisposable reservation)
    {
        if (!gate.Wait(0)) throw new InvalidOperationException("本地滤色轮正在执行其他命令。");
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (quarantined || connection == null || connection != config)
                throw new InvalidOperationException("请核对本地滤色轮配置并重新连接滤色轮。");
            var lease = new LocalCameraWheelLease(ExecuteCameraCommand, () =>
            {
                cameraCaptureActive = false;
                gate.Release();
                reservation.Dispose();
            });
            cameraCaptureActive = true;
            return lease;
        }
        catch { gate.Release(); throw; }
    }

    private int ExecuteCameraCommand(int? target)
    {
        if (disposed || quarantined || connection == null) throw new InvalidOperationException("本地滤色轮已关闭。");
        if (target is < 0 || target >= connection.Ports) throw new ArgumentOutOfRangeException(nameof(target), "滤色轮孔位超出配置范围。");
        if (target.HasValue)
        {
            transport.SetPort(target.Value, connection.Timeout);
            if (connection.Delay > 0) Thread.Sleep(connection.Delay);
        }
        int position = transport.ReadPort(connection.Timeout);
        if (position < 0 || position >= connection.Ports || (target.HasValue && position != target))
            throw new InvalidOperationException($"相机请求孔位 {target}，滤轮实际返回 {position}。");
        RecordConfirmation(position);
        CameraPositionConfirmed?.Invoke(position);
        return position;
    }

    private int ReadInitialPosition(LocalCfwPortConnection config, CancellationToken token, bool afterReset = false)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            // Give the controller time to reinitialize. Retry NOW only, never replay RESET.
            if (afterReset) Thread.Sleep(1000);
            int? port = null;
            TimeoutException? timeout = null;
            try { port = transport.ReadPort(config.Timeout); }
            catch (TimeoutException error) { timeout = error; }

            token.ThrowIfCancellationRequested();
            if (port is int actual && actual >= 0 && actual < config.Ports
                && (!afterReset || actual == 0 || attempt >= config.RetryCount)) return actual;
            if (attempt < config.RetryCount) continue;

            string detail = timeout != null
                ? "等待 NOW 孔位回包超时。"
                : $"NOW 返回无效孔位 {port}，有效范围为 0–{config.Ports - 1}。";
            throw new InvalidOperationException($"{detail} 共尝试 {attempt + 1L} 次。", timeout);
        }
    }

    private void CloseCore()
    {
        if (connection != null)
        {
            lock (historySync) confirmedOrder = [];
            SetStatus(DeviceStatusType.Closing);
            try { transport.Close(); }
            catch (Exception error)
            {
                quarantined = true;
                throw new InvalidOperationException($"释放滤色轮失败（{connection.PortName}）。", error);
            }

            lock (Owners) Owners.Remove(connection.PortName);
            connection = null;
        }
        SetStatus(DeviceStatusType.Closed);
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        await gate.WaitAsync().ConfigureAwait(false);
        try { if (!quarantined) await Task.Run(CloseCore).ConfigureAwait(false); }
        finally { gate.Release(); }
    }
}
