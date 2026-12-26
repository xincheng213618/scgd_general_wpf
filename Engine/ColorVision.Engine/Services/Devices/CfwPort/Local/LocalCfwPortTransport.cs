using System;
using System.IO;
using System.IO.Ports;
using System.Text;

namespace ColorVision.Engine.Services.Devices.CfwPort.Local;

internal interface ILocalCfwPortTransport
{
    void Open(LocalCfwPortConnection config);
    void Close();
    void SetPort(int port, int timeout);
    int ReadPort(int timeout);
    string Diagnostic(string command, int timeout);
}

internal sealed class LocalCfwPortTransport : ILocalCfwPortTransport
{
    private SerialPort? serialPort;

    public void Open(LocalCfwPortConnection config)
    {
        serialPort = CreateSerialPort(config);
        serialPort.Open();
    }

    // Match the standalone FilterWheel service's serial control lines.
    internal static SerialPort CreateSerialPort(LocalCfwPortConnection config) =>
        new(config.PortName, config.BaudRate, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            DtrEnable = false,
            RtsEnable = false
        };

    public void Close()
    {
        serialPort?.Dispose();
        serialPort = null;
    }

    public void SetPort(int port, int timeout)
    {
        serialPort!.DiscardInBuffer();
        // The wheel uses one byte for all positions: '0' plus the zero-based index.
        Exchange(serialPort.BaseStream, [(byte)('0' + port)], timeout);
    }

    public int ReadPort(int timeout)
    {
        serialPort!.DiscardInBuffer();
        return ReadPosition(serialPort.BaseStream, timeout);
    }

    internal static int ReadPosition(Stream stream, int timeout) => Exchange(stream, "NOW"u8, timeout) - '0';

    public string Diagnostic(string command, int timeout)
    {
        serialPort!.DiscardInBuffer();
        return ExchangeDiagnostic(serialPort.BaseStream, command, timeout);
    }

    internal static string ExchangeDiagnostic(Stream stream, string command, int timeout)
    {
        ReadOnlySpan<byte> request = command switch
        {
            "VRS" => "VRS"u8,
            "MXP" => "MXP"u8,
            "RESET" => "RESET"u8,
            _ => throw new NotSupportedException(command)
        };
        stream.WriteTimeout = timeout;
        stream.Write(request);
        // RESET has no synchronous position reply. The session probes NOW after the wheel restarts.
        if (command == "RESET") return string.Empty;

        // Keep the controller's actual reply, including leading zeroes. Firmware revisions
        // can use different lengths and need not terminate the reply with a newline.
        Span<byte> buffer = stackalloc byte[32];
        int count = 0;
        stream.ReadTimeout = timeout;
        while (count < buffer.Length)
        {
            int value;
            try { value = stream.ReadByte(); }
            catch (TimeoutException) when (count > 0) { break; }
            if (value < 0) throw new EndOfStreamException("串口已断开。");
            if (value is '\r' or '\n' or 0) break;
            buffer[count++] = (byte)value;
            if (count == 1) stream.ReadTimeout = Math.Min(timeout, 150);
        }
        if (count == 0) throw new InvalidDataException($"{command} 返回空数据。");
        var reply = buffer[..count];
        return reply.ContainsAnyExceptInRange((byte)0x20, (byte)0x7e)
            ? $"0x{Convert.ToHexString(reply)}" : Encoding.ASCII.GetString(reply);
    }

    private static int Exchange(Stream stream, ReadOnlySpan<byte> command, int timeout)
    {
        stream.WriteTimeout = timeout;
        stream.ReadTimeout = timeout;
        stream.Write(command);
        int response = stream.ReadByte();
        if (response < 0) throw new EndOfStreamException("串口已断开。");
        return response;
    }
}
