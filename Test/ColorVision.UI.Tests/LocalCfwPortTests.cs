using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.CfwPort.Local;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using ColorVision.Engine.Services.Devices.Spectrum.Local;
using System.IO;

namespace ColorVision.UI.Tests;

// Protect serial port ownership, verified positioning, and the shared manual/Flow/spectrum connection.
public sealed class LocalCfwPortTests
{
    private static int nextPort = 5000;
    private static LocalCfwPortConnection Connection() => new("COM" + Interlocked.Increment(ref nextPort), 9600, 5000, 1, 6, 0);

    [Theory]
    [InlineData('4', 4)]
    [InlineData(';', 11)]
    public void PositionQuerySendsNowBeforeReadingTheResponse(char reply, int expected)
    {
        using var wire = new QueryWire((byte)reply);
        Assert.Equal(expected, LocalCfwPortTransport.ReadPosition(wire, 5000));
        Assert.Equal(5000, wire.ReadTimeout);
        Assert.Equal(5000, wire.WriteTimeout);
    }

    [Fact]
    public async Task OpenRetriesOnSameSerialPortAfterInitialTimeout()
    {
        var config = Connection();
        var transport = new FakeTransport { Port = 3, ReadTimesOut = true };
        await using var session = new LocalCfwPortSession(transport);
        var statuses = new List<DeviceStatusType>();
        session.StatusChanged += statuses.Add;
        transport.OnGet = () =>
        {
            Assert.Equal(DeviceStatusType.Opening, statuses.Last());
            Assert.Equal(1, transport.Opens);
            Assert.Equal(0, transport.Closes);
            if (transport.Reads == 2) transport.ReadTimesOut = false;
        };

        Assert.Equal(3, await session.ExecuteAsync("Open", config));
        Assert.Equal(2, transport.Reads);
        Assert.Equal(0, transport.Sets);
        Assert.Equal(new[] { DeviceStatusType.Opening, DeviceStatusType.Opened }, statuses);
    }

    [Fact]
    public async Task CancellationStopsRetriesAfterInFlightProbeReturns()
    {
        using var cancellation = new CancellationTokenSource();
        var config = Connection() with { RetryCount = 3 };
        var transport = new FakeTransport { ReadTimesOut = true, OnGet = cancellation.Cancel };
        await using var session = new LocalCfwPortSession(transport);
        List<DeviceStatusType> statuses = [];
        session.StatusChanged += statuses.Add;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.ExecuteAsync("Open", config, token: cancellation.Token));

        Assert.Equal(1, transport.Reads);
        Assert.Equal(1, transport.Closes);
        Assert.Equal(DeviceStatusType.Closed, statuses.Last());
        LocalCfwPortSession.EnsureNotLocallyOwned(config.PortName);
    }

    [Fact]
    public async Task SpectrumOwnedNdReusesItsConnectionAndBlocksServiceUntilDisconnect()
    {
        var native = new FakeTransport();
        await using var session = new LocalCfwPortSession(native);
        var nd = new LocalSpectrumNd(directSession: session);
        var config = new NDConfig { IsNDPort = true, IsBingNDDevice = false, SzComName = Connection().PortName, BaudRate = 19200, LocalNDPortCount = 6 };
        try
        {
            await Task.Run(() =>
            {
                using (var operation = nd.Acquire(config)) Assert.Equal(2, operation.SetPort(2));
                Assert.Equal(0, native.Closes);
                using (var operation = nd.Acquire(config)) Assert.Equal(2, operation.GetPort());
                Assert.Equal(1, native.Opens);
                Assert.Equal(19200, native.Connection!.BaudRate);
                Assert.Throws<InvalidOperationException>(() => LocalCfwPortSession.EnsureNotLocallyOwned(config.SzComName));
                nd.Disconnect();
                Assert.Equal(1, native.Closes);
                LocalCfwPortSession.EnsureNotLocallyOwned(config.SzComName);
            });
        }
        finally { nd.Disconnect(); }
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData(0, 1)]
    [InlineData(3, 4)]
    public async Task FailedSetHonorsRetryCountWithoutReadingBackOrReportingSuccess(int? retries, int expectedAttempts)
    {
        var native = new FakeTransport { FailSet = true };
        await using var session = new LocalCfwPortSession(native);
        var settings = new ConfigCfwPort { SzComName = Connection().PortName };
        if (retries.HasValue) settings.RetryCount = retries.Value;
        var config = LocalCfwPortConnection.From(settings);

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExecuteAsync("SetPort", config, 5, autoConnect: true));

        Assert.Equal(expectedAttempts, native.Sets);
        Assert.Equal(1, native.Reads);
    }

    [Fact]
    public async Task MoveAndPositionQueriesUseTheConfiguredTimeout()
    {
        var config = Connection() with { Timeout = 3700 };
        var native = new FakeTransport();
        await using var session = new LocalCfwPortSession(native);

        Assert.Equal(0, await session.ExecuteAsync("Open", config));
        Assert.Equal(config.Timeout, native.ReadTimeout);
        Assert.Equal(5, await session.ExecuteAsync("SetPort", config, 5));
        Assert.Equal(config.Timeout, native.SetTimeout);
        Assert.Equal(config.Timeout, native.ReadTimeout);
        Assert.Equal(5, await session.ExecuteAsync("GetPort", config));
        Assert.Equal(config.Timeout, native.ReadTimeout);
    }

    [Fact]
    public async Task CancellationDuringTheFinalReadbackTakesPrecedenceOverAReadError()
    {
        using var cancellation = new CancellationTokenSource();
        var native = new FakeTransport();
        await using var session = new LocalCfwPortSession(native);
        List<DeviceStatusType> statuses = [];
        session.StatusChanged += statuses.Add;
        var config = Connection() with { RetryCount = 0 };
        await session.ExecuteAsync("Open", config);
        native.ReadTimesOut = true;
        native.OnGet = cancellation.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.ExecuteAsync("SetPort", config, 3, autoConnect: true, token: cancellation.Token));

        Assert.Equal(1, native.Sets);
        Assert.Equal(2, native.Reads);
        Assert.Equal(DeviceStatusType.Opened, statuses.Last());
    }

    private sealed class QueryWire(byte reply) : MemoryStream
    {
        public override int ReadTimeout { get; set; }
        public override int WriteTimeout { get; set; }

        public override int ReadByte()
        {
            Assert.Equal("NOW"u8.ToArray(), ToArray());
            return reply;
        }
    }

    private sealed class FakeTransport : ILocalCfwPortTransport
    {
        public int Opens, Closes, Sets, Reads, Port;
        public bool FailSet, ReadTimesOut;
        public int ReadTimeout, SetTimeout;
        public Action? OnGet;
        public LocalCfwPortConnection? Connection;
        public void Open(LocalCfwPortConnection config)
        {
            Opens++;
            Connection = config;
        }

        public void Close()
        {
            Closes++;
        }

        public void SetPort(int port, int timeout)
        {
            SetTimeout = timeout;
            Sets++;
            if (FailSet) throw new TimeoutException();
            Port = port;
        }

        public int ReadPort(int timeout)
        {
            Reads++;
            ReadTimeout = timeout;
            OnGet?.Invoke();
            if (ReadTimesOut) throw new TimeoutException();
            return Port;
        }
    }
}
