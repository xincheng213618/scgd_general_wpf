using ColorVision.Engine.Messages;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.CfwPort.Local;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using ColorVision.Engine.Services.Devices.Spectrum.Local;
using ColorVision.Themes;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

// Protect serial port ownership, verified positioning, and the shared manual/Flow/spectrum connection.
public sealed class LocalCfwPortTests
{
    private static int nextPort = 5000;
    private static LocalCfwPortConnection Connection() => new("COM" + Interlocked.Increment(ref nextPort), 9600, 5000, 1, 6, 0);

    [Fact]
    public Task OnlyTheFirstDirectoryStartsTheWheelAndRefreshDoesNotReopenIt() => WpfTestHost.Invoke(async () =>
    {
        _ = ServiceManager.GetInstance();
        var manager = new ServiceManager(Dispatcher.CurrentDispatcher);
        var snapshot = new ServiceManager.ServiceHierarchySnapshot([], new([], [], [], []), 0);
        var transport = new FakeTransport { Port = 2 };
        using var wheel = new DeviceCfwPort(new() { Id = -2, Code = "startup-wheel-" + Guid.NewGuid(), Value = "{}" }, new(transport));
        wheel.Config.SzComName = Connection().PortName;
        wheel.DisplayConfig.UseLocalCfwPort = wheel.DisplayConfig.LocalAutoConnect = true;
        var confirmed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        wheel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(wheel.ConfirmedPort) && wheel.ConfirmedPort is int port) confirmed.TrySetResult(port);
        };
        ServiceInitializer.ConnectLocalDevicesAtStartup(manager);
        Assert.True(await manager.ReloadServicesAsync(() => snapshot, () => true, () => manager.DeviceServices = [wheel]));
        Assert.Equal(2, await confirmed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, transport.Opens);
        Assert.Equal(MsgRecordState.Success, await wheel.DService.Clsoe().LegacyNotificationCompletion.WaitAsync(TimeSpan.FromSeconds(5)));
        manager.DeviceServices.Clear();
        Assert.True(await manager.ReloadServicesAsync(() => snapshot, () => true, () => manager.DeviceServices = [wheel]));
        Assert.False(wheel.CfwBackend.LocalOwned);
        Assert.Equal(1, transport.Opens);
    });

    [Fact]
    public Task StartupConnectsTheLocalWheelOnceWithoutMovingIt() => WpfTestHost.Invoke(async () =>
    {
        var transport = new FakeTransport { Port = 3 };
        using var device = new DeviceCfwPort(new() { Id = -2, Code = "startup-wheel-" + Guid.NewGuid(), Value = "{}" }, new(transport));
        device.Config.SzComName = Connection().PortName;
        device.Config.IsAutoOpen = true;
        ILocalAutoConnect startup = device;
        device.DisplayConfig.UseLocalCfwPort = true;
        Assert.Null(startup.TryConnectAtStartup());
        device.DisplayConfig.LocalAutoConnect = true;
        device.DisplayConfig.UseLocalCfwPort = false;
        Assert.Null(startup.TryConnectAtStartup());
        device.DisplayConfig.UseLocalCfwPort = true;
        device.CfwBackend.ObserveService(DeviceStatusType.Opened);
        Assert.Null(startup.TryConnectAtStartup());
        device.CfwBackend.ObserveService(DeviceStatusType.Closed);
        device.Config.IsAutoOpen = false;
        var record = startup.TryConnectAtStartup();
        Assert.NotNull(record);
        Assert.Null(startup.TryConnectAtStartup());
        Assert.Equal(MsgRecordState.Success, await record.WorkerCompletion!.WaitAsync(TimeSpan.FromSeconds(5)));
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.Null(startup.TryConnectAtStartup());
        Assert.Equal(3, device.ConfirmedPort);
        Assert.Equal((1, 1, 0), (transport.Opens, transport.Reads, transport.Sets));
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task BoundDevicesShareTheInitialWheelRead(bool useSpectrum, bool failRead) => WpfTestHost.Invoke(async () =>
    {
        var manager = ServiceManager.GetInstance();
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reply = new ManualResetEventSlim();
        var transport = new FakeTransport { Port = 3, ReadTimesOut = failRead };
        transport.OnGet = () =>
        {
            probing.TrySetResult();
            if (!reply.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Test did not release initial read.");
        };
        using var wheel = new DeviceCfwPort(new() { Id = -2, Code = "shared-wheel-" + Guid.NewGuid(), Value = "{}" }, new(transport));
        wheel.Config.SzComName = Connection().PortName;
        wheel.Config.RetryCount = 0;
        wheel.DisplayConfig.UseLocalCfwPort = wheel.DisplayConfig.LocalAutoConnect = true;
        using var spectrum = new DeviceSpectrum(new() { Id = -3, Code = "shared-spectrum-" + Guid.NewGuid(), Value = "{}" });
        spectrum.Config.NDConfig = new NDConfig { IsBingNDDevice = true, NDBindDeviceCode = wheel.Code };
        manager.DeviceServices.Add(wheel);
        try
        {
            var scope = useSpectrum ? LocalSpectrumOpticalScope.Capture(spectrum, spectrum.Config, includeShutter: false) : null;
            var opening = ((ILocalAutoConnect)wheel).TryConnectAtStartup();
            Assert.NotNull(opening);
            await probing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(opening, wheel.DService.Open());
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var read = Task.Run(() =>
            {
                started.SetResult();
                if (scope != null)
                {
                    using var nd = new LocalSpectrumNd().Acquire(spectrum.Config.NDConfig, scope);
                    return nd.GetPort();
                }
                using var camera = wheel.ReserveLocalCameraCapture();
                return camera.Execute(null);
            });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<TimeoutException>(() => read.WaitAsync(TimeSpan.FromMilliseconds(100)));
            reply.Set();
            if (failRead)
            {
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Contains(wheel.Config.SzComName, failure.Message);
                Assert.Equal($"本地滤色轮连接失败：{opening.MsgReturn?.Message}", failure.Message);
                if (useSpectrum) Assert.IsType<LocalCfwPortOpenException>(failure.InnerException);
                Assert.Equal((1, 1, 1, 0), (transport.Opens, transport.Closes, transport.Reads, transport.Sets));
                transport.ReadTimesOut = false;
                using var retry = await Task.Run(() => wheel.ReserveLocalCameraCapture());
                Assert.Equal(3, retry.Execute(null));
                Assert.Equal(2, transport.Opens);
            }
            else
            {
                Assert.Equal(3, await read.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal((1, 2, 0), (transport.Opens, transport.Reads, transport.Sets));
            }
        }
        finally
        {
            reply.Set();
            manager.DeviceServices.Remove(wheel);
        }
    });

    [Fact]
    public Task CameraFirstSkipsStandaloneOpenAndKeepsExclusiveControl() => WpfTestHost.Invoke(async () =>
    {
        var transport = new FakeTransport { Port = 4 };
        using var wheel = new DeviceCfwPort(new() { Id = -2, Code = "camera-wheel-" + Guid.NewGuid(), Value = "{}" }, new(transport));
        wheel.Config.SzComName = Connection().PortName;
        wheel.DisplayConfig.UseLocalCfwPort = wheel.DisplayConfig.LocalAutoConnect = true;
        ILocalAutoConnect startup = wheel;
        using (var camera = await Task.Run(() => wheel.ReserveLocalCameraCapture()))
        {
            Assert.Null(startup.TryConnectAtStartup());
            Assert.Equal(MsgRecordState.Fail, wheel.DService.SetPort(1).MsgRecordState);
            Assert.Throws<InvalidOperationException>(() => wheel.DService.ReserveForCalibration());
            Assert.Equal(4, camera.Execute(null));
        }
        Assert.Null(startup.TryConnectAtStartup());
        Assert.Equal((1, 2, 0), (transport.Opens, transport.Reads, transport.Sets));
    });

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

    [Theory]
    [InlineData("VRS", "20220701", "20220701")]
    [InlineData("MXP", "06\r\n", "06")]
    [InlineData("MXP", "6", "6")]
    [InlineData("RESET", "", "")]
    public void DiagnosticsUseBareAsciiAndDoNotExpectAResetAcknowledgement(string command, string response, string expected)
    {
        using var wire = new DiagnosticWire(response);
        Assert.Equal(expected, LocalCfwPortTransport.ExchangeDiagnostic(wire, command, 3700));
        Assert.Equal(Encoding.ASCII.GetBytes(command), wire.ToArray());
        Assert.Equal(3700, wire.WriteTimeout);
    }

    [Fact]
    public void DiagnosticQueryDoesNotTreatSilenceAsAReply()
    {
        using var wire = new DiagnosticWire("");
        Assert.Throws<TimeoutException>(() => LocalCfwPortTransport.ExchangeDiagnostic(wire, "VRS", 1700));
        Assert.Equal(1700, wire.ReadTimeout);
    }

    [Fact]
    public Task LocalWheelCardShowsManualDiagnosticsOnlyWhenConnected() => WpfTestHost.Invoke(async () =>
    {
        var resources = Application.Current.Resources.MergedDictionaries;
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        try
        {
            foreach (var dictionary in theme) resources.Add(dictionary);
            var transport = new FakeTransport { Port = 1 };
            using var wheel = new DeviceCfwPort(new() { Id = -2, Code = "card-" + Guid.NewGuid(), Value = "{}" }, new(transport));
            wheel.Config.Name = "DEV.FilterWheel.Default";
            wheel.Config.SzComName = Connection().PortName;
            wheel.DisplayConfig.UseLocalCfwPort = true;
            using var card = new DisplayCfwPort(wheel);
            var panel = (StackPanel)card.FindName("DiagnosticActions");
            Assert.Equal(Visibility.Collapsed, panel.Visibility);
            Assert.Equal(MsgRecordState.Success, await wheel.DService.Open().WorkerCompletion!);
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Equal(Visibility.Visible, panel.Visibility);
            Assert.True(panel.IsEnabled);
            Assert.Equal(new[] { "VRS", "MXP", "RESET" }, panel.Children.OfType<Button>().Select(b => b.Content));
            Assert.Empty(transport.Diagnostics);
            card.Measure(new Size(300, double.PositiveInfinity));
            card.Arrange(new Rect(0, 0, 300, card.DesiredSize.Height));
            card.UpdateLayout();
            var settings = (Button)card.FindName("ConfigureButton");
            Assert.True(settings.TransformToVisual(card).Transform(new Point(settings.ActualWidth, 0)).X
                <= panel.TransformToVisual(card).Transform(new Point()).X);
            Assert.Equal(MsgRecordState.Success, await wheel.DService.Clsoe().LegacyNotificationCompletion);
            Assert.Equal(Visibility.Collapsed, panel.Visibility);
        }
        finally
        {
            foreach (var dictionary in theme) resources.Remove(dictionary);
        }
    });

    [Fact]
    public Task DiagnosticsRequireAnIdleLocalWheelAndResetReplacesConfirmedPositions() => WpfTestHost.Invoke(async () =>
    {
        var transport = new FakeTransport { Port = 4 };
        using var wheel = new DeviceCfwPort(new() { Id = -2, Code = "diag-" + Guid.NewGuid(), Value = "{}" }, new(transport));
        wheel.Config.SzComName = Connection().PortName;
        wheel.DisplayConfig.WheelCount = 2;
        wheel.DisplayConfig.SecondWheelStart = 3;
        wheel.DisplayConfig.TargetPortNum = 2;
        wheel.CfwBackend.ObserveService(DeviceStatusType.Opened);
        await Assert.ThrowsAsync<InvalidOperationException>(() => wheel.RunLocalDiagnosticAsync("RESET"));
        wheel.CfwBackend.ObserveService(DeviceStatusType.Closed);
        wheel.DisplayConfig.UseLocalCfwPort = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => wheel.RunLocalDiagnosticAsync("RESET"));
        Assert.Equal(MsgRecordState.Success, await wheel.DService.Open().WorkerCompletion!);
        await Dispatcher.Yield(DispatcherPriority.Background);
        using (wheel.DService.ReserveForCalibration())
            await Assert.ThrowsAsync<InvalidOperationException>(() => wheel.RunLocalDiagnosticAsync("RESET"));
        Assert.Empty(transport.Diagnostics);
        Assert.Equal("20220701", (await wheel.RunLocalDiagnosticAsync("VRS")).Reply);
        Assert.Equal("06", (await wheel.RunLocalDiagnosticAsync("MXP")).Reply);
        Assert.Equal(4, wheel.ConfirmedPort);
        Assert.Equal(4, wheel.RecentPositions.Second);
        var reset = wheel.RunLocalDiagnosticAsync("RESET");
        Assert.Throws<InvalidOperationException>(() => wheel.DService.ReserveForCalibration());
        Assert.Equal(0, (await reset).Port);
        Assert.Equal(0, wheel.ConfirmedPort);
        Assert.Null(wheel.RecentPositions.Second);
        Assert.Null(wheel.LocalSession.LastConfirmedInRange(3, 6));
        Assert.Equal(2, wheel.DisplayConfig.TargetPortNum);
        Assert.Equal(0, transport.Sets);
        Assert.Equal(new[] { "VRS", "MXP", "RESET" }, transport.Diagnostics);
    });

    [Fact]
    public Task ResetRetriesOnlyNowAndDoesNotRetainOldPositionsOnTimeout() => WpfTestHost.Invoke(async () =>
    {
        var transport = new FakeTransport { Port = 3 };
        using var wheel = new DeviceCfwPort(new() { Id = -2, Code = "reset-" + Guid.NewGuid(), Value = "{}" }, new(transport));
        wheel.Config.SzComName = Connection().PortName;
        wheel.Config.RetryCount = 1;
        wheel.DisplayConfig.UseLocalCfwPort = true;
        Assert.Equal(MsgRecordState.Success, await wheel.DService.Open().WorkerCompletion!);
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.Equal(3, wheel.ConfirmedPort);
        transport.ReadTimesOut = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => wheel.RunLocalDiagnosticAsync("RESET"));
        Assert.Equal(new[] { "RESET" }, transport.Diagnostics);
        Assert.Equal(3, transport.Reads);
        Assert.Null(wheel.ConfirmedPort);
        Assert.Null(wheel.LocalSession.LastConfirmedInRange(0, 6));
        transport.ReadTimesOut = false;
        Assert.Equal(MsgRecordState.Success, await wheel.DService.GetPort().LegacyNotificationCompletion);
        Assert.Equal(0, wheel.ConfirmedPort);
    });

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

    private sealed class DiagnosticWire(string reply) : MemoryStream
    {
        private int index;
        public override int ReadTimeout { get; set; }
        public override int WriteTimeout { get; set; }
        public override int ReadByte() => index < reply.Length ? reply[index++] : throw new TimeoutException();
    }

    private sealed class FakeTransport : ILocalCfwPortTransport
    {
        public List<string> Diagnostics { get; } = [];
        public string Diagnostic(string command, int timeout)
        {
            Diagnostics.Add(command);
            if (command == "RESET") { Port = 0; return ""; }
            return command == "VRS" ? "20220701" : "06";
        }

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
