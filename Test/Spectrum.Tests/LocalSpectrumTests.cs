using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using ColorVision.Engine.Services.Devices.Spectrum.Local;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.CfwPort.Local;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.UI.Tests;
using cvColorVision;
using Newtonsoft.Json;
using EngineSettings = ColorVision.Engine.Services.Devices.Spectrum.Configs.GetDataConfig;
using EngineSpectrometerType = ColorVision.Engine.Services.Devices.Spectrum.Configs.SpectrometerType;
using System.IO;
using System.Text;

namespace Spectrum.Tests;

[CollectionDefinition("LocalSpectrumDriver", DisableParallelization = true)]
public sealed class LocalSpectrumDriverCollection;

[Collection("LocalSpectrumDriver")]
public sealed class LocalSpectrumTests
{
    [Theory]
    [InlineData(null, false, false)]
    [InlineData(-1, false, false)]
    [InlineData(0, false, false)]
    [InlineData(1, false, true)]
    [InlineData(null, true, true)]
    public void LocalOpenChecksExpiryOrSkipsValidationAndReleasesRejectedConnections(int? expirySeconds, bool skipValidation, bool allowed)
    {
        DateTime now = new(2026, 10, 13, 12, 0, 0);
        LicenseModel license = new() { LiceType = 1, ExpiryDate = expirySeconds.HasValue ? now.AddSeconds(expirySeconds.Value) : null, LicenseValue = "not a license payload" };
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native,
            ensureLicenseAvailable: config =>
            {
                Assert.Equal(native.Serial, config.SN);
                LocalSpectrumLicense.EnsureNotExpired(license.ExpiryDate, skipValidation, now);
            });

        if (allowed)
        {
            session.Open(Config());
            Assert.True(session.IsOpen);
            Assert.Equal(0, native.CloseCalls);
            Assert.Equal(0, native.ReleaseCalls);
        }
        else
        {
            Assert.Throws<LocalSpectrumLicenseException>(() => session.Open(Config()));
            Assert.False(session.IsOpen);
            Assert.False(session.IsQuarantined);
            Assert.Equal(1, native.CloseCalls);
            Assert.Equal(1, native.ReleaseCalls);
            using var lease = SpectrometerDriverLease.TryAcquire();
            Assert.NotNull(lease);
        }
        Assert.Equal(1, native.CreateCalls);
    }

    [Fact]
    public void ExpiryDoesNotInterruptAnOpenSpectrumSessionAndIsRecheckedAfterClose()
    {
        using var files = new CalibrationFiles();
        DateTime now = new(2026, 10, 13, 12, 0, 0);
        DateTime expiry = now.AddSeconds(1);
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native,
            ensureLicenseAvailable: _ => LocalSpectrumLicense.EnsureNotExpired(expiry, skipValidation: false, now));
        session.Open(files.Config);
        now = now.AddSeconds(2);

        session.Open(files.Config);
        session.Capture(new(), files.Config);
        Assert.True(session.IsOpen);
        Assert.Equal(1, native.CreateCalls);
        Assert.Equal(0, native.CloseCalls);

        session.Close();
        Assert.Throws<LocalSpectrumLicenseException>(() => session.Open(files.Config));
        Assert.False(session.IsOpen);
        Assert.Equal(2, native.CreateCalls);
        Assert.Equal(2, native.CloseCalls);
        Assert.Equal(2, native.ReleaseCalls);
    }

    [Fact]
    public void OfflinePreferenceExposesClosedAndLocalStatusIgnoresRemoteHeartbeat()
    {
        var state = new SpectrumBackendState(true);
        state.ObserveService(DeviceStatusType.OffLine);
        Assert.Equal(DeviceStatusType.Closed, state.Status);
        state.SetLocalStatus(DeviceStatusType.Opened);
        state.SetPreference(false);
        state.ObserveService(DeviceStatusType.OffLine);
        Assert.True(state.OpensLocally);
        Assert.Equal(DeviceStatusType.Opened, state.Status);
        Assert.Throws<InvalidOperationException>(() => state.BeginServiceCommand("GetData"));
        state.SetLocalStatus(DeviceStatusType.Closed);
        Assert.False(state.OpensLocally);
    }

    [Fact]
    public void LostServiceConnectionDoesNotReleaseItsHandle()
    {
        var state = new SpectrumBackendState(true);
        state.BeginServiceCommand("Open");
        state.ObserveService(DeviceStatusType.Opened);
        state.EndServiceCommand();
        state.ObserveService(DeviceStatusType.OffLine);
        Assert.False(state.OpensLocally);
        Assert.Throws<InvalidOperationException>(state.BeginLocalCommand);
        state.ObserveService(DeviceStatusType.Closed);
        state.BeginLocalCommand();
        Assert.Throws<InvalidOperationException>(state.BeginLocalCommand);
        Assert.Throws<InvalidOperationException>(() => state.BeginServiceCommand("Open"));
        state.EndLocalCommand();
    }

    [Theory]
    [InlineData(-123, 1)]
    [InlineData(-13004, -13006)]
    public void FailedInitializationReleasesNativeHandleAndAllowsRetry(int initCode, int closeCode)
    {
        var native = new FakeNative { InitCode = initCode, CloseCode = closeCode };
        using var session = new LocalSpectrumSession(native);
        var failure = Record.Exception(() => session.Open(Config()));
        Assert.False(session.IsQuarantined, failure?.Message);
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains($"连接光谱仪失败（{initCode}）", error.Message);
        Assert.Equal(1, native.CloseCalls);
        Assert.Equal(1, native.ReleaseCalls);
        Assert.False(session.IsOpen);
        native.InitCode = 1;
        native.CloseCode = 1;
        session.Open(Config());
        Assert.True(session.IsOpen);
    }

    [Theory]
    [InlineData(0.0005f, false)]
    [InlineData(2_147_483.75f, true)]
    public void UnrepresentableCaptureTimeIsRejectedBeforeCallingNative(float time, bool eqe)
    {
        using var files = new CalibrationFiles();
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native);
        session.Open(files.Config);

        Assert.Contains("积分时间", Assert.Throws<InvalidOperationException>(() =>
            session.Capture(new() { IntegralTime = time, Eqe = eqe, Current = 1, AutoInitDark = true }, files.Config)).Message);
        Assert.Empty(native.Calls);
    }

    [Theory]
    [InlineData(0.0005f)]
    [InlineData(2_147_483.75f)]
    public void UnrepresentableManualDarkTimeIsRejectedBeforeCallingNative(float time)
    {
        using var files = new CalibrationFiles();
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native);
        session.Open(files.Config);

        Assert.Contains("积分时间", Assert.Throws<InvalidOperationException>(() =>
            session.Dark(new() { IntegralTime = time }, files.Config)).Message);
        Assert.Empty(native.Calls);
    }

    [Theory]
    [InlineData(2_147_483.75f, null)]
    [InlineData(0.0005f, 0)]
    public void UnrepresentableAutoExposureResultDoesNotChangeTheRequestOrMoveNd(float time, int? ndPort)
    {
        using var files = new CalibrationFiles();
        if (ndPort.HasValue) ConfigureNd(files.Config, files.Config);
        var wheel = new FakeNd { Port = ndPort ?? 0 };
        var native = new FakeNative { AutoTimes = new([time, 100]) };
        using var session = new LocalSpectrumSession(native, nd: new(_ => wheel));
        session.Open(files.Config);
        var parameters = new LocalSpectrumParameters { IntegralTime = 25, AutoIntegration = true, AutoInitDark = true, IsWithND = ndPort.HasValue };

        Assert.Contains("积分时间", Assert.Throws<InvalidOperationException>(() => session.Capture(parameters, files.Config)).Message);
        Assert.Equal(25, parameters.IntegralTime);
        Assert.Empty(wheel.Moves);
        Assert.Equal(0, native.DarkCalls);
        Assert.Equal(0, native.CaptureCalls);
    }

    [Theory]
    [InlineData(0.001f)]
    [InlineData(2_147_483.5f)]
    public void RepresentableIntegrationTimeBoundariesReachDarkAndCapture(float time)
    {
        using var files = new CalibrationFiles();
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(files.Config);

        session.Capture(new() { IntegralTime = time, AutoInitDark = true }, files.Config);

        Assert.Equal(time, native.DarkTime);
        Assert.Equal((time, 1), native.CaptureTiming);
    }

    [Theory]
    [InlineData(25f, 30f, 2, false)]
    [InlineData(4f, 10f / 3f, 18, false)]
    [InlineData(4f, 10f / 3f, 18, true)]
    public void SynchronizedCaptureUsesTheSameEffectiveTimingForDarkAndLight(float time, float effectiveTime, int effectiveAverage, bool autoIntegration)
    {
        using var files = new CalibrationFiles();
        files.Config.GetDataConfig.IsSyncFrequencyEnabled = true;
        files.Config.GetDataConfig.Syncfreq = 100;
        files.Config.GetDataConfig.SyncfreqFactor = 3;
        files.Config.IsShutterEnable = autoIntegration;
        var native = new FakeNative { AutoTimes = new([time]), DarkSampleValue = exposure => exposure };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore,
            shutter: new(_ => new FakeShutterPort(native.Calls), waitForSettle: _ => { }));
        session.Open(files.Config);
        var parameters = new LocalSpectrumParameters { IntegralTime = autoIntegration ? 100 : time, NumberOfAverage = 2, AutoInitDark = true, AutoIntegration = autoIntegration };

        var result = session.Capture(parameters, files.Config);

        Assert.Equal(effectiveTime, native.DarkTime);
        Assert.Equal(effectiveAverage, native.DarkAverage);
        Assert.Equal((effectiveTime, effectiveAverage), native.CaptureTiming);
        Assert.Equal(effectiveTime, result.IntegralTime);
        Assert.Equal(effectiveAverage, LocalSpectrumResultService.CreateModel(result, parameters).iAveNum);
        Assert.Equal(effectiveTime, native.LastCaptureDark[0]);
        Assert.Equal(time, parameters.IntegralTime);
        Assert.Equal(2, parameters.NumberOfAverage);
    }

    [Fact]
    public void SdkFaultReportsRestartInstructionAndReleasesTheWrapperHandle()
    {
        var native = new FakeNative { InitCode = Spectrometer.SdkFaultErrorCode };
        using var session = new LocalSpectrumSession(native);

        var error = Assert.Throws<InvalidOperationException>(() => session.Open(Config()));

        Assert.Contains("-13025", error.Message);
        Assert.Contains("重启", error.Message);
        Assert.False(session.IsOpen);
        Assert.Equal(1, native.CloseCalls);
        Assert.Equal(1, native.ReleaseCalls);
        Assert.Equal(0, native.CaptureCalls);
    }

    [Theory]
    [InlineData(EngineSpectrometerType.Gaolitong, 0, "TEST-SPECTRUM")]
    [InlineData(EngineSpectrometerType.Gaolitong, 10, null)]
    [InlineData(EngineSpectrometerType.CMvSpectra, 0, null)]
    [InlineData(EngineSpectrometerType.LightModule, 0, null)]
    public void OnlyGaolitongUsbPassesTheSelectedSerialToInit(EngineSpectrometerType type, int port, string? expectedSerial)
    {
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native);
        var config = Config();
        config.SpectrometerType = type;
        config.ComPort = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        session.Open(config);
        Assert.Equal((port, expectedSerial), Assert.Single(native.InitTargets));
    }

    [Fact]
    public void MissingGaolitongUsbTargetDoesNotRetryAnotherDevice()
    {
        var native = new FakeNative { InitCode = Spectrometer.GaolitongUsbSerialErrorCode };
        using var session = new LocalSpectrumSession(native);
        var config = Config();
        config.SpectrometerType = EngineSpectrometerType.Gaolitong;
        config.ComPort = "0";
        Assert.Contains("序列号", Assert.Throws<InvalidOperationException>(() => session.Open(config)).Message);
        Assert.Equal((0, config.SN), Assert.Single(native.InitTargets));
        Assert.Equal(1, native.CloseCalls);
        Assert.Equal(1, native.ReleaseCalls);
        Assert.False(session.IsOpen);
    }

    [Fact]
    public void WrongSerialIsRejectedAndHandleReleased()
    {
        var native = new FakeNative { Serial = "OTHER" };
        using var session = new LocalSpectrumSession(native);
        Assert.Contains("SN", Assert.Throws<InvalidOperationException>(() => session.Open(Config())).Message);
        Assert.Equal(1, native.ReleaseCalls);
        Assert.False(session.IsOpen);
    }

    [Fact]
    public void RepeatedOpenReusesHandleAndOtherSessionCannotClaimIt()
    {
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native);
        using var second = new LocalSpectrumSession(new FakeNative());
        session.Open(Config());
        session.Open(Config());
        Assert.Equal(1, native.CreateCalls);
        Assert.Throws<InvalidOperationException>(() => second.Open(Config()));
        session.Close();
        second.Open(Config());
        Assert.True(second.IsOpen);
    }

    [Fact]
    public void SharedDriverLeaseAlsoProtectsNonEngineClients()
    {
        using var lease = SpectrometerDriverLease.TryAcquire();
        Assert.NotNull(lease);
        using var session = new LocalSpectrumSession(new FakeNative());
        Assert.Throws<InvalidOperationException>(() => session.Open(Config()));
    }

    [Fact]
    public void CalibrationFailurePreventsNativeMeasurement()
    {
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native);
        var config = Config();
        session.Open(config);
        Assert.Throws<InvalidOperationException>(() => session.Capture(new(), config));
        Assert.Equal(0, native.CaptureCalls);
    }

    [Fact]
    public void StopCancelsPendingCommandAndKeepsReservationUntilWorkReturns()
    {
        var backend = new SpectrumBackendState(true);
        backend.BeginLocalCommand();
        CancellationToken first = backend.LocalCancellationToken;
        Task stopped = backend.StopLocalCommandAsync();
        Assert.True(first.IsCancellationRequested);
        Assert.False(stopped.IsCompleted);
        Assert.Throws<InvalidOperationException>(backend.BeginLocalCommand);
        backend.EndLocalCommand();
        Assert.True(stopped.IsCompletedSuccessfully);
        backend.BeginLocalCommand();
        Assert.False(backend.LocalCancellationToken.IsCancellationRequested);
        backend.EndLocalCommand();
    }

    [Fact]
    public async Task StopReachesRunningAutoExposureAndSessionCanBeUsedAgain()
    {
        using var files = new CalibrationFiles();
        using var entered = new ManualResetEventSlim();
        using var finishSample = new ManualResetEventSlim();
        var backend = new SpectrumBackendState(true);
        var native = new FakeNative { OnAutoTime = token => {
            entered.Set();
            token.WaitHandle.WaitOne();
            finishSample.Wait(CancellationToken.None);
        } };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(files.Config);
        var parameters = new LocalSpectrumParameters { AutoIntegration = true, AutoInitDark = true };
        backend.BeginLocalCommand();
        CancellationToken token = backend.LocalCancellationToken;
        Task capture = Task.Run(() => {
            try { session.Capture(parameters, files.Config, token); }
            finally { backend.EndLocalCommand(); }
        });
        Task stopped;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "Automatic exposure did not start");
            stopped = backend.StopLocalCommandAsync();
            Assert.True(token.IsCancellationRequested);
            Assert.False(stopped.IsCompleted);
            Assert.Throws<InvalidOperationException>(backend.BeginLocalCommand);
        }
        finally { _ = backend.StopLocalCommandAsync(); finishSample.Set(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture.WaitAsync(TimeSpan.FromSeconds(10)));
        await stopped;
        Assert.Equal(100, parameters.IntegralTime);
        Assert.Equal(0, native.DarkCalls);
        Assert.Equal(0, native.CaptureCalls);
        Assert.True(session.IsOpen);
        native.OnAutoTime = null;
        session.Capture(new() { AutoIntegration = true }, files.Config);
        Assert.Equal(1, native.CaptureCalls);
        Assert.Equal(1, native.CreateCalls);
    }

    [Theory]
    [InlineData(Spectrometer.AutoExposureCancelledErrorCode)]
    [InlineData(Spectrometer.AutoExposureNotConvergedErrorCode)]
    public void AutoExposureFailureDoesNotContinueToDarkOrMeasurement(int code)
    {
        using var files = new CalibrationFiles();
        var native = new FakeNative { AutoTimeCode = code };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(files.Config);
        var parameters = new LocalSpectrumParameters { AutoIntegration = true, AutoInitDark = true };
        if (code == Spectrometer.AutoExposureCancelledErrorCode)
            Assert.Throws<OperationCanceledException>(() => session.Capture(parameters, files.Config));
        else
            Assert.Contains("无法收敛", Assert.Throws<InvalidOperationException>(() => session.Capture(parameters, files.Config)).Message);
        Assert.Equal(100, parameters.IntegralTime);
        Assert.Equal(0, native.DarkCalls);
        Assert.Equal(0, native.CaptureCalls);
        Assert.True(session.IsOpen);
    }

    [Fact]
    public void CancellationDuringFinalAcquisitionRetainsTheCompletedResult()
    {
        using var files = new CalibrationFiles();
        using var cancellation = new CancellationTokenSource();
        var native = new FakeNative { OnCapture = cancellation.Cancel };
        using var session = new LocalSpectrumSession(native);
        session.Open(files.Config);
        LocalSpectrumCapture result = session.Capture(new(), files.Config, cancellation.Token);
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(401, result.Data.fPL.Length);
        Assert.Equal(1, native.CaptureCalls);
    }

    [Fact]
    public void CaptureUsesAutoTimeDarkAndCalibrationThenReturnsSpectrumInMemory()
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(config);
        var result = session.Capture(new() { AutoIntegration = true, AutoInitDark = true }, config);
        Assert.Equal(240, result.IntegralTime);
        Assert.Equal(1, native.DarkCalls);
        Assert.Equal(new[] { "smoothing", "wave", "magnitude", "auto", "dark", "capture" }, native.Calls);
        Assert.Equal(401, result.Data.fPL.Length);
        Assert.True(session.IsOpen);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public void ShutterCaptureBlocksOnlyForDarkAndThenRestoresTransmission(bool eqe, bool useFilterWheel, bool reverseLocalShutter)
    {
        using var files = new CalibrationFiles();
        files.Config.IsShutterEnable = true;
        files.Config.ShutterCfg.UseFilterWheel = useFilterWheel;
        files.Config.ShutterCfg.ReverseLocalShutter = !reverseLocalShutter;
        var native = new FakeNative();
        var port = new FakeShutterPort(native.Calls) { DarkCommand = reverseLocalShutter ? "b" : "a" };
        var wheel = new FakeFilterWheel(native.Calls, files.Config.ShutterCfg);
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore, shutter: new(_ => port, _ => wheel, ms =>
        {
            Assert.Equal(files.Config.ShutterCfg.DelayTime, ms);
            native.Calls.Add("shutter-settled");
        }));
        session.Open(files.Config);
        files.Config.ShutterCfg.ReverseLocalShutter = reverseLocalShutter;
        var result = session.Capture(new() { AutoIntegration = true, AutoInitDark = true, Eqe = eqe, Current = 1 }, files.Config);
        Assert.Equal(240, result.IntegralTime);
        string[] expected = useFilterWheel
            ? ["smoothing", "wave", "magnitude", "auto", "shutter-dark", "dark", "shutter-light", "capture"]
            : ["smoothing", "wave", "magnitude", "shutter-light", "shutter-settled", "auto", "shutter-dark", "shutter-settled", "dark", "shutter-light", "shutter-settled", "capture"];
        Assert.Equal(expected, native.Calls);
        Assert.Equal((240f, 1), Assert.Single(native.DarkCaptureSettings));
        Assert.Equal((240f, 1), native.CaptureTiming);
        Assert.Equal(240f, files.DarkStore.LoadMeasured(files.Config.SN)!.IntegralTime);
        Assert.Equal(useFilterWheel ? 0 : 3, port.DiscardCalls);
        if (useFilterWheel)
        {
            Assert.Empty(port.Commands);
            Assert.Equal(new[] { 0, 5 }, wheel.Ports);
            Assert.True(wheel.Disposed);
        }
        else
        {
            string[] expectedCommands = reverseLocalShutter ? ["a", "b", "a"] : ["b", "a", "b"];
            Assert.Equal(expectedCommands, port.Commands);
        }
        session.Close();
        Assert.Equal(!useFilterWheel, port.Disposed);
    }

    [Theory]
    [InlineData("b", "a", false)]
    [InlineData("OPEN", "CLOSE", false)]
    [InlineData("a", "b", true)]
    public void LocalSerialShutterUsesItsOwnDirectionForManualControlAndCalibration(string serviceOpen, string serviceClose, bool reverseLocalShutter)
    {
        using var files = new CalibrationFiles();
        files.Config.IsShutterEnable = true;
        files.Config.ShutterCfg.OpenCmd = serviceOpen;
        files.Config.ShutterCfg.CloseCmd = serviceClose;
        files.Config.ShutterCfg.ReverseLocalShutter = reverseLocalShutter;
        var native = new FakeNative();
        var port = new FakeShutterPort(native.Calls);
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore, shutter: new(_ => port, waitForSettle: _ => { }));
        session.Open(files.Config);
        string[] expectedCommands = reverseLocalShutter ? ["b", "a"] : ["a", "b"];

        session.ControlShutter("ShutterDoClose", files.Config);
        session.ControlShutter("ShutterDoOpen", files.Config);
        Assert.Equal(expectedCommands, port.Commands);
        port.Commands.Clear();

        session.Dark(new(), files.Config);
        Assert.Equal(expectedCommands, port.Commands);
        port.Commands.Clear();

        session.Capture(new() { AutoInitDark = true }, files.Config);

        Assert.Equal(expectedCommands, port.Commands);
        Assert.Equal(2, native.DarkCalls);
        Assert.Equal(1, native.CaptureCalls);
    }

    [Theory]
    [InlineData(false, 2000f, 40000f, true)]
    [InlineData(true, 2000f, 40000f, false)]
    [InlineData(false, 40000f, 2000f, false)]
    [InlineData(true, 40000f, 2000f, true)]
    [InlineData(false, 2000f, 65535f, true)]
    [InlineData(false, 65535f, 67000f, null)]
    [InlineData(false, 2000f, 2500f, null)]
    public void ShutterDirectionCheckUsesFixedRawSamplesAndPreservesDarkCalibration(bool reverseLocalShutter,
        float aPeak, float bPeak, bool? matchesSetting)
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        config.IsShutterEnable = true;
        config.ShutterCfg.ReverseLocalShutter = reverseLocalShutter;
        var native = new FakeNative { DarkValue = 123 };
        var port = new FakeShutterPort(native.Calls) { DarkCommand = reverseLocalShutter ? "b" : "a" };
        using var session = new LocalSpectrumSession(native, shutter: new(_ => port, waitForSettle: _ => { }), adaptiveDarkStore: files.DarkStore);
        session.Open(config);
        session.Dark(new(), config);
        port.Commands.Clear();
        native.Calls.Clear();
        native.DarkCaptureSettings.Clear();
        var peaks = new Queue<float>([aPeak, bPeak]);
        native.DarkSampleValue = _ => peaks.Dequeue();

        var result = session.CheckShutterDirection(new() { IntegralTime = 123.5f, NumberOfAverage = 3,
            AutoIntegration = true, AutoInitDark = true }, config);

        Assert.Equal(matchesSetting, result.MatchesSetting);
        Assert.Equal((aPeak, bPeak), (result.APeak, result.BPeak));
        Assert.Equal((123.5f, 3), (result.IntegralTime, result.NumberOfAverage));
        Assert.Equal(new[] { (123.5f, 3), (123.5f, 3) }, native.DarkCaptureSettings);
        string[] expectedCommands = reverseLocalShutter ? ["a", "b", "a"] : ["a", "b"];
        Assert.Equal(expectedCommands, port.Commands);
        string[] expectedCalls = reverseLocalShutter
            ? ["shutter-light", "dark", "shutter-dark", "dark", "shutter-light"]
            : ["shutter-dark", "dark", "shutter-light", "dark"];
        Assert.Equal(expectedCalls, native.Calls);
        Assert.Equal(0, native.CaptureCalls);
        Assert.Equal(reverseLocalShutter, result.ReverseShutter);
        Assert.Equal(reverseLocalShutter, config.ShutterCfg.ReverseLocalShutter);

        session.Capture(new(), config);
        Assert.Equal(new[] { 123f, 123f, 0f }, native.LastCaptureDark[..3]);
    }

    [Theory]
    [InlineData(false, "acknowledgement")]
    [InlineData(false, "cancellation")]
    [InlineData(true, "capture")]
    public void ShutterDirectionCheckRestoresTransmissionWhenTheConfiguredDarkStepFails(bool reverseLocalShutter, string failure)
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        config.IsShutterEnable = true;
        config.ShutterCfg.ReverseLocalShutter = reverseLocalShutter;
        string darkCommand = reverseLocalShutter ? "b" : "a";
        int darkSampleIndex = reverseLocalShutter ? 2 : 1;
        using var stop = new CancellationTokenSource();
        var native = new FakeNative();
        native.OnDark = () =>
        {
            if (native.DarkCalls != darkSampleIndex) return;
            if (failure == "cancellation") stop.Cancel();
            else if (failure == "capture") native.DarkCode = -3;
        };
        var port = new FakeShutterPort(native.Calls)
        {
            DarkCommand = darkCommand,
            Reply = command =>
            {
                bool acknowledgeOn = command == "a";
                if (failure == "acknowledgement" && command == darkCommand) acknowledgeOn = !acknowledgeOn;
                return [acknowledgeOn ? "turn on" : "turn off"];
            }
        };
        using var session = new LocalSpectrumSession(native, shutter: new(_ => port, waitForSettle: _ => { }));
        session.Open(config);

        var error = Record.Exception(() => { session.CheckShutterDirection(new(), config, cancellationToken: stop.Token); });

        if (failure == "cancellation") Assert.IsAssignableFrom<OperationCanceledException>(error);
        else Assert.IsType<InvalidOperationException>(error);
        string[] expectedCommands = reverseLocalShutter ? ["a", "b", "a"] : ["a", "b"];
        Assert.Equal(expectedCommands, port.Commands);
        Assert.Equal(darkSampleIndex - (failure == "acknowledgement" ? 1 : 0), native.DarkCalls);
        Assert.Equal(0, native.CaptureCalls);
        Assert.True(session.IsOpen);
    }

    [Fact]
    public void ShutterDirectionCheckRejectsAnNdPositionChangeAndRestoresTransmission()
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        config.IsShutterEnable = true;
        ConfigureNd(config, config);
        var wheel = new FakeNd { Port = 1 };
        var native = new FakeNative { OnDark = () => wheel.Port = 0 };
        var port = new FakeShutterPort(native.Calls);
        using var session = new LocalSpectrumSession(native, shutter: new(_ => port, waitForSettle: _ => { }), nd: new(_ => wheel));
        session.Open(config);

        var error = Assert.Throws<InvalidOperationException>(() => session.CheckShutterDirection(new(), config));

        Assert.Contains("ND 孔位发生变化", error.Message);
        Assert.Equal(new[] { "a", "b" }, port.Commands);
        Assert.Equal(1, native.DarkCalls);
        Assert.Empty(wheel.Moves);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void ShutterDirectionCheckRejectsNonSerialShuttersBeforeAnyOpticalIo(bool enabled, bool useFilterWheel)
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        config.IsShutterEnable = enabled;
        config.ShutterCfg.UseFilterWheel = useFilterWheel;
        var native = new FakeNative();
        int opticalOpens = 0;
        var shutter = new LocalSpectrumShutter(_ => { opticalOpens++; return new FakeShutterPort(native.Calls); },
            _ => { opticalOpens++; return new FakeFilterWheel(native.Calls, config.ShutterCfg); }, _ => { });
        using var session = new LocalSpectrumSession(native, shutter: shutter);
        session.Open(config);
        native.Calls.Clear();

        Assert.Throws<InvalidOperationException>(() => session.CheckShutterDirection(new(), config));
        Assert.Equal(0, opticalOpens);
        Assert.Empty(native.Calls);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void CaptureWithoutDarkPreservesManualShutterState(bool shutterClosed, bool autoIntegration, bool useFilterWheel)
    {
        using var files = new CalibrationFiles();
        files.Config.IsShutterEnable = true;
        files.Config.ShutterCfg.UseFilterWheel = useFilterWheel;
        var native = new FakeNative();
        var port = new FakeShutterPort(native.Calls);
        using var session = new LocalSpectrumSession(native, shutter: new(_ => port,
            config => new FakeFilterWheel(native.Calls, config), _ => { }));
        session.Open(files.Config);
        session.ControlShutter(shutterClosed ? "ShutterDoClose" : "ShutterDoOpen", files.Config);
        Assert.Equal(new[] { shutterClosed ? "shutter-dark" : "shutter-light" }, native.Calls);
        native.Calls.Clear();

        session.Capture(new() { AutoIntegration = autoIntegration }, files.Config);

        string[] expected = ["smoothing", "wave", "magnitude"];
        Assert.Equal(expected.Concat(autoIntegration ? ["auto", "capture"] : new[] { "capture" }), native.Calls);
        string[] expectedCommands = useFilterWheel ? [] : [shutterClosed ? "a" : "b"];
        Assert.Equal(expectedCommands, port.Commands);
    }

    [Theory]
    [InlineData(true, 1, false, false, false)]
    [InlineData(false, -3, false, false, false)]
    [InlineData(false, 1, true, false, false)]
    [InlineData(false, -3, true, false, false)]
    [InlineData(true, 1, false, true, false)]
    [InlineData(false, -3, false, true, false)]
    [InlineData(false, 1, true, true, false)]
    [InlineData(false, -3, true, true, false)]
    [InlineData(true, 1, false, false, true)]
    [InlineData(false, -3, false, false, true)]
    [InlineData(false, 1, true, false, true)]
    public void FailedShutterOrDarkRestoresLightAndStopsMeasurement(bool closeFails, int darkCode, bool reopenFails, bool useFilterWheel, bool reverseLocalShutter)
    {
        using var files = new CalibrationFiles();
        files.Config.IsShutterEnable = true;
        files.Config.ShutterCfg.UseFilterWheel = useFilterWheel;
        files.Config.ShutterCfg.ReverseLocalShutter = reverseLocalShutter;
        string darkCommand = reverseLocalShutter ? "b" : "a";
        var native = new FakeNative { DarkCode = darkCode };
        bool Confirm(bool transmitting) => transmitting ? !reopenFails : !closeFails;
        var wheel = new FakeFilterWheel(native.Calls, files.Config.ShutterCfg) { Confirm = Confirm };
        int wheelAcquisitions = 0;
        var shutter = new LocalSpectrumShutter(_ => new FakeShutterPort(native.Calls)
        {
            DarkCommand = darkCommand,
            Reply = command =>
            {
                bool succeeded = Confirm(command != darkCommand);
                return [succeeded == (command == "a") ? "turn on" : "turn off"];
            }
        }, _ => { wheelAcquisitions++; return wheel; }, _ => { });
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore, shutter: shutter);
        session.Open(files.Config);
        var error = Assert.Throws<InvalidOperationException>(() => session.Capture(new() { AutoInitDark = true }, files.Config));
        string[] expected = ["smoothing", "wave", "magnitude", "shutter-dark"];
        Assert.Equal(expected.Concat(closeFails ? ["shutter-light"] : new[] { "dark", "shutter-light" }), native.Calls);
        Assert.Equal(closeFails ? 0 : 1, native.DarkCalls);
        Assert.Equal(0, native.CaptureCalls);
        if (closeFails && !useFilterWheel) Assert.Contains($"快门返回了相反状态：{(reverseLocalShutter ? "turn on" : "turn off")}", error.Message);
        if (reopenFails) Assert.Contains(useFilterWheel ? "恢复滤色轮测量位失败" : "恢复光闸通光状态失败", error.Message);
        if (darkCode != 1) Assert.Contains("光谱校零失败", error.Message);
        Assert.Equal(useFilterWheel ? 1 : 0, wheelAcquisitions);
        Assert.Equal(useFilterWheel ? 1 : 0, wheel.RestoreCalls);
        if (useFilterWheel) Assert.True(wheel.Disposed);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void FailedShutterAcknowledgementStopsCombinedCaptureAtTheFailedStep(int failedCommand)
    {
        using var files = new CalibrationFiles();
        files.Config.IsShutterEnable = true;
        var native = new FakeNative();
        var port = new FakeShutterPort(native.Calls);
        port.Reply = command =>
        {
            if (port.Commands.Count == failedCommand) command = command == "a" ? "b" : "a";
            return [command == "a" ? "turn on" : "turn off"];
        };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore, shutter: new(_ => port, waitForSettle: _ => { }));
        session.Open(files.Config);
        Assert.Throws<InvalidOperationException>(() => session.Capture(new() { AutoIntegration = true, AutoInitDark = true }, files.Config));
        Assert.Equal(failedCommand == 1 ? ["b"] : new[] { "b", "a", "b" }, port.Commands);
        Assert.Equal(failedCommand > 1, native.Calls.Contains("auto"));
        Assert.Equal(failedCommand == 3 ? 1 : 0, native.DarkCalls);
        Assert.Equal(0, native.CaptureCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CombinedShutterCaptureRestoresPreviousDarkIfAutoIntegrationOrMeasurementFails(bool autoIntegrationFails)
    {
        using var files = new CalibrationFiles();
        files.Config.IsShutterEnable = true;
        var native = new FakeNative { DarkValue = 17 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore, shutter: new(_ => new FakeShutterPort(native.Calls), waitForSettle: _ => { }));
        session.Open(files.Config);
        session.Dark(new() { IntegralTime = 55 }, files.Config);
        native.DarkValue = 99;
        native.AutoTimeCode = autoIntegrationFails ? Spectrometer.AutoExposureNotConvergedErrorCode : 1;
        native.CaptureFails = !autoIntegrationFails;

        Assert.Throws<InvalidOperationException>(() => session.Capture(new() { AutoIntegration = true, AutoInitDark = true }, files.Config));
        Assert.Equal(autoIntegrationFails ? [(55f, 1)] : new[] { (55f, 1), (240f, 1) }, native.DarkCaptureSettings);
        Assert.Equal(17, files.DarkStore.LoadMeasured(files.Config.SN)!.Samples.Span[0]);

        native.CaptureFails = false;
        session.Capture(new(), files.Config);
        Assert.Equal(new[] { 17f, 17f, 0f }, native.LastCaptureDark[..3]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void AdaptiveInitializationClosesShutterButReadingTheDarkTableDoesNot(bool useFilterWheel, bool reverseLocalShutter)
    {
        using var files = new CalibrationFiles();
        files.Config.IsShutterEnable = true;
        files.Config.ShutterCfg.UseFilterWheel = useFilterWheel;
        files.Config.ShutterCfg.ReverseLocalShutter = reverseLocalShutter;
        files.DarkSettings.StepCount = 1;
        var native = new FakeNative { DarkSampleValue = time => time };
        using var session = new LocalSpectrumSession(native, shutter: new(_ => new FakeShutterPort(native.Calls) { DarkCommand = reverseLocalShutter ? "b" : "a" },
            config => new FakeFilterWheel(native.Calls, config), _ => { }), adaptiveDarkStore: files.DarkStore);
        session.Open(files.Config);
        session.InitAutoDark(files.Config, new(files.DarkSettings));
        Assert.Equal(new[] { "shutter-dark", "dark", "dark", "shutter-light" }, native.Calls);
        native.Calls.Clear();
        float midpoint = 100 + files.DarkSettings.StepTime * 0.5f;
        session.Capture(new() { SelfAdaptionInitDark = true, IntegralTime = midpoint }, files.Config);
        Assert.Equal(new[] { "smoothing", "wave", "magnitude", "capture" }, native.Calls);
        Assert.Equal([midpoint, midpoint, 0], native.LastCaptureDark[..3]);
        Assert.Contains("暗表范围", Assert.Throws<InvalidOperationException>(
            () => session.Capture(new() { SelfAdaptionInitDark = true, IntegralTime = 99 }, files.Config)).Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AdaptiveDarkKeepsTheNdDarkHoleForEverySampleAndRestoresTheOriginalHole(bool sharedWheel)
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        ConfigureNd(config, config);
        files.DarkSettings.StepCount = 1;
        if (sharedWheel)
        {
            config.IsShutterEnable = true;
            config.ShutterCfg.UseFilterWheel = true;
            config.ShutterCfg.FilterWheelDeviceCode = "shared-wheel";
            config.ShutterCfg.DarkPort = 4;
            config.NDConfig.IsBingNDDevice = true;
            config.NDConfig.NDBindDeviceCode = "shared-wheel";
            config.NDConfig.DarkNDPort = -1;
        }

        var wheel = new FakeNd { Port = 1 };
        var native = new FakeNative { OnDark = () => Assert.Equal(4, wheel.Port) };
        var shutter = new LocalSpectrumShutter(acquireFilterWheel: _ => throw new InvalidOperationException("The ND operation already holds the wheel."));
        using var session = new LocalSpectrumSession(native, shutter: shutter, nd: new(_ => wheel), adaptiveDarkStore: files.DarkStore);
        session.Open(config);
        session.InitAutoDark(config, new(files.DarkSettings));

        Assert.Equal(2, native.DarkCalls);
        Assert.Equal([4, 1], wheel.Moves);
        Assert.Equal(1, wheel.Port);
        Assert.True(wheel.Disposed);
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("stop")]
    [InlineData("cancel")]
    public async Task PausingAdaptiveDarkFinishesTheExposureAndRestoresLightBeforeReturning(string action)
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        config.IsShutterEnable = true;
        files.DarkSettings.StepCount = 1;
        var native = new FakeNative { DarkValue = 7 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore,
            shutter: new(_ => new FakeShutterPort(native.Calls), waitForSettle: _ => { }));
        session.Open(config);
        session.Dark(new(), config);
        native.DarkValue = 11;
        session.InitAutoDark(config, new(files.DarkSettings));
        byte[] previous = File.ReadAllBytes(files.DarkPath);

        files.DarkSettings = new() { BeginIntegralTime = 20, StepTime = 20, StepCount = 2 };
        var run = new LocalAdaptiveDarkRun(files.DarkSettings);
        native.DarkSampleValue = time => time;
        native.DarkCaptureSettings.Clear();
        native.OnDark = () => { native.OnDark = null; run.TogglePause(); };
        using var cancellation = new CancellationTokenSource();
        var timeout = TimeSpan.FromSeconds(5);
        Task worker = Task.Run(() => session.InitAutoDark(config, run, cancellationToken: cancellation.Token));
        try
        {
            Assert.True(SpinWait.SpinUntil(() => run.GetProgress().IsPaused, timeout));
            var progress = run.GetProgress();
            Assert.Equal((1, 3, 40f), (progress.Completed, progress.Total, progress.IntegrationTimeMs));
            Assert.InRange(progress.RemainingMs, 100d, progress.EstimatedTotalMs);
            Assert.Equal([(20f, 1)], native.DarkCaptureSettings);
            if (action == "cancel")
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.WaitAsync(timeout));
                Assert.Equal(previous, File.ReadAllBytes(files.DarkPath));
            }
            else
            {
                if (action == "stop") run.RequestStop();
                else run.TogglePause();
                await worker.WaitAsync(timeout);
                float[] expected = action == "stop" ? [20] : [20, 40, 60];
                Assert.Equal(expected.Length, run.GetProgress().Completed);
                Assert.Equal(expected, native.DarkCaptureSettings.Select(item => item.Time));
                Assert.Equal(expected, files.DarkStore.Load(config.SN)!.GetRows().Select(row => row.IntegrationTimeMs));
            }
        }
        finally
        {
            if (!worker.IsCompleted) { cancellation.Cancel(); run.RequestStop(); }
        }

        Assert.Equal("shutter-light", native.Calls[^1]);
        var sample = new LocalSpectrumParameters { IntegralTime = action == "cancel" ? 100 : 20, SelfAdaptionInitDark = true };
        session.Capture(sample, config);
        Assert.Equal(action == "cancel" ? 11f : 20f, native.LastCaptureDark[0]);
        session.Close();
        session.Open(config);
        Assert.Equal("Adaptive", DarkSource(session.Capture(sample, config)));
        Assert.Equal("MeasuredFallback", DarkSource(session.Capture(new() { IntegralTime = 2 }, config)));
        Assert.Equal(7f, native.LastCaptureDark[0]);
    }

    [Fact]
    public void StopDuringExposureKeepsThatRowAndRedoReplacesOnlyAdaptiveHistory()
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        files.DarkSettings = new() { BeginIntegralTime = 10, StepTime = 10, StepCount = 3, NumberOfAverage = 4 };
        var native = new FakeNative { DarkValue = 9 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(config);
        session.Dark(new(), config);
        var run = new LocalAdaptiveDarkRun(files.DarkSettings);
        Assert.Equal(400, run.GetProgress().EstimatedTotalMs);
        native.DarkSampleValue = time => time;
        native.OnDark = () =>
        {
            if (native.DarkTime != 20) return;
            Assert.Equal(1, run.GetProgress().Completed);
            run.RequestStop();
        };
        session.InitAutoDark(config, run);
        Assert.Equal(2, run.GetProgress().Completed);
        Assert.Equal([10f, 20f], session.GetDarkTable(config).Table!.GetRows().Select(row => row.IntegrationTimeMs));
        Assert.Equal([10f, 20f], files.DarkStore.Load(config.SN)!.GetRows().Select(row => row.IntegrationTimeMs));
        session.Capture(new() { IntegralTime = 15 }, config, singleMeasurement: true);
        Assert.Equal(15f, native.LastCaptureDark[0]);

        native.OnDark = null;
        files.DarkSettings = new() { BeginIntegralTime = 6, StepTime = 2, StepCount = 2 };
        session.InitAutoDark(config, new(files.DarkSettings));
        Assert.Equal([6f, 8f, 10f], files.DarkStore.Load(config.SN)!.GetRows().Select(row => row.IntegrationTimeMs));
        Assert.Equal("MeasuredFallback", DarkSource(session.Capture(new() { IntegralTime = 15 }, config, singleMeasurement: true)));
        Assert.Equal(9f, native.LastCaptureDark[0]);
    }

    [Fact]
    public void StoppingBeforeFirstAdaptiveSampleClearsOnlyThePreviousTable()
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        files.DarkSettings.StepCount = 1;
        var native = new FakeNative { DarkValue = 7 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(config);
        session.Dark(new(), config);
        native.DarkValue = 11;
        session.InitAutoDark(config, new(files.DarkSettings));
        var run = new LocalAdaptiveDarkRun(files.DarkSettings);
        run.RequestStop();
        session.InitAutoDark(config, run);

        Assert.Null(files.DarkStore.Load(config.SN));
        Assert.Equal(7f, files.DarkStore.LoadMeasured(config.SN)!.Samples.Span[0]);
        Assert.Equal("Measured", DarkSource(session.Capture(new(), config)));
        Assert.Equal(7f, native.LastCaptureDark[0]);
    }

    [Theory]
    [InlineData("setup", 0)]
    [InlineData("sampling", 2)]
    [InlineData("restore", 3)]
    [InlineData("cancel", 2)]
    [InlineData("storage", 3)]
    public void AdaptiveDarkKeepsThePreviousTableUntilTheWholeOperationSucceeds(string failure, int attemptedSamples)
    {
        using var files = new CalibrationFiles();
        files.Config.IsShutterEnable = true;
        files.Config.ShutterCfg.UseFilterWheel = true;
        files.DarkSettings.StepCount = 2;
        var native = new FakeNative { DarkValue = 10 };
        bool rejectSetup = false;
        bool rejectRestore = false;
        var shutter = new LocalSpectrumShutter(acquireFilterWheel: config => rejectSetup
            ? throw new InvalidOperationException("Wheel unavailable")
            : new FakeFilterWheel(native.Calls, config) { Confirm = transmitting => !transmitting || !rejectRestore });
        using var session = new LocalSpectrumSession(native, shutter: shutter, adaptiveDarkStore: files.DarkStore);
        session.Open(files.Config);
        session.InitAutoDark(files.Config, new(files.DarkSettings));

        rejectSetup = failure == "setup";
        rejectRestore = failure == "restore";
        native.DarkValue = 99;
        using var cancellation = new CancellationTokenSource();
        int initialCalls = native.DarkCalls;
        native.OnDark = () =>
        {
            if (native.DarkCalls != initialCalls + 2) return;
            if (failure == "sampling") native.DarkCode = 0;
            if (failure == "cancel") cancellation.Cancel();
        };
        native.Calls.Clear();
        if (failure == "cancel")
            Assert.Throws<OperationCanceledException>(() => session.InitAutoDark(files.Config, new(files.DarkSettings), cancellationToken: cancellation.Token));
        else if (failure == "storage")
        {
            using var lockedFile = File.Open(Path.Combine(files.DarkStoreDirectory, files.Config.SN + ".dat"),
                FileMode.Open, FileAccess.Read, FileShare.Read);
            Assert.Contains("保存自适应暗表失败", Assert.Throws<InvalidOperationException>(
                () => session.InitAutoDark(files.Config, new(files.DarkSettings))).Message);
        }
        else
            Assert.Throws<InvalidOperationException>(() => session.InitAutoDark(files.Config, new(files.DarkSettings)));
        Assert.Equal(attemptedSamples, native.DarkCalls - initialCalls);
        Assert.Equal(failure != "setup", native.Calls.Contains("shutter-light"));

        rejectSetup = false;
        rejectRestore = false;
        native.DarkCode = 1;
        native.OnDark = null;
        var adaptive = new LocalSpectrumParameters { SelfAdaptionInitDark = true };
        session.Capture(adaptive, files.Config);
        Assert.Equal(10, native.LastCaptureDark[0]);
        session.Close();
        session.Open(files.Config);
        session.Capture(adaptive, files.Config);
        Assert.Equal(10, native.LastCaptureDark[0]);
        session.InitAutoDark(files.Config, new(files.DarkSettings));
        session.Capture(adaptive, files.Config);
        Assert.Equal(99, native.LastCaptureDark[0]);
        session.Close();
        session.Open(files.Config);
        session.Capture(adaptive, files.Config);
        Assert.Equal(99, native.LastCaptureDark[0]);
    }

    [Fact]
    public void ShutterCommandsReuseConnectionAndReleaseItOnDisconnectAndSpectrumClose()
    {
        var config = Config();
        config.IsShutterEnable = true;
        var native = new FakeNative();
        var ports = new List<FakeShutterPort>();
        var shutter = new LocalSpectrumShutter(_ => { var port = new FakeShutterPort(native.Calls); ports.Add(port); return port; }, waitForSettle: _ => { });
        using var session = new LocalSpectrumSession(native, shutter: shutter);
        session.Open(config);
        session.ControlShutter("ShutterConnect", config);
        session.ControlShutter("ShutterDoClose", config);
        session.ControlShutter("ShutterDoOpen", config);
        Assert.Single(ports);
        Assert.Equal(new[] { "shutter-dark", "shutter-light" }, native.Calls);
        session.ControlShutter("ShutterDisconnect", config);
        Assert.True(ports[0].Disposed);
        session.ControlShutter("ShutterConnect", config);
        config.ShutterCfg.Addr = "COM2";
        session.ControlShutter("ShutterDoOpen", config);
        Assert.Equal(3, ports.Count);
        Assert.True(ports[1].Disposed);
        session.Close();
        Assert.All(ports, port => Assert.True(port.Disposed));
    }

    [Fact]
    public void CloseStillReleasesTheDirectNdWheelWhenShutterDisposalFails()
    {
        var config = Config();
        config.IsShutterEnable = true;
        config.NDConfig.IsNDPort = true;
        config.NDConfig.IsBingNDDevice = false;
        config.NDConfig.SzComName = "COM48125";
        config.NDConfig.BaudRate = 9600;
        config.NDConfig.LocalNDPortCount = 6;

        var failure = new IOException("shutter disposal failed");
        var shutterPort = new FakeShutterPort([]) { DisposeFailure = failure };
        var shutter = new LocalSpectrumShutter(_ => shutterPort);
        var spectrum = new FakeNative();
        var wheel = new FakeDirectNdTransport();
        using var session = new LocalSpectrumSession(spectrum, shutter: shutter, nd: new(directSession: new(wheel)));
        session.Open(config);
        session.ControlShutter("ShutterConnect", config);
        Assert.Equal(1, wheel.OpenCalls);

        Assert.Same(failure, Assert.Throws<IOException>(session.Close));

        Assert.Equal(1, spectrum.CloseCalls);
        Assert.Equal(1, spectrum.ReleaseCalls);
        Assert.Equal(1, wheel.CloseCalls);
        LocalCfwPortSession.EnsureNotLocallyOwned(config.NDConfig.SzComName);
        Assert.False(session.IsOpen);
        Assert.False(session.IsQuarantined);
        session.Open(config);
        Assert.Equal(2, wheel.OpenCalls);
    }

    [Fact]
    public void ShutterTimeoutAndStaleOppositeReplyCannotConfirmCommand()
    {
        var config = new ShutterConfig { DelayTime = 1, OpenCmd = "OPEN", CloseCmd = "CLOSE" };
        var port = new FakeShutterPort([]) { Reply = _ => [] };
        int settleCalls = 0;
        var shutter = new LocalSpectrumShutter(_ => port, waitForSettle: _ => settleCalls++);
        shutter.Connect(config);
        port.Pending.Enqueue("turn on");
        Assert.Throws<TimeoutException>(() => shutter.SetTransmitting(false, config));
        Assert.Equal(1, port.DiscardCalls);
        Assert.True(port.Disposed);

        port = new FakeShutterPort([]) { Reply = _ => ["turn off\r\nturn on"] };
        Assert.Throws<InvalidOperationException>(() => shutter.SetTransmitting(false, config));
        Assert.True(port.Disposed);
        Assert.Equal(0, settleCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MeasuredDarkSurvivesANewSessionWithBothZeroingOptionsOff(bool auto)
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        var native = new FakeNative { DarkValue = 123.5f };
        var settings = new LocalSpectrumParameters { IntegralTime = 19, NumberOfAverage = 10, AutoInitDark = auto };
        using (var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore))
        {
            session.Open(config);
            if (auto) session.Capture(settings, config);
            else session.Dark(settings, config);
        }
        var saved = files.DarkStore.LoadMeasured(config.SN)!;
        Assert.Equal(19, saved.IntegralTime);
        Assert.Equal(10, saved.NumberOfAverage);
        Assert.Equal(2, saved.Samples.Length);
        Assert.Null(files.DarkStore.Load(config.SN));
        Assert.Equal(files.DarkPath, Assert.Single(Directory.GetFiles(files.DarkStoreDirectory)));
        Assert.Equal(1, native.DarkCalls);

        var next = new FakeNative();
        using var reopened = new LocalSpectrumSession(next, adaptiveDarkStore: files.DarkStore);
        config.SN = " test-spectrum ";
        reopened.Open(config);
        reopened.Capture(new() { IntegralTime = 19, NumberOfAverage = 10, Eqe = true, Current = 0.001f, AFactor = 0.857 }, config);
        Assert.Equal([123.5f, 123.5f, 0], next.LastCaptureDark[..3]);
        Assert.Equal(0, next.DarkCalls);
        reopened.Close();
        config.SN = next.Serial = "OTHER-SPECTRUM";
        reopened.Open(config);
        reopened.Capture(new(), config);
        Assert.Equal(0, next.LastCaptureDark[0]);
        reopened.Close();
        config.SN = next.Serial = "TEST-SPECTRUM";
        config.SpectrometerType = EngineSpectrometerType.LightModule;
        reopened.Open(config);
        reopened.Capture(new(), config);
        Assert.Equal(0, next.LastCaptureDark[0]);
    }

    [Fact]
    public void ForcedAdaptiveUsesActualExposureAndAcceptsBothEndsOfTheLoadedRange()
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        files.DarkSettings.StepCount = 1;
        var native = new FakeNative { DarkValue = 42, AutoTimes = new([70.294f, 201f]) };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(config);
        session.Dark(new(), config);
        native.DarkValue = 7;
        session.InitAutoDark(config, new(files.DarkSettings));
        files.DarkSettings.BeginIntegralTime = 10;
        var request = new LocalSpectrumParameters { IntegralTime = 150, AutoIntegration = true, SelfAdaptionInitDark = true };
        foreach (float time in new[] { 70.294f, 201f })
        {
            string error = Assert.Throws<InvalidOperationException>(() => session.Capture(request, config)).Message;
            Assert.Contains($"{time} ms", error);
            Assert.Contains("100–200 ms", error);
            Assert.Equal(0, native.CaptureCalls);
        }
        request.AutoIntegration = false;
        foreach (float time in new[] { 100f, 200f })
        {
            request.IntegralTime = time;
            Assert.Equal("Adaptive", DarkSource(session.Capture(request, config)));
            Assert.Equal(7, native.LastCaptureDark[0]);
        }
        Assert.Equal(42, files.DarkStore.LoadMeasured(config.SN)!.Samples.Span[0]);
    }

    [Fact]
    public void AdaptiveSelectionUsesSynchronizedExposureAndStillSavesTheActualAutomaticZero()
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        files.DarkSettings.BeginIntegralTime = 30;
        files.DarkSettings.StepCount = 1;
        config.GetDataConfig.IsSyncFrequencyEnabled = true;
        config.GetDataConfig.Syncfreq = 100;
        config.GetDataConfig.SyncfreqFactor = 3;
        var native = new FakeNative { DarkValue = 9 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(config);
        session.InitAutoDark(config, new(files.DarkSettings));
        native.DarkValue = 42;

        var result = session.Capture(new() { IntegralTime = 25, AutoInitDark = true }, config);

        Assert.Equal(30, result.IntegralTime);
        Assert.Equal("Adaptive", DarkSource(result));
        Assert.Equal(9, native.LastCaptureDark[0]);
        Assert.Equal(42, files.DarkStore.LoadMeasured(config.SN)!.Samples.Span[0]);
        Assert.Equal("MeasuredFallback", DarkSource(session.Capture(new() { IntegralTime = 20 }, config)));
        Assert.Equal(42, native.LastCaptureDark[0]);
    }

    [Fact]
    public void SingleMeasurementOutsideAdaptiveRangeSkipsSubtractionOnlyWhenMeasuredDarkIsMissing()
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        files.DarkSettings.BeginIntegralTime = 100;
        files.DarkSettings.StepCount = 1;
        var native = new FakeNative { DarkValue = 9 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(config);
        session.InitAutoDark(config, new(files.DarkSettings));
        var saved = File.ReadAllBytes(files.DarkPath);
        var request = new LocalSpectrumParameters { IntegralTime = 2, NumberOfAverage = 3 };

        var result = session.Capture(request, config, singleMeasurement: true);

        Assert.Equal("None", DarkSource(result));
        Assert.Equal((2f, 3), native.CaptureTiming);
        Assert.True(native.LastCaptureDark.Length >= native.DarkCount);
        Assert.All(native.LastCaptureDark, sample => Assert.Equal(0, sample));
        Assert.Equal(saved, File.ReadAllBytes(files.DarkPath));
        Assert.Throws<InvalidOperationException>(() => session.Capture(request, config));
        Assert.Equal("Adaptive", DarkSource(session.Capture(new() { IntegralTime = 100 }, config, singleMeasurement: true)));
        Assert.Equal(9, native.LastCaptureDark[0]);

        native.DarkValue = 42;
        session.Dark(request, config);
        Assert.Equal("MeasuredFallback", DarkSource(session.Capture(request, config, singleMeasurement: true)));
        Assert.Equal(42, native.LastCaptureDark[0]);
    }

    [Fact]
    public void RebuildingUnreadableAdaptiveTableRestoresSingleMeasurementOutsideItsRange()
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        files.DarkSettings.StepCount = 1;
        using var session = new LocalSpectrumSession(new FakeNative(), adaptiveDarkStore: files.DarkStore);
        session.Open(config);
        session.InitAutoDark(config, new(files.DarkSettings));
        session.Close();
        using (var stream = File.OpenWrite(files.DarkPath)) stream.SetLength(18);
        session.Open(config);
        var request = new LocalSpectrumParameters { IntegralTime = 2 };
        Assert.Throws<InvalidOperationException>(() => session.Capture(request, config, singleMeasurement: true));

        session.InitAutoDark(config, new(files.DarkSettings));
        Assert.Equal("None", DarkSource(session.Capture(request, config, singleMeasurement: true)));
    }

    [Fact]
    public void AdaptiveReadIsTemporaryAndNeverOverwritesMeasuredDark()
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        files.DarkSettings.StepCount = 1;
        var native = new FakeNative { DarkValue = 7 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(config);
        session.Dark(new(), config);
        native.DarkSampleValue = time => time;
        session.InitAutoDark(config, new(files.DarkSettings));
        session.Close();
        session.Open(config);
        Assert.Equal("Adaptive", DarkSource(session.Capture(new(), config)));
        Assert.Equal(100, native.LastCaptureDark[0]);
        var both = new LocalSpectrumParameters { IntegralTime = 150, AutoInitDark = true, SelfAdaptionInitDark = true };
        var snapshot = File.ReadAllBytes(files.DarkPath);
        using (File.Open(files.DarkPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal("Adaptive", DarkSource(session.Capture(both, config)));
            Assert.Equal([150, 150, 0], native.LastCaptureDark[..3]);
            Assert.Equal("MeasuredFallback", DarkSource(session.Capture(new() { IntegralTime = 201 }, config)));
            Assert.Equal(7, native.LastCaptureDark[0]);
            session.Capture(new() { IntegralTime = 125, SelfAdaptionInitDark = true }, config);
            Assert.Equal(125, native.LastCaptureDark[0]);
        }
        Assert.Equal(snapshot, File.ReadAllBytes(files.DarkPath));
        Assert.Equal(files.DarkPath, Assert.Single(Directory.GetFiles(files.DarkStoreDirectory)));
        session.Close();
        session.Open(config);
        session.Capture(new() { IntegralTime = 99 }, config);
        Assert.Equal([7, 7, 0], native.LastCaptureDark[..3]);
        Assert.Equal(3, native.DarkCalls);
        native.DarkSampleValue = null;
        native.DarkValue = 42;
        Assert.Equal("Adaptive", DarkSource(session.Capture(new() { AutoInitDark = true, IntegralTime = 150 }, config)));
        Assert.Equal(150, native.LastCaptureDark[0]);
        Assert.Equal(42, files.DarkStore.LoadMeasured(config.SN)!.Samples.Span[0]);
        session.Close();
        session.Open(config);
        session.Capture(new() { IntegralTime = 201 }, config);
        Assert.Equal(42, native.LastCaptureDark[0]);
        session.Capture(new() { IntegralTime = 175, SelfAdaptionInitDark = true }, config);
        Assert.Equal(175, native.LastCaptureDark[0]);
        session.Capture(new() { IntegralTime = 99 }, config);
        Assert.Equal(42, native.LastCaptureDark[0]);
        Assert.Equal(4, native.DarkCalls);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("range")]
    [InlineData("count")]
    [InlineData("damaged")]
    public void MeasuredDarkIsUsedAcrossTimingChangesWhenTheTableCannotSupplyDark(string fault)
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        var native = new FakeNative { DarkValue = 11 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(config);
        var adaptive = new LocalSpectrumParameters { IntegralTime = 19, NumberOfAverage = 10, SelfAdaptionInitDark = true };
        Assert.Contains("尚未建立自适应暗表", Assert.Throws<InvalidOperationException>(() => session.Capture(adaptive, config)).Message);
        Assert.Equal("None", DarkSource(session.Capture(new(), config)));
        Assert.All(native.LastCaptureDark, value => Assert.Equal(0, value));
        session.Dark(new() { IntegralTime = 19, NumberOfAverage = 10 }, config);
        if (fault != "missing")
        {
            files.DarkSettings.StepCount = 1;
            files.DarkSettings.BeginIntegralTime = fault == "range" ? 100 : 10;
            native.DarkCount = fault == "count" ? 1 : 2;
            native.DarkValue = 80;
            session.InitAutoDark(config, new(files.DarkSettings));
        }
        session.Close();
        if (fault == "damaged")
        {
            using var stream = File.OpenWrite(files.DarkPath);
            stream.SetLength(stream.Length - 1);
        }
        session.Open(config);
        int calls = native.DarkCalls;
        string expectedError = fault switch
        {
            "missing" => "尚未建立自适应暗表",
            "range" => "超出自适应暗表范围",
            "count" => "自适应暗表有 1 个采样点",
            _ => "自适应暗表加载失败"
        };
        Assert.Contains(expectedError, Assert.Throws<InvalidOperationException>(() => session.Capture(adaptive, config)).Message);
        adaptive.SelfAdaptionInitDark = false;
        string expected = fault is "missing" or "damaged" ? "Measured" : "MeasuredFallback";
        Assert.Equal(expected, DarkSource(session.Capture(adaptive, config)));
        Assert.Equal([11, 11, 0], native.LastCaptureDark[..3]);
        adaptive.IntegralTime = 20;
        Assert.Equal(expected, DarkSource(session.Capture(adaptive, config)));
        adaptive.NumberOfAverage = 1;
        var result = session.Capture(adaptive, config);
        Assert.Equal(expected, DarkSource(result));
        Assert.Equal([11, 11, 0], native.LastCaptureDark[..3]);
        Assert.Equal(19, (float)Newtonsoft.Json.Linq.JObject.Parse(result.AcquisitionParametersJson!)["Dark"]!["IntegralTime"]!);
        Assert.Equal(calls, native.DarkCalls);
        Assert.Equal(4, native.CaptureCalls);
    }

    private static string? DarkSource(LocalSpectrumCapture result) =>
        Newtonsoft.Json.Linq.JObject.Parse(result.AcquisitionParametersJson!)["Dark"]?["Source"]?.ToString();

    [Theory]
    [InlineData("file")]
    [InlineData("sample")]
    [InlineData("capture")]
    [InlineData("cancel")]
    public void FailedOrCanceledZeroKeepsPreviousSpectrumInMemoryAndOnDisk(string fault)
    {
        using var files = new CalibrationFiles();
        var native = new FakeNative { DarkValue = 17 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(files.Config);
        session.Dark(new(), files.Config);
        native.DarkValue = fault == "sample" ? float.NaN : 98;
        if (fault == "file")
        {
            using var locked = File.Open(files.DarkPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            Assert.Contains("保存暗谱失败", Assert.Throws<InvalidOperationException>(() => session.Dark(new(), files.Config)).Message);
        }
        else if (fault == "cancel")
        {
            using var stop = new CancellationTokenSource();
            native.OnCapture = stop.Cancel;
            Assert.Equal(401, session.Capture(new() { AutoInitDark = true }, files.Config, stop.Token).Data.fPL.Length);
            native.OnCapture = null;
        }
        else
        {
            native.CaptureFails = fault == "capture";
            Assert.Throws<InvalidOperationException>(() => session.Capture(new() { AutoInitDark = true }, files.Config));
            native.CaptureFails = false;
        }
        session.Capture(new(), files.Config);
        Assert.Equal(17, native.LastCaptureDark[0]);
        Assert.Single(Directory.GetFiles(files.DarkStoreDirectory));
        session.Close();
        session.Open(files.Config);
        session.Capture(new(), files.Config);
        Assert.Equal(17, native.LastCaptureDark[0]);
    }

    [Theory]
    [InlineData("checksum")]
    [InlineData("truncated")]
    [InlineData("damaged-table")]
    [InlineData("wrong-device")]
    [InlineData("count")]
    public void UnusableSavedDarkRequiresNewZeroOrResetBeforeMeasurement(string fault)
    {
        using var files = new CalibrationFiles();
        var native = new FakeNative { DarkValue = 11, DarkCount = fault == "count" ? 1 : 2 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(files.Config);
        if (fault == "damaged-table") session.InitAutoDark(files.Config, new(files.DarkSettings));
        else session.Dark(new(), files.Config);
        session.Close();
        string file = files.DarkPath;
        if (fault is "truncated" or "damaged-table")
        {
            using var stream = File.OpenWrite(file);
            stream.SetLength(18);
        }
        if (fault == "checksum")
        {
            byte[] bytes = File.ReadAllBytes(file);
            bytes[^1] ^= 1;
            File.WriteAllBytes(file, bytes);
        }
        if (fault == "wrong-device")
        {
            files.Config.SN = native.Serial = "OTHER";
            File.Move(file, file.Replace("TEST-SPECTRUM", "OTHER", StringComparison.Ordinal));
        }
        session.Open(files.Config);
        Assert.Contains("重新校零", Assert.Throws<InvalidOperationException>(() => session.Capture(new(), files.Config)).Message);
        Assert.Equal(0, native.CaptureCalls);
        native.DarkCount = 2;
        bool reset = fault is "wrong-device" or "truncated";
        if (reset) session.ResetDark(files.Config, session.GetDarkTable(files.Config));
        else session.Dark(new(), files.Config);
        session.Capture(new(), files.Config);
        Assert.Equal(reset ? 0 : 11, native.LastCaptureDark[0]);
    }

    [Fact]
    public void FailedResetKeepsBothTheActiveSpectrumAndAdaptiveTable()
    {
        using var files = new CalibrationFiles();
        files.DarkSettings.StepCount = 1;
        var native = new FakeNative { DarkValue = 18 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(files.Config);
        session.Dark(new(), files.Config);
        native.DarkValue = 80;
        session.InitAutoDark(files.Config, new(files.DarkSettings));
        var snapshot = session.GetDarkTable(files.Config);
        using (File.Open(files.DarkPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<InvalidOperationException>(() => session.ResetDark(files.Config, snapshot));
        session.Close();
        session.Open(files.Config);
        session.Capture(new() { IntegralTime = 99 }, files.Config);
        Assert.Equal(18, native.LastCaptureDark[0]);
        session.Capture(new() { SelfAdaptionInitDark = true }, files.Config);
        Assert.Equal(80, native.LastCaptureDark[0]);
    }

    [Fact]
    public void DarkTableShowsPersistedTimesAndProtectsANewerCalibration()
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        files.DarkSettings.BeginIntegralTime = 10;
        files.DarkSettings.StepTime = 15;
        files.DarkSettings.StepCount = 2;
        var native = new FakeNative { DarkSampleValue = time => time };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(config);
        session.Dark(new() { IntegralTime = 37.2f, NumberOfAverage = 5 }, config);
        session.InitAutoDark(config, new(files.DarkSettings));
        session.Close();
        files.DarkSettings.StepTime = 100;
        session.Open(config);
        var snapshot = session.GetDarkTable(config);
        Assert.Equal(37.2f, snapshot.Measured!.IntegralTime);
        Assert.Equal(5, snapshot.Measured.NumberOfAverage);
        var rows = snapshot.Table!.GetRows().ToArray();
        Assert.Equal([10f, 25f, 40f], rows.Select(row => row.IntegrationTimeMs));
        Assert.Equal([25f, 25f], rows[1].Samples.ToArray());

        session.Dark(new() { IntegralTime = 37.2f, NumberOfAverage = 5 }, config);
        Assert.Throws<InvalidOperationException>(() => session.ResetDark(config, snapshot));
        var updated = session.GetDarkTable(config);
        session.InitAutoDark(config, new(files.DarkSettings));
        Assert.Throws<InvalidOperationException>(() => session.ResetDark(config, updated));
        Assert.NotNull(files.DarkStore.LoadMeasured(config.SN));
        Assert.Equal(210f, files.DarkStore.Load(config.SN)!.MaximumIntegrationTimeMs);
    }

    [Fact]
    public void DarkTableCurvesKeepPixelSamplesSeparateFromAdaptiveTimeSeries() => WpfTestHost.Invoke(() =>
    {
        SpectrumAdaptiveDarkTable.Capture(10, 20, 1, 1, (float time, int average, float[] buffer, out int count) =>
        {
            count = 2;
            buffer[0] = time - 2;
            buffer[1] = time + 2;
            return 1;
        }, out var table);
        var measured = new SpectrumMeasuredDark(0, 20, 5, new float[] { 100, 150 });
        var window = new ColorVision.ImageEditor.Draw.SpectrumDarkTableWindow("TEST",
            (measured.IntegralTime, measured.NumberOfAverage, measured.Samples), table!.GetRows(), false, false);
        try
        {
            var plot = Assert.IsType<ScottPlot.WPF.WpfPlot>(window.FindName("Chart")).Plot;
            var measuredPoints = Assert.Single(plot.GetPlottables<ScottPlot.Plottables.Scatter>()).Data.GetScatterPoints();
            Assert.Equal([(0d, 100d), (1d, 150d)], measuredPoints.Select(p => (p.X, p.Y)));
            Assert.IsType<System.Windows.Controls.DataGrid>(window.FindName("Rows")).SelectedIndex = 2;
            var selected = Assert.Single(plot.GetPlottables<ScottPlot.Plottables.Scatter>()).Data.GetScatterPoints();
            Assert.Equal([28d, 32d], selected.Select(p => p.Y));

            Assert.IsType<System.Windows.Controls.RadioButton>(window.FindName("TrendMode")).IsChecked = true;
            var trends = plot.GetPlottables<ScottPlot.Plottables.Scatter>().Select(line => line.Data.GetScatterPoints()).ToArray();
            Assert.Equal([(10d, 10d), (30d, 30d)], trends[0].Select(p => (p.X, p.Y)));
            Assert.Equal([(10d, 12d), (30d, 32d)], trends[1].Select(p => (p.X, p.Y)));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void ResetDarkClearsManualAndAdaptiveDataWithoutReconnectingOrChangingCalibration()
    {
        using var files = new CalibrationFiles();
        var native = new FakeNative { DarkValue = 123 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        Assert.Throws<InvalidOperationException>(() => session.GetDarkTable(files.Config));
        session.Open(files.Config);
        session.Dark(new(), files.Config);
        session.Capture(new(), files.Config);
        Assert.Equal([123, 123, 0], native.LastCaptureDark[..3]);
        session.InitAutoDark(files.Config, new(files.DarkSettings));
        session.Capture(new() { SelfAdaptionInitDark = true }, files.Config);
        string wave = files.Config.WavelengthFile, magnitude = files.Config.MaguideFile;
        int darkCalls = native.DarkCalls;

        var snapshot = session.GetDarkTable(files.Config);
        session.ResetDark(files.Config, snapshot);
        var cleared = session.GetDarkTable(files.Config);
        Assert.Null(cleared.Measured);
        Assert.Null(cleared.Table);
        session.Capture(new(), files.Config);
        Assert.All(native.LastCaptureDark, value => Assert.Equal(0, value));
        Assert.Contains("尚未建立自适应暗表", Assert.Throws<InvalidOperationException>(
            () => session.Capture(new() { SelfAdaptionInitDark = true }, files.Config)).Message);
        Assert.Equal(darkCalls, native.DarkCalls);
        Assert.True(session.IsOpen);
        Assert.Equal(1, native.CreateCalls);
        Assert.Equal(0, native.CloseCalls);
        Assert.Equal(wave, files.Config.WavelengthFile);
        Assert.Equal(magnitude, files.Config.MaguideFile);

        session.Close();
        Assert.Throws<InvalidOperationException>(() => session.ResetDark(files.Config, snapshot));
        session.Open(files.Config);
        session.Capture(new(), files.Config);
        Assert.All(native.LastCaptureDark, value => Assert.Equal(0, value));
        Assert.Contains("尚未建立自适应暗表", Assert.Throws<InvalidOperationException>(
            () => session.Capture(new() { SelfAdaptionInitDark = true }, files.Config)).Message);
        session.InitAutoDark(files.Config, new(files.DarkSettings));
        session.Capture(new() { SelfAdaptionInitDark = true }, files.Config);
        Assert.Equal([123, 123, 0], native.LastCaptureDark[..3]);
    }

    [Theory]
    [InlineData(100, 100, 0, 1, "步数")]
    [InlineData(100, 0, 1, 1, "间隔")]
    [InlineData(100, 100, 1, 0, "平均次数")]
    [InlineData(0, 100, 1, 1, "积分时间")]
    [InlineData(2_147_400, 100, 1, 1, "积分时间")]
    [InlineData(100, int.MaxValue, int.MaxValue, 1, "积分时间")]
    public void InvalidAdaptiveDarkSettingsPreserveExistingCalibrationAndLeaveShutterAlone(float start, int step, int count, int average, string message)
    {
        using var files = new CalibrationFiles();
        files.Config.IsShutterEnable = true;
        var native = new FakeNative { DarkValue = 123 };
        using var session = new LocalSpectrumSession(native, shutter: new(_ => new FakeShutterPort(native.Calls), waitForSettle: _ => { }),
            adaptiveDarkStore: files.DarkStore);
        session.Open(files.Config);
        session.InitAutoDark(files.Config, new(files.DarkSettings));
        native.Calls.Clear();

        var settings = files.DarkSettings;
        settings.BeginIntegralTime = start;
        settings.StepTime = step;
        settings.StepCount = count;
        settings.NumberOfAverage = average;

        var error = Assert.Throws<InvalidOperationException>(() => session.InitAutoDark(files.Config, new(files.DarkSettings)));
        Assert.Contains(message, error.Message);
        Assert.Empty(native.Calls);
        session.Capture(new() { SelfAdaptionInitDark = true }, files.Config);
        Assert.Equal(123, native.LastCaptureDark[0]);
    }

    [Fact]
    public void AdaptiveDarkInitializationUsesTheSettingsValidatedBeforeWaitingForTheShutter()
    {
        using var files = new CalibrationFiles();
        files.Config.IsShutterEnable = true;
        var settings = files.DarkSettings;
        settings.BeginIntegralTime = 120;
        settings.StepTime = 30;
        settings.StepCount = 3;
        settings.NumberOfAverage = 2;

        var native = new FakeNative();
        var shutter = new LocalSpectrumShutter(_ => new FakeShutterPort(native.Calls), waitForSettle: _ =>
        {
            settings.BeginIntegralTime = 0;
            settings.StepTime = 0;
            settings.StepCount = 0;
            settings.NumberOfAverage = 0;
        });
        using var session = new LocalSpectrumSession(native, shutter: shutter, adaptiveDarkStore: files.DarkStore);
        session.Open(files.Config);
        session.InitAutoDark(files.Config, new(files.DarkSettings));

        Assert.Equal(0, settings.StepCount);
        Assert.Equal([(120f, 2), (150f, 2), (180f, 2), (210f, 2)], native.DarkCaptureSettings);
    }

    [Fact]
    public void ShutterRequiresOpenSpectrumAndEnabledConfiguration()
    {
        var config = Config();
        var native = new FakeNative();
        int connections = 0;
        using var session = new LocalSpectrumSession(native, shutter: new(_ => { connections++; return new FakeShutterPort([]); }));
        config.IsShutterEnable = true;
        Assert.Throws<InvalidOperationException>(() => session.ControlShutter("ShutterConnect", config));
        session.Open(config);
        config.IsShutterEnable = false;
        Assert.Throws<InvalidOperationException>(() => session.ControlShutter("ShutterDoOpen", config));
        Assert.Equal(0, connections);
    }

    [Fact]
    public void ConnectionConfigurationCannotChangeUnderAnOpenHandle()
    {
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native);
        var config = Config();
        session.Open(config);
        config.SN = "CHANGED";
        Assert.Throws<InvalidOperationException>(() => session.Dark(new(), config));
        Assert.Equal(0, native.DarkCalls);
    }

    [Fact]
    public void MeasurementFailureDoesNotCloseOrReconnectTheDevice()
    {
        using var files = new CalibrationFiles();
        var native = new FakeNative { CaptureFails = true };
        using var session = new LocalSpectrumSession(native);
        session.Open(files.Config);
        Assert.Throws<InvalidOperationException>(() => session.Capture(new(), files.Config));
        Assert.Equal(1, native.CreateCalls);
        Assert.Equal(0, native.CloseCalls);
        Assert.True(session.IsOpen);
    }

    [Theory]
    [InlineData(float.NaN, 1)]
    [InlineData(0, 1)]
    [InlineData(100, 0)]
    public void InvalidMeasurementParametersAreRejected(float time, int average)
        => Assert.Throws<InvalidOperationException>(() => new LocalSpectrumParameters { IntegralTime = time, NumberOfAverage = average }.Validate());

    [Fact]
    public void NdCaptureLoadsTheSelectedCalibrationFilesOnEveryMeasurement()
    {
        using var first = new CalibrationFiles();
        using var second = new CalibrationFiles();
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native);
        session.Open(first.Config);
        session.Capture(new() { IsWithND = true }, first.Config);
        Assert.Equal(Path.GetFullPath(first.Config.MaguideFile), native.MagnitudePath);
        session.Capture(new() { IsWithND = true }, second.Config);
        Assert.Equal(Path.GetFullPath(second.Config.MaguideFile), native.MagnitudePath);
        Assert.Equal(2, native.CaptureCalls);
    }

    // These cases protect the physical ND/calibration and dark-path boundaries, independently of UI routing.
    [Fact]
    public void SharedDualWheelConfirmsTheSelectedNdOnFirstCaptureAndRespectsLaterPhysicalChanges()
    {
        WithBoundWheel((session, scope, wheel, native) =>
        {
            var config = scope.Configuration;
            var parameters = new LocalSpectrumParameters { AutoIntegration = true, AutoInitDark = true };
            native.OnDark = () => Assert.Equal(5, wheel.Port);
            native.OnCapture = () => Assert.Equal(9, wheel.Port);
            var first = session.Capture(parameters, config, opticalScope: scope);
            Assert.Equal(1, first.NDPort);
            Assert.Equal("ND10", first.NdCalibration?.GroupName);
            Assert.Equal(config.CalibrationGroups[1].MaguideFile, native.MagnitudePath);
            Assert.Equal(1, wheel.Moves.First());

            wheel.Moves.Clear();
            Assert.Equal(1, session.Capture(parameters, config, opticalScope: scope).NDPort);
            Assert.Equal([5, 9], wheel.Moves);

            var binding = scope.Nd!;
            binding.ExecuteLocal("SetPort", 0, autoConnect: false);
            binding.ExecuteLocal("SetPort", 9, autoConnect: false);
            var changed = session.Capture(parameters, config, opticalScope: scope);
            Assert.Equal(0, changed.NDPort);
            Assert.Equal("ND0", changed.NdCalibration?.GroupName);
            Assert.Equal(config.CalibrationGroups[0].MaguideFile, native.MagnitudePath);

            binding.ExecuteLocal("Close", null, autoConnect: false);
            wheel.Moves.Clear();
            Assert.Equal(1, session.Capture(parameters, config, opticalScope: scope).NDPort);
            Assert.Equal(1, wheel.Moves.First());
        });
    }

    [Fact]
    public void SharedDualWheelValidatesAutomaticNdBeforeStartingAtTheResetPort()
    {
        WithBoundWheel((session, scope, wheel, native) =>
        {
            var config = scope.Configuration;
            var parameters = new LocalSpectrumParameters { IsWithND = true, AutoIntegration = true, AutoInitDark = true };
            config.NDConfig.LocalNDRates = new() { [0] = 0, [1] = 10, [9] = 100 };
            Assert.Throws<InvalidOperationException>(() => session.Capture(parameters, config, opticalScope: scope));
            Assert.Empty(wheel.Moves);

            config.NDConfig.LocalNDRates.Remove(9);
            native.AutoTimes = new([20, 240]);
            var result = session.Capture(parameters, config, opticalScope: scope);
            Assert.Equal([0, 1], wheel.Moves.Where(port => port < 5));
            Assert.Equal(1, result.NDPort);
            Assert.Equal(240, result.IntegralTime);
            Assert.Equal(config.CalibrationGroups[1].MaguideFile, native.MagnitudePath);
        });
    }

    [Fact]
    public void SharedDualWheelDoesNotMeasureWithAnInvalidOrUnconfirmedInitialNd()
    {
        WithBoundWheel((session, scope, wheel, native) =>
        {
            var config = scope.Configuration;
            void Capture() => session.Capture(new() { AutoIntegration = true, AutoInitDark = true }, config, opticalScope: scope);
            var group = config.CalibrationGroups[1];
            config.ActiveCalibrationGroupName = "missing";
            Assert.Throws<InvalidOperationException>(Capture);
            config.ActiveCalibrationGroupName = group.GroupName;
            group.NDHoleIndex = 9;
            Assert.Throws<InvalidOperationException>(Capture);
            group.NDHoleIndex = 1;
            string magnitude = group.MaguideFile;
            group.MaguideFile = "missing-mag.dat";
            Assert.Throws<InvalidOperationException>(Capture);
            Assert.Empty(wheel.Moves);

            group.MaguideFile = magnitude;
            wheel.IgnoreMoves = true;
            Assert.Throws<InvalidOperationException>(Capture);
            Assert.Equal([1], wheel.Moves);
            Assert.DoesNotContain("auto", native.Calls);
            Assert.Equal(0, native.DarkCalls);
            Assert.Equal(0, native.CaptureCalls);
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void SingleCaptureUsesCurrentCalibrationWhenBoundWheelCannotOpenAndRetriesNextTime(bool sharedShutter, bool autoNd)
    {
        WithBoundWheel((session, scope, wheel, native) =>
        {
            var config = scope.Configuration;
            config.ActiveCalibrationGroupName = "ND0";
            wheel.OpenFailure = new FileNotFoundException("Could not find file 'COM7649'.");
            var parameters = new LocalSpectrumParameters { AutoIntegration = autoNd, IsWithND = autoNd };
            var result = session.Capture(parameters, config, opticalScope: scope, singleMeasurement: true);
            Assert.Null(result.NDPort);
            Assert.Null(result.NdCalibration);
            Assert.Null(LocalSpectrumResultService.CreateModel(result, parameters).NDPort);
            Assert.Equal(config.MaguideFile, native.MagnitudePath);
            Assert.Equal(1, native.CaptureCalls);
            Assert.Empty(wheel.Moves);
            Assert.True(session.IsOpen);

            wheel.OpenFailure = null;
            wheel.Port = 1;
            var retry = session.Capture(new(), config, opticalScope: scope, singleMeasurement: true);
            Assert.Equal(1, retry.NDPort);
            Assert.Equal("ND10", retry.NdCalibration?.GroupName);
            Assert.Equal(config.CalibrationGroups[1].MaguideFile, native.MagnitudePath);
            Assert.Equal(2, wheel.OpenCalls);
            Assert.Equal(2, native.CaptureCalls);
        }, sharedShutter);
    }

    [Fact]
    public void IgnoringOpenFailureDoesNotBypassRequiredDarkOrAnOpenedWheelsReadFailure()
    {
        WithBoundWheel((session, scope, wheel, native) =>
        {
            var config = scope.Configuration;
            wheel.OpenFailure = new IOException("offline");
            config.NDConfig.IgnoreBoundWheelOpenFailure = false;
            Assert.Throws<LocalCfwPortOpenException>(() => session.Capture(new(), config, opticalScope: scope, singleMeasurement: true));
            config.NDConfig.IgnoreBoundWheelOpenFailure = true;
            Assert.Throws<LocalCfwPortOpenException>(() => session.Capture(new(), config, opticalScope: scope));
            Assert.Throws<LocalCfwPortOpenException>(() => session.Capture(new() { AutoInitDark = true }, config, opticalScope: scope, singleMeasurement: true));

            wheel.OpenFailure = null;
            scope.Nd!.ExecuteLocal("Open", null, autoConnect: true);
            wheel.Port = 99;
            Assert.Contains("读位失败", Assert.Throws<InvalidOperationException>(() =>
                session.Capture(new(), config, opticalScope: scope, singleMeasurement: true)).Message);
            Assert.Empty(wheel.Moves);
            Assert.Equal(0, native.DarkCalls);
            Assert.Equal(0, native.CaptureCalls);
        });
    }

    private static void WithBoundWheel(Action<LocalSpectrumSession, LocalSpectrumOpticalScope, FakeDirectNdTransport, FakeNative> run,
        bool sharedShutter = true)
        => WpfTestHost.Invoke(() =>
        {
            using var files = new CalibrationFiles();
            using var selected = new CalibrationFiles();
            var previousConfig = ColorVision.UI.ConfigService.Instance;
            var previousResources = SysResourceDao.Instance;
            try
            {
                ColorVision.UI.ConfigService.SetInstance(new ColorVision.UI.ConfigHandler { IsAutoSave = false });
                SysResourceDao.Instance = new(new ColorVision.Database.LocalTemplateStore(Path.Combine(files.DarkStoreDirectory, "devices.db")), () => false);
                var manager = ServiceManager.GetInstance();
                var devices = manager.DeviceServices;
                var transport = new FakeDirectNdTransport { Port = 9 };
                var settings = new ConfigCfwPort { SzComName = "COM7649", Ports = 12, RetryCount = 0 };
                using var wheel = new DeviceCfwPort(new() { Id = -2, Code = "dual-wheel", Value = JsonConvert.SerializeObject(settings) }, new(transport));
                wheel.DisplayConfig.UseLocalCfwPort = true;
                wheel.DisplayConfig.WheelCount = sharedShutter ? 2 : 1;
                wheel.DisplayConfig.SecondWheelStart = 5;
                using var spectrum = new DeviceSpectrum(new() { Id = -3, Code = "dual-spectrum", Value = JsonConvert.SerializeObject(files.Config) });
                var config = spectrum.Config;
                ConfigureNd(config, selected.Config);
                config.CalibrationGroups[1].GroupName = config.ActiveCalibrationGroupName = "ND10";
                config.NDConfig = new() { IsNDPort = true, NDBindDeviceCode = wheel.Code, EnableResetND = true };
                config.IsShutterEnable = sharedShutter;
                config.ShutterCfg = new() { UseFilterWheel = true, FilterWheelDeviceCode = wheel.Code, DarkPort = 5, MeasurementPort = 9 };
                var native = new FakeNative();
                using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
                try
                {
                    manager.DeviceServices = [spectrum, wheel];
                    session.Open(config);
                    run(session, spectrum.SnapshotLocalOptics("GetData"), transport, native);
                }
                finally { manager.DeviceServices = devices; }
            }
            finally
            {
                SysResourceDao.Instance = previousResources;
                ColorVision.UI.ConfigService.SetInstance(previousConfig);
            }
        });

    [Fact]
    public void BoundNdUsesTheCurrentHoleCalibrationEvenWithAutomaticSwitchingDisabled()
    {
        using var first = new CalibrationFiles();
        using var second = new CalibrationFiles();
        var config = first.Config;
        ConfigureNd(config, second.Config);
        config.ActiveCalibrationGroupName = "ND0";
        config.NDConfig.IsBingNDDevice = true;
        config.NDConfig.NDBindDeviceCode = "BOUND-ND";
        config.NDConfig.IsNDPort = false;
        config.NDConfig.EnableResetND = true;
        var wheel = new FakeNd();
        var native = new FakeNative { AutoTimes = new([1500, 1500]) };
        using var session = new LocalSpectrumSession(native, nd: new(_ => wheel));
        session.Open(config);

        wheel.Port = 1;
        var linked = session.Capture(new() { IsWithND = true, AutoIntegration = true }, config);
        Assert.Equal(1, linked.NDPort);
        Assert.Equal("ND1", linked.NdCalibration?.GroupName);
        Assert.Equal(Path.GetFullPath(second.Config.WavelengthFile), linked.NdCalibration?.WavelengthFile);
        Assert.Equal(Path.GetFullPath(second.Config.MaguideFile), native.MagnitudePath);
        Assert.Equal(1500, linked.IntegralTime);

        wheel.Port = 2;
        var unlinked = session.Capture(new() { IsWithND = true, AutoIntegration = true }, config);
        Assert.Equal(2, unlinked.NDPort);
        Assert.Null(unlinked.NdCalibration);
        Assert.Equal(Path.GetFullPath(first.Config.MaguideFile), native.MagnitudePath);
        Assert.Empty(wheel.Moves);
    }

    [Fact]
    public void BoundWheelFailureBlocksCaptureWithoutClosingTheSpectrometerAndCanBeRetried()
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        config.NDConfig.NDBindDeviceCode = "BOUND-ND";
        var native = new FakeNative();
        var wheel = new FakeNd { Port = 2 };
        int attempts = 0;
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore,
            nd: new(_ => ++attempts == 1 ? throw new InvalidOperationException("COM7 unavailable") : wheel));

        session.Open(config);
        Assert.Equal(0, attempts);
        Assert.Contains("COM7", Assert.Throws<InvalidOperationException>(() => session.Capture(new(), config)).Message);
        Assert.True(session.IsOpen);
        Assert.Equal(0, native.CaptureCalls);
        Assert.Equal(2, session.Capture(new(), config).NDPort);
        Assert.Equal(1, native.CreateCalls);
        Assert.Equal(1, native.CaptureCalls);
    }

    [Fact]
    public void BoundNdWithAutomaticSwitchingDisabledRejectsAnInvalidLinkedFile()
    {
        using var first = new CalibrationFiles();
        using var second = new CalibrationFiles();
        var config = first.Config;
        ConfigureNd(config, second.Config);
        config.NDConfig.IsBingNDDevice = true;
        config.NDConfig.NDBindDeviceCode = "BOUND-ND";
        config.NDConfig.IsNDPort = false;
        File.Delete(second.Config.MaguideFile);
        var wheel = new FakeNd { Port = 1 };
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native, nd: new(_ => wheel));
        session.Open(config);

        var error = Assert.Throws<InvalidOperationException>(() => session.Capture(new(), config));
        Assert.Contains(second.Config.MaguideFile, error.Message);
        Assert.Empty(wheel.Moves);
        Assert.Equal(0, native.CaptureCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void NdAutoIntegrationUsesConfirmedHoleCalibrationAndRestoresThatHoleAfterDark(bool eqe, bool usesSparseRates)
    {
        using var first = new CalibrationFiles();
        using var second = new CalibrationFiles();
        ConfigureNd(first.Config, second.Config);
        int measuringHole = usesSparseRates ? 2 : 1;
        int darkHole = usesSparseRates ? 1 : 4;
        if (usesSparseRates)
        {
            first.Config.CalibrationGroups[1].NDHoleIndex = measuringHole;
            first.Config.NDConfig.LocalNDRates = new Dictionary<int, int> { [0] = 0, [measuringHole] = 8 };
            first.Config.NDConfig.DarkNDPort = darkHole;
        }
        var wheel = new FakeNd();
        var native = new FakeNative { OnAutoTime = _ => { }, AutoTimes = new([1, 100]) };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: first.DarkStore, nd: new(_ => wheel));
        session.Open(first.Config);
        var result = session.Capture(new() { IsWithND = true, AutoIntegration = true, AutoInitDark = true, Eqe = eqe, Current = 1 }, first.Config);
        Assert.Equal(measuringHole, result.NDPort);
        Assert.Equal(measuringHole, LocalSpectrumResultService.CreateModel(result, new()).NDPort);
        Assert.Equal(100, result.IntegralTime);
        Assert.Equal(Path.GetFullPath(second.Config.MaguideFile), native.MagnitudePath);
        Assert.Equal("ND1", result.NdCalibration!.GroupName);
        Assert.Equal(new[] { measuringHole, darkHole, measuringHole }, wheel.Moves);
        Assert.Equal(measuringHole, wheel.Port);
        Assert.Equal(new[] { "auto", "auto", "dark", "capture" }, native.Calls.Where(call => call is "auto" or "dark" or "capture"));
        Assert.True(wheel.Disposed);
        Assert.Contains(Path.GetFileName(second.Config.MaguideFile), result.AcquisitionParametersJson);
    }

    [Theory]
    [InlineData(null, "配置非负且不重复")]
    [InlineData(false, "配置非负且不重复")]
    [InlineData(true, "校零孔位 1 不能参与自动换档")]
    public void NdAutoIntegrationRejectsMissingOrInvalidHoleRates(bool? includeDarkHole, string errorMessage)
    {
        using var files = new CalibrationFiles();
        ConfigureNd(files.Config, files.Config);
        files.Config.NDConfig.DarkNDPort = 1;
        files.Config.NDConfig.LocalNDRates = includeDarkHole switch
        {
            true => new Dictionary<int, int> { [0] = 0, [1] = 8 },
            false => [],
            null => null
        };
        var wheel = new FakeNd();
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native, nd: new(_ => wheel));
        session.Open(files.Config);

        var error = Assert.Throws<InvalidOperationException>(() => session.Capture(new() { IsWithND = true, AutoIntegration = true }, files.Config));
        Assert.Contains(errorMessage, error.Message);
        Assert.Empty(wheel.Moves);
        Assert.DoesNotContain("auto", native.Calls);
        Assert.Equal(0, native.CaptureCalls);
    }

    [Fact]
    public void DirectNdRequiresAnExplicitPortCount()
    {
        var config = new NDConfig { IsNDPort = true, IsBingNDDevice = false, LocalNDRates = new() { [8] = 8 } };
        Assert.Throws<InvalidOperationException>(() => LocalSpectrumNd.GetDirectConnection(config));
        config.LocalNDPortCount = 12;
        Assert.Equal(12, LocalSpectrumNd.GetDirectConnection(config).Ports);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedNdDarkRestoresLightAndNeverCaptures(bool restoreFails)
    {
        using var files = new CalibrationFiles();
        ConfigureNd(files.Config, files.Config);
        var wheel = new FakeNd { Port = 1, FailRestore = restoreFails };
        var native = new FakeNative { DarkCode = 0 };
        int wheelAcquisitions = 0;
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore, nd: new(_ => { wheelAcquisitions++; return wheel; }));
        session.Open(files.Config);
        var error = Assert.Throws<InvalidOperationException>(() => session.Capture(new() { IsWithND = true, AutoInitDark = true }, files.Config));
        Assert.Equal(new[] { 4, 1 }, wheel.Moves);
        Assert.Equal(1, Assert.Single(wheel.Restores));
        Assert.Equal(2, wheelAcquisitions);
        Assert.Equal(0, native.CaptureCalls);
        Assert.Contains(restoreFails ? "恢复 ND" : "光谱校零", error.Message);
        Assert.True(wheel.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NdAutoIntegrationRestoresInitialHoleOnCancellationOrNonconvergence(bool cancel)
    {
        using var files = new CalibrationFiles();
        ConfigureNd(files.Config, files.Config);
        var wheel = new FakeNd();
        using var stopped = new CancellationTokenSource();
        var native = new FakeNative { AutoTimes = new([1, 1500]), OnAutoTime = _ => { if (cancel && wheel.Port == 1) stopped.Cancel(); } };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore, nd: new(_ => wheel));
        session.Open(files.Config);
        var parameters = new LocalSpectrumParameters { IsWithND = true, AutoIntegration = true, AutoInitDark = true };
        if (cancel) Assert.Throws<OperationCanceledException>(() => session.Capture(parameters, files.Config, stopped.Token));
        else Assert.Contains("收敛", Assert.Throws<InvalidOperationException>(() => session.Capture(parameters, files.Config)).Message);
        Assert.Equal(new[] { 1, 0 }, wheel.Moves);
        Assert.Equal(0, Assert.Single(wheel.Restores));
        Assert.Equal(0, wheel.Port);
        Assert.Equal(0, native.DarkCalls);
        Assert.Equal(0, native.CaptureCalls);
        Assert.Equal(100, parameters.IntegralTime);
        Assert.True(wheel.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NdAutoIntegrationRestoresInitialHoleIfFinalCaptureFails(bool restoreFails)
    {
        using var files = new CalibrationFiles();
        ConfigureNd(files.Config, files.Config);
        files.Config.NDConfig.EnableResetND = true;
        var wheel = new FakeNd { Port = 1 };
        var native = new FakeNative { AutoTimes = new([100]), CaptureFails = true, DarkValue = 40 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore, nd: new(_ => wheel));
        session.Open(files.Config);
        session.Dark(new(), files.Config);
        wheel.Moves.Clear();
        wheel.Restores.Clear();
        wheel.FailRestore = restoreFails;
        native.DarkValue = 7;

        var error = Assert.Throws<InvalidOperationException>(() => session.Capture(new() { IsWithND = true, AutoIntegration = true, AutoInitDark = true }, files.Config));

        Assert.Equal(new[] { 0, 4, 0, 1 }, wheel.Moves);
        Assert.Equal(new[] { 0, 1 }, wheel.Restores);
        Assert.Equal(restoreFails ? 0 : 1, wheel.Port);
        Assert.Equal(1, native.CaptureCalls);
        Assert.Equal(7, native.LastCaptureDark[0]);
        Assert.Equal(40, files.DarkStore.LoadMeasured(files.Config.SN)!.Samples.Span[0]);
        if (restoreFails)
        {
            Assert.Contains("恢复初始孔位 1 失败", error.Message);
            Assert.Collection(Assert.IsType<AggregateException>(error.InnerException).InnerExceptions,
                capture => Assert.Equal("Native failure", capture.Message), restore => Assert.Equal("restore failed", restore.Message));
        }
        else
        {
            Assert.Equal("Native failure", error.Message);
            native.CaptureFails = false;
            Assert.Equal(1, session.Capture(new(), files.Config).NDPort);
            Assert.Equal(40, native.LastCaptureDark[0]);
        }
    }

    [Fact]
    public void NdRequiresExplicitHoleCalibrationBeforeAnyMovement()
    {
        using var files = new CalibrationFiles();
        ConfigureNd(files.Config, files.Config);
        var unlinked = files.Config.CalibrationGroups[1];
        unlinked.GroupName = new FilterWheelConfig().HoleMapping.Single(hole => hole.HoleIndex == 1).HoleName;
        unlinked.NDHoleIndex = -1;
        var wheel = new FakeNd();
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native, nd: new(_ => wheel));
        session.Open(files.Config);
        Assert.Throws<InvalidOperationException>(() => session.Capture(new() { IsWithND = true, AutoIntegration = true }, files.Config));
        Assert.Empty(wheel.Moves);
        Assert.Equal(0, native.CaptureCalls);
    }

    private static void ConfigureNd(ConfigSpectrum first, ConfigSpectrum second)
    {
        first.NDConfig.IsNDPort = true;
        first.NDConfig.IsBingNDDevice = false;
        first.NDConfig.LocalNDPortCount = 6;
        first.NDConfig.LocalNDRates = new() { [0] = 0, [1] = 8 };
        first.NDConfig.DarkNDPort = 4;
        first.CalibrationGroups = [new() { GroupName = "ND0", NDHoleIndex = 0, WavelengthFile = first.WavelengthFile, MaguideFile = first.MaguideFile },
            new() { GroupName = "ND1", NDHoleIndex = 1, WavelengthFile = second.WavelengthFile, MaguideFile = second.MaguideFile }];
    }

    private sealed class FakeNd : ILocalSpectrumNdOperation
    {
        public int Port;
        public bool Disposed, FailRestore;
        public List<int> Moves = [];
        public List<int> Restores = [];
        public int GetPort() => Port;
        public int SetPort(int port)
        {
            Moves.Add(port);
            if (FailRestore && Moves.Count > 1 && port == 1) throw new InvalidOperationException("restore failed");
            return Port = port;
        }
        public int RestorePort(int port) { Restores.Add(port); return SetPort(port); }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void ResultModelRetainsFullArrayAndDoesNotInventDatabaseIdentity()
    {
        var capture = new LocalSpectrumCapture { DeviceCode = "LOCAL.SPECTRUM", IntegralTime = 240, Data = NativeData() };
        var model = LocalSpectrumResultService.CreateModel(capture, new() { NumberOfAverage = 3 });
        Assert.Equal(0, model.Id);
        Assert.Equal("LOCAL.SPECTRUM", model.DeviceCode);
        Assert.Equal(240f, model.IntTime);
        Assert.Equal(401, Newtonsoft.Json.JsonConvert.DeserializeObject<float[]>(model.fPL!)!.Length);
        Assert.Contains("fCIEx", model.CieDataEx);
    }

    [Theory]
    [InlineData(1f, 401)]
    [InlineData(0.1f, 4001)]
    public void MainWindowResultViewUsesActualNativeGrid(float interval, int expected)
    {
        var previous = ColorVision.UI.ConfigService.Instance;
        ColorVision.UI.ConfigService.SetInstance(new ColorVision.UI.ConfigHandler());
        try
        {
        COLOR_PARA data = NativeData();
        data.fInterval = interval;
        data.fPL = Enumerable.Repeat(1f, 10000).ToArray();
        var view = new ColorVision.Engine.Services.Devices.Spectrum.Views.ViewResultSpectrum(data);
        Assert.Equal(expected, view.fPL.Length);
        Assert.Equal(401, view.SpectralDatas.Count);
        Assert.Equal(780f, view.SpectralDatas[^1].Wavelength, 3);
        }
        finally { ColorVision.UI.ConfigService.SetInstance(previous); }
    }

    private static ConfigSpectrum Config() => new() { SN = "TEST-SPECTRUM", WavelengthFile = "missing-wave.dat", MaguideFile = "missing-mag.dat" };

    [Fact]
    public void SmoothingSelectionIsAppliedEachCaptureAndCanReturnToMeanForEqe()
    {
        using var files = new CalibrationFiles();
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native);
        session.Open(files.Config);
        files.Config.GetDataConfig.SmoothingMethod = SpectrumSmoothingMethod.SavitzkyGolay;
        files.Config.GetDataConfig.FilterBW = 7;
        session.Capture(new(), files.Config);
        Assert.Equal((SpectrumSmoothingMethod.SavitzkyGolay, 7), native.Smoothing);
        files.Config.GetDataConfig.SmoothingMethod = SpectrumSmoothingMethod.Mean;
        files.Config.GetDataConfig.FilterBW = 4;
        session.Capture(new() { Eqe = true, Current = 1 }, files.Config);
        Assert.Equal((SpectrumSmoothingMethod.Mean, 4), native.Smoothing);
        Assert.Equal(1, native.CreateCalls);
        Assert.Equal(2, native.CaptureCalls);
    }

    [Theory]
    [InlineData(4, 1)]
    [InlineData(5, -3)]
    public void InvalidSgOrFailedSelectionPreventsCaptureAndDark(int width, int selectionCode)
    {
        using var files = new CalibrationFiles();
        var native = new FakeNative { SmoothingCode = selectionCode };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(files.Config);
        files.Config.GetDataConfig.SmoothingMethod = SpectrumSmoothingMethod.SavitzkyGolay;
        files.Config.GetDataConfig.FilterBW = width;
        Assert.Throws<InvalidOperationException>(() => session.Capture(new() { AutoInitDark = true }, files.Config));
        Assert.Equal(0, native.CaptureCalls);
        Assert.Equal(0, native.DarkCalls);
        Assert.DoesNotContain("wave", native.Calls);
    }

    [Theory]
    [InlineData(379f, 780f)]
    [InlineData(380f, 780.1f)]
    [InlineData(400f, 400f)]
    [InlineData(400.05f, 700f)]
    [InlineData(float.NaN, 780f)]
    public void InvalidRangeStopsBeforeCalibrationAndDark(float start, float end)
    {
        using var files = new CalibrationFiles();
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(files.Config);
        files.Config.GetDataConfig.SetWL1 = start;
        files.Config.GetDataConfig.SetWL2 = end;
        var error = Assert.Throws<InvalidOperationException>(() => session.Capture(new() { AutoInitDark = true }, files.Config));
        Assert.Contains("0.1 nm", error.Message);
        Assert.Equal(0, native.CaptureCalls);
        Assert.Equal(0, native.DarkCalls);
        Assert.DoesNotContain("wave", native.Calls);
    }

    [Theory]
    [InlineData(EngineSpectrometerType.CMvSpectra)]
    [InlineData(EngineSpectrometerType.Gaolitong)]
    [InlineData(EngineSpectrometerType.LightModule)]
    public void OnlySp100ReceivesDarkWindowSettingsAndDisablingReachesNative(EngineSpectrometerType type)
    {
        using var files = new CalibrationFiles();
        files.Config.SpectrometerType = type;
        files.Config.SetEmissionSP100Config.IsEnabled = true;
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native);
        session.Open(files.Config);
        session.Capture(new(), files.Config);
        files.Config.SetEmissionSP100Config.IsEnabled = false;
        session.Capture(new(), files.Config);
        session.Capture(new(), files.Config);
        if (type == EngineSpectrometerType.CMvSpectra)
            Assert.Equal([true, true, false], native.Sp100Settings);
        else
            Assert.Empty(native.Sp100Settings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BadAutomaticDarkCountPreventsCaptureAndRestoresPreviousDark(bool hasTable)
    {
        using var files = new CalibrationFiles();
        var native = new FakeNative { DarkValue = 17 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(files.Config);
        session.Dark(new(), files.Config);
        if (hasTable)
        {
            files.DarkSettings.StepCount = 1;
            native.DarkValue = 30;
            session.InitAutoDark(files.Config, new(files.DarkSettings));
        }
        native.DarkValue = 87;
        native.DarkCount = 1;
        var error = Assert.Throws<InvalidOperationException>(() => session.Capture(new() { AutoInitDark = true }, files.Config));
        Assert.Contains("波长标定点数", error.Message);
        Assert.Equal(0, native.CaptureCalls);
        session.Capture(new() { IntegralTime = 99 }, files.Config);
        Assert.Equal(17, native.LastCaptureDark[0]);
        Assert.Equal(17, files.DarkStore.LoadMeasured(files.Config.SN)!.Samples.Span[0]);
    }

    [Fact]
    public void AcquisitionSelectionAndWidthStayTogetherDuringLiveConfigEdits()
    {
        using var files = new CalibrationFiles();
        files.Config.GetDataConfig.SmoothingMethod = SpectrumSmoothingMethod.SavitzkyGolay;
        files.Config.GetDataConfig.FilterBW = 7;
        var native = new FakeNative { OnLoadMagnitude = () => {
            files.Config.GetDataConfig.SmoothingMethod = SpectrumSmoothingMethod.Mean;
            files.Config.GetDataConfig.FilterBW = 4;
        } };
        using var session = new LocalSpectrumSession(native);
        session.Open(files.Config);
        session.Capture(new(), files.Config);
        Assert.Equal((SpectrumSmoothingMethod.SavitzkyGolay, 7), native.Smoothing);
        Assert.Equal((SpectrumSmoothingMethod.SavitzkyGolay, 7), native.CaptureSmoothing);
        session.Capture(new(), files.Config);
        Assert.Equal((SpectrumSmoothingMethod.Mean, 4), native.CaptureSmoothing);
    }
    private static COLOR_PARA NativeData() => new() { fSpect1 = 380, fSpect2 = 780, fInterval = 1, fPL = Enumerable.Repeat(1f, 401).ToArray(), fRi = new float[15], fPh = 12, fCIEx = 1, fCIEy = 2, fCIEz = 3 };

    private sealed class FakeNative : ILocalSpectrumNative
    {
        public int InitCode = 1, CloseCode = 1, CreateCalls, CloseCalls, ReleaseCalls, CaptureCalls, DarkCalls, DarkCode = 1;
        public float DarkTime;
        public int DarkAverage;
        public (float Time, int Average) CaptureTiming;
        public float DarkValue;
        public Action? OnDark;
        public float[] LastCaptureDark = [];
        public Func<float, float>? DarkSampleValue;
        public List<(float Time, int Average)> DarkCaptureSettings = [];
        public bool CaptureFails;
        public Action? OnCapture;
        public int SmoothingCode = 1;
        public int DarkCount = 2;
        public List<bool> Sp100Settings { get; } = [];
        public (SpectrumSmoothingMethod Method, int Width) Smoothing;
        public (SpectrumSmoothingMethod Method, int Width) CaptureSmoothing;
        public Action? OnLoadMagnitude;
        public string Serial = "TEST-SPECTRUM";
        public List<string> Calls = [];
        public IntPtr Create(int type, Spectrometer.Emission_CallBack callback) { CreateCalls++; return (IntPtr)123; }
        public List<(int Port, string? Serial)> InitTargets { get; } = [];
        public int Init(IntPtr h, int port, int baud, string? gaolitongUsbSerial)
        {
            InitTargets.Add((port, gaolitongUsbSerial));
            return InitCode;
        }
        public int SerialNumber(IntPtr h, StringBuilder serial) { serial.Append(Serial); return 1; }
        public int Close(IntPtr h) { CloseCalls++; return CloseCode; }
        public int Release(IntPtr h) { ReleaseCalls++; return 1; }
        public int LoadWavelength(IntPtr h, string path) { Calls.Add("wave"); return 1; }
        public string? MagnitudePath;
        public int LoadMagnitude(IntPtr h, string path) { Calls.Add("magnitude"); MagnitudePath = path; OnLoadMagnitude?.Invoke(); return 1; }
        public int Configure(IntPtr h, ColorVision.Engine.Services.Devices.Spectrum.Configs.SetEmissionSP100Config c)
        {
            Sp100Settings.Add(c.IsEnabled);
            return 1;
        }
        public int ConfigureSmoothing(IntPtr h, SpectrumSmoothingMethod method, int filterWidth)
        { Calls.Add("smoothing"); Smoothing = (method, filterWidth); return SmoothingCode; }
        public Action<CancellationToken>? OnAutoTime;
        public int AutoTimeCode = 1;
        public Queue<float>? AutoTimes;
        public int AutoTime(IntPtr h, ref float time, ConfigSpectrum c, CancellationToken cancellationToken)
        { Calls.Add("auto"); OnAutoTime?.Invoke(cancellationToken); time = AutoTimes?.Dequeue() ?? 240; return AutoTimeCode; }
        public int CaptureRaw(IntPtr h, float time, int avg, float[] data, out int sampleCount)
        {
            Calls.Add("dark");
            DarkCalls++;
            DarkTime = time;
            DarkAverage = avg;
            DarkCaptureSettings.Add((time, avg));
            OnDark?.Invoke();
            sampleCount = DarkCode == 1 ? DarkCount : 0;
            Array.Fill(data, DarkSampleValue?.Invoke(time) ?? DarkValue, 0, sampleCount);
            return DarkCode;
        }
        public LocalSpectrumCapture Capture(IntPtr h, LocalSpectrumParameters p, EngineSettings settings, float[] dark)
        {
            CaptureSmoothing = (settings.SmoothingMethod, settings.FilterBW);
            CaptureTiming = (p.IntegralTime, p.NumberOfAverage);
            LastCaptureDark = dark.ToArray();
            Calls.Add("capture"); CaptureCalls++;
            OnCapture?.Invoke();
            if (CaptureFails) throw new InvalidOperationException("Native failure");
            return new() { IntegralTime = p.IntegralTime, Data = NativeData() };
        }
    }

    private sealed class FakeShutterPort(List<string> calls) : ILocalSpectrumShutterPort
    {
        public bool IsOpen { get; private set; }
        public bool Disposed;
        public Exception? DisposeFailure;
        public int DiscardCalls;
        public string DarkCommand { get; init; } = "a";
        public List<string> Commands = [];
        public Queue<string> Pending = new();
        public Func<string, string[]> Reply = command => command == "a" ? ["TURN ", "ON"] : ["turn ", "off"];
        public void Open() => IsOpen = true;
        public void DiscardInBuffer() { DiscardCalls++; Pending.Clear(); }
        public void Write(string command)
        {
            Commands.Add(command);
            calls.Add(command == DarkCommand ? "shutter-dark" : "shutter-light");
            foreach (string response in Reply(command)) Pending.Enqueue(response);
        }
        public string ReadExisting() => Pending.TryDequeue(out string? value) ? value : string.Empty;
        public void Dispose()
        {
            Disposed = true;
            IsOpen = false;
            if (DisposeFailure is { } failure) throw failure;
        }
    }

    private sealed class FakeDirectNdTransport : ILocalCfwPortTransport
    {
        internal int Port;
        internal bool IgnoreMoves;
        internal List<int> Moves { get; } = [];
        internal int OpenCalls { get; private set; }
        internal int CloseCalls { get; private set; }
        internal Exception? OpenFailure;
        public void Open(LocalCfwPortConnection config)
        {
            OpenCalls++;
            if (OpenFailure != null) throw OpenFailure;
        }
        public void Close() => CloseCalls++;
        public void SetPort(int port, int timeout) { Moves.Add(port); if (!IgnoreMoves) Port = port; }
        public int ReadPort(int timeout) => Port;
        public string Diagnostic(string command, int timeout) => throw new NotSupportedException(command);
    }

    private sealed class FakeFilterWheel(List<string> calls, ShutterConfig config) : ILocalSpectrumFilterWheelOperation
    {
        public bool Disposed;
        public int RestoreCalls;
        public List<int> Ports = [];
        public Func<bool, bool> Confirm = _ => true;
        public void SetTransmitting(bool transmitting)
        {
            Assert.False(Disposed);
            calls.Add(transmitting ? "shutter-light" : "shutter-dark");
            Ports.Add(transmitting ? config.MeasurementPort : config.DarkPort);
            if (!Confirm(transmitting)) throw new InvalidOperationException("滤色轮未确认到位。");
        }
        public void RestoreTransmitting() { RestoreCalls++; SetTransmitting(true); }
        public void Dispose() => Disposed = true;
    }

    private sealed class CalibrationFiles : IDisposable
    {
        public ConfigSpectrum Config { get; } = LocalSpectrumTests.Config();
        public SelfAdaptionInitDark DarkSettings { get; set; } = new();
        public string DarkStoreDirectory { get; } = Path.Combine(Path.GetTempPath(), $"local-spectrum-dark-{Guid.NewGuid():N}");
        public string DarkPath => Path.Combine(DarkStoreDirectory, Config.SN + ".dat");
        public SpectrumAdaptiveDarkStore DarkStore => new(DarkStoreDirectory);
        public CalibrationFiles()
        {
            Config.WavelengthFile = Path.Combine(Path.GetTempPath(), $"local-spectrum-wave-{Guid.NewGuid():N}.dat");
            Config.MaguideFile = Path.Combine(Path.GetTempPath(), $"local-spectrum-mag-{Guid.NewGuid():N}.dat");
            using (var writer = new BinaryWriter(File.Create(Config.WavelengthFile))) { writer.Write(24UL); writer.Write(380d); writer.Write(780d); }
            using (var writer = new BinaryWriter(File.Create(Config.MaguideFile)))
            { writer.Write(56UL); writer.Write(4f); writer.Write(683); writer.Write(2UL); writer.Write(380d); writer.Write(780d); writer.Write(1d); writer.Write(1d); }
        }
        public void Dispose()
        {
            File.Delete(Config.WavelengthFile);
            File.Delete(Config.MaguideFile);
            if (!Directory.Exists(DarkStoreDirectory)) return;
            foreach (string file in Directory.EnumerateFiles(DarkStoreDirectory))
                File.Delete(file);
            Directory.Delete(DarkStoreDirectory);
        }
    }
}
