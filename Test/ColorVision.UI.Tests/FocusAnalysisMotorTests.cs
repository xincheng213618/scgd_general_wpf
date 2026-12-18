using ColorVision.Core;
using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.Devices.Camera.Diagnostics;
using ColorVision.Engine.Services.Devices.Camera.Local;
using cvColorVision;
using log4net;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public sealed class FocusAnalysisMotorTests : IDisposable
{
    private static readonly FocusScan Scan = new(100, 500, 100, 2, 10, 1, default);
    private readonly ConfigCamera config = LocalCameraMotorTests.Configuration("COM885");
    private readonly LocalCameraMotorTests.FakeMotor motor = new() { Position = 700 };
    private readonly LocalCameraSession session;
    private int captures;

    public FocusAnalysisMotorTests()
    {
        session = new(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: motor);
        motor.OnSample = () => captures++;
        motor.OnPreview = consume =>
        {
            using var image = OpenCVMediaHelper.AllocateHImage(20, 10, 1, 8);
            Marshal.Copy(new byte[200], 0, image.pData, 200);
            consume!(new(image.pData, 20, 10, 8, 1));
        };
    }

    public void Dispose() => session.Dispose();

    private void Open(int maximum = 1000, FOCUS_COMMUN controller = FOCUS_COMMUN.VID_SERIAL)
    {
        config.MotorConfig.eFOCUSCOMMUN = controller;
        config.MotorConfig.MaxPosition = maximum;
        session.Open("camera", TakeImageMode.Measure_Normal, 8);
    }

    internal static void CaptureEdge(LocalCameraMotorTests.FakeMotor motor, Action<LocalAutoFocusFrame> consume)
    {
        using var image = OpenCVMediaHelper.AllocateHImage(20, 10, 1, 8);
        byte bright = checked((byte)(220 - Math.Abs(motor.Position - 300) / 2));
        var bytes = Enumerable.Range(0, 200).Select(i => i % 20 < 10 ? (byte)0 : bright).ToArray();
        Marshal.Copy(bytes, 0, image.pData, bytes.Length);
        consume(new(image.pData, 20, 10, 8, 1));
    }

    [Fact]
    public void AutomaticScanUsesOneSessionAndReturnsOnlyAfterBothIndependentSetsOfFrames()
    {
        Open();
        var scan = Scan with { AutoRefine = true };
        var targets = new List<int>();
        motor.MoveResponse = p => { targets.Add(p); return cvErrorDefine.CV_ERR_SUCCESS; };
        motor.OnPreview = consume => CaptureEdge(motor, consume!);
        var progress = new List<int>();
        FocusScan? plan = null;
        var result = session.AnalyzeFocus(scan, default, (n, _) => progress.Add(n), fine =>
        {
            Assert.Equal(scan.Frames, captures);
            Assert.Equal(scan.LastTarget, motor.Position);
            plan = fine;
        });

        var coarse = Assert.IsType<FocusAnalysis>(result.Coarse);
        Assert.Empty(coarse.Recommendations);
        Assert.Equal(plan, result.Scan);
        Assert.Equal((200, 400, 10, 42), (result.Scan.Start, result.Scan.LastTarget, result.Scan.Step, result.Scan.Frames));
        Assert.Equal(scan.Frames, coarse.Samples.Count);
        Assert.Equal(result.Scan.Frames, result.Samples.Count);
        Assert.Equal(scan.Frames + result.Scan.Frames, captures);
        Assert.Equal(Enumerable.Range(1, scan.Frames).Concat(Enumerable.Range(1, result.Scan.Frames)), progress);
        Assert.Equal(coarse.Samples.Concat(result.Samples).Select(p => p.Position).Append(700), targets);
        Assert.Equal(700, config.MotorConfig.Readout.Position);
        Assert.NotEmpty(result.Recommendations);
        Assert.All(result.Recommendations, c => Assert.Equal(300, c.Peak));
        Assert.Empty(motor.ScopeChanges);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(42)]
    public void CanceledFineScanDoesNotScheduleAnotherMoveOrReturn(int fineCaptures)
    {
        Open();
        using var stop = new CancellationTokenSource();
        motor.OnPreview = consume => CaptureEdge(motor, consume!);
        Assert.ThrowsAny<OperationCanceledException>(() =>
            session.AnalyzeFocus(Scan with { AutoRefine = true }, stop.Token, (_, _) =>
            {
                if (fineCaptures > 0 && captures == Scan.Frames + fineCaptures) stop.Cancel();
            }, _ => { if (fineCaptures == 0) stop.Cancel(); }));
        Assert.Equal(Scan.Frames + fineCaptures, captures);
        Assert.Equal(captures, motor.Moves);
        Assert.Equal(motor.Position, config.MotorConfig.Readout.Position);
    }

    [Fact]
    public void FlatCoarseScanFinishesWithoutAdditionalSamplesOrAFallbackRecommendation()
    {
        Open();
        var result = session.AnalyzeFocus(Scan with { AutoRefine = true }, default, (_, _) => { },
            _ => Assert.Fail("An all-black frame must not trigger a fine scan."));
        Assert.Equal("NoCandidate", result.RefinementIssue);
        Assert.Empty(result.Recommendations);
        Assert.Equal(Scan.Frames, captures);
        Assert.Equal(Scan.Frames + 1, motor.Moves);
        Assert.Equal(700, motor.Position);
    }

    [Fact]
    public void ChangedTravelRequiresReconnectEvenWhenTheScanWouldFitBothRanges()
    {
        Open();
        config.MotorConfig.MaxPosition = 900;
        Assert.Throws<InvalidOperationException>(() => session.AnalyzeFocus(Scan, default, (_, _) => { }));
        Assert.Equal(0, motor.Moves);
        Assert.Equal(0, captures);
        Assert.Empty(motor.ScopeChanges);
    }

    [Theory]
    [InlineData(0, 49)]
    [InlineData(1, 1001)]
    [InlineData(3, 49)]
    [InlineData(6, 1001)]
    [InlineData(11, 49)]
    public void OutOfTravelReadbackStopsBeforeAnyFurtherCaptureOrMove(int move, int invalidPosition)
    {
        config.MotorConfig.MinPosition = 50;
        motor.PositionResponse = () => (motor.Moves == move ? invalidPosition : motor.Position, cvErrorDefine.CV_ERR_SUCCESS);
        Open();
        var error = Assert.Throws<InvalidOperationException>(() => session.AnalyzeFocus(Scan, default, (_, _) => { }));
        Assert.Equal(string.Format(EngineLocalization.Get("FocusAnalysis_Outside"), invalidPosition, 50, 1000), error.Message);
        Assert.Contains(invalidPosition.ToString(), error.Message);
        Assert.Equal(invalidPosition, config.MotorConfig.Readout.Position);
        Assert.Equal(LocalMotorState.Connected, session.MotorStatus.State);
        Assert.Equal(move, motor.Moves);
        Assert.Equal(Math.Max(0, move - 1), captures);
        Assert.Empty(motor.ScopeChanges);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NedRejectsUnrepresentableScanOrReturnTargetsBeforeMoving(bool returnTarget)
    {
        var scan = returnTarget ? Scan : Scan with { Start = 0, End = 40000, Step = 10000 };
        if (returnTarget) motor.Position = 40000;
        Open(50000, FOCUS_COMMUN.NED_SERIAL);
        var error = Assert.Throws<InvalidOperationException>(() => session.AnalyzeFocus(scan, default, (_, _) => { }));
        Assert.Equal(string.Format(EngineLocalization.Get("FocusAnalysis_NedTarget"), 40000), error.Message);
        Assert.Contains("40000", error.Message);
        Assert.Equal(0, motor.Moves);
        Assert.Equal(0, captures);
    }

    [Fact]
    public void InRangeVidMoveWithoutConfirmationStopsAtTheFourthTargetAndAllowsReadback()
    {
        motor.Position = 100000;
        var targets = new List<int>();
        motor.MoveResponse = position =>
        {
            targets.Add(position);
            if (position != 150000) return cvErrorDefine.CV_ERR_SUCCESS;
            motor.Position = 123761;
            return 0;
        };
        Open(240000);
        var scan = new FocusScan(0, 240000, 50000, 3, 100, 10, default);
        var error = Assert.Throws<InvalidOperationException>(() => session.AnalyzeFocus(scan, default, (_, _) => { }));
        Assert.Contains("(0)", error.Message);
        Assert.Contains("150000", error.Message);
        Assert.Contains("240000", error.Message);
        Assert.Equal(error.Message, session.MotorStatus.Detail);
        Assert.Equal(LocalMotorState.Unconfirmed, session.MotorStatus.State);
        Assert.True(session.MotorStatus.CanRead);
        Assert.Null(config.MotorConfig.Readout.Position);
        Assert.Equal(3, captures);
        Assert.Equal([0, 50000, 100000, 150000], targets);
        Assert.Empty(motor.ScopeChanges);
        Assert.Equal(123761, session.UseMotor(m => m.ReadPosition()));
        Assert.Equal(LocalMotorState.Connected, session.MotorStatus.State);
        Assert.Equal(4, motor.Moves);
    }

    [Fact]
    public void NativeTravelRejectionRetainsItsErrorCodeAndDoesNotRetry()
    {
        Open();
        motor.MoveResult = cvErrorDefine.CV_ERR_MOTOR_OUT_SCOPO;
        var error = Assert.Throws<LocalMotorTravelLimitException>(() => session.AnalyzeFocus(Scan, default, (_, _) => { }));
        Assert.Contains("(-10073)", error.Message);
        Assert.Null(config.MotorConfig.Readout.Position);
        Assert.Equal(1, motor.Moves);
        Assert.Equal(0, captures);
    }

    [Fact]
    public void NedChecksTheLastSampledCoordinateRatherThanTheUnsampledUpperBound()
    {
        motor.Position = short.MaxValue;
        Open(50000, FOCUS_COMMUN.NED_SERIAL);
        var scan = Scan with { Start = 3, End = 32768, Step = 8191 };
        var result = session.AnalyzeFocus(scan, default, (_, _) => { });
        Assert.Equal(short.MaxValue, result.Samples[^1].Position);
        Assert.Equal(scan.Frames + 1, motor.Moves);
        Assert.Equal(scan.Frames, captures);
    }

    [Fact]
    public void EachPassUsesTheAbsoluteGridThenReturnsToTheInitialPositionWithNoAssumedTolerance()
    {
        motor.Position = 250000;
        motor.PositionResponse = () => (motor.Position == 20000 ? 19997 : motor.Position, cvErrorDefine.CV_ERR_SUCCESS);
        var targets = new List<int>();
        motor.MoveResponse = position => { targets.Add(position); return cvErrorDefine.CV_ERR_SUCCESS; };
        Open(250000);
        var scan = new FocusScan(0, 250000, 20000, 3, 350, 10, default);
        var result = session.AnalyzeFocus(scan, default, (_, _) => { });
        Assert.Equal(Enumerable.Range(0, 39).Select(i => i % 13 * 20000).Append(250000), targets);
        Assert.Equal(19997, result.Samples[1].Readback);
        Assert.Equal(39, captures);
        Assert.Empty(motor.ScopeChanges);
    }

    [Fact]
    public void CancellationAtTheLastFrameDoesNotScheduleTheReturnMove()
    {
        Open();
        using var stop = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => session.AnalyzeFocus(Scan, stop.Token, (count, _) =>
        {
            if (count == Scan.Frames) stop.Cancel();
        }));
        Assert.Equal(Scan.Frames, captures);
        Assert.Equal(Scan.Frames, motor.Moves);
        Assert.Equal(Scan.End, motor.Position);
        Assert.Equal(Scan.End, config.MotorConfig.Readout.Position);
    }

    [Theory]
    [InlineData("InitialReadback", 0, 0, "NA", "NA")]
    [InlineData("SampleMove", 7, 2, "200", "100")]
    [InlineData("SampleReadback", 7, 2, "200", "100")]
    [InlineData("Capture", 7, 2, "200", "200")]
    [InlineData("ReturnMove", 11, 2, "700", "500")]
    [InlineData("ReturnReadback", 11, 2, "700", "500")]
    public void HardwareErrorPreservesCauseAndLogsTheFailedOperation(string stage, int move, int round, string target, string lastReadback)
    {
        Open();
        var failure = new InvalidOperationException("simulated controller error");
        motor.MoveResponse = _ => motor.Moves == move && stage.EndsWith("Move", StringComparison.Ordinal)
            ? throw failure : cvErrorDefine.CV_ERR_SUCCESS;
        motor.PositionResponse = () => motor.Moves == move && stage.EndsWith("Readback", StringComparison.Ordinal)
            ? throw failure : (motor.Position, cvErrorDefine.CV_ERR_SUCCESS);
        motor.OnSample = () => { if (motor.Moves == move && stage == "Capture") throw failure; };
        var logger = (Logger)LogManager.GetLogger(typeof(LocalCameraMotorSession).Assembly, typeof(LocalCameraMotorSession)).Logger;
        var hierarchy = Assert.IsType<Hierarchy>(logger.Repository);
        bool configured = hierarchy.Configured;
        Level level = logger.Level;
        var appender = new MemoryAppender();
        try
        {
            hierarchy.Configured = true;
            logger.Level = Level.Error;
            logger.AddAppender(appender);
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => session.AnalyzeFocus(Scan, default, (_, _) => { })));
            Assert.Equal(move, motor.Moves);
            var entry = Assert.Single(appender.GetEvents(), e => e.RenderedMessage?.Contains("[FocusAnalysis] Failed", StringComparison.Ordinal) == true);
            Assert.Contains("Port=COM885 Controller=VID_SERIAL MotorRange=[0,1000]", entry.RenderedMessage);
            Assert.Contains($"Stage={stage} Round={round} Target={target} LastReadback={lastReadback}", entry.RenderedMessage);
            Assert.Same(failure, entry.ExceptionObject);
        }
        finally
        {
            logger.RemoveAppender(appender);
            logger.Level = level;
            hierarchy.Configured = configured;
        }
    }
}
