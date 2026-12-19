#pragma warning disable CA1707
using ColorVision.Engine.Services.Devices.Spectrum.Local;
using ColorVision.UI;
using ColorVision.UI.Json;
using cvColorVision;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Spectrum.Calibration;
using Spectrum.Configs;
using Spectrum.Data;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using EngineConfig = ColorVision.Engine.Services.Devices.Spectrum.Configs.ConfigSpectrum;
using EngineSpectrometerType = ColorVision.Engine.Services.Devices.Spectrum.Configs.SpectrometerType;

namespace Spectrum.Tests;

[Collection("LocalSpectrumDriver")]
public sealed class SpectrumCalibrationStateTests
{
    private const string TestSerialNumber = "SPECTRUM-TEST";

    private static SpectrometerManager Calibrated(CalibrationFiles files)
    {
        var manager = new SpectrometerManager { WavelengthFile = files.WavelengthPath, MaguideFile = files.MagnitudePath };
        ConnectTestManager(manager);
        LoadTestCalibration(manager, files);
        manager.Calibration.SaveGroups = (_, _) => SpectrumCalibrationApplyResult.Success;
        return manager;
    }

    private static CalibrationGroupConfig Candidate(CalibrationFiles files, string name) => new()
    {
        ActiveGroupName = name,
        Groups = { new CalibrationGroup { GroupName = name, WavelengthFile = files.WavelengthPath, MaguideFile = files.MagnitudePath } }
    };

    [Theory]
    [InlineData("load")]
    [InlineData("save")]
    [InlineData("throw")]
    [InlineData("restore")]
    [InlineData("replace")]
    public async Task SwitchRestoresOnlyTheExactPreviousCalibration(string failure)
    {
        using var first = CalibrationFiles.Create();
        using var second = CalibrationFiles.Create();
        var manager = Calibrated(first);
        var original = manager.Calibration.Loaded;
        List<string> loads = [];
        manager.Calibration.LoadFiles = (_, candidate) =>
        {
            loads.Add(candidate.GroupName);
            if (candidate.GroupName == "Default") return failure == "restore" ? new(false, "restore") : SpectrumCalibrationApplyResult.Success;
            if (failure == "replace") WriteWavelengthFile(first.WavelengthPath, [381, 780], FileMode.Create);
            if (failure == "throw") throw new InvalidOperationException("native");
            return failure == "save" ? SpectrumCalibrationApplyResult.Success : new(false, "load");
        };
        manager.Calibration.SaveGroups = (_, _) => new(false, "save");

        var result = await manager.Calibration.ApplyAsync(Candidate(second, "ND1"), manager.Session.Id);
        Assert.False(result.IsSuccess);
        Assert.Equal("Default", manager.ActiveCalibrationGroupName);
        Assert.Equal(first.MagnitudePath, manager.MaguideFile);
        Assert.False(manager.IsCalibrationConfigurationPending);
        Assert.Equal(failure == "replace" ? ["ND1"] : new[] { "ND1", "Default" }, loads);
        bool restored = failure is not ("restore" or "replace");
        Assert.Equal(restored, manager.IsCalibrationReady);
        Assert.Equal(restored ? original : null, manager.Calibration.Loaded);
        Assert.Contains(restored ? "已恢复" : "恢复原标定失败", result.ErrorMessage);
    }

    [Fact]
    public async Task FilterWheelFailedSwitchCannotMeasureWithRestoredFilesForAnotherPosition()
    {
        using var files = CalibrationFiles.Create();
        using var next = CalibrationFiles.Create();
        var manager = Calibrated(files);
        using var wheel = new FakeFilterWheelController(currentPosition: 1, setResults: []);
        manager.FilterWheelController = wheel;
        var nd = Candidate(next, "ND1").ActiveGroup!;
        nd.FilterWheelPosition = 2;
        manager.CalibrationGroupConfig.Groups.Add(nd);
        var candidate = manager.CalibrationGroupConfig.Clone();
        candidate.ActiveGroupName = nd.GroupName;
        var previous = manager.Calibration.Loaded;
        manager.Calibration.LoadFiles = (_, group) => group.GroupName == nd.GroupName
            ? new(false, "bad ND file") : SpectrumCalibrationApplyResult.Success;
        Assert.True(manager.IsCalibrationReady);
        wheel.CurrentPosition = 2;
        var result = await manager.Calibration.ApplyAsync(candidate, manager.Session.Id);
        Assert.False(result.IsSuccess);
        Assert.Same(previous, manager.Calibration.Loaded);
        Assert.False(manager.IsCalibrationReady);
        Assert.False(manager.Calibration.CheckReady(previous, out var error));
        Assert.Contains("孔位 2", error);
        Assert.Contains(nd.GroupName, error);
        Assert.DoesNotContain("继续使用", manager.CalibrationStatus);

        wheel.CurrentPosition = 1;
        Assert.True(manager.Calibration.CheckReady(previous, out _));
        wheel.CurrentPosition = 2;
        manager.Calibration.LoadFiles = (_, _) => SpectrumCalibrationApplyResult.Success;
        Assert.True((await manager.Calibration.ApplyAsync(candidate, manager.Session.Id)).IsSuccess);
        Assert.True(manager.IsCalibrationReady);
        Assert.Equal(nd.GroupName, manager.Calibration.Loaded!.GroupName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FilterWheelFailedRestoreBlocksLightUntilPositionConfirmed(bool throws)
    {
        using var files = CalibrationFiles.Create();
        var manager = Calibrated(files);
        using var wheel = new FakeFilterWheelController(currentPosition: 1, setResults: [true, false]) { ThrowOnFailure = throws };
        manager.FilterWheelController = wheel;
        manager.AutodarkParam.FilterWheelDarkPosition = 3;
        var result = await manager.ExecuteDarkOperationWithFilterWheelCoreAsync(true, CancellationToken.None, () => 1);
        Assert.Equal(SpectrometerManager.FilterWheelOperationFailed, result.Result);
        Assert.Equal(-1, wheel.CurrentPosition);
        Assert.False(manager.Calibration.CheckReady(manager.Calibration.Loaded, out string error));
        Assert.Contains("孔位", error);
        manager.CalibrationGroupConfig.Groups.Add(new CalibrationGroup { GroupName = "ND1", FilterWheelPosition = 2 });
        wheel.CurrentPosition = 2;
        Assert.False(manager.IsCalibrationReady);
        wheel.CurrentPosition = 1;
        Assert.True(manager.IsCalibrationReady);
    }

    [Theory]
    [InlineData("before-light", 0)]
    [InlineData("timeout", 1)]
    [InlineData("during-light", 1)]
    public async Task FilterWheelMappingIsRecheckedAroundEachLightCapture(string change, int expectedCalls)
    {
        using var history = new SpectrumHistoryFixture();
        using var files = CalibrationFiles.Create();
        using var wheel = new FakeFilterWheelController(currentPosition: 1, setResults: []);
        int calls = 0;
        var manager = new SpectrometerManager
        {
            FilterWheelController = wheel,
            WavelengthFile = files.WavelengthPath,
            MaguideFile = files.MagnitudePath,
            EnableAutoIntegration = false,
            EnableAutodark = false,
            ConfigureMeasurementSmoothing = (_, _, _) =>
            {
                if (change == "before-light") wheel.CurrentPosition = 2;
                return 1;
            },
            CaptureLight = (_, _, _, _, _, _, _) =>
            {
                ++calls;
                wheel.CurrentPosition = 2;
                return (change == "timeout" ? -13007 : 1, new COLOR_PARA());
            }
        };
        // A mapped position takes precedence over its ND name. Unmapped holes use case-insensitive ND names.
        manager.CalibrationGroupConfig.ActiveGroup!.FilterWheelPosition = 1;
        manager.CalibrationGroupConfig.Groups.Add(new CalibrationGroup { GroupName = "ND10" });
        manager.CalibrationGroupConfig.Groups.Add(new CalibrationGroup { GroupName = "nd100" });
        ConnectTestManager(manager);
        LoadTestCalibration(manager, files);
        var result = await manager.CaptureMeasurementCoreAsync(new(manager), new SpectrumMeasurementProfile(), CancellationToken.None);
        Assert.Equal(SpectrometerManager.CalibrationUnavailable, result.ErrorCode);
        Assert.Contains("nd100", result.ErrorMessage);
        Assert.Equal(expectedCalls, calls);
    }

    [Fact]
    public async Task LaterSelectionSupersedesInFlightLoadWithoutPublishingOrSavingIt()
    {
        using var files = CalibrationFiles.Create();
        using var next = CalibrationFiles.Create();
        var manager = Calibrated(files);
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<string> loads = [], saved = [];
        manager.Calibration.LoadFiles = (_, snapshot) =>
        {
            loads.Add(snapshot.GroupName);
            if (snapshot.GroupName == "ND1")
            {
                started.SetResult();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            }
            return SpectrumCalibrationApplyResult.Success;
        };
        manager.Calibration.SaveGroups = (config, _) =>
        {
            saved.Add(config.ActiveGroupName);
            return SpectrumCalibrationApplyResult.Success;
        };
        var a = manager.Calibration.ApplyAsync(Candidate(next, "ND1"), manager.Session.Id);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(manager.IsCalibrationReady);
        Assert.True(manager.IsCalibrationConfigurationPending);
        Assert.False((await manager.ApplyConfiguredCalibrationAsync()).IsSuccess);
        var candidate = Candidate(next, "ND2");
        var b = manager.Calibration.ApplyAsync(candidate, manager.Session.Id);
        candidate.ActiveGroup!.MaguideFile = "changed-by-editor.dat";
        release.Set();

        Assert.False((await a).IsSuccess);
        Assert.True((await b).IsSuccess);
        Assert.Equal(new[] { "ND1", "Default", "ND2" }, loads);
        Assert.Equal(new[] { "ND2" }, saved);
        Assert.True(manager.IsCalibrationReady);
        Assert.False(manager.IsCalibrationConfigurationPending);
        Assert.Equal("ND2", manager.ActiveCalibrationGroupName);
        Assert.Equal(next.MagnitudePath, manager.MaguideFile);
        Assert.Equal(next.MagnitudePath, manager.Calibration.Loaded!.MagnitudePath);
    }

    [Fact]
    public async Task CancelledOrStaleConnectionCannotLeavePendingOrTouchHardware()
    {
        using var files = CalibrationFiles.Create();
        var manager = Calibrated(files);
        var previous = manager.Calibration.Loaded;
        manager.Calibration.LoadFiles = (_, _) => throw new InvalidOperationException("unexpected load");
        var candidate = Candidate(files, "ND1");
        Assert.False((await manager.Calibration.ApplyAsync(candidate, Guid.NewGuid())).IsSuccess);
        await manager.RunExclusiveAsync(async _ =>
        {
            using var stop = new CancellationTokenSource();
            var queued = manager.Calibration.ApplyAsync(candidate, manager.Session.Id, stop.Token);
            Assert.True(manager.IsCalibrationConfigurationPending);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
            return 0;
        });
        Assert.True(manager.IsCalibrationReady);
        Assert.False(manager.IsCalibrationConfigurationPending);
        Assert.Equal(previous, manager.Calibration.Loaded);
    }

    [Fact]
    public async Task CorrectionAndHistoryWritesCannotFollowTheSameIdIntoANewDatabase()
    {
        using var files = CalibrationFiles.Create();
        using var history = new SpectrumHistoryFixture();
        var db = history.Manager;
        var device = Calibrated(files);
        static SprectrumModel New(float luminance) => new()
        {
            ColorParam = new COLOR_PARA { fPh = luminance, fPL = [1, .5f, .1f], fSpect1 = 500, fSpect2 = 502, fInterval = 1 }
        };

        var original = db.SaveMeasurement(New(42), null, null, new SpectrumMeasurementProfile());
        var source = new SpectrumMeasurementIdentity(original.RecordKey!.Value, device.Session.Id, device.SerialNumber, device.Calibration.Loaded!);
        db.SaveMeasurement(New(84), null, null, new SpectrumMeasurementProfile());
        db.LoadAll();
        Assert.True(source.TryResolve(device, db.ViewResluts, out var reloaded, out var error), error);
        Assert.NotSame(original, reloaded);
        Assert.Equal(42, reloaded!.fPh);
        Assert.False((source with { ConnectionId = Guid.NewGuid() }).TryResolve(device, db.ViewResluts, out _, out _));
        Assert.False((source with { SerialNumber = "other" }).TryResolve(device, db.ViewResluts, out _, out _));

        original.CalculateEqeParams(3.4f, 12);
        await db.UpdateEqeFieldsAsync([original], true);
        db.LoadAll();
        Assert.True(db.ViewResluts.Single(row => row.Id == original.Id).IsRecalculated);
        var pending = new SpectrumMeasurementProfile { CaptureGeneration = ViewResultManager.DatabaseGeneration };
        Assert.True(db.ResetDatabase());
        Assert.Throws<InvalidOperationException>(() => db.SaveMeasurement(New(51), null, null, pending));
        db.SaveMeasurementProfile(pending);
        using (var sql = history.OpenDatabase()) Assert.Empty(sql.Queryable<SpectrumMeasurementProfile>().ToList());
        var other = db.SaveMeasurement(New(91), null, null, new SpectrumMeasurementProfile());
        db.LoadAll();
        Assert.Equal(original.Id, other.Id);
        Assert.NotEqual(original.RecordKey, other.RecordKey);
        Assert.False(source.TryResolve(device, db.ViewResluts, out _, out error));
        Assert.Contains("数据库", error);
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.UpdateEqeFieldsAsync([original], true));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await db.CreateRawExportSnapshotAsync([original], false));
        Assert.Throws<InvalidOperationException>(() => db.DeleteSelected([original]));
        db.LoadAll();
        var retained = Assert.Single(db.ViewResluts);
        Assert.Equal(91, retained.fPh);
        Assert.False(retained.IsRecalculated);
        Assert.Null(retained.Eqe);
    }

    [Fact]
    public void ChangedWavelengthInvalidatesAnOtherwiseMatchingMagnitude()
    {
        using var files = CalibrationFiles.Create();
        var manager = Calibrated(files);
        var previous = manager.Calibration.Loaded;
        WriteWavelengthFile(files.WavelengthPath, [381, 780], FileMode.Create);
        Assert.False(manager.Calibration.CheckReady(previous, out var error));
        Assert.Contains("发生变化", error);
        Assert.False(manager.IsCalibrationReady);
        Assert.Null(manager.Calibration.Loaded);
    }

    [Fact]
    public void TryCreateCalibrationSnapshot_ValidFilesCapturesNormalizedPathsAndHashes()
    {
        using var files = CalibrationFiles.Create();

        bool success = SpectrumCalibrationSnapshot.TryCreate(
            "default",
            files.WavelengthPath,
            files.MagnitudePath,
            out SpectrumCalibrationSnapshot? snapshot,
            out string errorMessage);

        Assert.True(success, errorMessage);
        SpectrumCalibrationSnapshot value = Assert.IsType<SpectrumCalibrationSnapshot>(snapshot);
        Assert.Equal("default", value.GroupName);
        Assert.Equal(Path.GetFullPath(files.WavelengthPath), value.WavelengthPath);
        Assert.Equal(Path.GetFullPath(files.MagnitudePath), value.MagnitudePath);
        Assert.Equal(ComputeSha256(files.WavelengthPath), value.WavelengthSha256);
        Assert.Equal(ComputeSha256(files.MagnitudePath), value.MagnitudeSha256);
        Assert.True(value.MatchesConfigured("default", files.WavelengthPath, files.MagnitudePath));
        Assert.False(value.MatchesConfigured("other", files.WavelengthPath, files.MagnitudePath));
        Assert.False(value.MatchesConfigured("default", files.MagnitudePath, files.WavelengthPath));
    }

    [Fact]
    public void TryCreateCalibrationSnapshot_ChangedValidContentProducesDifferentHash()
    {
        using var files = CalibrationFiles.Create();
        Assert.True(SpectrumCalibrationSnapshot.TryCreate(
            "default",
            files.WavelengthPath,
            files.MagnitudePath,
            out SpectrumCalibrationSnapshot? before,
            out string beforeError), beforeError);

        WriteWavelengthFile(files.WavelengthPath, [381d, 780d], FileMode.Create);

        Assert.True(SpectrumCalibrationSnapshot.TryCreate(
            "default",
            files.WavelengthPath,
            files.MagnitudePath,
            out SpectrumCalibrationSnapshot? after,
            out string afterError), afterError);
        Assert.NotNull(before);
        Assert.NotNull(after);
        Assert.NotEqual(before.WavelengthSha256, after.WavelengthSha256);
        Assert.Equal(before.MagnitudeSha256, after.MagnitudeSha256);
        Assert.NotEqual(before, after);
    }

    [Fact]
    public void TryCreateCalibrationSnapshot_InvalidMagnitudeFileReturnsNoSnapshot()
    {
        using var files = CalibrationFiles.Create();
        File.WriteAllBytes(files.MagnitudePath, [0x01, 0x02, 0x03]);

        bool success = SpectrumCalibrationSnapshot.TryCreate(
            "default",
            files.WavelengthPath,
            files.MagnitudePath,
            out SpectrumCalibrationSnapshot? snapshot,
            out string errorMessage);

        Assert.False(success);
        Assert.Null(snapshot);
        Assert.Contains("幅值文件无效", errorMessage);
    }

    [Fact]
    public void AutodarkParam_CountAndEndpointRoundTrip()
    {
        var parameter = new AutodarkParam
        {
            fTimeStart = 50,
            nStepTime = 100,
            nStepCount = 3,
        };

        Assert.Equal(350, parameter.nEndTime);

        parameter.nStepCount = 1;
        Assert.Equal(150, parameter.nEndTime);

        parameter.nEndTime = 350;
        Assert.Equal(3, parameter.nStepCount);
        Assert.Equal(350, parameter.nEndTime);
    }

    [Fact]
    public void AutodarkParam_InvalidRangesClampToSingleInterval()
    {
        var parameter = new AutodarkParam
        {
            fTimeStart = 50,
            nStepTime = 100,
        };

        parameter.nStepCount = 0;
        Assert.Equal(1, parameter.nStepCount);
        Assert.Equal(150, parameter.nEndTime);

        parameter.nEndTime = -100;
        Assert.Equal(1, parameter.nStepCount);

        parameter.nStepCount = 5;
        parameter.nStepTime = 0;
        parameter.nEndTime = 500;
        Assert.Equal(1, parameter.nStepCount);
        Assert.Equal(50, parameter.nEndTime);
    }

    [Fact]
    public void AutodarkParam_LegacyDerivedEndpointCannotOverrideTheConfiguredStepCount()
    {
        var saved = JObject.Parse("""{"fTimeStart":50,"nStepTime":100,"nStepCount":3,"nEndTime":250}""");
        var serializer = new JsonSerializer { ContractResolver = new WpfContractResolver() };

        var parameter = Assert.IsType<AutodarkParam>(saved.ToObject<AutodarkParam>(serializer));

        Assert.Equal(3, parameter.nStepCount);
        Assert.Equal(350, parameter.nEndTime);
        Assert.Null(JObject.FromObject(parameter, serializer)["nEndTime"]);

        var endpointChanges = new List<int>();
        parameter.PropertyChanged += (_, evt) =>
        {
            if (evt.PropertyName == nameof(AutodarkParam.nEndTime))
                endpointChanges.Add(parameter.nEndTime);
        };
        parameter.fTimeStart = 60;
        parameter.nStepTime = 120;
        parameter.nStepCount = 2;
        Assert.Equal(new[] { 360, 420, 300 }, endpointChanges);
    }

    [Fact]
    public void AutodarkParam_DefaultsToShutterAndRequiresExplicitFilterWheelDarkPosition()
    {
        var parameter = new AutodarkParam();

        Assert.Equal(AutoDarkControlMode.Shutter, parameter.ControlMode);
        Assert.Equal(-1, parameter.FilterWheelDarkPosition);
    }

    [Theory]
    [InlineData(50, 0, 1, 1, "步进")]
    [InlineData(50, 100, 1, 0, "平均次数")]
    [InlineData(0, 100, 1, 1, "积分时间")]
    [InlineData(2_147_400, 100, 1, 1, "积分时间")]
    [InlineData(50, int.MaxValue, int.MaxValue, 1, "积分时间")]
    public async Task AdaptiveDark_InvalidSettingsDoNotReachTheShutterOrRawCapture(float start, int step, int count, int average, string error)
    {
        using var controller = new FakeShutterController();
        using var storage = new AdaptiveDarkTestDirectory();
        var manager = ConnectedAdaptiveDarkManager(controller, storage.Store, (IntPtr _, float _, int _, float[] _, out int sampleCount) =>
        {
            controller.Commands.Add("native");
            sampleCount = 2;
            return 1;
        });
        manager.AutodarkParam.fTimeStart = start;
        manager.AutodarkParam.nStepTime = step;
        manager.AutodarkParam.nStepCount = count;
        manager.Average = average;

        int result = await manager.PerformAdaptiveDarkCalibrationAsync();

        Assert.NotEqual(1, result);
        Assert.Contains(error, manager.GetOperationErrorMessage(result));
        Assert.Empty(controller.Commands);
    }

    [Fact]
    public async Task AdaptiveDark_ShutterWaitCannotChangeTheRequestedRawCaptureParameters()
    {
        using var controller = new FakeShutterController();
        using var storage = new AdaptiveDarkTestDirectory();
        var captureSettings = new List<(float Time, int Average)>();
        var manager = ConnectedAdaptiveDarkManager(controller, storage.Store, (IntPtr _, float time, int average, float[] _, out int sampleCount) =>
        {
            captureSettings.Add((time, average));
            sampleCount = 2;
            return 1;
        });
        manager.Average = 2;
        controller.OnBlock = () =>
        {
            manager.AutodarkParam.fTimeStart = 1;
            manager.AutodarkParam.nStepTime = 0;
            manager.AutodarkParam.nStepCount = 3;
            manager.Average = 0;
        };

        int result = await manager.PerformAdaptiveDarkCalibrationAsync();

        Assert.Equal(1, result);
        Assert.Equal(new[] { (50f, 2), (150f, 2) }, captureSettings);
        Assert.Equal(new[] { "a", "b" }, controller.Commands);
    }

    [Fact]
    public async Task AdaptiveDark_CapturesBothEndpointsAtTheConfiguredFilterWheelDarkPosition()
    {
        using var storage = new AdaptiveDarkTestDirectory();
        var controller = new FakeFilterWheelController(currentPosition: 2, setResults: [true, true]);
        var captured = new List<(float Time, int Position)>();
        var manager = new SpectrometerManager
        {
            AdaptiveDarkStore = storage.Store,
            FilterWheelController = controller,
            CaptureRaw = (IntPtr _, float time, int _, float[] _, out int sampleCount) =>
            {
                captured.Add((time, controller.CurrentPosition));
                sampleCount = 2;
                return 1;
            },
        };
        ConnectTestManager(manager);
        manager.AutodarkParam.ControlMode = AutoDarkControlMode.FilterWheel;
        manager.AutodarkParam.FilterWheelDarkPosition = 4;

        Assert.Equal(1, await manager.PerformAdaptiveDarkCalibrationAsync());

        Assert.Equal(new[] { (50f, 4), (150f, 4) }, captured);
        Assert.Equal(new[] { 4, 2 }, controller.SetPositions);
        Assert.Equal(2, controller.CurrentPosition);
    }

    [Fact]
    public async Task DarkCalibration_UnknownSerialRejectsAdaptiveButKeepsSingleZeroInMemoryOnly()
    {
        using var storage = new AdaptiveDarkTestDirectory();
        using var controller = new FakeShutterController();
        var manager = new SpectrometerManager
        {
            ShutterController = controller,
            AdaptiveDarkStore = storage.Store,
            CaptureRaw = (IntPtr _, float _, int _, float[] samples, out int count) =>
            {
                count = 2;
                samples[0] = 17;
                return 1;
            },
        };
        ConnectTestManager(manager, "Unknown", restoreDark: true);

        int result = await manager.PerformAdaptiveDarkCalibrationAsync();

        Assert.NotEqual(1, result);
        Assert.Equal(Properties.Resources.AdaptiveAutoDarkSerialNumberRequired, manager.GetOperationErrorMessage(result));
        Assert.Empty(controller.Commands);
        Assert.Equal(1, await manager.PerformDarkCalibrationAsync());
        Assert.Equal(17f, manager.Session.Dark.Values[0]);
        Assert.False(Directory.Exists(storage.DirectoryPath));
    }

    [Fact]
    public async Task AdaptiveDark_CorruptStoredTableCanBeReplacedAfterConnection()
    {
        using var storage = new AdaptiveDarkTestDirectory();
        using var controller = new FakeShutterController();
        var manager = new SpectrometerManager
        {
            ShutterController = controller,
            AdaptiveDarkStore = storage.Store,
            CaptureRaw = (IntPtr _, float _, int _, float[] _, out int sampleCount) =>
            {
                sampleCount = 2;
                return 1;
            },
        };
        Directory.CreateDirectory(storage.DirectoryPath);
        File.WriteAllBytes(storage.TablePath, [1, 2, 3]);

        ConnectTestManager(manager, restoreDark: true);

        Assert.True(manager.IsConnected);
        Assert.Equal(1, await manager.PerformAdaptiveDarkCalibrationAsync());
        var table = Assert.IsType<SpectrumAdaptiveDarkTable>(storage.Store.Load(TestSerialNumber));
        Assert.Equal(1, table.Read(50, new float[2], out int count));
        Assert.Equal(2, count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdaptiveDark_OutsideTableWithoutMeasuredSamplesAlwaysReportsTheRange(bool forceAdaptive)
    {
        using var files = CalibrationFiles.Create();
        using var controller = new FakeShutterController();
        using var storage = new AdaptiveDarkTestDirectory();
        var manager = new SpectrometerManager
        {
            AdaptiveDarkStore = storage.Store,
            ShutterController = controller,
            WavelengthFile = files.WavelengthPath,
            MaguideFile = files.MagnitudePath,
            IntTime = 200,
            EnableAdaptiveAutoDark = forceAdaptive,
            ConfigureMeasurementSmoothing = (_, _, _) => 1,
            CaptureRaw = (IntPtr _, float _, int _, float[] _, out int sampleCount) =>
            {
                sampleCount = 2;
                return 1;
            },
            CaptureLight = (_, _, _, _, _, _, _) => throw new InvalidOperationException("Outside the dark table"),
        };
        ConnectTestManager(manager);
        LoadTestCalibration(manager, files);
        Assert.Equal(1, await manager.PerformAdaptiveDarkCalibrationAsync());

        var result = await manager.CaptureMeasurementCoreAsync(new(manager), new(), CancellationToken.None);

        Assert.False(result.ColorParam.HasValue);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, Properties.Resources.AdaptiveAutoDarkTimeOutOfRange, 200, 50, 150), result.ErrorMessage);
        Assert.Equal(new[] { "a", "b" }, controller.Commands);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DarkCalibration_LocalAndStandaloneShareBothSpectraAcrossConnections(bool automatic)
    {
        using var files = CalibrationFiles.Create();
        using var storage = new AdaptiveDarkTestDirectory();
        using var shutter = new FakeShutterController();
        var config = new EngineConfig
        {
            SN = TestSerialNumber,
            SpectrometerType = EngineSpectrometerType.LightModule,
            WavelengthFile = files.WavelengthPath,
            MaguideFile = files.MagnitudePath,
        };
        config.SelfAdaptionInitDark.StepCount = 1;
        var native = new LocalSpectrumTests.FakeNative { Serial = TestSerialNumber, DarkValue = 7 };
        using (var local = new LocalSpectrumSession(native, adaptiveDarkStore: storage.Store))
        {
            local.Open(config);
            local.Dark(new() { IntegralTime = 2000 }, config);
            native.DarkSampleValue = time => time;
            local.InitAutoDark(config);
        }

        float sample = 31;
        var applied = new List<float>();
        var manager = new SpectrometerManager
        {
            AdaptiveDarkStore = storage.Store,
            ShutterController = shutter,
            WavelengthFile = files.WavelengthPath,
            MaguideFile = files.MagnitudePath,
            ConfigureMeasurementSmoothing = (_, _, _) => 1,
            CaptureRaw = (IntPtr _, float _, int _, float[] samples, out int count) =>
            {
                count = 2;
                samples[0] = samples[1] = sample;
                return 1;
            },
            CaptureLight = (_, _, _, _, dark, _, _) =>
            {
                applied.Add(dark[0]);
                return (1, new COLOR_PARA());
            },
        };
        manager.Session.DeviceType = SpectrometerType.LightModule;
        ConnectTestManager(manager, restoreDark: true);
        LoadTestCalibration(manager, files);

        async Task Measure(float time)
        {
            manager.IntTime = time;
            var result = await manager.CaptureMeasurementCoreAsync(new(manager), new(), CancellationToken.None);
            Assert.True(result.ColorParam.HasValue, result.ErrorMessage);
        }

        await Measure(125);
        await Measure(250);
        Assert.Equal(new[] { 125f, 7f }, applied);
        if (automatic)
        {
            manager.EnableAutodark = true;
            await Measure(125);
            Assert.Equal(125f, applied[^1]);
        }
        else
        {
            manager.EnableAdaptiveAutoDark = true;
            Assert.Equal(1, await manager.PerformDarkCalibrationAsync());
            Assert.True(manager.EnableAdaptiveAutoDark);
            sample = 51;
            Assert.Equal(1, await manager.PerformAdaptiveDarkCalibrationAsync());
        }

        Assert.Equal(storage.TablePath, Assert.Single(Directory.GetFiles(storage.DirectoryPath)));
        var next = new LocalSpectrumTests.FakeNative { Serial = TestSerialNumber };
        using var reopened = new LocalSpectrumSession(next, adaptiveDarkStore: storage.Store);
        reopened.Open(config);
        reopened.Capture(new() { IntegralTime = 125, SelfAdaptionInitDark = true }, config);
        Assert.Equal(automatic ? 125f : 51f, next.LastCaptureDark[0]);
        reopened.Capture(new() { IntegralTime = 250 }, config);
        Assert.Equal(new[] { 31f, 31f, 0f }, next.LastCaptureDark[..3]);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("range")]
    [InlineData("count")]
    [InlineData("corrupt")]
    public async Task AdaptiveDark_OnlyFallsBackToMeasuredSamplesWhenUnchecked(string fault)
    {
        using var files = CalibrationFiles.Create();
        using var storage = new AdaptiveDarkTestDirectory();
        storage.Store.SaveMeasured(TestSerialNumber, new((int)SpectrometerType.CMvSpectra, 2000, 1, new[] { 7f, 8f }));
        if (fault != "missing")
        {
            Assert.Equal(1, SpectrumAdaptiveDarkTable.Capture(100, 100, 1, 1,
                (float _, int _, float[] samples, out int count) =>
                {
                    count = fault == "count" ? 1 : 2;
                    samples[0] = 90;
                    return 1;
                }, out var table));
            storage.Store.Save(TestSerialNumber, table!);
            if (fault == "corrupt")
            {
                using var file = File.Open(storage.TablePath, FileMode.Append);
                file.WriteByte(0);
            }
        }

        float[]? applied = null;
        var manager = new SpectrometerManager
        {
            AdaptiveDarkStore = storage.Store,
            WavelengthFile = files.WavelengthPath,
            MaguideFile = files.MagnitudePath,
            EnableAdaptiveAutoDark = true,
            IntTime = 150,
            EnableAutoIntegration = true,
            ReadAutoIntegrationTime = (_, _) => (1, fault == "range" ? 70.294f : 150f),
            ConfigureMeasurementSmoothing = (_, _, _) => 1,
            CaptureLight = (_, _, _, _, dark, _, _) =>
            {
                applied = dark[..3];
                return (1, new COLOR_PARA());
            },
        };
        ConnectTestManager(manager, restoreDark: true);
        LoadTestCalibration(manager, files);
        var rejected = await manager.CaptureMeasurementCoreAsync(new(manager), new(), CancellationToken.None);
        Assert.False(rejected.ColorParam.HasValue);
        Assert.Null(applied);
        Assert.True(manager.EnableAdaptiveAutoDark);
        Assert.Equal(fault switch
        {
            "missing" => Properties.Resources.PleaseRunAdaptiveAutoDarkFirst,
            "range" => string.Format(CultureInfo.CurrentCulture, Properties.Resources.AdaptiveAutoDarkTimeOutOfRange, 70.294f, 100, 200),
            "count" => string.Format(CultureInfo.CurrentCulture, Properties.Resources.AdaptiveAutoDarkSampleCountMismatch, 1, 2),
            _ => Properties.Resources.AdaptiveAutoDarkLoadFailed,
        }, rejected.ErrorMessage);

        manager.EnableAdaptiveAutoDark = false;
        var accepted = await manager.CaptureMeasurementCoreAsync(new(manager), new(), CancellationToken.None);
        Assert.True(accepted.ColorParam.HasValue, accepted.ErrorMessage);
        Assert.Equal(new[] { 7f, 8f, 0f }, applied);
        Assert.False(manager.EnableAdaptiveAutoDark);
    }

    [Theory]
    [InlineData("capture", 2)]
    [InlineData("restore", 3)]
    [InlineData("cancel", 3)]
    [InlineData("save", 3)]
    public async Task AdaptiveDark_FailedInitializationPreservesTheCompletePreviousTable(string failure, int attemptedSamples)
    {
        using var files = CalibrationFiles.Create();
        using var controller = new FakeShutterController();
        using var storage = new AdaptiveDarkTestDirectory();
        using var cancellation = new CancellationTokenSource();
        int captured = 0;
        float offset = 0;
        string? activeFailure = null;
        var manager = new SpectrometerManager
        {
            AdaptiveDarkStore = storage.Store,
            ShutterController = controller,
            WavelengthFile = files.WavelengthPath,
            MaguideFile = files.MagnitudePath,
            EnableAdaptiveAutoDark = true,
            ConfigureMeasurementSmoothing = (_, _, _) => 1,
            CaptureRaw = (IntPtr _, float time, int _, float[] samples, out int sampleCount) =>
            {
                captured++;
                samples[0] = time + offset;
                samples[1] = time + offset + 20;
                sampleCount = 2;
                return activeFailure == "capture" && captured == 2 ? Spectrometer.RawCaptureInvalidArgumentErrorCode : 1;
            },
            CaptureLight = (_, _, _, _, _, _, _) => (1, new COLOR_PARA()),
        };
        ConnectTestManager(manager);
        LoadTestCalibration(manager, files);
        manager.AutodarkParam.nStepCount = 2;
        manager.IntTime = 100;
        Assert.Equal(1, await manager.PerformAdaptiveDarkCalibrationAsync());
        Assert.Equal(3, captured);
        byte[] originalFile = File.ReadAllBytes(storage.TablePath);

        captured = 0;
        offset = 1_000;
        activeFailure = failure;
        controller.RestoreConfirmed = failure != "restore";
        if (failure == "cancel")
        {
            controller.OnTransmit = cancellation.Cancel;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.PerformAdaptiveDarkCalibrationAsync(cancellation.Token));
        }
        else
        {
            // An open file without delete sharing prevents atomic replacement on Windows.
            using FileStream? lockedTable = failure == "save" ? new FileStream(storage.TablePath, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            int result = await manager.PerformAdaptiveDarkCalibrationAsync();
            if (failure == "save")
            {
                Assert.NotEqual(1, result);
                Assert.Contains("无法保存自适应暗表", manager.GetOperationErrorMessage(result));
            }
            else
            {
                Assert.Equal(failure == "restore" ? SpectrometerManager.ShutterOperationFailed : Spectrometer.RawCaptureInvalidArgumentErrorCode, result);
            }
        }
        Assert.Equal(attemptedSamples, captured);
        Assert.Equal(new[] { "a", "b", "a", "b" }, controller.Commands);
        Assert.Equal(originalFile, File.ReadAllBytes(storage.TablePath));

        var previousConfig = ConfigService.Instance;
        ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
        try
        {
            Assert.True((await manager.CaptureMeasurementCoreAsync(new(manager), new(), CancellationToken.None)).ColorParam.HasValue);
            Assert.Equal(2, manager.Session.Dark.SampleCount);
            Assert.Equal(new[] { 100f, 120f }, manager.Session.Dark.Values[..2]);

            activeFailure = null;
            controller.OnTransmit = null;
            controller.RestoreConfirmed = true;
            Assert.Equal(1, await manager.PerformAdaptiveDarkCalibrationAsync());
            Assert.True((await manager.CaptureMeasurementCoreAsync(new(manager), new(), CancellationToken.None)).ColorParam.HasValue);
            Assert.Equal(new[] { 1_100f, 1_120f }, manager.Session.Dark.Values[..2]);

            // Model a lost native handle so disconnect can reset the manager without calling hardware.
            typeof(SpectrometerManager).GetProperty(nameof(SpectrometerManager.Handle))!.SetValue(manager, IntPtr.Zero);
            Assert.Equal(1, manager.Disconnect());
            Assert.Equal(0, manager.Session.Dark.SampleCount);
            ConnectTestManager(manager, "SPECTRUM-OTHER", restoreDark: true);
            LoadTestCalibration(manager, files);
            var result = await manager.CaptureMeasurementCoreAsync(new(manager), new(), CancellationToken.None);
            Assert.False(result.ColorParam.HasValue);
            Assert.Equal(Properties.Resources.PleaseRunAdaptiveAutoDarkFirst, result.ErrorMessage);

            ConnectTestManager(manager, restoreDark: true);
            result = await manager.CaptureMeasurementCoreAsync(new(manager), new(), CancellationToken.None);
            Assert.True(result.ColorParam.HasValue, result.ErrorMessage);
            Assert.Equal(new[] { 1_100f, 1_120f }, manager.Session.Dark.Values[..2]);
        }
        finally
        {
            ConfigService.SetInstance(previousConfig);
        }
    }

    [Theory]
    [InlineData(true, false, false, 10f / 3f, 18)]
    [InlineData(true, true, false, 10f / 3f, 18)]
    [InlineData(false, false, false, 4f, 2)]
    [InlineData(false, false, true, 4f, 2)]
    public async Task Measurement_SerialShutterZerosOnceAtCurrentTimeBeforeSearchingAndUsesFinalTimeForLight(
        bool synchronized, bool adaptive, bool reverse, float expectedTime, int expectedAverage)
    {
        using var files = CalibrationFiles.Create();
        using var controller = new FakeShutterController();
        controller.Config.ReverseShutter = reverse;
        using var storage = new AdaptiveDarkTestDirectory();
        (float Time, int Average) darkTiming = default;
        (float Time, int Average, int Filter, float StartWavelength, float EndWavelength, float DarkSample) lightSettings = default;

        var manager = new SpectrometerManager
        {
            AdaptiveDarkStore = storage.Store,
            ShutterController = controller,
            WavelengthFile = files.WavelengthPath,
            MaguideFile = files.MagnitudePath,
            IntTime = 100,
            Average = 2,
            EnableAutoIntegration = true,
            EnableAutodark = !adaptive,
            EnableAdaptiveAutoDark = adaptive,
            ConfigureMeasurementSmoothing = (_, _, _) => 1,
            ReadAutoIntegrationTime = (_, _) =>
            {
                controller.Commands.Add("auto-time");
                return (1, 4f);
            },
            CaptureRaw = (IntPtr _, float time, int average, float[] samples, out int sampleCount) =>
            {
                controller.Commands.Add("dark");
                darkTiming = (time, average);
                samples[0] = time;
                sampleCount = 2;
                return 1;
            },
            CaptureLight = (_, time, average, filter, dark, start, end) =>
            {
                controller.Commands.Add("light");
                lightSettings = (time, average, filter, start, end, dark[0]);
                return (1, new COLOR_PARA { fPh = 12.5f });
            },
        };
        ConnectTestManager(manager);
        LoadTestCalibration(manager, files);
        if (adaptive)
        {
            manager.AutodarkParam.fTimeStart = 1;
            Assert.Equal(1, await manager.PerformAdaptiveDarkCalibrationAsync());
            controller.Commands.Clear();
        }

        manager.GetDataConfig.IsSyncFrequencyEnabled = synchronized;
        manager.GetDataConfig.Syncfreq = 100;
        manager.GetDataConfig.SyncfreqFactor = 3;
        manager.GetDataConfig.FilterBW = 5;
        manager.GetDataConfig.SetWL1 = 380;
        manager.GetDataConfig.SetWL2 = 780;
        controller.OnBlock = () =>
        {
            manager.Average = 7;
            manager.GetDataConfig.Syncfreq = 200;
            manager.GetDataConfig.FilterBW = 9;
            manager.GetDataConfig.SetWL1 = 400;
            manager.GetDataConfig.SetWL2 = 760;
        };

        var profile = new SpectrumMeasurementProfile();
        var previousConfig = ConfigService.Instance;
        ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
        SpectrometerManager.MeasurementCapture result;
        try
        {
            result = await manager.CaptureMeasurementCoreAsync(new(manager), profile, CancellationToken.None);
        }
        finally
        {
            ConfigService.SetInstance(previousConfig);
        }

        Assert.True(result.ColorParam.HasValue, result.ErrorMessage);
        Assert.Equal(12.5f, result.ColorParam.Value.fPh);
        string[] expectedCalls = adaptive ? ["auto-time", "light"]
            : reverse ? ["b", "dark", "a", "auto-time", "light"]
            : ["a", "dark", "b", "auto-time", "light"];
        Assert.Equal(expectedCalls, controller.Commands);
        if (!adaptive)
            Assert.Equal((100f, 2), darkTiming);
        Assert.Equal(2, manager.Session.Dark.SampleCount);
        Assert.Equal((expectedTime, expectedAverage, 5, 380f, 780f, adaptive ? expectedTime : 100f), lightSettings);
        Assert.Equal((expectedTime, expectedAverage), result.Timing);
        Assert.Equal(4f, manager.IntTime);
        var requested = JObject.Parse(Assert.IsType<string>(profile.InputParametersJson));
        Assert.Equal(100f, requested.Value<float>("RequestedIntTime"));
        Assert.Equal(2, requested.Value<int>("Average"));
        var actual = JObject.Parse(Assert.IsType<string>(profile.StepDetailsJson));
        Assert.Equal(expectedTime, actual.Value<float>("ActualIntTime"));
        Assert.Equal(expectedAverage, actual.Value<int>("ActualAverage"));
    }

    [Theory]
    [InlineData(true, true, AutoDarkControlMode.Shutter, "a dark b auto-time light", 100f)]
    [InlineData(true, true, AutoDarkControlMode.FilterWheel, "auto-time dark light", 240f)]
    [InlineData(true, false, AutoDarkControlMode.Shutter, "a dark b light", 100f)]
    [InlineData(false, true, AutoDarkControlMode.Shutter, "auto-time light", 0f)]
    public async Task Measurement_MatchesLocalOrderAndUpdatesTimeOnlyAfterCapture(
        bool autoDark, bool autoTime, AutoDarkControlMode mode, string expectedOrder, float expectedDark)
    {
        using var files = CalibrationFiles.Create();
        using var storage = new AdaptiveDarkTestDirectory();
        using var shutter = new FakeShutterController();
        using var wheel = new FakeFilterWheelController(currentPosition: 2, setResults: [true, true]);
        var manager = new SpectrometerManager
        {
            AdaptiveDarkStore = storage.Store,
            ShutterController = shutter,
            FilterWheelController = wheel,
            WavelengthFile = files.WavelengthPath,
            MaguideFile = files.MagnitudePath,
            IntTime = 100,
            EnableAutoIntegration = autoTime,
            EnableAutodark = autoDark,
            ConfigureMeasurementSmoothing = (_, _, _) => 1,
            ReadAutoIntegrationTime = (_, _) =>
            {
                Assert.Equal(2, wheel.CurrentPosition);
                shutter.Commands.Add("auto-time");
                return (1, 240f);
            },
            CaptureRaw = (IntPtr _, float time, int _, float[] samples, out int count) =>
            {
                Assert.Equal(mode == AutoDarkControlMode.FilterWheel ? 4 : 2, wheel.CurrentPosition);
                shutter.Commands.Add("dark");
                samples[0] = time;
                count = 2;
                return 1;
            },
            CaptureLight = (_, time, _, _, dark, _, _) =>
            {
                Assert.Equal(2, wheel.CurrentPosition);
                Assert.Equal(autoTime ? 240f : 100f, time);
                Assert.Equal(expectedDark, dark[0]);
                shutter.Commands.Add("light");
                return (1, new COLOR_PARA());
            }
        };
        manager.AutodarkParam.ControlMode = mode;
        manager.AutodarkParam.FilterWheelDarkPosition = 4;
        ConnectTestManager(manager);
        LoadTestCalibration(manager, files);
        manager.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(manager.IntTime))
                Assert.Equal("light", shutter.Commands[^1]);
        };
        var previousConfig = ConfigService.Instance;
        ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
        try
        {
            var result = await manager.CaptureMeasurementCoreAsync(new(manager), new SpectrumMeasurementProfile(), CancellationToken.None);
            Assert.True(result.ColorParam.HasValue, result.ErrorMessage);
            Assert.Equal(expectedOrder, string.Join(" ", shutter.Commands));
            Assert.Equal(autoTime ? 240f : 100f, manager.IntTime);
        }
        finally
        {
            ConfigService.SetInstance(previousConfig);
        }
    }

    [Theory]
    [InlineData("block-ack")]
    [InlineData("dark")]
    [InlineData("light-ack")]
    [InlineData("switch-mode")]
    [InlineData("auto-time")]
    [InlineData("capture")]
    public async Task CombinedAutoFailurePreservesPreviousDarkAndStopsAtFailedStep(string failure)
    {
        using var files = CalibrationFiles.Create();
        using var storage = new AdaptiveDarkTestDirectory();
        using var controller = new FakeShutterController(blockConfirmed: failure != "block-ack", restoreConfirmed: failure != "light-ack");
        var manager = new SpectrometerManager
        {
            AdaptiveDarkStore = storage.Store,
            ShutterController = controller,
            WavelengthFile = files.WavelengthPath,
            MaguideFile = files.MagnitudePath,
            EnableAutoIntegration = true,
            EnableAutodark = true,
            ConfigureMeasurementSmoothing = (_, _, _) => 1,
            ReadAutoIntegrationTime = (_, _) =>
            {
                controller.Commands.Add("auto-time");
                return (failure == "auto-time" ? -1 : 1, 4f);
            },
            CaptureRaw = (IntPtr _, float _, int _, float[] values, out int count) =>
            {
                controller.Commands.Add("dark");
                values[0] = 123;
                count = 2;
                return failure == "dark" ? -1 : 1;
            },
            CaptureLight = (_, _, _, _, _, _, _) =>
            {
                controller.Commands.Add("light");
                return (-1, default);
            }
        };
        ConnectTestManager(manager);
        LoadTestCalibration(manager, files);
        var dark = manager.Session.Dark;
        if (failure == "switch-mode") controller.OnTransmit = () => manager.AutodarkParam.ControlMode = AutoDarkControlMode.FilterWheel;
        var result = await manager.CaptureMeasurementCoreAsync(new(manager), new SpectrumMeasurementProfile(), CancellationToken.None);
        Assert.False(result.ColorParam.HasValue);
        Assert.Equal(100f, manager.IntTime);
        Assert.Same(dark.Values, manager.Session.Dark.Values);
        Assert.Equal(0, manager.Session.Dark.Values[0]);
        Assert.Null(storage.Store.LoadMeasured(TestSerialNumber));
        string[] expected = failure switch
        {
            "block-ack" => ["a", "b"],
            "dark" or "light-ack" or "switch-mode" => ["a", "dark", "b"],
            "auto-time" => ["a", "dark", "b", "auto-time"],
            _ => ["a", "dark", "b", "auto-time", "light"]
        };
        Assert.Equal(expected, controller.Commands);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Measurement_UsesElectricalAndAutoIntegrationSettingsFromStart(bool eqe)
    {
        using var files = CalibrationFiles.Create();
        var previous = ConfigService.Instance;
        ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
        try
        {
            var config = MainWindowConfig.Instance;
            config.EqeEnabled = eqe;
            config.EqeVoltage = 5;
            config.EqeCurrentMA = 20;
            var integration = new IntTimeConfig { MaxPercent = 60, Max = 39100, IntLimitTime = 700, AutoIntTimeB = 3 };
            (double Threshold, int Max, int Limit, float Start, bool Legacy) actual = default;
            var manager = new SpectrometerManager
            {
                WavelengthFile = files.WavelengthPath,
                MaguideFile = files.MagnitudePath,
                EnableAutoIntegration = true,
                EnableAutodark = false,
                EnableAdaptiveAutoDark = false,
                ConfigureMeasurementSmoothing = (_, _, _) =>
                {
                    integration.MaxPercent = 80;
                    integration.IntLimitTime = 1100;
                    integration.AutoIntTimeB = 6;
                    integration.IsOldVersion = true;
                    return 1;
                },
                ReadAutoIntegrationTime = (_, input) =>
                {
                    actual = (input.MaxPercent, input.Max, input.IntLimitTime, input.AutoIntTimeB, input.IsOldVersion);
                    return (1, 50);
                },
                CaptureLight = (_, _, _, _, _, _, _) =>
                {
                    config.EqeEnabled = !eqe;
                    config.EqeVoltage = 9;
                    config.EqeCurrentMA = 40;
                    return (1, new COLOR_PARA { fPh = 35 });
                }
            };
            manager.MeasurementDataConfig.IntTimeConfig = integration;
            ConnectTestManager(manager);
            LoadTestCalibration(manager, files);
            var profile = new SpectrumMeasurementProfile();
            var result = await manager.CaptureMeasurementCoreAsync(new(manager, config.Electrical), profile, CancellationToken.None);
            Assert.True(result.ColorParam.HasValue, result.ErrorMessage);
            Assert.Equal(eqe ? 20f : (float?)null, result.EqeCurrent);
            Assert.Equal(eqe ? 5f : (float?)null, result.EqeVoltage);
            Assert.Equal((60d, 39100, 700, 3f, false), actual);
            Assert.Equal(40, config.EqeCurrentMA);
            var details = JObject.Parse(profile.StepDetailsJson!);
            Assert.Equal(eqe ? "Manual" : "None", details.Value<string>("EqeSource"));
            Assert.Equal(eqe, details.Value<bool>("EqeMeasurement"));
        }
        finally { ConfigService.SetInstance(previous); }
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("automatic")]
    [InlineData("range")]
    [InlineData("sp100")]
    public async Task Measurement_RejectsInvalidInputsBeforeLightAndPreservesPreviousDark(string failure)
    {
        using var files = CalibrationFiles.Create();
        using var storage = new AdaptiveDarkTestDirectory();
        using var shutter = new FakeShutterController();
        var manager = new SpectrometerManager
        {
            AdaptiveDarkStore = storage.Store,
            ShutterController = shutter,
            WavelengthFile = files.WavelengthPath,
            MaguideFile = files.MagnitudePath,
            EnableAutoIntegration = false,
            EnableAutodark = false,
            ConfigureMeasurementSmoothing = (_, _, _) => 1,
            CaptureRaw = (IntPtr _, float _, int _, float[] data, out int count) =>
            {
                data[0] = 17;
                count = 1;
                return 1;
            },
            CaptureLight = (_, _, _, _, _, _, _) => throw new InvalidOperationException("unexpected light")
        };
        ConnectTestManager(manager);
        LoadTestCalibration(manager, files);
        if (failure == "manual") Assert.Equal(1, await manager.PerformDarkCalibrationAsync());
        if (failure == "automatic") manager.EnableAutodark = true;
        if (failure == "range") manager.GetDataConfig.SetWL1 = 395.05f;
        if (failure == "sp100") manager.Session.Sp100ConfigurationCode = -13000;
        var previous = manager.Session.Dark;
        var result = await manager.CaptureMeasurementCoreAsync(new(manager), new(), CancellationToken.None);
        Assert.Null(result.ColorParam);
        Assert.Contains(failure switch { "range" => "0.1 nm", "sp100" => "SP100", _ => "波长标定点数" }, result.ErrorMessage);
        Assert.Same(previous, manager.Session.Dark);
    }

    [Fact]
    public async Task AmplitudeCalibration_PreviewCannotReplaceMeasurementDark()
    {
        using var files = CalibrationFiles.Create();
        using var storage = new AdaptiveDarkTestDirectory();
        int seed = 7;
        float actual = 0;
        var manager = new SpectrometerManager
        {
            AdaptiveDarkStore = storage.Store,
            WavelengthFile = files.WavelengthPath,
            MaguideFile = files.MagnitudePath,
            EnableAutodark = false,
            EnableAutoIntegration = false,
            EnableAdaptiveAutoDark = false,
            ConfigureMeasurementSmoothing = (_, _, _) => 1,
            CaptureRaw = (IntPtr _, float _, int _, float[] destination, out int sampleCount) =>
            {
                sampleCount = 2;
                destination[0] = seed;
                return 1;
            },
            CaptureLight = (_, _, _, _, dark, _, _) =>
            {
                actual = dark[0];
                return (1, new COLOR_PARA { fPh = 35 });
            }
        };
        ConnectTestManager(manager);
        LoadTestCalibration(manager, files);
        Assert.Equal(1, await manager.PerformDarkCalibrationAsync());
        seed = 93;
        manager.IntTime = 12;
        var preview = new AmplitudeCalibration(manager, manager.Session);
        Assert.Equal(1, await preview.CaptureAsync(dark: true));
        manager.IntTime = 100;
        var profile = new SpectrumMeasurementProfile();
        var result = await manager.CaptureMeasurementCoreAsync(new(manager), profile, CancellationToken.None);
        Assert.True(result.ColorParam.HasValue, result.ErrorMessage);
        Assert.Equal(7, actual);
        Assert.Equal(7f, storage.Store.LoadMeasured(TestSerialNumber)!.Samples.Span[0]);
    }

    [Fact]
    public async Task AmplitudeCalibration_PublishesIndependentSampleCountsAndRejectsMismatchedDarkData()
    {
        using var files = CalibrationFiles.Create();
        int captureNumber = 0;
        var manager = new SpectrometerManager
        {
            WavelengthFile = files.WavelengthPath,
            CaptureRaw = (IntPtr _, float _, int _, float[] destination, out int sampleCount) =>
            {
                sampleCount = ++captureNumber == 1 ? 1 : 2;
                for (int i = 0; i < sampleCount; i++)
                    destination[i] = sampleCount;
                return 1;
            },
        };
        ConnectTestManager(manager);
        string outputPath = files.MagnitudePath + ".unwritten";

        var preview = new AmplitudeCalibration(manager, manager.Session);
        Assert.Equal(1, await preview.CaptureAsync(dark: true));
        Assert.Equal(1, await preview.CaptureAsync(dark: false));
        Assert.Equal(1, preview.Dark.SampleCount);
        Assert.Equal(0, manager.Session.Dark.SampleCount);
        Assert.Equal(2, preview.Light.SampleCount);

        var result = await preview.GenerateAsync(outputPath);

        Assert.Equal((1, SpectrometerManager.CalibrationUnavailable), result);
        Assert.Contains("暗数据有效点数 1 与亮数据有效点数 2 不一致",
            manager.GetOperationErrorMessage(result.GenerateResult));
        Assert.False(File.Exists(outputPath));
    }

    [Fact]
    public async Task AutoIntegrationPreview_ReturnsSynchronizedTimeAndKeepsTheRawInput()
    {
        var manager = new SpectrometerManager
        {
            IntTime = 100,
            Average = 2,
            ReadAutoIntegrationTime = (_, _) => (1, 4f),
        };
        ConnectTestManager(manager);
        manager.GetDataConfig.IsSyncFrequencyEnabled = true;
        manager.GetDataConfig.Syncfreq = 100;
        manager.GetDataConfig.SyncfreqFactor = 3;

        var result = await manager.TryGetAutoIntegrationTimeAsync();

        Assert.True(result.Entered);
        Assert.Equal(10f / 3f, result.IntegrationTime);
        Assert.Equal(4f, manager.IntTime);
        Assert.Equal(2, manager.Average);
    }

    private static SpectrometerManager ConnectedAdaptiveDarkManager(FakeShutterController controller, SpectrumAdaptiveDarkStore store, SpectrometerManager.CaptureRawSamples capture)
    {
        var manager = new SpectrometerManager { ShutterController = controller, AdaptiveDarkStore = store, CaptureRaw = capture };
        ConnectTestManager(manager);
        return manager;
    }

    private static void ConnectTestManager(SpectrometerManager manager, string serialNumber = TestSerialNumber, bool restoreDark = false)
    {
        typeof(SpectrometerManager).GetProperty(nameof(SpectrometerManager.Handle))!.SetValue(manager, new IntPtr(123));
        typeof(SpectrometerManager).GetProperty(nameof(SpectrometerManager.SerialNumber))!.SetValue(manager, serialNumber);
        if (restoreDark)
            typeof(SpectrometerManager).GetMethod("RestoreDarkForSerialNumber", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(manager, null);
        typeof(SpectrometerManager).GetProperty(nameof(SpectrometerManager.IsConnected))!.SetValue(manager, true);
    }

    private static void LoadTestCalibration(SpectrometerManager manager, CalibrationFiles files)
    {
        Assert.Equal(files.WavelengthPath, manager.WavelengthFile);
        Assert.Equal(files.MagnitudePath, manager.MaguideFile);
        manager.Calibration.LoadFiles = (_, _) => SpectrumCalibrationApplyResult.Success;
        manager.Calibration.LoadOnConnect();
        Assert.True(manager.IsCalibrationReady, manager.CalibrationStatus);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShutterAutoDark_UsesConfiguredDirection(bool reverse)
    {
        using var controller = new FakeShutterController();
        controller.Config.ReverseShutter = reverse;
        var manager = new SpectrometerManager { ShutterController = controller };
        string block = reverse ? "b" : "a", light = reverse ? "a" : "b";

        (int result, string error) = await manager.ExecuteDarkOperationWithShutterCoreAsync(true, CancellationToken.None, () =>
        {
            Assert.Equal(new[] { block }, controller.Commands);
            controller.Commands.Add("dark");
            return 1;
        });

        Assert.Equal(1, result);
        Assert.Empty(error);
        Assert.Equal(new[] { block, "dark", light }, controller.Commands);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShutterAutoDark_BlockFailureSkipsDarkAndAttemptsLightRecovery(bool restoreConfirmed)
    {
        using var controller = new FakeShutterController(blockConfirmed: false, restoreConfirmed: restoreConfirmed);
        var manager = new SpectrometerManager { ShutterController = controller };
        bool captured = false;

        (int result, string error) = await manager.ExecuteDarkOperationWithShutterCoreAsync(true, CancellationToken.None, () =>
        {
            captured = true;
            return 1;
        });

        Assert.Equal(SpectrometerManager.ShutterOperationFailed, result);
        Assert.Contains("未能确认遮光", error);
        if (!restoreConfirmed) Assert.Contains("恢复通光也失败", error);
        Assert.False(captured);
        Assert.Equal(new[] { "a", "b" }, controller.Commands);
    }

    [Fact]
    public async Task ShutterAutoDark_LightRecoveryFailureRejectsSuccess()
    {
        using var controller = new FakeShutterController(restoreConfirmed: false);
        var manager = new SpectrometerManager { ShutterController = controller };

        (int result, string error) = await manager.ExecuteDarkOperationWithShutterCoreAsync(true, CancellationToken.None, () =>
        {
            controller.Commands.Add("dark");
            return 1;
        });

        Assert.Equal(SpectrometerManager.ShutterOperationFailed, result);
        Assert.Contains("未能恢复通光", error);
        Assert.Equal(new[] { "a", "dark", "b" }, controller.Commands);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutterAutoDark_NativeExceptionOrCancellationStillRestoresLight(bool cancelled)
    {
        using var controller = new FakeShutterController();
        var manager = new SpectrometerManager { ShutterController = controller };
        Func<Task> run = () => manager.ExecuteDarkOperationWithShutterCoreAsync(true, new CancellationToken(cancelled), () =>
        {
            controller.Commands.Add("dark");
            throw new InvalidOperationException("native failed");
        });

        if (cancelled) await Assert.ThrowsAnyAsync<OperationCanceledException>(run);
        else await Assert.ThrowsAsync<InvalidOperationException>(run);
        Assert.Equal(cancelled ? new[] { "a", "b" } : new[] { "a", "dark", "b" }, controller.Commands);
    }

    [Fact]
    public async Task FilterWheelAutoDark_SwitchesToConfiguredDarkPositionAndRestoresMeasurementPosition()
    {
        var controller = new FakeFilterWheelController(currentPosition: 2, setResults: [true, true]);
        var manager = new SpectrometerManager { FilterWheelController = controller };
        manager.AutodarkParam.ControlMode = AutoDarkControlMode.FilterWheel;
        manager.AutodarkParam.FilterWheelDarkPosition = 4;
        bool capturedInDarkPosition = false;

        (int result, string error) = await manager.ExecuteDarkOperationWithFilterWheelCoreAsync(
            requireAutomaticControl: true,
            CancellationToken.None,
            () =>
            {
                capturedInDarkPosition = controller.CurrentPosition == 4;
                return 1;
            });

        Assert.Equal(1, result);
        Assert.Equal(string.Empty, error);
        Assert.True(capturedInDarkPosition);
        Assert.Equal(new[] { 4, 2 }, controller.SetPositions);
        Assert.Equal(2, controller.CurrentPosition);
    }

    [Fact]
    public async Task FilterWheelAutoDark_RestoreFailureRejectsMeasurementSuccess()
    {
        var controller = new FakeFilterWheelController(currentPosition: 1, setResults: [true, false]);
        var manager = new SpectrometerManager { FilterWheelController = controller };
        manager.AutodarkParam.FilterWheelDarkPosition = 3;

        (int result, string error) = await manager.ExecuteDarkOperationWithFilterWheelCoreAsync(
            requireAutomaticControl: true,
            CancellationToken.None,
            () => 1);

        Assert.Equal(SpectrometerManager.FilterWheelOperationFailed, result);
        Assert.Contains("恢复测量孔位 1", error);
        Assert.Equal(new[] { 3, 1 }, controller.SetPositions);
    }

    [Fact]
    public async Task FilterWheelAutoDark_AutomaticMeasurementCannotStartAtDarkPosition()
    {
        var controller = new FakeFilterWheelController(currentPosition: 4, setResults: []);
        var manager = new SpectrometerManager { FilterWheelController = controller };
        manager.AutodarkParam.FilterWheelDarkPosition = 4;
        bool captured = false;

        (int result, string error) = await manager.ExecuteDarkOperationWithFilterWheelCoreAsync(
            requireAutomaticControl: true,
            CancellationToken.None,
            () =>
            {
                captured = true;
                return 1;
            });

        Assert.Equal(SpectrometerManager.FilterWheelOperationFailed, result);
        Assert.Contains("无法确定校零后要恢复的测量孔位", error);
        Assert.False(captured);
        Assert.Empty(controller.SetPositions);
    }

    private static string ComputeSha256(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void WriteWavelengthFile(
        string path,
        IReadOnlyList<double> wavelengths,
        FileMode mode = FileMode.CreateNew)
    {
        using var stream = new FileStream(path, mode, FileAccess.Write);
        using var writer = new BinaryWriter(stream);
        writer.Write(checked((ulong)(sizeof(ulong) + wavelengths.Count * sizeof(double))));
        foreach (double wavelength in wavelengths)
            writer.Write(wavelength);
    }

    private static void WriteMagnitudeFile(
        string path,
        IReadOnlyList<double> wavelengths,
        IReadOnlyList<double> coefficients)
    {
        Assert.Equal(wavelengths.Count, coefficients.Count);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        using var writer = new BinaryWriter(stream);
        writer.Write(checked((ulong)(24 + wavelengths.Count * 2 * sizeof(double))));
        writer.Write(4f);
        writer.Write(683);
        writer.Write(checked((ulong)wavelengths.Count));
        foreach (double wavelength in wavelengths)
            writer.Write(wavelength);
        foreach (double coefficient in coefficients)
            writer.Write(coefficient);
    }

    private sealed class CalibrationFiles : IDisposable
    {
        public string WavelengthPath { get; }
        public string MagnitudePath { get; }

        private CalibrationFiles(string wavelengthPath, string magnitudePath)
        {
            WavelengthPath = wavelengthPath;
            MagnitudePath = magnitudePath;
        }

        public static CalibrationFiles Create()
        {
            string prefix = Path.Combine(Path.GetTempPath(), $"spectrum-calibration-{Guid.NewGuid():N}");
            string wavelengthPath = $"{prefix}-wave.dat";
            string magnitudePath = $"{prefix}-magnitude.dat";
            WriteWavelengthFile(wavelengthPath, [380d, 780d]);
            WriteMagnitudeFile(magnitudePath, [380d, 780d], [1d, 1d]);
            return new CalibrationFiles(wavelengthPath, magnitudePath);
        }

        public void Dispose()
        {
            if (File.Exists(WavelengthPath))
                File.Delete(WavelengthPath);
            if (File.Exists(MagnitudePath))
                File.Delete(MagnitudePath);
        }
    }

    private sealed class AdaptiveDarkTestDirectory : IDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), $"spectrum-adaptive-dark-{Guid.NewGuid():N}");
        public string TablePath => Path.Combine(DirectoryPath, TestSerialNumber + ".dat");
        public SpectrumAdaptiveDarkStore Store => new(DirectoryPath);

        public void Dispose()
        {
            if (!Directory.Exists(DirectoryPath))
                return;
            foreach (string file in Directory.EnumerateFiles(DirectoryPath))
                File.Delete(file);
            Directory.Delete(DirectoryPath);
        }
    }

    private sealed class FakeShutterController : ShutterController
    {
        private readonly bool blockConfirmed;
        public List<string> Commands { get; } = [];
        public Action? OnBlock { get; set; }
        public Action? OnTransmit { get; set; }
        public bool RestoreConfirmed { get; set; }
        public override global::Spectrum.Configs.ShutterConfig Config { get; } = new();

        public FakeShutterController(bool blockConfirmed = true, bool restoreConfirmed = true)
        {
            IsConnected = true;
            this.blockConfirmed = blockConfirmed;
            RestoreConfirmed = restoreConfirmed;
        }

        protected override Task<bool> SendCommand(string cmd, string expectedResponse)
        {
            Commands.Add(cmd);
            bool block = cmd == (Config.ReverseShutter ? "b" : "a");
            if (block) OnBlock?.Invoke();
            else OnTransmit?.Invoke();
            return Task.FromResult(block ? blockConfirmed : RestoreConfirmed);
        }
    }

    private sealed class FakeFilterWheelController : FilterWheelController
    {
        private readonly Queue<bool> setResults;

        public FakeFilterWheelController(int currentPosition, IEnumerable<bool> setResults)
        {
            CurrentPosition = currentPosition;
            IsConnected = true;
            this.setResults = new Queue<bool>(setResults);
        }

        public bool ThrowOnFailure { get; init; }
        public List<int> SetPositions { get; } = [];

        public override Task<int> QueryPositionAsync() => Task.FromResult(CurrentPosition);

        public override Task<bool> SetPositionAsync(int position)
        {
            SetPositions.Add(position);
            bool success = setResults.Count == 0 || setResults.Dequeue();
            if (!success && ThrowOnFailure) throw new IOException("restore failed");
            if (success)
                CurrentPosition = position;
            return Task.FromResult(success);
        }
    }
}
