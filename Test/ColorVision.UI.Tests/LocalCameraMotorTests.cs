using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Templates.AutoFocus;
using ColorVision.Engine.Services.PhyCameras.Configs;
using cvColorVision;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using ColorVision.Engine.Messages;
using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Camera;
using log4net;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;

namespace ColorVision.UI.Tests;

public class LocalCameraMotorTests
{
    internal static ConfigCamera Configuration(string port = "COM791") => new()
    {
        MotorConfig = new MotorConfig { IsUseMotor = true, IsCameraLinkage = true, SzComName = port, MaxPosition = 1000 }
    };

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
    public void CameraOwnsConfiguredMotorAndReusesItUntilClose()
    {
        var camera = new LocalCameraSessionTests.FakeNative();
        var motor = new FakeMotor();
        var config = Configuration();
        using var session = new LocalCameraSession(camera, new CameraBackendState(true), config, motorNative: motor);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        Assert.Equal(new[] { "open", "configure" }, motor.Events);
        Assert.Equal(1000, motor.Settings!.Maximum);
        Assert.Equal(config.MotorConfig.RunSpeed, motor.Settings.Speed);
        Assert.Equal(config.MotorConfig.HomeTimeout, motor.Settings.HomeTimeout);
        Assert.Equal(150, session.UseMotor(m => m.Move(150, true)));
        Assert.Equal(130, session.UseMotor(m => m.Move(-20, false)));
        int moves = motor.Moves;
        Assert.Equal(1001, session.UseMotor(m => m.Move(1001, true)));
        Assert.Equal(moves + 1, motor.Moves);
        motor.Position = int.MaxValue;
        Assert.Throws<ArgumentOutOfRangeException>(() => session.UseMotor(m => m.Move(1, false)));
        Assert.Equal(moves + 1, motor.Moves);
        session.Close(true);
        Assert.Equal(1, motor.Closes);
        Assert.Equal(1, camera.Closes);
    }

    [Theory]
    [InlineData(TakeImageMode.Measure_Normal, 0)]
    [InlineData(TakeImageMode.Live, 734)]
    [InlineData(TakeImageMode.Measure_Normal, -8)]
    [InlineData(TakeImageMode.Measure_Normal, 11190)]
    public void ConnectionReadsPositionOnceWithoutMovingAndRefreshesAfterReconnect(TakeImageMode mode, int position)
    {
        var config = Configuration();
        var native = new FakeMotor { Position = position };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: native);
        Assert.Equal(LocalMotorState.Disconnected, session.MotorStatus.State);
        Assert.Null(config.MotorConfig.Readout.Position);
        session.Open("camera", mode, 16);
        session.Open("camera", mode, 16);
        Assert.Equal(1, native.PositionReads);
        Assert.Equal(position, config.MotorConfig.Readout.Position);
        Assert.Equal(LocalMotorState.Connected, session.MotorStatus.State);
        Assert.Equal(config.MotorConfig.SzComName, session.MotorStatus.Port);
        Assert.True(session.MotorStatus.CanRead);
        config.MotorConfig.MaxPosition = 950;
        Assert.Equal(LocalMotorState.Reconnect, session.MotorStatus.State);
        session.Close(true);
        Assert.Null(config.MotorConfig.Readout.Position);
        Assert.Equal(LocalMotorState.Disconnected, session.MotorStatus.State);
        native.Position = 231;
        session.Open("camera", mode, 16);
        Assert.Equal(2, native.PositionReads);
        Assert.Equal(231, config.MotorConfig.Readout.Position);
        Assert.Equal(LocalMotorState.Connected, session.MotorStatus.State);
        Assert.Equal((0, 0), (native.Moves, native.Homes));
        Assert.Empty(native.PowerCommands);
        Assert.Empty(native.ScopeChanges);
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
    public void DisabledMotorIsNotOpenedOrRead()
    {
        var config = Configuration();
        config.MotorConfig.IsUseMotor = false;
        var native = new FakeMotor();
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: native);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        Assert.Equal(LocalMotorState.Disabled, session.MotorStatus.State);
        Assert.Empty(native.Events);
        Assert.Equal(0, native.PositionReads);
        Assert.Null(config.MotorConfig.Readout.Position);
    }

    [Fact]
    public void PositionFailureDoesNotRollBackTheCameraOrShowAnOldPosition()
    {
        var config = Configuration();
        config.MotorConfig.Position = 111;
        config.MotorConfig.VIDPosition = 22;
        var native = new FakeMotor { PositionResponse = () => (555, 0) };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: native);
        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("camera", TakeImageMode.Measure_Normal, 16));
        Assert.True(session.IsOpen);
        Assert.Equal(LocalMotorState.ReadFailed, session.MotorStatus.State);
        Assert.True(session.MotorStatus.CanRead);
        Assert.NotNull(session.MotorStatus.Detail);
        Assert.Null(config.MotorConfig.Readout.Position);
        Assert.Null(config.MotorConfig.Readout.VidPosition);
        Assert.Equal(1, native.PositionReads);
        native.PositionResponse = () => (0, cvErrorDefine.CV_ERR_SUCCESS);
        Assert.Equal(0, session.UseMotor(motor => motor.ReadPosition()));
        Assert.Equal(LocalMotorState.Connected, session.MotorStatus.State);
        Assert.Equal((0, 0), (native.Moves, native.Homes));
    }

    [Fact]
    public void FailedAutofocusStartingReadDiscardsTheConnectionReadoutWithoutMoving()
    {
        var config = Configuration();
        var native = new FakeMotor { Position = 340 };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: native);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        Assert.Equal(340, config.MotorConfig.Readout.Position);
        native.PositionResponse = () => (0, 0);
        Assert.Throws<InvalidOperationException>(() => session.AutoFocus(Settings(), 10, 1));
        Assert.Equal(LocalMotorState.ReadFailed, session.MotorStatus.State);
        Assert.Null(config.MotorConfig.Readout.Position);
        Assert.Equal(0, native.Moves);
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


    [Theory]
    [InlineData(FOCUS_COMMUN.SV6100)]
    [InlineData(FOCUS_COMMUN.VID_SERIAL)]
    public void ReleasedMotorBlocksMotionUntilPowerIsRestored(FOCUS_COMMUN controller)
    {
        var config = Configuration();
        config.MotorConfig.eFOCUSCOMMUN = controller;
        int samples = 0;
        var native = new FakeMotor { Position = 123, OnSample = () => samples++ };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: native);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);

        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.SwitchMode(TakeImageMode.Live, 8));
        Assert.True(session.MotorPowerEnabled);
        session.SetMotorPowerEnabled(false);
        Assert.False(session.MotorPowerEnabled);
        Assert.Throws<InvalidOperationException>(() => session.AutoFocus(Settings(), 10, 1));
        Assert.Equal(TakeImageMode.Live, session.OpenedMode);

        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.SwitchMode(TakeImageMode.Measure_Normal, 16));
        Assert.False(session.MotorPowerEnabled);
        Assert.Equal(123, session.UseMotor(motor => motor.ReadPosition()));

        Assert.Throws<InvalidOperationException>(() => session.UseMotor(motor => motor.Move(150, absolute: true)));
        Assert.Throws<InvalidOperationException>(() => session.UseMotor(motor => motor.Move(20, absolute: false)));
        Assert.Throws<InvalidOperationException>(() => session.UseMotor(motor => motor.Home()));
        Assert.Throws<InvalidOperationException>(() => session.UseMotor(motor => { motor.Aperture(2.8); return true; }));
        Assert.Throws<InvalidOperationException>(() => session.AutoFocus(Settings(), 10, 1));
        Assert.Equal(0, native.Moves);
        Assert.Equal(0, native.Homes);
        Assert.Equal(0, native.ApertureChanges);
        Assert.Equal(0, samples);

        session.SetMotorPowerEnabled(true);
        Assert.True(session.MotorPowerEnabled);
        Assert.Equal(150, session.UseMotor(motor => motor.Move(150, absolute: true)));
        Assert.Equal(new[] { false, true }, native.PowerCommands);
    }

    [Fact]
    public void FailedPowerCommandsKeepTheLastSuccessfulState()
    {
        var config = Configuration();
        config.MotorConfig.eFOCUSCOMMUN = FOCUS_COMMUN.SV6100;
        var native = new FakeMotor { PowerResult = -10066 };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: native);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);

        Assert.Throws<InvalidOperationException>(() => session.SetMotorPowerEnabled(false));
        Assert.True(session.MotorPowerEnabled);

        native.PowerResult = cvErrorDefine.CV_ERR_SUCCESS;
        session.SetMotorPowerEnabled(false);
        Assert.False(session.MotorPowerEnabled);

        native.PowerResult = -10066;
        Assert.Throws<InvalidOperationException>(() => session.SetMotorPowerEnabled(true));
        Assert.False(session.MotorPowerEnabled);
        Assert.Throws<InvalidOperationException>(() => session.UseMotor(motor => motor.Move(150, absolute: true)));
        Assert.Equal(0, native.Moves);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CameraLinkageControlsOpenFailureAndReconnectionCanRecover(bool linkage)
    {
        var camera = new LocalCameraSessionTests.FakeNative();
        var motor = new FakeMotor { ConfigurationError = true };
        var config = Configuration();
        config.MotorConfig.IsCameraLinkage = linkage;
        using var session = new LocalCameraSession(camera, new CameraBackendState(true), config, motorNative: motor);
        if (linkage) Assert.Throws<InvalidOperationException>(() => session.Open("camera", TakeImageMode.Measure_Normal, 16));
        else session.Open("camera", TakeImageMode.Measure_Normal, 16);
        Assert.Equal(!linkage, session.IsOpen);
        Assert.Equal(LocalMotorState.Failed, session.MotorStatus.State);
        Assert.False(session.MotorStatus.CanRead);
        Assert.Equal(0, motor.PositionReads);
        Assert.Null(config.MotorConfig.Readout.Position);
        Assert.Equal(1, motor.Closes);
        if (!linkage) Assert.Throws<InvalidOperationException>(() => session.UseMotor(m => m.ReadPosition()));
        session.Close(true);
        motor.ConfigurationError = false;
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        Assert.True(session.IsOpen);
        Assert.Equal(LocalMotorState.Connected, session.MotorStatus.State);
        Assert.Equal(1, motor.PositionReads);
        Assert.Equal(0, session.UseMotor(m => m.ReadPosition()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MotorSetupAndRollbackFailurePreservesOwnershipAndHonorsLinkage(bool linkage)
    {
        var camera = new LocalCameraSessionTests.FakeNative();
        var motor = new FakeMotor { ConfigurationError = true, CloseResult = -10063 };
        var config = Configuration();
        config.MotorConfig.IsCameraLinkage = linkage;
        var backend = new CameraBackendState(true);
        using var session = new LocalCameraSession(camera, backend, config, motorNative: motor);
        try
        {
            if (linkage)
                Assert.Throws<AggregateException>(() => session.Open("camera", TakeImageMode.Measure_Normal, 16));
            else
                Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("camera", TakeImageMode.Measure_Normal, 16));

            Assert.True(session.IsOpen);
            Assert.True(backend.LocalOwned);
            Assert.Equal(1, camera.Opens);
            Assert.Equal(0, camera.Closes);
            int measurements = 0;
            int UseCamera() => session.UseOpened(_ => ++measurements);
            if (linkage)
            {
                Assert.All(new Action[]
                {
                    () => session.EnsureMeasurement(autoConnect: true),
                    () => session.Open("camera", TakeImageMode.Measure_Normal, 16),
                    () => session.SwitchMode(TakeImageMode.Measure_Normal, 16),
                    () => UseCamera()
                }, operation => Assert.Contains("重新连接", Assert.Throws<InvalidOperationException>(operation).Message));
                Assert.Equal(0, measurements);
            }
            else
            {
                session.EnsureMeasurement(autoConnect: false);
                Assert.Equal(1, UseCamera());
            }
        }
        finally
        {
            motor.CloseResult = cvErrorDefine.CV_ERR_SUCCESS;
            motor.ConfigurationError = false;
        }

        session.Close(unregisterCallback: true);
        Assert.False(backend.LocalOwned);
        Assert.Equal(1, camera.Closes);
        Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("camera", TakeImageMode.Measure_Normal, 16));
        Assert.Equal(2, camera.Opens);
        session.EnsureMeasurement(autoConnect: false);
        Assert.Equal(session.Handle, session.UseOpened(handle => handle));
        Assert.Equal(0, session.UseMotor(m => m.ReadPosition()));
    }

    [Fact]
    public void DisabledMotorNeverOpensAndChangedConnectionRequiresReopen()
    {
        var config = Configuration();
        config.MotorConfig.IsUseMotor = false;
        var motor = new FakeMotor();
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: motor);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        Assert.Empty(motor.Events);
        Assert.Throws<InvalidOperationException>(() => session.UseMotor(m => m.ReadPosition()));
        config.MotorConfig.IsUseMotor = true;
        Assert.Throws<InvalidOperationException>(() => session.UseMotor(m => m.ReadPosition()));
        Assert.Empty(motor.Events);
        session.Close(true);
        session.Open("camera", TakeImageMode.Live, 8);
        Assert.Throws<InvalidOperationException>(() => session.UseMotor(m => m.Move(20, true)));
        Assert.Equal(0, motor.Moves);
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

    [Fact]
    public async Task ClosingDuringFocusWaitsForTheNativeSampleAndPreventsFurtherMotion()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var native = new FakeMotor { OnSample = () => { entered.Set(); release.Wait(); } };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), Configuration(), motorNative: native);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        var focus = Task.Run(() => session.AutoFocus(Settings(), 10, 1));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            var close = Task.Run(() => session.Close(true));
            // Synchronize on the cancellation signal rather than dispatcher timing.
            Assert.True(SpinWait.SpinUntil(() => FocusCancellationRequested(session), TimeSpan.FromSeconds(10)));
            Assert.False(close.IsCompleted);
            Assert.Equal(0, native.Closes);
            release.Set();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await focus);
            await close.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, native.Moves);
            Assert.Equal(1, native.Closes);
        }
        finally { release.Set(); }
    }

    private static bool FocusCancellationRequested(LocalCameraSession session)
    {
        var field = typeof(LocalCameraSession).GetField("focusCancellation", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        return (field.GetValue(session) as CancellationTokenSource)?.IsCancellationRequested == true;
    }

    internal static LocalAutoFocusSettings Settings(FindFuncModel method = FindFuncModel.FindMaxDiff) =>
        new(EvaFunc.Tenengrad, method, 0, 1000, 100, 100, 0.5, 1, 0, 10000);

    [Theory]
    [InlineData(0, 450)]
    [InlineData(500, 1000)]
    public void MaximumDifferenceCanSelectTheFitOutsideConfiguredMotorTravel(int minimum, int maximum)
    {
        var config = Configuration();
        config.MotorConfig.MinPosition = minimum;
        config.MotorConfig.MaxPosition = maximum;
        var motor = new FakeMotor
        {
            MoveResponse = position =>
            {
                Assert.InRange(position, 0, 1000);
                return cvErrorDefine.CV_ERR_SUCCESS;
            }
        };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: motor);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);

        var result = session.AutoFocus(Settings(), 10, 1);

        Assert.Equal(463, Assert.IsType<LocalFocusVerification>(result.Verification).Position);
        Assert.Equal(463, result.Position);
        Assert.Equal(result.Position, motor.Position);
        Assert.Equal([(0, 1000), (minimum, maximum)], motor.ScopeChanges);
    }

    [Theory]
    [InlineData(FindFuncModel.FindMaxDiff, false, 7800)]
    [InlineData(FindFuncModel.FindMaxDiff, false, 1000)]
    [InlineData(FindFuncModel.FindMaxSearch, false, 1000)]
    [InlineData(FindFuncModel.FindDichotomy, false, 1000)]
    [InlineData(FindFuncModel.FindMaxDiff, true, 1000)]
    public void AutofocusUsesTheTemplateWhenItDoesNotOverlapConfiguredMotorTravel(FindFuncModel method, bool fineOnly, int motorMaximum)
    {
        var config = Configuration();
        config.MotorConfig.MaxPosition = motorMaximum;
        config.MotorConfig.FindFuncModel = method;
        var template = new AutoFocusParam { MinPosition = 42000, MaxPosition = 43000, CurStep = 100, Forwardparam = 100, StopStep = 1 };
        var focus = LocalAutoFocusSettings.FromTemplate(template, config.MotorConfig) with { FineOnly = fineOnly };
        var motor = new FakeMotor { Position = 42480, FocusPosition = 42463 };
        motor.MoveResponse = position =>
        {
            Assert.Equal((42000, 43000), motor.ScopeChanges[^1]);
            Assert.InRange(position, 42000, 43000);
            return cvErrorDefine.CV_ERR_SUCCESS;
        };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: motor);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);

        var result = session.AutoFocus(focus, 10, 1);

        Assert.True(motor.Moves > 0);
        Assert.InRange(result.Position, 42462, 42464);
        Assert.Equal(result.Position, motor.Position);
        Assert.Equal([(42000, 43000), (0, motorMaximum)], motor.ScopeChanges);
        Assert.Equal(motorMaximum, config.MotorConfig.MaxPosition);
    }

    [Fact]
    public void ChangingOnlyTheMotorTravelWhileConnectedDoesNotBlockAutofocus()
    {
        var config = Configuration();
        var motor = new FakeMotor();
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: motor);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        config.MotorConfig.MinPosition = 500;
        config.MotorConfig.MaxPosition = 900;

        var result = session.AutoFocus(Settings(), 10, 1);

        Assert.Equal(463, result.Position);
        Assert.Empty(motor.ScopeChanges);
        int moves = motor.Moves;
        var error = Assert.Throws<InvalidOperationException>(() => session.UseMotor(device => device.Move(600, absolute: true)));
        Assert.Contains("重新连接", error.Message);
        Assert.Equal(moves, motor.Moves);
    }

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

    [Fact]
    public void AutofocusScopeRestoreFailureBlocksFurtherMotorCommands()
    {
        var config = Configuration();
        config.MotorConfig.MaxPosition = 7800;
        var motor = new FakeMotor
        {
            Position = 42480,
            FocusPosition = 42463,
            OnSetMotorScope = (_, maximum) =>
            {
                if (maximum == 7800) throw new InvalidOperationException("restore failed");
            }
        };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: motor);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);

        var error = Assert.Throws<InvalidOperationException>(() => session.AutoFocus(Settings() with { Minimum = 42000, Maximum = 43000 }, 10, 1));
        Assert.Contains("恢复电机行程失败", error.Message);
        int moves = motor.Moves;
        Assert.Throws<InvalidOperationException>(() => session.UseMotor(device => device.Move(200, absolute: true)));
        Assert.Equal(moves, motor.Moves);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutoFocusSwitchesTheNativeLiveSessionBeforeMovingTheMotor(bool previewRegistered)
    {
        var camera = new LocalCameraSessionTests.FakeNative { SwitchResult = -10048 };
        var motor = new FakeMotor();
        var config = Configuration();
        config.CameraModel = CameraModel.HK_USB;
        config.CameraMode = CameraMode.BV_MODE;
        config.ImageBpp = ImageBpp.bpp16;
        using var session = new LocalCameraSession(camera, new CameraBackendState(true), config, motorNative: motor);
        session.Open("camera", TakeImageMode.Live, 8);
        int stopped = 0;
        if (previewRegistered) session.RegisterPreview(_ => cvErrorDefine.CV_ERR_SUCCESS, () => stopped++);

        Assert.Throws<InvalidOperationException>(() => session.AutoFocus(Settings(), 10, 1));
        Assert.Equal(0, motor.Moves);
        Assert.Equal(TakeImageMode.Live, session.OpenedMode);
        Assert.Equal(0, stopped);

        camera.SwitchResult = cvErrorDefine.CV_ERR_SUCCESS;
        motor.OnSample = () =>
        {
            Assert.Equal(TakeImageMode.Measure_Normal, camera.LastMode);
            Assert.Equal(16, camera.LastBpp);
            Assert.Equal(previewRegistered ? 1 : 0, stopped);
        };
        var result = session.AutoFocus(Settings(), 10, 1);

        Assert.True(result.Samples > 0);
        Assert.Equal(TakeImageMode.Measure_Normal, session.OpenedMode);
        Assert.Equal(1, camera.Opens);
        Assert.Equal(0, camera.Closes);
    }

    [Fact]
    public void ExhaustedFocusBudgetReportsTemplateTimeoutInsteadOfGenericMotorFailure()
    {
        var focus = Settings() with { Timeout = 30000 };
        var error = Assert.Throws<TimeoutException>(() => LocalCameraMotorSession.CheckFocusOperation(0, focus, 30001, "自动对焦移动电机至 385000", default));
        Assert.Contains("模板总超时 30000 ms", error.Message);
        Assert.Contains("385000", error.Message);
        Assert.DoesNotContain("failure", error.Message);
        Assert.Throws<InvalidOperationException>(() => LocalCameraMotorSession.CheckFocusOperation(0, focus, 100, "自动对焦移动电机", default));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => LocalCameraMotorSession.CheckFocusOperation(0, focus, 30001, "移动", stop.Token));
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

    [Fact]
    public void HardwareRoiFocusRejectsUnverifiedGeometryBeforeMovingTheMotor()
    {
        var camera = new LocalCameraSessionTests.FakeNative { SensorRoi = new(0, 0, 4096, 2160) };
        var motor = new FakeMotor();
        using var session = OpenHardwareRoiTestSession(camera, motor);

        Assert.Throws<InvalidOperationException>(() => session.AutoFocus(Settings() with { UseHardwareFocusRoiTest = true }, 10, 1));

        Assert.Empty(camera.RoiWrites);
        Assert.Equal(0, motor.Moves);
        Assert.True(session.IsOpen);
    }

    [Fact]
    public void HardwareRoiFocusRestoresOriginalAfterAPartialSetFailure()
    {
        var camera = new LocalCameraSessionTests.FakeNative { SensorRoi = FullFocusTestRegion };
        camera.OnSetCameraRoi = roi =>
        {
            if (roi == SmallFocusTestRegion) throw new InvalidOperationException("failed after changing geometry");
        };
        var motor = new FakeMotor();
        using var session = OpenHardwareRoiTestSession(camera, motor);

        Assert.Throws<InvalidOperationException>(() => session.AutoFocus(Settings() with { UseHardwareFocusRoiTest = true }, 10, 1));

        Assert.Equal(new[] { SmallFocusTestRegion, FullFocusTestRegion }, camera.RoiWrites);
        Assert.Equal(FullFocusTestRegion, session.UseOpened(camera.ReadCameraRoi));
        Assert.Equal(0, motor.Moves);
    }

    [Fact]
    public void HardwareRoiFocusRequiresACloseAfterRestoreFailure()
    {
        var camera = new LocalCameraSessionTests.FakeNative { SensorRoi = FullFocusTestRegion };
        camera.OnSetCameraRoi = roi =>
        {
            if (roi != FullFocusTestRegion) return;
            camera.SensorRoi = SmallFocusTestRegion;
            throw new InvalidOperationException("cannot restore geometry");
        };
        using var session = OpenHardwareRoiTestSession(camera, new FakeMotor());
        var focus = Settings() with { UseHardwareFocusRoiTest = true };

        Assert.Throws<InvalidOperationException>(() => session.AutoFocus(focus, 10, 1));
        Assert.Throws<InvalidOperationException>(() => session.UseOpened(camera.ReadCameraRoi));

        session.Close(true);
        camera.SensorRoi = FullFocusTestRegion;
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        Assert.Equal(FullFocusTestRegion, session.UseOpened(camera.ReadCameraRoi));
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

    [Fact]
    public void AutofocusRetriesTheSameVidMotorTargetBeforeSampling()
    {
        var operations = new List<string>();
        var native = new FakeMotor
        {
            MoveResponse = position =>
            {
                operations.Add($"move:{position}");
                return operations.Count == 1 ? 0 : cvErrorDefine.CV_ERR_SUCCESS;
            },
            OnSample = () => operations.Add("sample")
        };
        using var motor = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), Configuration(), motorNative: native);
        motor.Open("camera", TakeImageMode.Measure_Normal, 16);

        var result = motor.AutoFocus(Settings(), 10, 1);

        Assert.Equal(new[] { "move:0", "move:0", "sample" }, operations.Take(3));
        Assert.Equal(native.Moves, native.VidFocusMoves);
        Assert.Equal((1, 1), (native.ScanStarts, native.ScanEnds));
        Assert.True(result.Samples > 0);
        Assert.Equal(LocalMotorState.Connected, motor.MotorStatus.State);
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

    [Fact]
    public void VidScanPreparationIsScopedToEachSearchAndRespectsReleasedPower()
    {
        var native = new FakeMotor();
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), Configuration(), motorNative: native);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        session.SetMotorPowerEnabled(false);
        Assert.Throws<InvalidOperationException>(() => session.AutoFocus(Settings(), 10, 1));
        Assert.Equal(0, native.ScanStarts);
        session.SetMotorPowerEnabled(true);
        native.ScanResult = -10066;
        Assert.Throws<InvalidOperationException>(() => session.AutoFocus(Settings(), 10, 1));
        Assert.Equal((1, 0, 0), (native.ScanStarts, native.ScanEnds, native.Moves));
        native.ScanResult = cvErrorDefine.CV_ERR_SUCCESS;
        session.AutoFocus(Settings(), 10, 1);
        session.AutoFocus(Settings(), 10, 1);
        Assert.Equal((3, 2), (native.ScanStarts, native.ScanEnds));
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
    public void HeadlessFocusLogsEverySampleAndOnlyWarnsAtTheBoundary()
    {
        var native = new FakeMotor { FocusPosition = -20 };
        var expected = new List<string>();
        int index = 0;
        native.OnSample = () =>
        {
            double score = 1000000 - Math.Pow(native.Position - native.FocusPosition, 2);
            expected.Add(FormattableString.Invariant($"[LocalAutoFocus] Sample Port=COM791 Index={++index} TargetPosition={native.Position} Score={score:R}"));
        };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), Configuration(), motorNative: native);
        session.Open("boundary-camera", TakeImageMode.Measure_Normal, 16);
        var logger = (Logger)LogManager.GetLogger(typeof(LocalCameraSession).Assembly, typeof(LocalCameraSession)).Logger;
        var motorLogger = (Logger)LogManager.GetLogger(typeof(LocalCameraMotorSession).Assembly, typeof(LocalCameraMotorSession)).Logger;
        var hierarchy = Assert.IsType<Hierarchy>(logger.Repository);
        bool configured = hierarchy.Configured;
        Level level = logger.Level;
        Level motorLevel = motorLogger.Level;
        var appender = new MemoryAppender();
        try
        {
            hierarchy.Configured = true;
            logger.Level = Level.Info;
            motorLogger.Level = Level.Info;
            logger.AddAppender(appender);
            motorLogger.AddAppender(appender);
            var result = session.AutoFocus(Settings(), 10, 1);
            Assert.Equal(0, result.Position);
            index = 0;
            native.FocusPosition = 463;
            Assert.Equal(463, session.AutoFocus(Settings(), 10, 1).Position);
            var events = appender.GetEvents();
            var samples = events.Where(e => e.Level == Level.Info && e.RenderedMessage?.StartsWith("[LocalAutoFocus] Sample ", StringComparison.Ordinal) == true);
            Assert.Equal(expected, samples.Select(e => e.RenderedMessage));
            var warning = Assert.Single(events, e => e.RenderedMessage?.Contains("[LocalAutoFocus] SearchBoundary Camera=boundary-camera") == true);
            Assert.Equal(Level.Warn, warning.Level);
            Assert.Contains("Boundary=Lower Position=0 TemplateRange=[0,1000]", warning.RenderedMessage);
            Assert.Equal(2, events.Count(e => e.RenderedMessage?.Contains("[LocalAutoFocus] Completed Camera=boundary-camera") == true));
        }
        finally
        {
            motorLogger.RemoveAppender(appender);
            motorLogger.Level = motorLevel;
            logger.RemoveAppender(appender);
            logger.Level = level;
            hierarchy.Configured = configured;
        }
    }

    [Fact]
    public void FocusPreviewUsesEachEvaluationWithoutAnotherCaptureAndStopsWithTheSearch()
    {
        var native = new FakeMotor();
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), Configuration(), motorNative: native);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        int evaluations = 0, previews = 0;
        native.OnSample = () => evaluations++;
        native.OnPreview = sink => sink?.Invoke(new(IntPtr.Zero, 2, 1, 16, 1));
        var updates = new List<(int Position, double? Score)>();
        var result = session.AutoFocus(Settings(), 10, 1, preview: frame => { Assert.Equal(16, frame.Bits); previews++; },
            progress: (position, _, score) => { Assert.Equal(native.Position, position); updates.Add((position, score)); });
        var verification = Assert.IsType<LocalFocusVerification>(result.Verification);
        Assert.Equal(463, verification.Position);
        Assert.Equal((verification.Position, (double?)verification.MeasuredScore), updates[^2]);
        Assert.Equal(verification.MeasuredScore, result.Score);
        Assert.Equal(result.Samples, native.Moves);
        Assert.Equal(result.Samples, evaluations);
        Assert.Equal(evaluations, previews);
        Assert.Equal(result.Samples + 1, updates.Count(update => !update.Score.HasValue));
        Assert.Equal(result.Samples, updates.Count(update => update.Score.HasValue));
        Assert.Equal((result.Position, (double?)null), updates[^1]);
        Assert.All(updates.Where(update => update.Score.HasValue), update =>
            Assert.Equal(1000000 - Math.Pow(update.Position - 463, 2), update.Score!.Value));
        using var stop = new CancellationTokenSource();
        int moves = native.Moves;
        Assert.Throws<OperationCanceledException>(() => session.AutoFocus(Settings(), 10, 1, stop.Token, _ => stop.Cancel()));
        Assert.Equal(moves + 1, native.Moves);
    }

    [Fact]
    public void StopRequestedAfterTheMotorMoveSkipsTheNextCapture()
    {
        int evaluations = 0;
        var native = new FakeMotor { OnSample = () => evaluations++ };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), Configuration(), motorNative: native);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        using var stop = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() =>
            session.AutoFocus(Settings(), 10, 1, stop.Token, progress: (_, _, _) => stop.Cancel()));
        Assert.Equal(1, native.Moves);
        Assert.Equal(0, evaluations);
        Assert.True(session.IsOpen);
    }

    [Fact]
    public void TemplateSnapshotUsesItsOwnRangeAndDoesNotChangeWhenTemplateIsEdited()
    {
        var config = Configuration();
        var template = new AutoFocusParam { MinPosition = 0, MaxPosition = 1000, CurStep = 100, Forwardparam = 100, StopStep = 1 };
        var snapshot = LocalAutoFocusSettings.FromTemplate(template, config.MotorConfig);
        template.MaxPosition = 2000;
        template.CurStep = 200;
        template.Forwardparam = 300;
        template.StopStep = 2;
        template.Curtailparam = 0.4;
        template.nTimeout = 60000;
        Assert.Equal(1000, snapshot.Maximum);
        Assert.Equal((100, 100d, 1, 0.3, 30000), (snapshot.InitialStep, snapshot.FineStep, snapshot.StopStep, snapshot.Reduction, snapshot.Timeout));
        var nextRun = LocalAutoFocusSettings.FromTemplate(template, config.MotorConfig);
        Assert.Equal((2000, 200, 300d, 2, 0.4, 60000), (nextRun.Maximum, nextRun.InitialStep, nextRun.FineStep, nextRun.StopStep, nextRun.Reduction, nextRun.Timeout));
        template.MinPosition = 300000;
        template.MaxPosition = 450000;
        var vidFocus = LocalAutoFocusSettings.FromTemplate(template, config.MotorConfig);
        Assert.Equal(300000, vidFocus.Minimum);
        Assert.Equal(450000, vidFocus.Maximum);
        template.MinPosition = 1000;
        template.MaxPosition = 1000;
        Assert.Throws<ArgumentException>(() => LocalAutoFocusSettings.FromTemplate(template, config.MotorConfig));
        template.MinPosition = 0;
        template.Curtailparam = 1;
        Assert.Throws<ArgumentException>(() => LocalAutoFocusSettings.FromTemplate(template, config.MotorConfig));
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
    public void MovingToVidUsesTheFirstInRangeSolutionAndReportsTheReachedPosition()
    {
        string path = Path.GetTempFileName();
        var config = Configuration();
        config.MotorConfig.MinPosition = 300;
        config.MotorConfig.MaxPosition = 900;
        config.MotorConfig.VID.IsUseVID = true;
        config.MotorConfig.VID.MappingFileName = path;
        File.WriteAllText(path, """{"VidNewVision":{"positionValue":500,"shortSighted":{"a":0,"b":0,"c":2,"d":1},"longSighted":{"a":0,"b":0,"c":4,"d":2}}}""");
        try
        {
            var native = new FakeMotor { Position = 800 };
            using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: native);
            session.Open("camera", TakeImageMode.Measure_Normal, 16);

            Assert.Equal((398, (double?)200), session.UseMotor(motor => motor.MoveToVid(200)));
            Assert.Equal((504, (double?)128), session.UseMotor(motor => motor.MoveToVid(128)));
            Assert.Throws<LocalMotorTravelLimitException>(() => session.UseMotor(motor => motor.MoveToVid(110)));
            Assert.Equal(2, native.Moves);
            Assert.Equal(504, native.Position);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MovingToVidReportsTheConfiguredMotorRangeBeforeIssuingAMove()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"a":-112972,"b":0,"c":1,"d":0}""");
            var config = Configuration();
            config.MotorConfig.MaxPosition = 7800;
            config.MotorConfig.VID.IsUseVID = true;
            config.MotorConfig.VID.MappingFileName = path;
            var native = new FakeMotor { Position = 115000 };
            using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: native);
            session.Open("camera", TakeImageMode.Measure_Normal, 16);

            var unreachable = Assert.Throws<LocalMotorTravelLimitException>(() => session.UseMotor(motor => motor.MoveToVid(2200)));
            Assert.Contains("0–7800", unreachable.Message);
            Assert.Equal((0, 7800), (unreachable.Minimum, unreachable.Maximum));
            Assert.Equal(0, native.Moves);

            session.Close(unregisterCallback: true);
            config.MotorConfig.MinPosition = 100000;
            config.MotorConfig.MaxPosition = 130000;
            session.Open("camera", TakeImageMode.Measure_Normal, 16);
            Assert.Equal((115172, (double?)2200), session.UseMotor(motor => motor.MoveToVid(2200)));
            Assert.Equal(1, native.Moves);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(-35, 10)]
    [InlineData(60, 11)]
    [InlineData(1, null)]
    public void VidInverseRoundingStaysOnTheSameSideOfThePole(double vid, int? expected)
    {
        var mapping = JObject.Parse("""{"a":0,"b":1,"c":-10.8,"d":0}""");
        Assert.Equal(expected, VidMappingCoefficients.FindFirstPosition(mapping, vid, 0, 20));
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

    [Fact]
    public async Task MotorCommandsUseTheLocalCameraSession()
    {
        WpfTestHost.Invoke(() => { });
        var config = Configuration();
        config.Code = "local-motor-test";
        var backend = new CameraBackendState(true);
        var native = new FakeMotor();
        Action? onNextSessionUse = null;
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), backend, config,
            ensureAvailable: _ => Interlocked.Exchange(ref onNextSessionUse, null)?.Invoke(), motorNative: native);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        var device = (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));
        device.Config = config;
        device.SysResourceModel = new SysResourceModel { Code = config.Code };
        typeof(DeviceCamera).GetField("<CameraBackend>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(device, backend);
        typeof(DeviceCamera).GetField("<LocalCameraSession>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(device, session);
        Assert.Equal(MsgRecordState.Success, (await Execute(() => device.RunLocalMotorCommand("Move", motor => motor.Move(150, absolute: true)))).MsgRecordState);
        Assert.Equal(MsgRecordState.Success, (await Execute(() => device.RunLocalMotorCommand("Move", motor => motor.Move(-20, absolute: false)))).MsgRecordState);
        Assert.Equal(130, native.Position);
        Assert.Equal(MsgRecordState.Success, (await Execute(() => device.RunLocalMotorCommand("Move", motor => motor.Move(10, absolute: false)))).MsgRecordState);
        Assert.Equal(140, native.Position);
        Assert.Equal(MsgRecordState.Success, (await Execute(device.ReadMotorPositionLocally)).MsgRecordState);

        int homePositionReads = 0;
        native.PositionResponse = () =>
        {
            homePositionReads++;
            return (63, cvErrorDefine.CV_ERR_SUCCESS);
        };
        Assert.Equal(MsgRecordState.Success, (await Execute(device.HomeMotorLocally)).MsgRecordState);
        Assert.Equal(1, homePositionReads);
        WpfTestHost.Invoke(() => Assert.Equal(63, config.MotorConfig.Position));

        session.Close(true);
        config.MotorConfig.VID.MappingFileName = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "vid.json");
        config.MotorConfig.VID.IsUseVID = true;
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        Assert.Equal(63, config.MotorConfig.Readout.Position);
        Assert.Null(config.MotorConfig.Readout.VidPosition);
        native.PositionResponse = () => (10, cvErrorDefine.CV_ERR_SUCCESS);
        var invalidVid = await Execute(device.HomeMotorLocally);
        Assert.Equal(MsgRecordState.Fail, invalidVid.MsgRecordState);
        Assert.Contains("读取电机 VID 映射失败", invalidVid.MsgReturn.Message);
        WpfTestHost.Invoke(() => Assert.Equal(10, config.MotorConfig.Position));
        session.Close(true);
        config.MotorConfig.VID.IsUseVID = false;
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        Assert.Equal(10, config.MotorConfig.Readout.Position);
        native.PositionResponse = null;

        Assert.Equal(MsgRecordState.Success, (await Execute(() => device.MoveDiaphragmLocally(2.8))).MsgRecordState);
        native.MoveResult = -10063;
        var failed = await Execute(() => device.RunLocalMotorCommand("Move", motor => motor.Move(2000, absolute: true)));
        Assert.Equal(MsgRecordState.Fail, failed.MsgRecordState);
        Assert.Contains("移动本地电机", failed.MsgReturn.Message);
        Assert.Null((object?)failed.MsgReturn.Data);
        native.MoveResult = cvErrorDefine.CV_ERR_MOTOR_OUT_SCOPO;
        var outOfTravel = await Execute(() => device.MoveMotorAndCaptureLocally(2000, absolute: true));
        Assert.Equal(MsgRecordState.Fail, outOfTravel.MsgRecordState);
        Assert.Contains("(-10073)", outOfTravel.MsgReturn.Message);
        var travel = Assert.IsType<DeviceCamera.LocalMotorTravelLimit>((object?)outOfTravel.MsgReturn.Data);
        Assert.Equal((0, 1000), (travel.Minimum, travel.Maximum));
        WpfTestHost.Invoke(() => Assert.Equal(10, config.MotorConfig.Position));

        native.MoveResult = cvErrorDefine.CV_ERR_SUCCESS;
        var display = device.DisplayConfig;
        float originalGain = display.Gain;
        var previewStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var finishPreview = new ManualResetEventSlim();
        native.MoveResponse = _ =>
        {
            Interlocked.Exchange(ref onNextSessionUse, () =>
            {
                previewStarted.TrySetResult();
                Assert.True(finishPreview.Wait(TimeSpan.FromSeconds(15)));
            });
            return cvErrorDefine.CV_ERR_SUCCESS;
        };
        try
        {
            // Force the follow-up capture to fail validation before it can call the native camera.
            WpfTestHost.Invoke(() => display.Gain = -1);
            Task<MsgRecord> move = Execute(() => device.MoveMotorAndCaptureLocally(150, absolute: true));
            await previewStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(MsgRecordState.Success, (await move.WaitAsync(TimeSpan.FromSeconds(5))).MsgRecordState);
            Assert.False(backend.IsCommandRunning);
            Assert.Equal(150, native.Position);
            WpfTestHost.Invoke(() => Assert.Equal(150, config.MotorConfig.Position));
        }
        finally
        {
            finishPreview.Set();
            WpfTestHost.Invoke(() => display.Gain = originalGain);
        }

        session.Close(true);
        foreach (Func<MsgRecord> command in new Func<MsgRecord>[]
        {
            () => device.RunLocalMotorCommand("Move", motor => motor.Move(150, absolute: true)),
            device.ReadMotorPositionLocally, device.HomeMotorLocally, () => device.MoveDiaphragmLocally(2.8)
        })
        {
            var closed = await Execute(command);
            Assert.Equal(MsgRecordState.Fail, closed.MsgRecordState);
            Assert.Contains("本地相机尚未打开", closed.MsgReturn.Message);
        }
        Assert.Equal(MsgRecordState.Fail, (await Execute(() => device.AutoFocusLocally(new AutoFocusParam()))).MsgRecordState);
    }

    [Fact]
    public async Task LocalPanelMotorCommandsKeepLivePreviewAndTheFlowGuard()
    {
        WpfTestHost.Invoke(() => { });
        string mapping = Path.GetTempFileName();
        try
        {
            File.WriteAllText(mapping, """{"VidNewVision":{"positionValue":500,"shortSighted":{"a":0,"b":0,"c":2,"d":1},"longSighted":{"a":0,"b":0,"c":4,"d":2}}}""");
            var config = Configuration();
            config.Code = "local-live-motor-test";
            config.MotorConfig.eFOCUSCOMMUN = FOCUS_COMMUN.VID_SERIAL;
            config.MotorConfig.MinPosition = 300;
            config.MotorConfig.MaxPosition = 900;
            config.MotorConfig.VID.IsUseVID = true;
            config.MotorConfig.VID.MappingFileName = mapping;

            var backend = new CameraBackendState(true);
            var camera = new LocalCameraSessionTests.FakeNative();
            var motor = new FakeMotor { Position = 800 };
            using var session = new LocalCameraSession(camera, backend, config, motorNative: motor);
            Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("camera", TakeImageMode.Live, 8));
            int previewStops = 0;
            session.RegisterPreview(_ => cvErrorDefine.CV_ERR_SUCCESS, () => previewStops++);
            string[] cameraEvents = camera.Events.ToArray();
            int measurementPreparations = camera.MeasurementPreparations;

            var device = (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));
            device.Config = config;
            device.SysResourceModel = new SysResourceModel { Code = config.Code };
            typeof(DeviceCamera).GetField("<CameraBackend>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(device, backend);
            typeof(DeviceCamera).GetField("<LocalCameraSession>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(device, session);

            Assert.Throws<InvalidOperationException>(() => device.ExecuteLocalMotor(m => m.Move(300, absolute: true)));
            Assert.Equal(MsgRecordState.Success, (await Execute(() => device.SetLocalMotorPower(false))).MsgRecordState);
            Assert.False(session.MotorPowerEnabled);
            Assert.Equal(MsgRecordState.Success, (await Execute(device.ReadMotorPositionLocally)).MsgRecordState);
            WpfTestHost.Invoke(() => Assert.Equal(800, config.MotorConfig.Position));
            Assert.Equal(MsgRecordState.Fail, (await Execute(() => device.MoveMotorAndCaptureLocally(400, absolute: true))).MsgRecordState);
            Assert.Equal(MsgRecordState.Fail, (await Execute(device.HomeMotorLocally)).MsgRecordState);
            Assert.Equal(0, motor.Moves);
            Assert.Equal(0, motor.Homes);

            Assert.Equal(MsgRecordState.Success, (await Execute(() => device.SetLocalMotorPower(true))).MsgRecordState);
            Assert.True(session.MotorPowerEnabled);
            Assert.Equal(MsgRecordState.Success, (await Execute(() => device.MoveMotorAndCaptureLocally(450, absolute: true))).MsgRecordState);
            WpfTestHost.Invoke(() => Assert.Equal(450, config.MotorConfig.Position));
            Assert.Equal(MsgRecordState.Success, (await Execute(() => device.MoveToVidLocally(200))).MsgRecordState);
            WpfTestHost.Invoke(() =>
            {
                Assert.Equal(398, config.MotorConfig.Position);
                Assert.Equal(200, config.MotorConfig.VIDPosition);
            });
            motor.PositionResponse = () => (455, cvErrorDefine.CV_ERR_SUCCESS);
            Assert.Equal(MsgRecordState.Success, (await Execute(device.HomeMotorLocally)).MsgRecordState);
            WpfTestHost.Invoke(() => Assert.Equal(455, config.MotorConfig.Position));
            Assert.Equal(MsgRecordState.Success, (await Execute(() => device.MoveDiaphragmLocally(2.8))).MsgRecordState);
            Assert.Equal(1, motor.Homes);
            Assert.Equal(1, motor.ApertureChanges);
            Assert.Equal(new[] { false, true }, motor.PowerCommands);
            Assert.Equal(2, motor.Moves);
            Assert.Equal(TakeImageMode.Live, session.OpenedMode);
            Assert.True(session.HasRegisteredPreview);
            Assert.Equal(0, previewStops);
            Assert.Equal(0, camera.Switches);
            Assert.Equal(measurementPreparations, camera.MeasurementPreparations);
            Assert.Equal(cameraEvents, camera.Events);
        }
        finally { File.Delete(mapping); }
    }

    private static async Task<MsgRecord> Execute(Func<MsgRecord> command)
    {
        var completed = new TaskCompletionSource<MsgRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
        WpfTestHost.Invoke(() =>
        {
            MsgRecord record = command();
            record.MsgRecordStateChanged += (_, state) =>
            {
                if (state is MsgRecordState.Success or MsgRecordState.Fail) completed.TrySetResult(record);
            };
            if (record.MsgRecordState is MsgRecordState.Success or MsgRecordState.Fail) completed.TrySetResult(record);
        });
        return await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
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
        internal bool ConfigurationError;
        internal LocalMotorSettings? Settings;
        internal VidMotorSpeedParameters? ActiveVidSpeedParameters;
        internal Func<VidMotorSpeedParameters, VidMotorSpeedParameters>? VidWriteResponse;
        internal Func<bool, int>? PrepareVidResponse;
        internal Action? BeforeVidRead;
        internal Action<int, int>? OnSetMotorScope;
        internal Func<int, int>? MoveResponse;
        internal Func<LocalMotorSettings, bool, int, CancellationToken, Action<int?>, int>? JogResponse;
        internal int? VidActualVelocity;
        internal Func<(int Position, int Code)>? PositionResponse;
        internal Action? OnSample;
        internal Action<Action<LocalAutoFocusFrame>?>? OnPreview;
        public int Open(ref IntPtr handle, LocalMotorSettings settings) { Events.Add("open"); Settings = settings; handle = new IntPtr(700); return 1; }
        public void Configure(IntPtr handle, LocalMotorSettings settings) { Events.Add("configure"); if (ConfigurationError) throw new InvalidOperationException("configuration failed"); }
        public void SetMotorScope(IntPtr handle, int minimum, int maximum)
        {
            ScopeChanges.Add((minimum, maximum));
            OnSetMotorScope?.Invoke(minimum, maximum);
        }
        public VidMotorSpeedParameters ReadVidSpeedParameters(IntPtr handle, int timeout)
        {
            BeforeVidRead?.Invoke();
            LocalMotorSettings settings = Settings!;
            VidMotorSpeedParameters current = ActiveVidSpeedParameters ?? new(settings.Speed, settings.Acceleration, settings.Deceleration,
                settings.HomeAcceleration, settings.HomeHighSpeed, settings.HomeLowSpeed);
            VidOperations.Add(("read", current));
            return current;
        }

        public void WriteVidSpeedParameters(IntPtr handle, VidMotorSpeedParameters parameters)
        {
            VidOperations.Add(("write", parameters));
            ActiveVidSpeedParameters = VidWriteResponse?.Invoke(parameters) ?? parameters;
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
