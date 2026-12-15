using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.CfwPort.Local;
using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace ColorVision.UI.Tests;

public sealed class LocalCfwCameraBridgeTests
{
    private static readonly LocalCfwPortConnection Connection = new("COM181", 19200, 5000, 0, 12, 0, "COM182");

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" com181 ")]
    [InlineData("COM0")]
    [InlineData("COM1X")]
    public void CameraEndpointMustBeValidAndDistinct(string port)
    {
        var config = new ConfigCfwPort { SzComName = Connection.PortName };
        Assert.ThrowsAny<ArgumentException>(() => LocalCfwPortConnection.From(config, port).Validate());
    }

    [Fact]
    public async Task DisabledBridgeDoesNotTouchCameraPortOrEnableItOnAnOpenSession()
    {
        var config = Connection with { CameraPort = null };
        await using var session = new LocalCfwPortSession(new Wheel(), () => throw new IOException("Unexpected camera port"));
        Assert.Equal(0, await session.ExecuteAsync("Open", config));
        Assert.False(session.HasCameraBridge);
        Assert.Equal(0, session.LastConfirmedInRange(0, 5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExecuteAsync("GetPort", Connection));
        Assert.Equal(2, await session.ExecuteAsync("SetPort", config, 2));
        Assert.Equal(2, session.LastConfirmedInRange(0, 5));
    }

    [Fact]
    public async Task HistoryCombinesPhysicalAndCameraConfirmationsBeforeNotifyingObservers()
    {
        var wheel = new Wheel { Position = 4 };
        var camera = new CameraPort();
        await using var session = new LocalCfwPortSession(wheel, () => camera);
        int? observed = null;
        session.CameraPositionConfirmed += _ => observed = session.LastConfirmedInRange(0, 12);
        Assert.False(session.HasCameraBridge);
        Assert.Null(session.LastConfirmedInRange(0, 12));
        await session.ExecuteAsync("Open", Connection);
        Assert.True(session.HasCameraBridge);
        Assert.Equal(4, session.LastConfirmedInRange(0, 5));
        Assert.Null(session.LastConfirmedInRange(5, 12));

        await session.ExecuteAsync("SetPort", Connection, 2);
        Assert.Equal("5", await camera.ExchangeAsync("5"));
        Assert.Equal(5, observed);
        Assert.Equal(2, session.LastConfirmedInRange(0, 5));
        Assert.Equal(5, session.LastConfirmedInRange(5, 12));
        wheel.Position = 9;
        Assert.Equal("9", await camera.ExchangeAsync("NOW"));
        Assert.Equal(9, session.LastConfirmedInRange(5, 12));
        wheel.Position = 4;
        await session.ExecuteAsync("GetPort", Connection);
        await session.ExecuteAsync("Open", Connection);
        Assert.Equal(4, session.LastConfirmedInRange(0, 12));
        Assert.Equal(9, session.LastConfirmedInRange(5, 12));
        Assert.Null(session.LastConfirmedInRange(5, 5));
        Assert.Null(session.LastConfirmedInRange(10, 12));
        Assert.Equal(new[] { 2, 5 }, wheel.Moves);
    }

    [Fact]
    public async Task CameraRestoresSpectraOverTheBridgeWhenTheLastCommandWasForNd()
    {
        var wheel = new Wheel();
        var camera = new CameraPort();
        await using var session = new LocalCfwPortSession(wheel, () => camera);
        await session.ExecuteAsync("Open", Connection);
        await session.ExecuteAsync("SetPort", Connection, 9);
        await session.ExecuteAsync("SetPort", Connection, 2);
        // The SDK issues synchronous commands on the camera side of the virtual pair.
        await Task.Run(() =>
        {
            string Exchange(string data) => camera.ExchangeAsync(data).GetAwaiter().GetResult();
            int Read() => Assert.Single(Exchange("NOW")) - '0';
            void Move(int port) => Assert.Equal(port.ToString(), Exchange(port.ToString()));
            LocalCameraWheelRestore.Run(Read, Move, () => Assert.Equal("5675", Exchange("5675")),
                observed => LocalCameraWheelRestore.SelectReturnPort(observed, 12, 5, [5, 6, 7], session.LastConfirmedInRange));
        });
        Assert.Equal(new[] { 9, 2, 5, 6, 7, 5, 9 }, wheel.Moves);
        Assert.Equal(2, session.LastConfirmedInRange(0, 5));
        Assert.Equal(9, session.LastConfirmedInRange(5, 12));
        Assert.Equal(9, wheel.Position);
    }

    [Fact]
    public async Task MismatchesAndTimeoutsNeverReplaceConfirmedPositions()
    {
        var wheel = new Wheel { Position = 3, IgnoreMoves = true };
        var camera = new CameraPort();
        await using var session = new LocalCfwPortSession(wheel, () => camera);
        await session.ExecuteAsync("Open", Connection);
        wheel.Position = 1;
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExecuteAsync("SetPort", Connection, 2));
        Assert.Empty(await camera.ExchangeAsync("5"));
        Assert.Equal(3, session.LastConfirmedInRange(0, 5));
        Assert.Null(session.LastConfirmedInRange(5, 12));

        wheel.IgnoreMoves = false;
        wheel.TimeoutOnRead = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExecuteAsync("SetPort", Connection, 0));
        Assert.Empty(await camera.ExchangeAsync("7NOW"));
        Assert.Equal(3, session.LastConfirmedInRange(0, 5));
        Assert.Null(session.LastConfirmedInRange(5, 12));
    }

    [Fact]
    public async Task SplitQueriesAndConsecutiveCommandsShareThePhysicalWheel()
    {
        var config = LocalCfwPortConnection.From(new ConfigCfwPort
        {
            SzComName = Connection.PortName, BaudRate = Connection.BaudRate, Ports = 12
        }, " com182 ");
        var wheel = new Wheel();
        var camera = new CameraPort();
        await using var session = new LocalCfwPortSession(wheel, () => camera);
        Assert.Equal(2, await session.ExecuteAsync("SetPort", config, 2, autoConnect: true));
        Assert.Equal(Connection.CameraPort, camera.PortName);
        Assert.Equal(config.BaudRate, camera.BaudRate);

        Assert.Empty(await camera.ExchangeAsync("NO"));
        Assert.Equal("25567;;", await camera.ExchangeAsync("W5NOW67;NOW"));
        Assert.Equal(new[] { 2, 5, 6, 7, 11 }, wheel.Moves);
        Assert.Equal(11, await session.ExecuteAsync("GetPort", config));
    }

    [Fact]
    public async Task InvalidInputAndUnconfirmedMovesDoNotProduceFalseAcknowledgements()
    {
        var wheel = new Wheel { IgnoreMoves = true };
        var camera = new CameraPort();
        await using var session = new LocalCfwPortSession(wheel, () => camera);
        await session.ExecuteAsync("Open", Connection with { Ports = 6 });
        Assert.Empty(await camera.ExchangeAsync("NO?W6"));
        Assert.Empty(wheel.Moves);
        Assert.Empty(await camera.ExchangeAsync("3"));
        Assert.Equal(new[] { 3 }, wheel.Moves);
        wheel.IgnoreMoves = false;
        Assert.Equal("04", await camera.ExchangeAsync("NOW4"));
    }

    [Fact]
    public async Task HandshakeSignalsEachPeerOnceWithoutMovingTheWheel()
    {
        var wheel = new Wheel();
        var camera = new CameraPort();
        await using var session = new LocalCfwPortSession(wheel, () => camera);
        await session.ExecuteAsync("Open", Connection);
        Assert.Empty(await camera.ExchangeAsync("", peer: 0));
        Assert.Equal("0", await camera.ExchangeAsync("", peer: 1));
        Assert.Empty(wheel.Moves);
        Assert.Equal("5", await camera.ExchangeAsync("5"));
        Assert.Empty(await camera.ExchangeAsync("", peer: 0));
        Assert.Equal("0", await camera.ExchangeAsync("", peer: 2));
        Assert.Equal("50", await camera.ExchangeAsync("NOW0"));
        Assert.Equal(new[] { 5, 0 }, wheel.Moves);
    }

    [Fact]
    public async Task FailedCameraOpenReleasesBothPortsAndCloseAllowsFreshReader()
    {
        var wheel = new Wheel();
        var failed = new CameraPort(failOpen: true);
        var first = new CameraPort();
        var second = new CameraPort();
        var ports = new Queue<CameraPort>([failed, first, second]);
        await using var session = new LocalCfwPortSession(wheel, ports.Dequeue);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExecuteAsync("Open", Connection));
        Assert.True(failed.Disposed);
        Assert.False(session.HasCameraBridge);
        Assert.Null(session.LastConfirmedInRange(0, 12));
        Assert.Equal(1, wheel.Closes);
        Assert.Null(session.Endpoint);
        LocalCfwPortSession.EnsureNotLocallyOwned(Connection.PortName);
        LocalCfwPortSession.EnsureNotLocallyOwned(Connection.CameraPort!);

        await session.ExecuteAsync("Open", Connection);
        Assert.Equal("5", await first.ExchangeAsync("5N"));
        Assert.Equal(0, session.LastConfirmedInRange(0, 5));
        Assert.Equal(5, session.LastConfirmedInRange(5, 12));
        await session.ExecuteAsync("Close", Connection).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(first.Disposed);
        Assert.False(session.HasCameraBridge);
        Assert.Null(session.LastConfirmedInRange(0, 12));
        Assert.Equal(5, await session.ExecuteAsync("Open", Connection));
        Assert.True(session.HasCameraBridge);
        Assert.Null(session.LastConfirmedInRange(0, 5));
        Assert.Equal(5, session.LastConfirmedInRange(5, 12));
        Assert.Equal("5", await second.ExchangeAsync("OWNOW"));
    }

    private sealed class Wheel : ILocalCfwPortTransport
    {
        internal int Position;
        internal bool TimeoutOnRead;
        internal readonly List<int> Moves = [];
        internal bool IgnoreMoves;
        internal int Closes;
        public void Open(LocalCfwPortConnection config) { }
        public void Close() => Closes++;
        public int ReadPort(int timeout) => TimeoutOnRead ? throw new TimeoutException() : Position;
        public void SetPort(int port)
        {
            Moves.Add(port);
            if (!IgnoreMoves) Position = port;
        }
    }

    internal sealed class CameraPort(bool failOpen = false) : ILocalCfwCameraPort
    {
        private readonly BlockingCollection<int> incoming = new();
        private readonly StringBuilder replies = new();
        private TaskCompletionSource<string> drained = null!;
        internal string? PortName;
        internal int BaudRate;
        internal bool Disposed;
        public int? PeerSession { get; private set; }

        public void Open(string portName, int baudRate)
        {
            if (failOpen) throw new IOException("Camera port in use");
            PortName = portName;
            BaudRate = baudRate;
        }

        internal Task<string> ExchangeAsync(string input, int? peer = null)
        {
            drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (peer.HasValue) incoming.Add(-2 - peer.Value);
            foreach (char c in input) incoming.Add(c);
            // A marker is consumed only when the reader asks for another byte after processing this input.
            incoming.Add(-1);
            return drained.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public int ReadByte()
        {
            while (incoming.TryTake(out int value, 100))
            {
                if (value >= 0) return value;
                if (value < -1)
                {
                    // The peer opens or closes during an idle serial read.
                    PeerSession = -2 - value;
                    throw new TimeoutException();
                }
                string output = replies.ToString();
                replies.Clear();
                drained.SetResult(output);
            }
            throw new TimeoutException();
        }

        public void WriteByte(byte value) => replies.Append((char)value);
        public void Dispose()
        {
            Disposed = true;
            incoming.Dispose();
        }
    }
}
