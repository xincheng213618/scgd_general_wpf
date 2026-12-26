using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras.Configs;
using cvColorVision;
using System.IO;
using ColorVision.Engine;

namespace ColorVision.UI.Tests;

public class LocalCameraMotorTests
{
    internal static ConfigCamera Configuration(string port = "COM791") => new()
    {
        MotorConfig = new MotorConfig { IsUseMotor = true, IsCameraLinkage = true, SzComName = port, MaxPosition = 1000 }
    };

    [Fact]
    public void AutoFocusUsesOneVidMappingWhenTheCalibrationFileIsReplaced()
    {
        string path = Path.GetTempFileName();
        var config = Configuration();
        config.MotorConfig.VID.IsUseVID = true;
        config.MotorConfig.VID.MappingFileName = path;
        try
        {
            File.WriteAllText(path, """{"a":0,"b":0,"c":1,"d":10}""");
            using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config,
                motorNative: new FakeMotor(), vidHistory: new AutoFocusVidHistory(path + ".db"));
            session.Open("camera", TakeImageMode.Measure_Normal, 16);

            var updates = new List<(int Position, double? Vid)>();
            var result = session.AutoFocus(Settings(), 10, 1, progress: (position, vid, _) =>
            {
                if (updates.Count == 0)
                    File.WriteAllText(path, """{"a":0,"b":0,"c":1,"d":1000}""");
                updates.Add((position, vid));
            });

            Assert.True(updates.Count > 1);
            Assert.All(updates, update => Assert.Equal(update.Position + 10, update.Vid));
            Assert.Equal(result.Position + 10, result.VidPosition);
            var nextRun = session.AutoFocus(Settings(), 10, 1);
            Assert.Equal(nextRun.Position + 1000, nextRun.VidPosition);
        }
        finally { File.Delete(path); File.Delete(path + ".db"); }
    }

    [Fact]
    public void CalibrationFocusReadsRawMotorPositionWithoutTheConfiguredVidMap()
    {
        var config = Configuration();
        config.MotorConfig.VID.IsUseVID = true;
        config.MotorConfig.VID.MappingFileName = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dat");
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: new FakeMotor());
        session.Open("camera", TakeImageMode.Measure_Normal, 16);

        Assert.Throws<InvalidOperationException>(() => session.AutoFocus(Settings(), 10, 1));
        var result = session.AutoFocus(Settings(), 10, 1, includeVid: false);

        Assert.Null(result.VidPosition);
        Assert.Equal(result.Position, session.UseMotor(motor => motor.ReadPosition()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinuousVidJogStopsOnReleaseOrClosePreview(bool closePreview)
    {
        var config = Configuration("COM793");
        config.MotorConfig.eFOCUSCOMMUN = FOCUS_COMMUN.VID_SERIAL;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new CancellationTokenSource();
        var speeds = new List<int?>();
        var motor = new FakeMotor
        {
            JogResponse = (settings, towardMaximum, speed, stop, reportSpeed) =>
            {
                Assert.True(towardMaximum);
                Assert.Equal(1000, settings.Maximum);
                Assert.Equal(10000, speed);
                reportSpeed(6234);
                started.SetResult();
                Assert.True(stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)));
                reportSpeed(0);
                return cvErrorDefine.CV_ERR_SUCCESS;
            },
            Position = 300
        };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: motor);
        session.Open("camera", TakeImageMode.Live, 8);
        Action owner = () => { };
        session.RegisterPreview(_ => cvErrorDefine.CV_ERR_SUCCESS, owner);

        var move = Task.Run(() => session.JogVidMotor(owner, towardMaximum: true, 10000, release.Token, speeds.Add));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(session.TryReadVidJogSpeed(owner));
            if (closePreview) await Task.Run(() => session.StopPreview(owner, closeCamera: false)).WaitAsync(TimeSpan.FromSeconds(5));
            else release.Cancel();

            Assert.Equal(300, (await move.WaitAsync(TimeSpan.FromSeconds(5)))?.Position);
            Assert.Equal(!closePreview, session.HasRegisteredPreview);
            Assert.Equal(0, motor.Moves);
            Assert.Equal(new int?[] { 6234, 0 }, speeds);
            if (!closePreview)
            {
                motor.VidActualVelocity = -847;
                Assert.Equal(-847, session.TryReadVidJogSpeed(owner));
                Assert.Null(session.TryReadVidJogSpeed(() => { }));
            }
        }
        finally { release.Cancel(); }
    }

    [Fact]
    public void UnconfirmedVidStopRequiresVerifiedRecoveryOnReconnect()
    {
        var config = Configuration("COM797");
        config.MotorConfig.eFOCUSCOMMUN = FOCUS_COMMUN.VID_SERIAL;
        var reconnectRequests = new List<bool>();
        bool canRecover = false;
        var motor = new FakeMotor
        {
            JogResponse = (_, _, _, _, _) => cvErrorDefine.CV_ERR_MOTOR_STOP_UNCONFIRMED,
            PrepareVidResponse = requireHalt =>
            {
                reconnectRequests.Add(requireHalt);
                return requireHalt && !canRecover ? cvErrorDefine.CV_ERR_MOTOR_STOP_UNCONFIRMED : cvErrorDefine.CV_ERR_SUCCESS;
            }
        };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: motor);
        session.Open("camera", TakeImageMode.Live, 8);
        Action owner = () => { };
        session.RegisterPreview(_ => cvErrorDefine.CV_ERR_SUCCESS, owner);

        Assert.Throws<InvalidOperationException>(() => session.JogVidMotor(owner, towardMaximum: false, 10000, CancellationToken.None, _ => { }));
        Assert.Throws<InvalidOperationException>(() => session.UseMotor(m => m.Move(10, absolute: false), allowLive: true));
        Assert.Null(session.MotorPowerEnabled);
        Assert.Equal(0, motor.Moves);
        session.Close(unregisterCallback: true);
        Assert.Throws<InvalidOperationException>(() => session.Open("camera", TakeImageMode.Live, 8));
        Assert.Equal(new[] { false, true }, reconnectRequests);
        Assert.Null(session.MotorPowerEnabled);
        Assert.Equal(0, motor.Moves);

        canRecover = true;
        session.Open("camera", TakeImageMode.Live, 8);
        Assert.True(session.MotorPowerEnabled);
        Assert.Equal(new[] { false, true, true }, reconnectRequests);
        session.Close(unregisterCallback: true);
        session.Open("camera", TakeImageMode.Live, 8);
        Assert.Equal(new[] { false, true, true, false }, reconnectRequests);
    }

    [Fact]
    public void SignedVidTravelPreservesReadbackAndDoesNotChangeOtherControllers()
    {
        var config = Configuration();
        config.MotorConfig.MinPosition = -10;
        config.MotorConfig.MaxPosition = 780000;
        var native = new FakeMotor { Position = -8 };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: native);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        Assert.Equal((-10, 780000), (native.Settings!.Minimum, native.Settings.Maximum));
        Assert.Equal(-8, config.MotorConfig.Readout.Position);
        Assert.Equal(LocalMotorState.Connected, session.MotorStatus.State);
        Assert.Equal((0, 0), (native.Moves, native.Homes));
        session.Close(true);
        config.MotorConfig.eFOCUSCOMMUN = FOCUS_COMMUN.SV6100;
        Assert.Throws<ArgumentException>(() => LocalMotorSettings.FromConfig(config.MotorConfig).Validate());
        config.MotorConfig.MinPosition = 0;
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        Assert.Equal(LocalMotorState.Outside, session.MotorStatus.State);
    }

    [Fact]
    public void HomingTimeoutReportsConfiguredWindowAndGenericFailureStaysDistinct()
    {
        var config = Configuration();
        config.MotorConfig.HomeTimeout = 7000;
        var native = new FakeMotor { HomeResult = cvErrorDefine.CV_ERR_MOTOR_GOHOME_TIMEOUT };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: native);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);

        var timeout = Assert.Throws<TimeoutException>(() => session.UseMotor(motor => motor.Home()));
        Assert.Equal(string.Format(EngineLocalization.Get("LocalMotor_HomingTimedOut"), 7000, native.HomeResult), timeout.Message);

        native.HomeResult = cvErrorDefine.CV_ERR_MOTOR_GOHOME;
        var failure = Assert.Throws<InvalidOperationException>(() => session.UseMotor(motor => motor.Home()));
        Assert.Equal(string.Format(EngineLocalization.Get("LocalMotor_HomingFailed"), native.HomeResult), failure.Message);
    }

    [Theory]
    [InlineData(0x39C0)]
    [InlineData(0)]
    [InlineData(-1)]
    public void HomingDriveFaultReportsStatusAndAnyAvailableCode(int driveErrorCode)
    {
        var native = new FakeMotor
        {
            HomeResult = cvErrorDefine.CV_ERR_MOTOR_GOHOME_DRIVE_FAULT,
            HomeStatusWord = 0x2228,
            HomeDriveErrorCode = driveErrorCode
        };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true),
            Configuration(), motorNative: native);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);

        native.PositionResponse = () => throw new InvalidOperationException("Position read after failed homing.");
        var failure = Assert.Throws<InvalidOperationException>(() => session.UseMotor(motor => motor.Home()));
        Assert.Contains("0x2228", failure.Message);
        if (driveErrorCode >= 0)
            Assert.Contains($"0x{driveErrorCode:X4}", failure.Message);
        else
            Assert.Equal(string.Format(EngineLocalization.Get("LocalMotor_HomingDriveFaultCodeUnavailable"), 0x2228), failure.Message);
    }

    [Fact]
    public void FailedMotorCloseRetainsCameraAndPortUntilRetrySucceeds()
    {
        var camera = new LocalCameraSessionTests.FakeNative();
        var native = new FakeMotor { CloseResult = -10063 };
        var backend = new CameraBackendState(true);
        using var owner = new LocalCameraSession(camera, backend, Configuration(), motorNative: native);
        using var other = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), Configuration(), motorNative: new FakeMotor());
        owner.Open("camera", TakeImageMode.Measure_Normal, 16);
        Assert.Throws<InvalidOperationException>(() => owner.Close(true));
        Assert.True(owner.IsOpen);
        Assert.Equal(0, camera.Closes);
        camera.OpenResult = -10009;
        Assert.Equal(-10009, owner.SwitchMode(TakeImageMode.Live, 8));
        Assert.False(owner.IsOpen);
        Assert.True(backend.LocalOwned);
        Assert.Throws<InvalidOperationException>(() => other.Open("other", TakeImageMode.Measure_Normal, 16));
        native.CloseResult = 1;
        owner.Close(true);
        Assert.Equal(1, other.Open("other", TakeImageMode.Measure_Normal, 16));
    }

    internal static LocalAutoFocusSettings Settings(FindFuncModel method = FindFuncModel.FindMaxDiff) =>
        new(EvaFunc.Tenengrad, method, 0, 1000, 100, 100, 0.5, 1, 0, 10000);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutofocusRestoresTheConfiguredScopeAfterAnInterruptedSearch(bool cancel)
    {
        var config = Configuration();
        config.MotorConfig.MaxPosition = 7800;
        using var stop = new CancellationTokenSource();
        var motor = new FakeMotor
        {
            Position = 42480,
            MoveResult = cancel ? cvErrorDefine.CV_ERR_SUCCESS : cvErrorDefine.CV_ERR_UNKNOWN,
            OnSample = cancel ? stop.Cancel : null
        };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: motor);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        var focus = Settings() with { Minimum = 42000, Maximum = 43000 };

        Exception? error = Record.Exception(() => session.AutoFocus(focus, 10, 1, stop.Token));

        if (cancel) Assert.IsAssignableFrom<OperationCanceledException>(error);
        else Assert.IsAssignableFrom<InvalidOperationException>(error);
        Assert.Equal(1, motor.Moves);
        Assert.Equal([(42000, 43000), (0, 7800)], motor.ScopeChanges);
    }

    private static readonly CameraSensorRoi FullFocusTestRegion = new(0, 0, 9568, 6380);
    private static readonly CameraSensorRoi SmallFocusTestRegion = new(3744, 2164, 2048, 2048);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HardwareRoiFocusRestoresAcquisitionOnCompletionOrCancellation(bool cancel)
    {
        var camera = new LocalCameraSessionTests.FakeNative { SensorRoi = FullFocusTestRegion };
        using var cancellation = new CancellationTokenSource();
        var motor = new FakeMotor { OnSample = () =>
        {
            Assert.Equal(SmallFocusTestRegion, camera.SensorRoi);
            if (cancel) cancellation.Cancel();
        } };
        using var session = OpenHardwareRoiTestSession(camera, motor);
        var focus = Settings() with { UseHardwareFocusRoiTest = true };

        if (cancel) Assert.ThrowsAny<OperationCanceledException>(() => session.AutoFocus(focus, 10, 1, cancellation.Token));
        else Assert.Equal(463, session.AutoFocus(focus, 10, 1, cancellation.Token).Position);

        Assert.Equal(new[] { SmallFocusTestRegion, FullFocusTestRegion }, camera.RoiWrites);
        Assert.Equal(FullFocusTestRegion, session.UseOpened(camera.ReadCameraRoi));
        Assert.Equal(0, motor.Homes);
    }

    private static LocalCameraSession OpenHardwareRoiTestSession(LocalCameraSessionTests.FakeNative camera, FakeMotor motor)
    {
        var config = Configuration();
        config.CameraModel = CameraModel.HK_USB;
        config.CameraMode = CameraMode.BV_MODE;
        var session = new LocalCameraSession(camera, new CameraBackendState(true), config, getUseHikMvs: () => true, motorNative: motor);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        return session;
    }

    [Theory]
    [InlineData(FOCUS_COMMUN.VID_SERIAL)]
    [InlineData(FOCUS_COMMUN.CANON_SERIAL)]
    public void OnlyVidAutofocusUsesDriveArrivalForCapture(FOCUS_COMMUN controller)
    {
        var config = Configuration();
        config.MotorConfig.eFOCUSCOMMUN = controller;
        var native = new FakeMotor();
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: native);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);

        var result = session.AutoFocus(Settings(), 10, 1);
        Assert.Equal(463, result.Position);
        int scanMoves = native.Moves;
        Assert.True(scanMoves > 0);
        session.UseMotor(motor => motor.Move(100, true));
        Assert.Equal(scanMoves + 1, native.Moves);
        Assert.Equal(controller == FOCUS_COMMUN.VID_SERIAL ? scanMoves : 0, native.VidFocusMoves);
        Assert.Equal(controller == FOCUS_COMMUN.VID_SERIAL ? (1, 1) : (0, 0), (native.ScanStarts, native.ScanEnds));
    }

    [Theory]
    [InlineData(FOCUS_COMMUN.VID_SERIAL, 0, 2, false)]
    [InlineData(FOCUS_COMMUN.VID_SERIAL, -10063, 1, false)]
    [InlineData(FOCUS_COMMUN.CANON_SERIAL, 0, 1, false)]
    [InlineData(FOCUS_COMMUN.VID_SERIAL, 0, 1, true)]
    public void AutofocusStopsWhenTheMoveCannotRecover(FOCUS_COMMUN controller, int code, int expectedMoves, bool cancel)
    {
        using var stop = new CancellationTokenSource();
        int samples = 0;
        var native = new FakeMotor
        {
            MoveResponse = _ =>
            {
                if (cancel) stop.Cancel();
                return code;
            },
            OnSample = () => samples++
        };
        var config = Configuration();
        config.MotorConfig.eFOCUSCOMMUN = controller;
        using var motor = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: native);
        motor.Open("camera", TakeImageMode.Measure_Normal, 16);

        var error = Record.Exception(() => motor.AutoFocus(Settings(), 10, 1, stop.Token));

        if (cancel) Assert.IsAssignableFrom<OperationCanceledException>(error);
        else Assert.Contains($"({code})", Assert.IsType<InvalidOperationException>(error).Message);
        if (!cancel && code == 0 && controller == FOCUS_COMMUN.VID_SERIAL)
        {
            Assert.Equal(LocalMotorState.Unconfirmed, motor.MotorStatus.State);
            Assert.Null(config.MotorConfig.Readout.Position);
        }
        Assert.Equal(expectedMoves, native.Moves);
        Assert.Equal(0, samples);
        Assert.Equal(controller == FOCUS_COMMUN.VID_SERIAL ? (1, 1) : (0, 0), (native.ScanStarts, native.ScanEnds));
    }

    [Fact]
    public void VidUsesTheSamePiecewiseMappingAsTheService()
    {
        string path = Path.GetTempFileName();
        var config = Configuration();
        config.MotorConfig.VID.IsUseVID = true;
        config.MotorConfig.VID.MappingFileName = path;
        File.WriteAllText(path, "{\"VidNewVision\":{\"positionValue\":500,\"shortSighted\":{\"a\":0,\"b\":0,\"c\":2,\"d\":1},\"longSighted\":{\"a\":0,\"b\":0,\"c\":4,\"d\":2}}}");
        try
        {
            using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: new FakeMotor());
            session.Open("camera", TakeImageMode.Measure_Normal, 16);
            Assert.Equal(251, session.UseMotor(m => m.ConvertVid(500)));
            Assert.Equal(152, session.UseMotor(m => m.ConvertVid(600)));
            File.WriteAllText(path, "{\"a\":0,\"b\":0,\"c\":0,\"d\":0}");
            Assert.Throws<InvalidOperationException>(() => session.UseMotor(m => m.ConvertVid(500)));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DuplicateVidChangesOnlyTheFinalReportedPointAfterReadback()
    {
        string path = Path.GetTempFileName();
        var config = Configuration();
        config.MotorConfig.VID.IsUseVID = true;
        config.MotorConfig.VID.MappingFileName = path;
        var moves = new List<int>();
        var native = new FakeMotor { MoveResponse = position => { moves.Add(position); return 1; } };
        native.PositionResponse = () => (native.Position + 7, 1);
        try
        {
            File.WriteAllText(path, """{"a":0,"b":0,"c":1,"d":10}""");
            using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config,
                motorNative: native, vidHistory: new AutoFocusVidHistory(path + ".db"));
            session.Open("history-camera", TakeImageMode.Measure_Normal, 16);
            var original = session.AutoFocus(Settings(), 10, 1);
            var originalMoves = moves.ToArray();
            moves.Clear();
            int reads = native.PositionReads;
            var updates = new List<(int Position, double? Vid, double? Score)>();
            var options = Settings() with { UseUniqueAutoFocusPosition = true };
            var adjusted = session.AutoFocus(options, 10, 1, progress: (p, v, s) =>
            {
                if (updates.Count == 0) File.WriteAllText(path, """{"a":0,"b":0,"c":1,"d":1000}""");
                updates.Add((p, v, s));
            });
            Assert.Equal(originalMoves, moves);
            Assert.Equal(2, native.PositionReads - reads);
            Assert.Equal(original.Samples, adjusted.Samples);
            Assert.Equal(original.Score, adjusted.Score);
            Assert.Equal(original.Verification, adjusted.Verification);
            Assert.Equal(original.Position, native.Position);
            Assert.Equal(original.Position + 7, adjusted.ActualPosition);
            Assert.Equal(original.MotorPosition + 1, adjusted.ResultPosition);
            Assert.Equal(adjusted.ResultPosition + 10, adjusted.VidPosition);
            Assert.Equal((adjusted.ResultPosition, adjusted.VidPosition, (double?)null), updates[^1]);
            Assert.Equal(original.Samples, updates.Count(update => update.Score.HasValue));
            var micro = session.AutoFocus(options with { FineOnly = true }, 10, 1);
            Assert.Null(micro.VidPointOverride);
            Assert.Equal(micro.MotorPosition + 1000, micro.VidPosition);
            var calibration = session.AutoFocus(options, 10, 1, includeVid: false);
            Assert.Null(calibration.VidPosition);
            Assert.Null(calibration.VidPointOverride);
            Assert.Equal(original.MotorPosition - 1, session.AutoFocus(options, 10, 1).ResultPosition);
        }
        finally { File.Delete(path); File.Delete(path + ".db"); }
    }

    [Theory]
    [InlineData(false, true, 1)]
    [InlineData(true, true, 1)]
    [InlineData(false, true, 0)]
    [InlineData(false, false, 0)]
    public void AutoFocusVidUsesTheConfiguredPositionSource(bool fineOnly, bool useReadback, int readbackCode)
    {
        string path = Path.GetTempFileName();
        var config = Configuration();
        config.MotorConfig.VID.IsUseVID = true;
        config.MotorConfig.VID.MappingFileName = path;
        try
        {
            File.WriteAllText(path, """{"a":0,"b":0,"c":1,"d":10}""");
            var operations = new List<string>();
            var native = new FakeMotor { Position = 425 };
            native.MoveResponse = position => { operations.Add($"move:{position}"); return 1; };
            native.OnSample = () => operations.Add("sample");
            native.PositionResponse = () =>
            {
                bool initial = operations.Count == 0;
                operations.Add("read");
                return initial ? (native.Position, 1) : (native.Position + 7, readbackCode);
            };
            using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config,
                motorNative: native, vidHistory: new AutoFocusVidHistory(path + ".db"));
            session.Open("camera", TakeImageMode.Measure_Normal, 16);
            Assert.Equal("read", Assert.Single(operations));
            Assert.Equal(425, config.MotorConfig.Readout.Position);
            Assert.Equal(435, config.MotorConfig.Readout.VidPosition);
            operations.Clear();
            var focus = Settings() with { FineOnly = fineOnly, UseMotorReadbackForVid = useReadback };
            var updates = new List<(int Position, double? Vid, double? Score)>();
            LocalAutoFocusResult Run() => session.AutoFocus(focus, 10, 1, progress: (position, vid, score) => updates.Add((position, vid, score)));

            if (useReadback && readbackCode == 0)
            {
                var error = Assert.Throws<InvalidOperationException>(() => Run());
                Assert.Contains("读取对焦完成后的电机实际位置", error.Message);
                Assert.NotEmpty(updates);
                Assert.NotNull(updates[^1].Score);
                Assert.Equal(LocalMotorState.ReadFailed, session.MotorStatus.State);
                Assert.Null(config.MotorConfig.Readout.Position);
                Assert.Null(config.MotorConfig.Readout.VidPosition);
            }
            else
            {
                var result = Run();
                Assert.Equal(native.Position, result.Position);
                int expectedPosition = useReadback ? native.Position + 7 : native.Position;
                Assert.Equal(useReadback ? expectedPosition : (int?)null, result.ActualPosition);
                Assert.Equal(expectedPosition, result.MotorPosition);
                Assert.Equal(expectedPosition + 10, result.VidPosition);
                Assert.Equal((expectedPosition, result.VidPosition, (double?)null), updates[^1]);
                Assert.Equal(result.Samples, updates.Count(update => update.Score.HasValue));
            }
            Assert.Equal(useReadback ? 2 : 1, operations.Count(operation => operation == "read"));
            Assert.Equal("read", operations[0]);
            int lastAction = operations.Count - (useReadback ? 2 : 1);
            if (!fineOnly) Assert.Equal("sample", operations[lastAction--]);
            Assert.Equal($"move:{native.Position}", operations[lastAction]);
            if (useReadback) Assert.Equal("read", operations[^1]);
        }
        finally { File.Delete(path); File.Delete(path + ".db"); }
    }

    internal sealed class FakeMotor : ILocalCameraMotorNative
    {
        internal readonly List<string> Events = [];
        internal readonly List<bool> PowerCommands = [];
        internal readonly List<(string Stage, VidMotorSpeedParameters Parameters)> VidOperations = [];
        internal readonly List<(int Minimum, int Maximum)> ScopeChanges = [];
        internal int Moves, Closes, Homes, ApertureChanges, Position, PositionReads, MoveResult = 1, CloseResult = 1, PowerResult = 1;
        internal int FocusPosition = 463;
        internal int VidFocusMoves;
        internal int ScanStarts, ScanEnds, ScanResult = cvErrorDefine.CV_ERR_SUCCESS;
        private ulong activeScan;
        internal int HomeResult = cvErrorDefine.CV_ERR_SUCCESS;
        internal ushort HomeStatusWord;
        internal int HomeDriveErrorCode = -1;
        internal LocalMotorSettings? Settings;
        internal VidMotorSpeedParameters? ActiveVidSpeedParameters;
        internal Func<bool, int>? PrepareVidResponse;
        internal Func<int, int>? MoveResponse;
        internal Func<LocalMotorSettings, bool, int, CancellationToken, Action<int?>, int>? JogResponse;
        internal int? VidActualVelocity;
        internal Func<(int Position, int Code)>? PositionResponse;
        internal Action? OnSample;
        internal Action<Action<LocalAutoFocusFrame>?>? OnPreview;
        public int Open(ref IntPtr handle, LocalMotorSettings settings) { Events.Add("open"); Settings = settings; handle = new IntPtr(700); return 1; }
        public void Configure(IntPtr handle, LocalMotorSettings settings) { Events.Add("configure"); }
        public void SetMotorScope(IntPtr handle, int minimum, int maximum)
        {
            ScopeChanges.Add((minimum, maximum));
        }
        public VidMotorSpeedParameters ReadVidSpeedParameters(IntPtr handle, int timeout)
        {
            LocalMotorSettings settings = Settings!;
            VidMotorSpeedParameters current = ActiveVidSpeedParameters ?? new(settings.Speed, settings.Acceleration, settings.Deceleration,
                settings.HomeAcceleration, settings.HomeHighSpeed, settings.HomeLowSpeed);
            VidOperations.Add(("read", current));
            return current;
        }

        public void WriteVidSpeedParameters(IntPtr handle, VidMotorSpeedParameters parameters)
        {
            VidOperations.Add(("write", parameters));
            ActiveVidSpeedParameters = parameters;
        }

        public int PrepareVidMotor(IntPtr handle, LocalMotorSettings settings, bool requireHalt)
        {
            Configure(handle, settings);
            return PrepareVidResponse?.Invoke(requireHalt) ?? cvErrorDefine.CV_ERR_SUCCESS;
        }

        public int Close(IntPtr handle) { Closes++; Events.Add("close"); return CloseResult; }
        public int SetPowerEnabled(IntPtr handle, bool enabled) { PowerCommands.Add(enabled); return PowerResult; }
        public int Move(IntPtr handle, int position, int timeout) { Moves++; Position = position; return MoveResponse?.Invoke(position) ?? MoveResult; }
        public int PrepareVidFocusScan(IntPtr handle, int timeout, CancellationToken stop, out ulong scanId)
        {
            Assert.Equal(0UL, activeScan);
            stop.ThrowIfCancellationRequested();
            ScanStarts++;
            scanId = activeScan = ScanResult == cvErrorDefine.CV_ERR_SUCCESS ? (ulong)ScanStarts : 0;
            return ScanResult;
        }
        public int MoveVidFocusStep(IntPtr handle, ulong scanId, int position, int timeout)
        {
            Assert.NotEqual(0UL, scanId);
            Assert.Equal(activeScan, scanId);
            VidFocusMoves++;
            return Move(handle, position, timeout);
        }
        public void ReleaseVidFocusScan(IntPtr handle, ulong scanId)
        {
            Assert.Equal(activeScan, scanId);
            activeScan = 0;
            ScanEnds++;
        }
        public int JogVid(IntPtr handle, LocalMotorSettings settings, bool towardMaximum, int speed, CancellationToken stop, Action<int?> reportSpeed)
            => JogResponse!(settings, towardMaximum, speed, stop, reportSpeed);
        public int? TryReadVidActualVelocity(IntPtr handle) => VidActualVelocity;
        public int GetPosition(IntPtr handle, out int position, int timeout)
        {
            PositionReads++;
            (position, int code) = PositionResponse?.Invoke() ?? (Position, 1);
            return code;
        }
        public int Home(IntPtr handle, LocalMotorSettings settings, out ushort statusWord, out int driveErrorCode)
        {
            Homes++;
            statusWord = HomeStatusWord;
            driveErrorCode = HomeDriveErrorCode;
            if (HomeResult == cvErrorDefine.CV_ERR_SUCCESS) Position = 0;
            return HomeResult;
        }
        public int Aperture(IntPtr handle, float aperture, int timeout) { ApertureChanges++; return 1; }
        public void PrepareFocus(IntPtr cameraHandle, float exposure, float gain) { }
        public int CaptureFocusFrame(IntPtr cameraHandle, Action<LocalAutoFocusFrame> consume)
        {
            OnSample?.Invoke();
            OnPreview?.Invoke(consume);
            return cvErrorDefine.CV_ERR_SUCCESS;
        }
        public int EvaluateFocus(IntPtr cameraHandle, EvaFunc evaluation, out double value, Action<LocalAutoFocusFrame>? preview) { OnSample?.Invoke(); value = 1000000 - Math.Pow(Position - FocusPosition, 2); OnPreview?.Invoke(preview); return 1; }
    }
}
