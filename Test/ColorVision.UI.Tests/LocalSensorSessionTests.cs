using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Sensor.Local;
using ColorVision.Engine.Services.Devices.Sensor.Templates;
using MQTTMessageLib.Sensor;
using System.Net;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace ColorVision.UI.Tests;

// These regressions protect framing, cancellation and persisted template compatibility.
public sealed class LocalSensorSessionTests
{
    [Fact]
    public async Task FramingWaitsForCompleteBytes()
    {
        var command = new LocalSensorCommand { Request = "Q", Response = "OK" };
        command.Validate();
        var exchange = new LocalSensorSession.Exchange(command);
        byte[] bytes = Encoding.ASCII.GetBytes("OK");
        foreach (byte value in bytes[..^1]) { exchange.Receive([value]); Assert.False(exchange.Completion.Task.IsCompleted); }
        exchange.Receive(bytes.AsSpan(bytes.Length - 1));
        Assert.Equal(bytes, await exchange.Completion.Task);
        Assert.True(exchange.Matches(bytes));
    }

    [Fact]
    public async Task Utf8AndHexMatchBytesAcrossCharacterBoundaries()
    {
        foreach (var command in new[] {
            new LocalSensorCommand { CmdType = SensorCmdType.UTF8, Request = "查询", Response = "完成" },
            new LocalSensorCommand { CmdType = SensorCmdType.Hex, Request = "0x01 02", Response = "AA,00,FF" } })
        {
            byte[] response = command.Encode(command.Response);
            var exchange = new LocalSensorSession.Exchange(command);
            exchange.Receive(response.AsSpan(0, 1));
            Assert.False(exchange.Completion.Task.IsCompleted);
            exchange.Receive(response.AsSpan(1));
            Assert.True(exchange.Matches(await exchange.Completion.Task));
        }
    }

    [Fact]
    public async Task ClosingCancelsActiveAndQueuedCommands()
    {
        var transport = new FakeTransport();
        using var session = new LocalSensorSession(_ => transport);
        await session.OpenAsync(Config());
        Task first = session.ExecuteAsync([new() { Request = "Q", Response = "OK", Timeout = 10000 }]);
        await transport.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task queued = session.ExecuteAsync([new() { Request = "NEXT" }]);
        await session.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Equal(1, transport.Writes);
        Assert.Equal(DeviceStatusType.Closed, session.Status);
    }

    [Fact]
    public async Task PartialTimeoutClosesConnectionBeforeNextCommand()
    {
        var transport = new FakeTransport { Reply = _ => "O" };
        using var session = new LocalSensorSession(_ => transport);
        await session.OpenAsync(Config());
        var failure = await Assert.ThrowsAsync<TimeoutException>(() => session.ExecuteAsync([new() { Name = "query", Request = "Q", Response = "OK", Timeout = 100 }]));
        Assert.Contains("query", failure.Message);
        Assert.Contains("O", failure.Message);
        Assert.Equal(DeviceStatusType.Closed, session.Status);
        var history = session.Diagnostics.GetSnapshot(-1, out _)!;
        Assert.Contains(history, entry => entry.Kind == LocalSensorDiagnosticKind.Received && entry.Hex == "4F");
        Assert.Contains(history, entry => entry.Kind == LocalSensorDiagnosticKind.Error && entry.Text.Contains(failure.Message));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExecuteAsync([new() { Request = "NEXT" }]));
        Assert.Equal(1, transport.Writes);
    }

    [Fact]
    public async Task DuplicateEndpointCannotOpenUntilOwnerCloses()
    {
        using var first = new LocalSensorSession(_ => new FakeTransport());
        using var second = new LocalSensorSession(_ => new FakeTransport());
        var config = Config();
        await first.OpenAsync(config);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.OpenAsync(config));
        await first.CloseAsync();
        await second.OpenAsync(config);
        Assert.True(second.IsOpen);
    }

    [Fact]
    public async Task TcpTransportReceivesReplyAndDetectsDisconnect()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var config = new LocalSensorConnectionConfig { IsNet = true, Addr = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port };
        using var session = new LocalSensorSession();
        await session.OpenAsync(config);
        using var peer = await listener.AcceptTcpClientAsync();
        var run = session.ExecuteAsync([new() { Request = "Q", Response = "OK" }]);
        byte[] request = new byte[1];
        await peer.GetStream().ReadExactlyAsync(request).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((byte)'Q', request[0]);
        await peer.GetStream().WriteAsync("O"u8.ToArray());
        await peer.GetStream().WriteAsync("K"u8.ToArray());
        Assert.Equal("OK", (await run.WaitAsync(TimeSpan.FromSeconds(5))).Single().ResponseText);
        Task next = session.ExecuteAsync([new() { Request = "N", Response = "OK" }]);
        await peer.GetStream().ReadExactlyAsync(request).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        peer.Dispose();
        await Assert.ThrowsAnyAsync<IOException>(() => next.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(DeviceStatusType.Closed, session.Status);
    }

    [Fact]
    public void ExistingTemplateFieldsAndValueBArePreserved()
    {
        const string stored = "Q,OK,WITH,COMMA,Ascii,1000/20,2";
        var detail = new ColorVision.Engine.ModDetailModel { ValueA = stored, ValueB = "historical backup" };
        var editor = new SensorCommand(detail);
        var old = LocalSensorCommand.FromTemplate(detail.ValueA);
        Assert.Equal("OK,WITH,COMMA", old.Response);
        Assert.Equal(20, old.Delay);
        Assert.Equal(2, old.RetryCount);
        Assert.Equal(editor.Request, old.Request);
        Assert.Equal(editor.Response, old.Response);
        Assert.Equal(stored, detail.ValueA);
        editor.Timeout = 1500;
        Assert.Equal("Q,OK,WITH,COMMA,Ascii,1500/20,2", detail.ValueA);
        Assert.Equal("historical backup", detail.ValueB);
    }

    private static LocalSensorConnectionConfig Config() => new() { IsNet = true, Addr = "fake-" + Guid.NewGuid(), Port = 1234 };
    private sealed class FakeTransport : ILocalSensorTransport
    {
        private readonly Channel<byte[]> received = Channel.CreateUnbounded<byte[]>();
        public bool BlockOpen { get; init; }
        public bool CompleteOpenOnCancellation { get; init; }
        public TaskCompletionSource? OpeningUnwind { get; init; }
        public Func<int, string>? Reply { get; init; }
        public Func<int, byte[][]>? ReplyChunks { get; init; }
        public int Opens, Writes;
        private int reads;
        public bool Disposed { get; private set; }
        public TaskCompletionSource OpenStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void QueueReceived(byte[] bytes) => received.Writer.TryWrite(bytes);
        public async Task OpenAsync(LocalSensorConnectionConfig config, CancellationToken token)
        {
            Opens++; OpenStarted.TrySetResult();
            if (BlockOpen)
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) when (CompleteOpenOnCancellation) { }
                finally { if (OpeningUnwind != null) await OpeningUnwind.Task; }
            }
        }
        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
        { if (++reads == 2) SecondReadStarted.TrySetResult(); byte[] bytes = await received.Reader.ReadAsync(token); bytes.CopyTo(buffer); return bytes.Length; }
        public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Writes++;
            if (Reply != null) received.Writer.TryWrite(Encoding.ASCII.GetBytes(Reply(Writes)));
            if (ReplyChunks != null) foreach (byte[] chunk in ReplyChunks(Writes)) received.Writer.TryWrite(chunk);
            WriteStarted.TrySetResult(); return ValueTask.CompletedTask;
        }
        public void Dispose() { Disposed = true; received.Writer.TryComplete(); }
    }
}
