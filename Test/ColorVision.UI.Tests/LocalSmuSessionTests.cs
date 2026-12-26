using ColorVision.Engine.Messages;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.SMU.Configs;
using ColorVision.Engine.Services.Devices.SMU.Local;
using cvColorVision;
using Newtonsoft.Json.Linq;
using System.Text;
using Channel = ColorVision.Engine.Services.Devices.SMU.Dao.SMUChannelType;

namespace ColorVision.UI.Tests;

// Protect the unit contract and native handle/output ownership across cancellation and failure.
public sealed class LocalSmuSessionTests
{
    private static LocalSmuConnection Config() => new(false, "synthetic-" + Guid.NewGuid(), Pss_Type.Keithley_2600, 10, true, false);
    private static LocalSmuParameters Point(Channel channel = Channel.A) => new() { Channel = channel, MeasureValue = 5, LimitValue = 10 };

    [Fact]
    public async Task NetworkIgnoresSerialSettingsAndSwitchingBackRestoresConfiguredBaudRate()
    {
        var sdk = new FakeNative();
        await using var session = new LocalSmuSession(sdk);
        var device = new ConfigSMU { DevType = Pss_Type.Keithley_2600, IsNet = false, DevName = "COM965" };
        var network = LocalSmuConnection.From(device, 115200, isNet: true, deviceName: " 192.0.2.10 ");
        await session.OpenAsync(network);
        Assert.True(sdk.OpenedConnection!.IsNet);
        Assert.Equal("192.0.2.10", sdk.OpenedConnection.DeviceName);
        Assert.Equal(0, sdk.OpenedConnection.BaudRate);

        await session.OpenAsync(network with { BaudRate = 57600 });
        Assert.Equal(1, sdk.Opens);
        await session.OpenAsync(LocalSmuConnection.From(device, 115200));
        Assert.False(sdk.OpenedConnection.IsNet);
        Assert.Equal("COM965", sdk.OpenedConnection.DeviceName);
        Assert.Equal(115200, sdk.OpenedConnection.BaudRate);
        await session.OpenAsync(LocalSmuConnection.From(device, 9600));
        Assert.Equal(9600, sdk.OpenedConnection.BaudRate);
    }

    [Fact]
    public Task LocalStartupConnectsOnlyAnIdleSmuWithoutSourcingOrMeasuring() => WpfTestHost.Invoke(async () =>
    {
        var sdk = new FakeNative();
        using var device = new DeviceSMU(new() { Id = -2, Code = "startup-smu-" + Guid.NewGuid(), Value = "{}" }, new(sdk));
        device.Config.DevType = Pss_Type.Keithley_2600;
        device.Config.DevName = "COM965";
        device.Config.IsAutoStart = true;
        ILocalAutoConnect startup = device;
        Assert.Null(startup.TryConnectAtStartup());
        device.DisplayConfig.LocalAutoConnect = true;
        device.DisplayConfig.UseLocalSmu = false;
        Assert.Null(startup.TryConnectAtStartup());
        device.DisplayConfig.UseLocalSmu = true;
        device.SmuBackend.ObserveService(DeviceStatusType.Busy);
        Assert.Null(startup.TryConnectAtStartup());
        device.SmuBackend.ObserveService(DeviceStatusType.Closed);
        device.Config.IsAutoStart = false;
        var record = startup.TryConnectAtStartup();
        Assert.NotNull(record);
        Assert.Equal(MsgRecordState.Success, await record.LegacyNotificationCompletion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(startup.TryConnectAtStartup());
        Assert.Equal("COM965", sdk.OpenedConnection?.DeviceName);
        Assert.Equal(["open"], sdk.Events);
        Assert.Equal(0, sdk.Reads);
        Assert.Empty(sdk.ClosedOutputs);
    });

    [Theory]
    [InlineData(2, 9.909999530030929e37, "电流")]
    [InlineData(-9.91e37, 0.001, "电压")]
    [InlineData(2, 9e35, "电流")]
    public async Task OrdinaryPointRejectsOverrangeBeforePublishingAndClosesItsChannel(double voltage, double amperes, string quantity)
    {
        var sdk = new FakeNative { PointVoltage = voltage, PointCurrentAmps = amperes };
        await using var session = new LocalSmuSession(sdk);
        var config = Config();
        await session.OpenAsync(config);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.CaptureAsync(config, Point(Channel.B), false, false, true));
        Assert.Contains($"{quantity}测量超量程", error.Message);
        Assert.Equal(Channel.B, Assert.Single(sdk.ClosedOutputs));
        Assert.Contains(error.Message.Split('\n')[0], session.GetCommunicationLog(out _));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.CaptureAsync(config, Point(Channel.B), false, false, true, read: true));
        Assert.Equal(0, sdk.Reads);
    }

    [Theory]
    [InlineData(true, 5, 10, 5, 0.01)]
    [InlineData(false, 10, 5, 0.01, 5)]
    public async Task PointAndReadUseVoltsAndMilliamps(bool voltage, double source, double limit, double nativeSource, double nativeLimit)
    {
        var sdk = new FakeNative();
        await using var session = new LocalSmuSession(sdk);
        var config = Config();
        await session.OpenAsync(config);
        var parameters = Point(Channel.B) with { IsSourceV = voltage, MeasureValue = source, LimitValue = limit };
        var point = await session.CaptureAsync(config, parameters, false, true, true);
        Assert.Equal(nativeSource, sdk.LastSource);
        Assert.Equal(nativeLimit, sdk.LastLimit);
        Assert.Equal(5, point.V);
        Assert.Equal(12, point.I);
        var read = await session.CaptureAsync(config, Point(), false, false, false, read: true);
        Assert.Equal(Channel.B, read.Parameters.Channel);
        Assert.Equal(voltage, read.Parameters.IsSourceV);
        Assert.Equal(12, read.I);
        var stored = LocalSmuResultService.CreateMeasurement(point, "synthetic");
        Assert.Equal(12, stored.IResult);
        Assert.Equal((float)source, stored.SrcValue);
        Assert.Equal((float)limit, stored.LimitValue);
        Assert.Equal(point.TotalTime, stored.TotalTime);
        var view = new ColorVision.Engine.Services.Devices.SMU.Views.ViewResultSMU(stored);
        Assert.Equal((float)source, view.LimitStart);
        Assert.Equal((float)limit, view.LimitEnd);
        Assert.Equal(point.TotalTime, view.TotalTime);
        dynamic response = LocalSmuResultService.Response(point, 0);
        Assert.Equal(12d, (double)response.I);
        await session.CloseAsync();
        Assert.Equal(new[] { Channel.B }, sdk.ClosedOutputs);
        Assert.Equal(DeviceStatusType.Closed, session.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SweepKeepsRangesAndClosesSubmittedChannelBeforeQueuedMeasurement(bool autoRange)
    {
        var sdk = new FakeNative { BlockCapture = true };
        await using var session = new LocalSmuSession(sdk);
        var config = Config();
        await session.OpenAsync(config);
        var scan = Point(Channel.B) with { IsSourceV = false, BeginValue = 1, EndValue = 3, Points = 3,
            IsAutoRng = autoRange, SrcRng = 0.1, LmtRng = 20, IsCloseOutput = true };
        Task<LocalSmuCapture> scanning = session.CaptureAsync(config, scan, true, false, true);
        await sdk.CaptureStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<LocalSmuCapture> queued = session.CaptureAsync(config, Point(), false, false, true);
        sdk.Release.TrySetResult();
        var result = await scanning;
        await queued;
        Assert.Equal(new double[] { 10, 20, 30 }, result.Currents);
        Assert.Equal(autoRange, sdk.ScanParameters!.IsAutoRng);
        Assert.Equal(0.1, sdk.ScanParameters.SrcRng);
        Assert.Equal(20, sdk.ScanParameters.LmtRng);
        Assert.True(sdk.Events.IndexOf("off:B") < sdk.Events.IndexOf("measure:A"));
        var model = LocalSmuResultService.CreateScan(result, "synthetic");
        Assert.Equal(new double[] { 0.01, 0.02, 0.03 }, JArray.Parse(model.IResult!).ToObject<double[]>());
        Assert.Equal(new double[] { 0.001, 0.002, 0.003 }, LocalSmuResultService.Response(result, 0)["ScanList"]!.ToObject<double[]>());
        Assert.Equal(Channel.B, LocalSmuResultService.CreateView(result, "synthetic", 0).ChannelType);
    }

    [Fact]
    public async Task ClosingWaitsForNativeReturnAndRejectsQueuedCapture()
    {
        var sdk = new FakeNative { BlockCapture = true };
        await using var session = new LocalSmuSession(sdk);
        var config = Config();
        await session.OpenAsync(config);
        Task first = session.CaptureAsync(config, Point(Channel.B), false, true, true);
        await sdk.CaptureStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task queued = session.CaptureAsync(config, Point(), false, true, true);
        Task closing = session.CloseAsync();
        Assert.False(closing.IsCompleted);
        Assert.Equal(0, sdk.Closes);
        await using var contender = new LocalSmuSession(new FakeNative());
        await Assert.ThrowsAsync<InvalidOperationException>(() => contender.OpenAsync(config));
        sdk.Release.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        await closing;
        Assert.Equal(1, sdk.Measurements);
        Assert.Equal(1, sdk.Closes);
        Assert.Equal(new[] { Channel.B }, sdk.ClosedOutputs);
        await contender.OpenAsync(config);
    }

    [Fact]
    public async Task FailedCloseQuarantinesEndpointUntilConfirmedRelease()
    {
        var sdk = new FakeNative { CloseCode = 0 };
        var session = new LocalSmuSession(sdk);
        var config = Config();
        try
        {
            await session.OpenAsync(config);
            await session.CaptureAsync(config, Point(Channel.B), false, true, true);
            await Assert.ThrowsAsync<AggregateException>(() => session.CloseAsync());
            Assert.Equal(DeviceStatusType.Unknown, session.Status);
            await using var contender = new LocalSmuSession(new FakeNative());
            await Assert.ThrowsAsync<InvalidOperationException>(() => contender.OpenAsync(config));
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.OpenAsync(config));
            sdk.CloseCode = 1;
            await session.CloseAsync();
            await contender.OpenAsync(config);
        }
        finally { sdk.CloseCode = 1; await session.DisposeAsync(); }
    }

    [Fact]
    public async Task InvalidSweepNeverReconnectsOrReachesMeasurement()
    {
        var sdk = new FakeNative();
        await using var session = new LocalSmuSession(sdk);
        var config = Config();
        await session.OpenAsync(config);
        var changed = config with { BaudRate = 115200 };
        await Assert.ThrowsAsync<ArgumentException>(() => session.CaptureAsync(changed,
            Point() with { BeginValue = 50, EndValue = 1, Points = 3 }, true, false, true));
        await Assert.ThrowsAsync<ArgumentException>(() => session.CaptureAsync(changed,
            Point() with { Points = 1 }, true, false, true));
        Assert.Equal(1, sdk.Opens);
        Assert.Equal(0, sdk.Closes);
        Assert.Equal(0, sdk.Measurements);
    }

    [Fact]
    public void BackendStaysPinnedUntilCurrentOwnerIsClosed()
    {
        var backend = new SmuBackendState(false);
        backend.ObserveService(DeviceStatusType.LiveOpened);
        backend.SetPreference(true);
        backend.ObserveService(DeviceStatusType.OffLine);
        Assert.False(backend.OpensLocally);
        Assert.Throws<InvalidOperationException>(backend.EnsureLocalAvailable);
        backend.ObserveService(DeviceStatusType.Closed);
        Assert.True(backend.OpensLocally);
        backend.SetLocalStatus(DeviceStatusType.Opened);
        backend.SetPreference(false);
        Assert.True(backend.OpensLocally);
        Assert.Throws<InvalidOperationException>(backend.EnsureServiceAvailable);
        backend.SetLocalStatus(DeviceStatusType.Closed);
        Assert.False(backend.OpensLocally);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FailedRepeatScanClosesOutputWithoutRetryingPointMeasurements(bool list, bool network)
    {
        var sdk = new FakeNative { SweepCapabilities = 3, SweepCode = 0, ListCode = 0 };
        await using var session = new LocalSmuSession(sdk);
        var config = Config() with { IsNet = network, DeviceType = network ? Pss_Type.Keithley_2400 : Pss_Type.Keithley_2600, DelayTime = 100 };
        await session.OpenAsync(config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.CaptureAsync(config, Scan(list), true, false, true));
        Assert.Contains("SDK 返回 0", error.Message);
        Assert.Contains(config.DeviceName, error.Message);
        Assert.Contains(config.DeviceType.ToString(), error.Message);
        Assert.Contains(network ? "网络" : "串口 9600 baud", error.Message);
        Assert.Contains(list ? "列表扫描" : "线性扫描", error.Message);
        Assert.Contains("通道=B", error.Message);
        Assert.Contains("点数=3", error.Message);
        Assert.Contains("保护=10 mA", error.Message);
        Assert.Contains("延时=100 ms", error.Message);
        Assert.Equal(1, sdk.Sweeps + sdk.Lists);
        Assert.Equal(0, sdk.PointMeasurements);
        Assert.Equal(new[] { Channel.B }, sdk.ClosedOutputs);
        Assert.Equal(DeviceStatusType.Opened, session.Status);
    }

    private static LocalSmuParameters Scan(bool list, bool voltageSource = true)
    {
        double[] values = list ? [3, 1, 4] : [1, 2, 3];
        return Point(Channel.B) with
        {
            IsSourceV = voltageSource, MeasureValue = values[0], BeginValue = values[0], EndValue = values[^1], Points = values.Length,
            IsAutoRng = false, SrcRng = voltageSource ? 20 : 0.1, LmtRng = voltageSource ? 0.1 : 20, SourceValues = values, IsListSweep = list
        };
    }

    private sealed class FakeNative : ILocalSmuNative
    {
        internal int Opens;
        internal int WiringCode = 1, CloseCode = 1, MeasureCode = 1, CloseOutputCode = 1, Closes, Measurements, Reads;
        internal int SweepCapabilities, SweepCode = 1, ListCode = 1, Sweeps, Lists, PointMeasurements;
        internal bool BlockCapture;
        internal double LastSource, LastLimit;
        internal double PointVoltage = 5, PointCurrentAmps = .012;
        internal LocalSmuParameters? ScanParameters;
        internal double[]? ListSourceValues;
        internal LocalSmuConnection? OpenedConnection;
        internal readonly TaskCompletionSource CaptureStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<string> Events = [];
        internal readonly List<double> AppliedDelays = [];
        internal readonly List<double> AppliedNplc = [];
        internal int NplcCode = 1;
        internal readonly List<Channel> ClosedOutputs = [];
        private Channel channel;
        public int Open(LocalSmuConnection c)
        {
            Events.Add("open");
            Opens++;
            OpenedConnection = c;
            return 0; // Zero is a valid SDK handle.
        }
        public int GetIdn(int h, StringBuilder text, ref int length) { text.Append("synthetic SMU"); return 1; }
        public int SetWiring(int h, bool wire, bool front) => WiringCode;
        public int SetDelay(int h, double delay) { AppliedDelays.Add(delay); return 1; }
        public int SetNplc(int h, double nplc, Pss_Type type) { AppliedNplc.Add(nplc); return NplcCode; }
        public int SetChannel(int h, bool channelA) { channel = channelA ? Channel.A : Channel.B; return 1; }
        public int SetSource(int h, bool voltage) { Events.Add("source"); return 1; }
        private void Capture()
        {
            Measurements++;
            CaptureStarted.TrySetResult();
            if (BlockCapture) Release.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        }
        public int Measure(int h, LocalSmuParameters p, bool step, ref double v, ref double i)
        {
            PointMeasurements++;
            Events.Add("measure:" + channel); Capture();
            LastSource = p.NativeSource(p.MeasureValue); LastLimit = p.NativeLimit;
            v = PointVoltage; i = PointCurrentAmps; return MeasureCode;
        }
        public int Read(int h, ref double v, ref double i) { Reads++; v = 5; i = 0.012; return 1; }
        public int Sweep(int h, LocalSmuParameters p, double[] v, double[] i)
        {
            Sweeps++; ScanParameters = p;
            Events.Add("scan:" + channel); Capture();
            for (int index = 0; index < v.Length; index++) { v[index] = index + 1; i[index] = (index + 1) * 0.01; }
            return SweepCode;
        }
        public int GetSweepCapabilities(int h) => SweepCapabilities;
        public int List(int h, LocalSmuParameters p, double[] sourceValues, double[] v, double[] i)
        {
            Lists++; ScanParameters = p; ListSourceValues = (double[])sourceValues.Clone();
            Events.Add("list:" + channel); Capture();
            for (int index = 0; index < v.Length; index++) { v[index] = index + 1; i[index] = (index + 1) * 0.01; }
            return ListCode;
        }
        public int CloseOutput(int h) { Events.Add("off:" + channel); ClosedOutputs.Add(channel); return CloseOutputCode; }
        public int Close(int h) { Events.Add("close"); Closes++; return CloseCode; }
    }
}
