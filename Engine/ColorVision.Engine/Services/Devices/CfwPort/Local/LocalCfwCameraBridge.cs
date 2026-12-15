using System;
using System.IO;
using System.IO.Ports;
using System.Threading;

namespace ColorVision.Engine.Services.Devices.CfwPort.Local;

internal interface ILocalCfwCameraPort : IDisposable
{
    // Zero means disconnected. A new positive value identifies each DTR assertion across the virtual pair.
    int? PeerSession { get; }
    void Open(string portName, int baudRate);
    int ReadByte();
    void WriteByte(byte value);
}

internal sealed class SerialCfwCameraPort : ILocalCfwCameraPort
{
    private readonly SerialPort serial = new()
    {
        Handshake = Handshake.None, DtrEnable = true, RtsEnable = false,
        ReadTimeout = 100, WriteTimeout = 500
    };
    private int generation;
    private int current;
    private readonly object pins = new();

    public void Open(string portName, int baudRate)
    {
        serial.PortName = portName;
        serial.BaudRate = baudRate;
        serial.PinChanged += PinChanged;
        serial.Open();
        serial.DiscardInBuffer();
    }

    // Notice a disconnect even during a blocking physical move. Only the reader writes to the camera.
    private void PinChanged(object sender, SerialPinChangedEventArgs args)
    {
        if (args.EventType != SerialPinChange.DsrChanged) return;
        try { _ = PeerSession; }
        catch (Exception e) when (e is IOException or InvalidOperationException) { /* Reader handles port loss. */ }
    }

    public int? PeerSession
    {
        get
        {
            lock (pins)
            {
                if (!serial.DsrHolding) current = 0;
                else if (current == 0) current = ++generation;
                return current;
            }
        }
    }

    public int ReadByte() => serial.ReadByte();
    public void WriteByte(byte value) => serial.BaseStream.WriteByte(value);
    public void Dispose()
    {
        serial.PinChanged -= PinChanged;
        serial.Dispose();
    }
}

// The CV SDK expects a greeting, single-byte position commands and ASCII NOW queries.
// Keep framing and replies on one worker, independent of the UI dispatcher and the physical serial reader.
internal sealed class LocalCfwCameraBridge(ILocalCfwCameraPort port, Func<int?, CancellationToken, int> forward) : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private Thread? reader;

    internal void Open(string name, int baudRate, int count)
    {
        try
        {
            port.Open(name, baudRate);
            reader = new Thread(() => Listen(name, count)) { IsBackground = true, Name = $"CfwCamera-{name}" };
            reader.Start();
            MQTTServiceBase.log.Info($"本地滤色轮相机兼容串口 {name} 已打开，等待相机连接。");
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"无法打开相机兼容串口 {name}，请检查虚拟串口对和端口占用。{e.Message}", e);
        }
    }

    private void Listen(string name, int count)
    {
        try
        {
            int? peer = null;
            int prefix = 0;
            long lastByte = 0;
            while (!stop.IsCancellationRequested)
            {
                int? session = port.PeerSession;
                if (peer != session)
                {
                    peer = session;
                    prefix = 0;
                    if (peer > 0)
                    {
                        // This is the controller's ready byte, NOT a request to move to ND0.
                        port.WriteByte((byte)'0');
                        MQTTServiceBase.log.Info($"相机兼容串口 {name} 已发送连接握手。");
                    }
                }
                int input;
                try { input = port.ReadByte(); }
                catch (TimeoutException) { continue; }
                if (input < 0) throw new EndOfStreamException("相机兼容串口已断开。");
                if (stop.IsCancellationRequested || peer == 0 || peer != port.PeerSession) continue;
                long now = Environment.TickCount64;
                if (now - lastByte > 500) prefix = 0;
                lastByte = now;
                if (input == 'N') { prefix = 1; continue; }
                if (prefix == 1 && input == 'O') { prefix = 2; continue; }
                bool query = prefix == 2 && input == 'W';
                prefix = 0;
                if (!query && (input < '0' || input >= '0' + count)) continue;

                int actual;
                try { actual = forward(query ? null : input - '0', stop.Token); }
                catch (Exception e) when (e is TimeoutException or IOException or InvalidOperationException)
                {
                    // No success byte on a rejected command, timeout or failed readback.
                    MQTTServiceBase.log.Warn($"相机兼容串口 {name} 请求失败：{e.Message}");
                    continue;
                }
                if (!stop.IsCancellationRequested && peer == port.PeerSession && Environment.TickCount64 - now < 2000)
                    port.WriteByte((byte)('0' + actual));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception e) { MQTTServiceBase.log.Error($"相机兼容串口 {name} 已停止，请重新连接本地滤色轮。", e); }
    }

    public void Dispose()
    {
        stop.Cancel();
        if (reader?.IsAlive == true) reader.Join();
        try { port.Dispose(); }
        finally { stop.Dispose(); }
    }
}
