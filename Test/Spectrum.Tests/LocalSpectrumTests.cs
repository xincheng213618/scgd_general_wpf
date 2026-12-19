using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine;
using ColorVision.Database;
using ColorVision.Engine.Messages;
using ColorVision.Engine.MQTT;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using ColorVision.Engine.Services.Devices.Spectrum.Local;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.CfwPort.Local;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.SMU.Dao;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Services.Types;
using ColorVision.UI;
using ColorVision.UI.Tests;
using ColorVision.UI.Views;
using cvColorVision;
using MQTTnet;
using Newtonsoft.Json;
using EngineSettings = ColorVision.Engine.Services.Devices.Spectrum.Configs.GetDataConfig;
using EngineSpectrometerType = ColorVision.Engine.Services.Devices.Spectrum.Configs.SpectrometerType;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using SqlSugar;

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
    [InlineData(25f, 30f, 2)]
    [InlineData(4f, 10f / 3f, 18)]
    public void SynchronizedCaptureUsesTheSameEffectiveTimingForDarkAndLight(float requestedTime, float effectiveTime, int effectiveAverage)
    {
        using var files = new CalibrationFiles();
        files.Config.GetDataConfig.IsSyncFrequencyEnabled = true;
        files.Config.GetDataConfig.Syncfreq = 100;
        files.Config.GetDataConfig.SyncfreqFactor = 3;
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(files.Config);
        var parameters = new LocalSpectrumParameters { IntegralTime = requestedTime, NumberOfAverage = 2, AutoInitDark = true };

        var result = session.Capture(parameters, files.Config);

        Assert.Equal(effectiveTime, native.DarkTime);
        Assert.Equal(effectiveAverage, native.DarkAverage);
        Assert.Equal((effectiveTime, effectiveAverage), native.CaptureTiming);
        Assert.Equal(effectiveTime, result.IntegralTime);
        Assert.Equal(effectiveAverage, LocalSpectrumResultService.CreateModel(result, parameters).iAveNum);
        Assert.Equal(requestedTime, parameters.IntegralTime);
        Assert.Equal(2, parameters.NumberOfAverage);
    }

    [Theory]
    [InlineData(true, 10f / 3f, 18, 4f)]
    [InlineData(false, 240f, 2, 240f)]
    public void PublishingLocalResultKeepsSynchronizedRequestTiming(bool synchronized, float actualTime, int actualAverage, float nextRequestTime)
    {
        using var files = new CalibrationFiles();
        files.Config.Code = "TEST-SPECTRUM-TIMING";
        files.Config.GetDataConfig.IsSyncFrequencyEnabled = synchronized;
        files.Config.GetDataConfig.Syncfreq = 100;
        files.Config.GetDataConfig.SyncfreqFactor = 3;
        var native = new FakeNative();
        using var session = new LocalSpectrumSession(native);
        session.Open(files.Config);

        var previous = ConfigService.Instance;
        ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
        try
        {
            // Use the actual result and request paths without constructing the runtime device services or UI.
            var device = (DeviceSpectrum)RuntimeHelpers.GetUninitializedObject(typeof(DeviceSpectrum));
            device.Config = files.Config;
            device.SysResourceModel = new SysResourceModel { Code = files.Config.Code };
            var view = new DockViewRegistration(() => throw new InvalidOperationException(), "Spectrum", isVisible: false);
            typeof(DeviceSpectrum).GetField("_view", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(device, view);
            device.DisplayConfig.IntTime = 4;
            device.DisplayConfig.AveNum = 2;
            device.DisplayConfig.IsAutoIntTime = !synchronized;

            var first = session.Capture(device.BuildLocalSpectrumParameters(), files.Config);
            device.DisplayLocalSpectrum(first, false, device.CaptureConfigurationTarget(), null);
            var nextRequest = device.BuildLocalSpectrumParameters();
            var second = session.Capture(nextRequest, files.Config);

            Assert.Equal(actualTime, first.IntegralTime);
            Assert.Equal(actualTime, DeviceSpectrum.CreateLocalSpectrumView(first).IntTime);
            Assert.Equal(actualTime, second.IntegralTime);
            Assert.Equal((actualTime, actualAverage), native.CaptureTiming);
            Assert.Equal(nextRequestTime, device.DisplayConfig.IntTime);
        }
        finally { ConfigService.SetInstance(previous); }
    }

    [Fact]
    public async Task OwnedGetDataResultPreservesElectricalUnitsAndMeasuredZeroFromOfflineLocalEqe()
    {
        using var files = new CalibrationFiles();
        files.Config.Code = $"SPECTRUM-OFFLINE-{Guid.NewGuid():N}";
        var native = new FakeNative { EqeData = new COLOR_PARA_EQE { dIm = 0, dEqe = .12 } };
        using var session = new LocalSpectrumSession(native);
        session.Open(files.Config);
        var previous = ConfigService.Instance;
        ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
        try
        {
            Assert.Null(MySqlControl.GetInstance().ConnectedEndpoint);
            await WpfTestHost.Invoke(async () =>
            {
                var device = (DeviceSpectrum)RuntimeHelpers.GetUninitializedObject(typeof(DeviceSpectrum));
                device.Config = files.Config;
                device.SysResourceModel = new SysResourceModel { Id = 0, Code = files.Config.Code };
                var backend = new SpectrumBackendState(true);
                backend.SetLocalStatus(DeviceStatusType.Opened);
                typeof(DeviceSpectrum).GetField("<SpectrumBackend>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(device, backend);
                typeof(DeviceSpectrum).GetField("<LocalSession>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(device, session);
                using var registration = new DockViewRegistration(() => throw new InvalidOperationException("No spectrum view should be created."), device.Code, false);
                typeof(DeviceSpectrum).GetField("_view", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(device, registration);
                using var client = new MqttClientFactory().CreateMqttClient();
                using var service = new MQTTSpectrum(device, new MQTTControl(client), (_, _) => throw new InvalidOperationException("Offline results must not query a database."),
                    () => new Version(), _ => null);
                device.DService = service;
                device.DisplayConfig.IsLuminousFluxMode = true;
                device.DisplayConfig.V = 4.5;
                device.DisplayConfig.I = 25;
                var source = (DeviceSMU)RuntimeHelpers.GetUninitializedObject(typeof(DeviceSMU));
                bool sourceCurrent = true;
                ApplySmuCurrent(17);

                await AssertCaptureAsync(expectedVoltage: 2.5f, expectedAmps: .017, expectedMilliamps: 17f);

                sourceCurrent = false;
                await AssertCaptureAsync(expectedVoltage: 4.5f, expectedAmps: .025, expectedMilliamps: 25f);

                sourceCurrent = true;
                double?[] invalidCurrents = [null, double.NaN];
                foreach (double? invalidCurrent in invalidCurrents)
                {
                    ApplySmuCurrent(17);
                    ApplySmuCurrent(invalidCurrent);
                    await AssertCaptureAsync(expectedVoltage: 4.5f, expectedAmps: .025, expectedMilliamps: 25f);
                }

                device.DisplayConfig.I = .025;
                await AssertCaptureAsync(expectedVoltage: 4.5f, expectedAmps: .000025, expectedMilliamps: .025f);
                Assert.Equal(3 + invalidCurrents.Length, native.CaptureCalls);
                Assert.False(client.IsConnected);
                Assert.Equal(DeviceStatusType.Opened, backend.Status);

                void ApplySmuCurrent(double? current) => device.ApplySmuReadings(null, 2.5, current, () => sourceCurrent,
                    sourceDevice: source, sourceChannel: SMUChannelType.A);

                async Task AssertCaptureAsync(float expectedVoltage, double expectedAmps, float expectedMilliamps)
                {
                    var (succeeded, result) = await service.GetDataResultAsync().WaitAsync(TimeSpan.FromSeconds(5));

                    Assert.True(succeeded);
                    var model = Assert.IsType<SpectumResultEntity>(result);
                    Assert.Equal(0, model.Id);
                    Assert.Equal(device.Code, model.DeviceCode);
                    Assert.True(model.DataType);
                    Assert.Equal(0f, model.LuminousFlux);
                    Assert.Null(model.LuminousEfficacy);
                    Assert.Equal(.12, model.Eqe);
                    Assert.Equal((expectedVoltage, expectedAmps), native.EqeElectricalInputs);
                    Assert.Equal(expectedVoltage, model.VResult);
                    Assert.Equal(expectedMilliamps, model.IResult);
                }
            });
        }
        finally { ConfigService.SetInstance(previous); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalCommandKeepsTheInFlightSampleOnTheAdmittedDatabase(bool continuous)
    {
        using var files = new CalibrationFiles();
        files.Config.Code = $"SPECTRUM-COMMAND-{Guid.NewGuid():N}";
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-spectrum-command-");
        var previous = ConfigService.Instance;
        ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
        try
        {
            MySqlConnectedEndpoint? active = null;
            MySqlConnectedEndpoint Endpoint(string name) => new(candidate => ReferenceEquals(candidate, active),
                () => new SqlSugarClient(new ConnectionConfig
                {
                    ConnectionString = $"Data Source={Path.Combine(directory.FullName, name)};Pooling=False",
                    DbType = DbType.Sqlite, InitKeyType = InitKeyType.Attribute, IsAutoCloseConnection = true,
                }));
            MySqlConnectedEndpoint first = Endpoint("a.db"), second = Endpoint("b.db");
            active = first;
            using var a = first.CreateDbClient();
            using var b = second.CreateDbClient();
            a.CodeFirst.InitTables<SpectumResultEntity>();
            b.CodeFirst.InitTables<SpectumResultEntity>();
            int otherId = b.Insertable(new SpectumResultEntity { DeviceCode = "different-device", IntTime = 88 }).ExecuteReturnIdentity();

            var native = new FakeNative();
            using var session = new LocalSpectrumSession(native);
            session.Open(files.Config);
            var device = (DeviceSpectrum)RuntimeHelpers.GetUninitializedObject(typeof(DeviceSpectrum));
            device.Config = files.Config;
            device.SysResourceModel = new SysResourceModel { Id = 1, Code = files.Config.Code };
            device.ResultDatabaseEndpoint = first;
            var backend = new SpectrumBackendState(true);
            backend.SetLocalStatus(DeviceStatusType.Opened);
            typeof(DeviceSpectrum).GetField("<SpectrumBackend>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(device, backend);
            typeof(DeviceSpectrum).GetField("<LocalSession>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(device, session);

            var loopStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            backend.Changed += () =>
            {
                if (backend.Status == DeviceStatusType.Opened && !first.IsCurrent)
                    loopStopped.TrySetResult();
            };
            native.OnCapture = () =>
            {
                active = second;
                device.ResultDatabaseEndpoint = second;
            };

            var commandFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var record = WpfTestHost.Invoke(() =>
                {
                    var pending = device.RunLocalSpectrumCommand(continuous ? "GetDataAuto" : "GetData");
                    pending.MsgRecordStateChanged += (_, state) =>
                    {
                        if (state is MsgRecordState.Success or MsgRecordState.Fail) commandFinished.TrySetResult();
                    };
                    if (pending.MsgRecordState is MsgRecordState.Success or MsgRecordState.Fail) commandFinished.TrySetResult();
                    return pending;
                });
                await commandFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(record.MsgRecordState == MsgRecordState.Success, record.MsgReturn.Message);
                if (continuous) await loopStopped.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Equal(1, native.CaptureCalls);
                Assert.False(first.IsCurrent);
                var saved = a.Queryable<SpectumResultEntity>().Single();
                Assert.Equal(otherId, saved.Id);
                Assert.Equal(device.Code, saved.DeviceCode);
                var untouched = b.Queryable<SpectumResultEntity>().Single();
                Assert.Equal("different-device", untouched.DeviceCode);
                Assert.Equal(88, untouched.IntTime);
                if (!continuous)
                {
                    var result = Assert.IsType<LocalSpectrumCommandResult>((object)record.MsgReturn.Data);
                    Assert.Equal(saved.Id, result.MasterId);
                    Assert.Equal(saved.Id, result.Capture.MeasurementId);
                }
            }
            finally { await backend.StopLocalCommandAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        }
        finally
        {
            ConfigService.SetInstance(previous);
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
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
            : ["smoothing", "wave", "magnitude", "shutter-dark", "shutter-settled", "dark", "shutter-light", "shutter-settled", "auto", "capture"];
        Assert.Equal(expected, native.Calls);
        Assert.Equal((useFilterWheel ? 240f : 100f, 1), Assert.Single(native.DarkCaptureSettings));
        Assert.Equal((240f, 1), native.CaptureTiming);
        Assert.Equal(useFilterWheel ? 0 : 2, port.DiscardCalls);
        if (useFilterWheel)
        {
            Assert.Empty(port.Commands);
            Assert.Equal(new[] { 0, 5 }, wheel.Ports);
            Assert.True(wheel.Disposed);
        }
        else
        {
            string[] expectedCommands = reverseLocalShutter ? ["b", "a"] : ["a", "b"];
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
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void FailedShutterAcknowledgementPreventsAutoIntegrationAndCapture(bool failsWhenBlocking, int expectedDarkCaptures)
    {
        using var files = new CalibrationFiles();
        files.Config.IsShutterEnable = true;
        var native = new FakeNative();
        var port = new FakeShutterPort(native.Calls) { Reply = _ => [failsWhenBlocking ? "turn off" : "turn on"] };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore, shutter: new(_ => port, waitForSettle: _ => { }));
        session.Open(files.Config);
        Assert.Throws<InvalidOperationException>(() => session.Capture(new() { AutoIntegration = true, AutoInitDark = true }, files.Config));
        Assert.Equal(new[] { "a", "b" }, port.Commands);
        Assert.DoesNotContain("auto", native.Calls);
        Assert.Equal(expectedDarkCaptures, native.DarkCalls);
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
        Assert.Equal(new[] { (55f, 1), (100f, 1) }, native.DarkCaptureSettings);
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
        files.Config.SelfAdaptionInitDark.StepCount = 1;
        var native = new FakeNative { DarkSampleValue = time => time };
        using var session = new LocalSpectrumSession(native, shutter: new(_ => new FakeShutterPort(native.Calls) { DarkCommand = reverseLocalShutter ? "b" : "a" },
            config => new FakeFilterWheel(native.Calls, config), _ => { }), adaptiveDarkStore: files.DarkStore);
        session.Open(files.Config);
        session.InitAutoDark(files.Config);
        Assert.Equal(new[] { "shutter-dark", "dark", "dark", "shutter-light" }, native.Calls);
        native.Calls.Clear();
        float midpoint = 100 + files.Config.SelfAdaptionInitDark.StepTime * 0.5f;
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
        config.SelfAdaptionInitDark.StepCount = 1;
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
        session.InitAutoDark(config);

        Assert.Equal(2, native.DarkCalls);
        Assert.Equal([4, 1], wheel.Moves);
        Assert.Equal(1, wheel.Port);
        Assert.True(wheel.Disposed);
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
        files.Config.SelfAdaptionInitDark.StepCount = 2;
        var native = new FakeNative { DarkValue = 10 };
        bool rejectSetup = false;
        bool rejectRestore = false;
        var shutter = new LocalSpectrumShutter(acquireFilterWheel: config => rejectSetup
            ? throw new InvalidOperationException("Wheel unavailable")
            : new FakeFilterWheel(native.Calls, config) { Confirm = transmitting => !transmitting || !rejectRestore });
        using var session = new LocalSpectrumSession(native, shutter: shutter, adaptiveDarkStore: files.DarkStore);
        session.Open(files.Config);
        session.InitAutoDark(files.Config);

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
            Assert.Throws<OperationCanceledException>(() => session.InitAutoDark(files.Config, cancellationToken: cancellation.Token));
        else if (failure == "storage")
        {
            using var lockedFile = File.Open(Path.Combine(files.DarkStoreDirectory, files.Config.SN + ".dat"),
                FileMode.Open, FileAccess.Read, FileShare.Read);
            Assert.Contains("保存自适应暗表失败", Assert.Throws<InvalidOperationException>(
                () => session.InitAutoDark(files.Config)).Message);
        }
        else
            Assert.Throws<InvalidOperationException>(() => session.InitAutoDark(files.Config));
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
        session.InitAutoDark(files.Config);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingleZeroKeepsAdaptiveSelectionAndRequiresTheTableUntilUnchecked(bool hasTable)
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        config.Code = $"single-zero-{Guid.NewGuid():N}";
        var native = new FakeNative { DarkValue = 7, AutoTimes = new([70.294f]) };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(config);
        if (hasTable)
        {
            config.SelfAdaptionInitDark.BeginIntegralTime = 10;
            config.SelfAdaptionInitDark.StepCount = 1;
            session.InitAutoDark(config);
        }
        var previous = ConfigService.Instance;
        ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
        try
        {
            await WpfTestHost.Invoke<Task>(async () =>
            {
                var device = (DeviceSpectrum)RuntimeHelpers.GetUninitializedObject(typeof(DeviceSpectrum));
                device.Config = config;
                device.SysResourceModel = new SysResourceModel { Id = 0, Code = config.Code };
                var backend = new SpectrumBackendState(true);
                backend.SetLocalStatus(DeviceStatusType.Opened);
                typeof(DeviceSpectrum).GetField("<SpectrumBackend>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(device, backend);
                typeof(DeviceSpectrum).GetField("<LocalSession>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(device, session);
                var settings = device.DisplayConfig;
                settings.IntTime = 2000;
                settings.IsAutoIntTime = true;
                settings.IsShutter = true;

                Task<MsgRecordState> Run(string command) => ScheduledDeviceJobHelper.WaitForTerminalStateAsync(
                    device.RunLocalSpectrumCommand(command), TimeSpan.FromSeconds(5), CancellationToken.None);
                native.DarkCode = 0;
                Assert.Equal(MsgRecordState.Fail, await Run("InitDark"));
                Assert.True(settings.IsShutter);
                native.DarkCode = 1;
                native.DarkValue = 42;
                Assert.Equal(MsgRecordState.Success, await Run("InitDark"));
                Assert.True(settings.IsShutter);
                Assert.False(settings.IsAutoDark);
                Assert.Equal(2000, native.DarkTime);
                int darkCalls = native.DarkCalls;
                if (!hasTable)
                {
                    var single = device.RunLocalSpectrumCommand("GetData");
                    Assert.Equal(MsgRecordState.Fail, await ScheduledDeviceJobHelper.WaitForTerminalStateAsync(
                        single, TimeSpan.FromSeconds(5), CancellationToken.None));
                    Assert.Contains("尚未建立自适应暗表", single.MsgReturn.Message);
                    var stopped = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    device.LocalCaptureFailed += error => stopped.TrySetResult(error);
                    Assert.Equal(MsgRecordState.Success, await Run("GetDataAuto"));
                    Assert.Equal(single.MsgReturn.Message, await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                    Assert.Equal(single.MsgReturn.Message, device.LocalContinuousError);
                    Assert.Equal(MsgRecordState.Success, await Run("GetDataAutoStop"));
                    Assert.Null(device.LocalContinuousError);
                    Assert.True(settings.IsShutter);
                    Assert.DoesNotContain("auto", native.Calls);
                    Assert.Equal(0, native.CaptureCalls);
                    settings.IsShutter = false;
                }
                var result = device.CaptureLocalSpectrum(device.BuildLocalSpectrumParameters(), device.SnapshotLocalOptics("GetData"));
                Assert.Equal(70.294f, result.IntegralTime);
                Assert.Equal(hasTable ? "Adaptive" : "Measured", DarkSource(result));
                Assert.Equal(hasTable ? 7 : 42, native.LastCaptureDark[0]);
                Assert.Equal(darkCalls, native.DarkCalls);
                Assert.Equal(hasTable, settings.IsShutter);
                settings.IsShutter = true;
                Assert.Equal(MsgRecordState.Success, await Run("ResetDark"));
                Assert.True(settings.IsShutter);
                Assert.False(settings.IsAutoDark);
                settings.IsAutoDark = true;
                Assert.Equal(MsgRecordState.Success, await Run("ResetDark"));
                Assert.True(settings.IsAutoDark);
                Assert.False(settings.IsShutter);
            });
        }
        finally { ConfigService.SetInstance(previous); }
    }

    [Fact]
    public void ForcedAdaptiveUsesActualExposureAndAcceptsBothEndsOfTheLoadedRange()
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        config.SelfAdaptionInitDark.StepCount = 1;
        var native = new FakeNative { DarkValue = 42, AutoTimes = new([70.294f, 201f]) };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(config);
        session.Dark(new(), config);
        native.DarkValue = 7;
        session.InitAutoDark(config);
        config.SelfAdaptionInitDark.BeginIntegralTime = 10;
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
        config.SelfAdaptionInitDark.BeginIntegralTime = 30;
        config.SelfAdaptionInitDark.StepCount = 1;
        config.GetDataConfig.IsSyncFrequencyEnabled = true;
        config.GetDataConfig.Syncfreq = 100;
        config.GetDataConfig.SyncfreqFactor = 3;
        var native = new FakeNative { DarkValue = 9 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(config);
        session.InitAutoDark(config);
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
    public void AdaptiveReadIsTemporaryAndNeverOverwritesMeasuredDark()
    {
        using var files = new CalibrationFiles();
        var config = files.Config;
        config.SelfAdaptionInitDark.StepCount = 1;
        var native = new FakeNative { DarkValue = 7 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(config);
        session.Dark(new(), config);
        native.DarkSampleValue = time => time;
        session.InitAutoDark(config);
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
            config.SelfAdaptionInitDark.StepCount = 1;
            config.SelfAdaptionInitDark.BeginIntegralTime = fault == "range" ? 100 : 10;
            native.DarkCount = fault == "count" ? 1 : 2;
            native.DarkValue = 80;
            session.InitAutoDark(config);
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
        if (fault == "damaged-table") session.InitAutoDark(files.Config);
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
        if (reset) session.ResetDark(files.Config);
        else session.Dark(new(), files.Config);
        session.Capture(new(), files.Config);
        Assert.Equal(reset ? 0 : 11, native.LastCaptureDark[0]);
    }

    [Fact]
    public void FailedResetKeepsBothTheActiveSpectrumAndAdaptiveTable()
    {
        using var files = new CalibrationFiles();
        files.Config.SelfAdaptionInitDark.StepCount = 1;
        var native = new FakeNative { DarkValue = 18 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        session.Open(files.Config);
        session.Dark(new(), files.Config);
        native.DarkValue = 80;
        session.InitAutoDark(files.Config);
        using (File.Open(files.DarkPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<InvalidOperationException>(() => session.ResetDark(files.Config));
        session.Close();
        session.Open(files.Config);
        session.Capture(new() { IntegralTime = 99 }, files.Config);
        Assert.Equal(18, native.LastCaptureDark[0]);
        session.Capture(new() { SelfAdaptionInitDark = true }, files.Config);
        Assert.Equal(80, native.LastCaptureDark[0]);
    }

    [Fact]
    public void ResetDarkClearsManualAndAdaptiveDataWithoutReconnectingOrChangingCalibration()
    {
        using var files = new CalibrationFiles();
        var native = new FakeNative { DarkValue = 123 };
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
        Assert.Throws<InvalidOperationException>(() => session.ResetDark(files.Config));
        session.Open(files.Config);
        session.Dark(new(), files.Config);
        session.Capture(new(), files.Config);
        Assert.Equal([123, 123, 0], native.LastCaptureDark[..3]);
        session.InitAutoDark(files.Config);
        session.Capture(new() { SelfAdaptionInitDark = true }, files.Config);
        string wave = files.Config.WavelengthFile, magnitude = files.Config.MaguideFile;
        int darkCalls = native.DarkCalls;

        session.ResetDark(files.Config);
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
        session.Open(files.Config);
        session.Capture(new(), files.Config);
        Assert.All(native.LastCaptureDark, value => Assert.Equal(0, value));
        Assert.Contains("尚未建立自适应暗表", Assert.Throws<InvalidOperationException>(
            () => session.Capture(new() { SelfAdaptionInitDark = true }, files.Config)).Message);
        session.InitAutoDark(files.Config);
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
        session.InitAutoDark(files.Config);
        native.Calls.Clear();

        var settings = files.Config.SelfAdaptionInitDark;
        settings.BeginIntegralTime = start;
        settings.StepTime = step;
        settings.StepCount = count;
        settings.NumberOfAverage = average;

        var error = Assert.Throws<InvalidOperationException>(() => session.InitAutoDark(files.Config));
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
        var settings = files.Config.SelfAdaptionInitDark;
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
        session.InitAutoDark(files.Config);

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

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void SharedDualWheelDarkNeverRestoresTheAttenuatorInsteadOfTheLightPath(int nd)
    {
        WithSharedDualWheel(nd, 5, 9, (session, scope, wheel, native) =>
        {
            native.OnDark = () => Assert.Equal(5, wheel.Port);
            native.OnCapture = () => Assert.Equal(9, wheel.Port);
            var result = session.Capture(new() { AutoInitDark = true }, scope.Configuration, opticalScope: scope);
            Assert.Equal(nd, result.NDPort);
            Assert.Equal([5, 9], wheel.Moves);
        });
    }

    [Theory]
    [InlineData(1, 5, 9)]
    [InlineData(3, 5, 9)]
    [InlineData(2, 8, 7)]
    public void SharedDualWheelUsesConfiguredLightForSearchAndCaptureAndKeepsNdAcrossShots(int nd, int dark, int light)
    {
        WithSharedDualWheel(nd, dark, light, (session, scope, wheel, native) =>
        {
            var config = scope.Configuration;
            native.OnAutoTime = _ => Assert.Equal(light, wheel.Port);
            native.OnDark = () => Assert.Equal(dark, wheel.Port);
            native.OnCapture = () => Assert.Equal(light, wheel.Port);
            for (int shot = 0; shot < 2; shot++)
            {
                var result = session.Capture(new() { AutoIntegration = true, AutoInitDark = true }, config, opticalScope: scope);
                Assert.Equal(nd, result.NDPort);
                Assert.Equal("selected", result.NdCalibration?.GroupName);
                Assert.Equal(config.CalibrationGroups[1].MaguideFile, native.MagnitudePath);
                Assert.Equal(light, wheel.Port);
            }
            Assert.Equal([light, dark, light, dark, light], wheel.Moves);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedDualWheelStopsBeforeCaptureWhenMeasurementCannotBeConfirmed(bool beforeSearch)
    {
        WithSharedDualWheel(1, 5, 9, (session, scope, wheel, native) =>
        {
            wheel.FailPort = 9;
            var error = Assert.Throws<InvalidOperationException>(() =>
                session.Capture(new() { AutoIntegration = beforeSearch, AutoInitDark = true }, scope.Configuration, opticalScope: scope));
            Assert.Contains("9", error.Message);
            Assert.Equal(beforeSearch ? 0 : 1, native.DarkCalls);
            Assert.DoesNotContain("auto", native.Calls);
            Assert.Equal(0, native.CaptureCalls);
        });
    }

    [Fact]
    public void SharedDualWheelKeepsAutomaticNdOnTheAttenuatorAndForgetsItOnWheelReconnect()
    {
        WithSharedDualWheel(1, 5, 9, (session, scope, wheel, native) =>
        {
            var config = scope.Configuration;
            config.NDConfig.EnableResetND = true;
            native.AutoTimes = new([20, 220]);
            var result = session.Capture(new() { IsWithND = true, AutoIntegration = true, AutoInitDark = true }, config, opticalScope: scope);
            Assert.Equal([9, 0, 1, 5, 9], wheel.Moves);
            Assert.Equal(1, result.NDPort);
            Assert.Equal("selected", result.NdCalibration?.GroupName);

            var binding = scope.Nd!;
            binding.ExecuteLocal("Close", null, autoConnect: false);
            binding.ExecuteLocal("Open", null, autoConnect: true);
            Assert.Contains("尚未确认 ND", Assert.Throws<InvalidOperationException>(() =>
                session.Capture(new() { AutoInitDark = true }, config, opticalScope: scope)).Message);
            Assert.Equal(1, native.CaptureCalls);
            Assert.Equal(1, native.DarkCalls);
        });
    }

    [Fact]
    public void SharedDualWheelRejectsShutterPositionsInAutomaticNdRates()
    {
        WithSharedDualWheel(1, 5, 9, (session, scope, wheel, native) =>
        {
            scope.Configuration.NDConfig.LocalNDRates![9] = 10;
            Assert.Contains("光路轮", Assert.Throws<InvalidOperationException>(() =>
                session.Capture(new() { IsWithND = true, AutoIntegration = true }, scope.Configuration, opticalScope: scope)).Message);
            Assert.Empty(wheel.Moves);
            Assert.DoesNotContain("auto", native.Calls);
        });
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("adaptive")]
    [InlineData("failure")]
    [InlineData("cancel")]
    [InlineData("restore")]
    public void SharedDualWheelReturnsToMeasurementEvenWhenStartingAtDarkOrSamplingFails(string mode)
    {
        WithSharedDualWheel(5, 5, 9, (session, scope, wheel, native) =>
        {
            using var stop = new CancellationTokenSource();
            native.OnDark = () =>
            {
                Assert.Equal(5, wheel.Port);
                if (mode == "cancel") stop.Cancel();
                if (mode == "restore") wheel.FailPort = 9;
            };
            var config = scope.Configuration;
            void Zero() => session.Dark(new(), config, opticalScope: scope, cancellationToken: stop.Token);
            switch (mode)
            {
                case "manual": Zero(); break;
                case "adaptive": session.InitAutoDark(config, scope); break;
                case "failure":
                    native.DarkCode = 0;
                    Assert.Contains("光谱校零", Assert.Throws<InvalidOperationException>(Zero).Message);
                    break;
                case "cancel": Assert.Throws<OperationCanceledException>(Zero); break;
                case "restore":
                    Assert.Contains("恢复", Assert.Throws<InvalidOperationException>(Zero).Message);
                    break;
            }
            Assert.Equal(mode == "adaptive" ? 2 : 1, native.DarkCalls);
            Assert.Equal(9, wheel.Moves.Last());
            Assert.Equal(mode == "restore" ? 5 : 9, wheel.Port);
            Assert.Equal(0, native.CaptureCalls);
        });
    }

    private static void WithSharedDualWheel(int initial, int dark, int light,
        Action<LocalSpectrumSession, LocalSpectrumOpticalScope, FakeDirectNdTransport, FakeNative> run)
    {
        using var files = new CalibrationFiles();
        using var selected = new CalibrationFiles();
        WpfTestHost.Invoke(() =>
        {
            var managerField = typeof(ServiceManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
            object? previousManager = managerField.GetValue(null);
            var previousConfig = ConfigService.Instance;
            try
            {
                ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
                var manager = (ServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(ServiceManager));
                managerField.SetValue(null, manager);
                manager.DeviceServices = [];
                var transport = new FakeDirectNdTransport { Port = initial };
                var settings = new ConfigCfwPort { SzComName = "COM7649", IsAutoOpen = false, Ports = 12, Delay = 0, RetryCount = 0 };
                var resource = new SysResourceModel { Id = -2, Code = $"dual-{Guid.NewGuid():N}", Type = (int)ServiceTypes.FilterWheel, Value = JsonConvert.SerializeObject(settings) };
                using var wheel = new DeviceCfwPort(resource, new LocalCfwPortSession(transport));
                wheel.DisplayConfig.UseLocalCfwPort = true;
                wheel.DisplayConfig.WheelCount = 2;
                wheel.DisplayConfig.SecondWheelStart = 5;
                var config = files.Config;
                ConfigureNd(config, selected.Config);
                config.CalibrationGroups[1].GroupName = "selected";
                config.CalibrationGroups[1].NDHoleIndex = initial < 5 ? initial : 1;
                config.NDConfig.IsBingNDDevice = true;
                config.NDConfig.NDBindDeviceCode = wheel.Code;
                config.NDConfig.DarkNDPort = -1;
                config.IsShutterEnable = true;
                config.ShutterCfg.UseFilterWheel = true;
                config.ShutterCfg.FilterWheelDeviceCode = wheel.Code;
                config.ShutterCfg.DarkPort = dark;
                config.ShutterCfg.MeasurementPort = light;
                config.SelfAdaptionInitDark.StepCount = 1;
                config.Code = $"dual-spectrum-{Guid.NewGuid():N}";
                var spectrum = (DeviceSpectrum)RuntimeHelpers.GetUninitializedObject(typeof(DeviceSpectrum));
                spectrum.SysResourceModel = new SysResourceModel { Id = -3, Code = config.Code, Type = (int)ServiceTypes.Spectrum };
                spectrum.Config = config;
                manager.DeviceServices = [spectrum, wheel];
                var native = new FakeNative();
                using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
                var scope = LocalSpectrumOpticalScope.Capture(spectrum, config);
                session.Open(config, opticalScope: scope);
                run(session, scope, transport, native);
            }
            finally
            {
                managerField.SetValue(null, previousManager);
                ConfigService.SetInstance(previousConfig);
            }
        });
    }

    [Theory]
    [InlineData("before open")]
    [InlineData("ND dark")]
    [InlineData("shutter dark")]
    [InlineData("continuous")]
    public async Task ScopedOpticsNeverAdoptAReplacementWheelAndRestoreOnlyTheOriginal(string timing)
    {
        using var files = new CalibrationFiles();
        await WpfTestHost.Invoke<Task>(async () =>
        {
            var managerField = typeof(ServiceManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
            object? previousManager = managerField.GetValue(null);
            var manager = (ServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(ServiceManager));
            var previousConfig = ConfigService.Instance;
            ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
            managerField.SetValue(null, manager);
            manager.DeviceServices = [];

            string code = $"scoped-wheel-{Guid.NewGuid():N}";
            var oldWheelNative = new FakeDirectNdTransport { Port = 1 };
            var newWheelNative = new FakeDirectNdTransport { Port = 1 };
            try
            {
                using var original = NewWheel("COM7651", oldWheelNative);
                using var replacement = NewWheel("COM7652", newWheelNative);
                ConfigSpectrum config = files.Config;
                config.Code = $"scoped-spectrum-{Guid.NewGuid():N}";
                var spectrum = (DeviceSpectrum)RuntimeHelpers.GetUninitializedObject(typeof(DeviceSpectrum));
                spectrum.SysResourceModel = new SysResourceModel { Id = -3, Code = config.Code, Type = (int)ServiceTypes.Spectrum };
                spectrum.Config = config;
                typeof(DeviceSpectrum).GetField("<SpectrumBackend>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(spectrum, new SpectrumBackendState(true));
                spectrum.DService = (MQTTSpectrum)RuntimeHelpers.GetUninitializedObject(typeof(MQTTSpectrum));
                spectrum.DService.Device = spectrum;
                manager.DeviceServices = [spectrum, original];

                if (timing == "shutter dark")
                {
                    config.IsShutterEnable = true;
                    config.ShutterCfg.UseFilterWheel = true;
                    config.ShutterCfg.FilterWheelDeviceCode = code;
                    config.ShutterCfg.DarkPort = 4;
                    config.ShutterCfg.MeasurementPort = 1;
                }
                else
                {
                    ConfigureNd(config, config);
                    config.NDConfig.IsBingNDDevice = true;
                    config.NDConfig.NDBindDeviceCode = code;
                }

                void ReplaceWheel() => manager.DeviceServices = [spectrum, replacement];
                var native = new FakeNative { OnDark = ReplaceWheel };
                using var session = new LocalSpectrumSession(native, adaptiveDarkStore: files.DarkStore);
                var scope = LocalSpectrumOpticalScope.Capture(spectrum, config);
                if (timing == "before open")
                {
                    ReplaceWheel();
                    Assert.Throws<InvalidOperationException>(() => session.Open(config, opticalScope: scope));
                    Assert.Equal(0, native.CreateCalls);
                    Assert.Equal(0, oldWheelNative.OpenCalls);
                    Assert.Empty(oldWheelNative.Moves);
                }
                else if (timing == "continuous")
                {
                    session.Open(config, opticalScope: scope);
                    typeof(DeviceSpectrum).GetField("<LocalSession>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(spectrum, session);
                    using var registration = new DockViewRegistration(() => throw new InvalidOperationException("No chart should be created."), config.Code, false);
                    typeof(DeviceSpectrum).GetField("_view", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(spectrum, registration);
                    native.OnCapture = ReplaceWheel;
                    spectrum.SpectrumBackend.SetLocalStatus(DeviceStatusType.Opened);
                    spectrum.DisplayConfig.PortNum = 5;
                    int delivered = 0;
                    var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    spectrum.LocalResultAvailable += (_, _) => delivered++;
                    spectrum.LocalCaptureFailed += error => failure.TrySetResult(error);
                    try
                    {
                        spectrum.RunLocalSpectrumCommand("GetDataAuto");
                        Assert.Contains("绑定滤色轮已更改", await failure.Task.WaitAsync(TimeSpan.FromSeconds(10)));
                        Assert.Equal(1, native.CaptureCalls);
                        Assert.Equal(1, delivered);
                        Assert.Equal(5, spectrum.DisplayConfig.PortNum);
                    }
                    finally { await spectrum.SpectrumBackend.StopLocalCommandAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
                }
                else
                {
                    session.Open(config, opticalScope: scope);
                    Assert.Throws<InvalidOperationException>(() => session.Capture(new() { AutoInitDark = true }, config, opticalScope: scope));
                    Assert.Equal(new[] { 4, 1 }, oldWheelNative.Moves);
                    Assert.Equal(1, oldWheelNative.Port);
                    Assert.Equal(0, native.CaptureCalls);
                    Assert.Equal(1, native.DarkCalls);
                }
                Assert.Equal(0, newWheelNative.OpenCalls);
                Assert.Empty(newWheelNative.Moves);
            }
            finally
            {
                managerField.SetValue(null, previousManager);
                ConfigService.SetInstance(previousConfig);
            }

            DeviceCfwPort NewWheel(string port, FakeDirectNdTransport native)
            {
                var configuration = new ConfigCfwPort { SzComName = port, IsAutoOpen = false };
                var resource = new SysResourceModel { Id = -2, Code = code, Type = (int)ServiceTypes.FilterWheel, Value = JsonConvert.SerializeObject(configuration) };
                var wheel = new DeviceCfwPort(resource, new LocalCfwPortSession(native));
                wheel.DisplayConfig.UseLocalCfwPort = true;
                return wheel;
            }
        });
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
            files.Config.SelfAdaptionInitDark.StepCount = 1;
            native.DarkValue = 30;
            session.InitAutoDark(files.Config);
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

    internal sealed class FakeNative : ILocalSpectrumNative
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
        public COLOR_PARA_EQE? EqeData;
        public (float Voltage, double Current) EqeElectricalInputs;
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
            if (p.Eqe) EqeElectricalInputs = (p.Voltage, p.Current);
            CaptureSmoothing = (settings.SmoothingMethod, settings.FilterBW);
            CaptureTiming = (p.IntegralTime, p.NumberOfAverage);
            LastCaptureDark = dark.ToArray();
            Calls.Add("capture"); CaptureCalls++;
            OnCapture?.Invoke();
            if (CaptureFails) throw new InvalidOperationException("Native failure");
            return new() { IntegralTime = p.IntegralTime, Data = NativeData(), EqeData = p.Eqe ? EqeData : null };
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
        internal int? FailPort;
        internal List<int> Moves { get; } = [];
        internal int OpenCalls { get; private set; }
        internal int CloseCalls { get; private set; }
        public void Open(LocalCfwPortConnection config) => OpenCalls++;
        public void Close() => CloseCalls++;
        public void SetPort(int port) { Moves.Add(port); if (FailPort != port) Port = port; }
        public int ReadPort(int timeout) => Port;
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
