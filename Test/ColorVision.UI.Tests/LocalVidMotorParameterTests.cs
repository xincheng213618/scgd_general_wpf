using System.Globalization;
using System.Text.RegularExpressions;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras.Configs;
using cvColorVision;
using log4net;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;
using Xunit.Abstractions;

namespace ColorVision.UI.Tests;

public sealed class LocalVidMotorParameterTests(ITestOutputHelper output)
{
    private static readonly VidMotorSpeedParameters DriveValues = new(180000, 155000, 165000, 310000, 8300, 390);
    private static readonly VidMotorSpeedParameters ConfiguredValues = new(250000, 200000, 210000, 409600, 10000, 500);

    [Fact]
    public void OpeningAndReusingTheCameraDoesNotReadOrWriteSpeedRegisters()
    {
        var native = new LocalCameraMotorTests.FakeMotor { ActiveVidSpeedParameters = DriveValues };
        using var session = CreateCamera(native);

        session.Open("camera", TakeImageMode.Live, 8);
        session.Open("camera", TakeImageMode.Live, 8);

        Assert.True(session.CanEditVidMotorSpeedParameters);
        Assert.Equal(new[] { "open", "configure" }, native.Events);
        Assert.Empty(native.VidOperations);
        Assert.Equal(DriveValues, native.ActiveVidSpeedParameters);
    }

    [Fact]
    public void ApprovedEditorChangeRereadsBeforeWritingAndVerifiesTheReadback()
    {
        var native = new LocalCameraMotorTests.FakeMotor { ActiveVidSpeedParameters = DriveValues };
        var session = new LocalCameraMotorSession(native);
        var logger = (Logger)LogManager.GetLogger(typeof(LocalCameraMotorSession).Assembly, typeof(LocalCameraMotorSession)).Logger;
        var hierarchy = Assert.IsType<Hierarchy>(logger.Repository);
        bool previousConfigured = hierarchy.Configured;
        Level previousLevel = logger.Level;
        var appender = new MemoryAppender();
        try
        {
            hierarchy.Configured = true;
            logger.Level = Level.Info;
            logger.AddAppender(appender);
            session.Open(CreateConfig());

            Assert.Empty(native.VidOperations);
            var snapshot = session.ReadVidMotorSpeedParameters();
            Assert.Equal("COM792", snapshot.Port);
            Assert.Equal(DriveValues, snapshot.Current);
            Assert.Equal(new[] { ("read", DriveValues) }, native.VidOperations);

            session.CompleteVidMotorSpeedChange(snapshot, ConfiguredValues, approved: true, confirmationElapsed: TimeSpan.FromMilliseconds(125));

            Assert.Equal(ConfiguredValues, native.ActiveVidSpeedParameters);
            Assert.Equal(new[] { ("read", DriveValues), ("read", DriveValues), ("write", ConfiguredValues), ("read", ConfiguredValues) }, native.VidOperations);
            var messages = appender.GetEvents().Select(log => log.RenderedMessage)
                .Where(message => message.StartsWith("[VidMotorSpeed]", StringComparison.Ordinal) && message.Contains($"Id={snapshot.Id:N}", StringComparison.Ordinal)).ToArray();
            Assert.Equal(new[] { "InitialRead", "Confirm", "PreWriteRead", "Write", "ReadBack", "Complete" },
                messages.Select(message => LogValue(message, "Stage")));
            Assert.Equal("Verified", LogValue(messages[^1], "Result"));
            foreach (string message in messages)
            {
                Assert.True(DateTimeOffset.TryParse(LogValue(message, "Timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.None, out _), message);
                Assert.True(double.TryParse(LogValue(message, "ElapsedMs"), NumberStyles.Float, CultureInfo.InvariantCulture, out double elapsed) && elapsed >= 0, message);
                Assert.NotEmpty(LogValue(message, "Result"));
                output.WriteLine(message);
            }
            Assert.Equal(125d, double.Parse(LogValue(messages[1], "ElapsedMs"), CultureInfo.InvariantCulture));
            Assert.Throws<InvalidOperationException>(() => session.CompleteVidMotorSpeedChange(snapshot, DriveValues, approved: true, confirmationElapsed: TimeSpan.Zero));
            Assert.Single(native.VidOperations, operation => operation.Stage == "write");
        }
        finally
        {
            logger.RemoveAppender(appender);
            logger.Level = previousLevel;
            hierarchy.Configured = previousConfigured;
            session.Close();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadingOrDecliningInEditorLeavesDriveValuesAlone(bool declined)
    {
        var native = new LocalCameraMotorTests.FakeMotor { ActiveVidSpeedParameters = DriveValues };
        var session = new LocalCameraMotorSession(native);
        try
        {
            session.Open(CreateConfig());
            var snapshot = session.ReadVidMotorSpeedParameters();
            if (declined)
                session.CompleteVidMotorSpeedChange(snapshot, ConfiguredValues, approved: false, confirmationElapsed: TimeSpan.Zero);

            Assert.Equal(new[] { ("read", DriveValues) }, native.VidOperations);
            Assert.Equal(DriveValues, native.ActiveVidSpeedParameters);
            Assert.Equal(80, session.Move(80, absolute: true));
        }
        finally { session.Close(); }
    }

    [Fact]
    public void ApprovingTheOriginalProfileDoesNotWriteItAgain()
    {
        var native = new LocalCameraMotorTests.FakeMotor { ActiveVidSpeedParameters = DriveValues };
        var session = new LocalCameraMotorSession(native);
        try
        {
            session.Open(CreateConfig());
            var snapshot = session.ReadVidMotorSpeedParameters();

            session.CompleteVidMotorSpeedChange(snapshot, snapshot.Current, approved: true, confirmationElapsed: TimeSpan.Zero);

            Assert.DoesNotContain(native.VidOperations, operation => operation.Stage == "write");
            Assert.Equal(DriveValues, native.ActiveVidSpeedParameters);
        }
        finally { session.Close(); }
    }

    [Fact]
    public void ChangedDriveValuesInvalidateTheOriginalApprovalBeforeAnyWrite()
    {
        var native = new LocalCameraMotorTests.FakeMotor { ActiveVidSpeedParameters = DriveValues };
        var session = new LocalCameraMotorSession(native);
        try
        {
            session.Open(CreateConfig());
            var snapshot = session.ReadVidMotorSpeedParameters();
            var updatedByAnotherController = DriveValues with { HomeLowSpeed = 440 };
            native.ActiveVidSpeedParameters = updatedByAnotherController;

            Assert.Throws<InvalidOperationException>(() => session.CompleteVidMotorSpeedChange(snapshot, ConfiguredValues, approved: true, confirmationElapsed: TimeSpan.Zero));

            Assert.Equal(new[] { ("read", DriveValues), ("read", updatedByAnotherController) }, native.VidOperations);
        }
        finally { session.Close(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RefreshingOrReopeningRejectsThePreviousSnapshotAndKeepsTheNewOne(bool reopen)
    {
        var native = new LocalCameraMotorTests.FakeMotor { ActiveVidSpeedParameters = DriveValues };
        using var session = CreateCamera(native);
        session.Open("camera", TakeImageMode.Live, 8);
        var previous = session.ReadVidMotorSpeedParameters();
        VidMotorSpeedSnapshot current;
        if (reopen)
        {
            session.Close(true);
            session.Open("camera", TakeImageMode.Live, 8);
            Assert.Throws<InvalidOperationException>(() => session.CompleteVidMotorSpeedChange(previous, ConfiguredValues, approved: true, confirmationElapsed: TimeSpan.Zero));
            current = session.ReadVidMotorSpeedParameters();
        }
        else
        {
            current = session.ReadVidMotorSpeedParameters();
            Assert.Throws<InvalidOperationException>(() => session.CompleteVidMotorSpeedChange(previous, ConfiguredValues, approved: true, confirmationElapsed: TimeSpan.Zero));
        }

        Assert.DoesNotContain(native.VidOperations, operation => operation.Stage == "write");
        session.CompleteVidMotorSpeedChange(current, ConfiguredValues, approved: true, confirmationElapsed: TimeSpan.Zero);
        Assert.Equal(("write", ConfiguredValues), Assert.Single(native.VidOperations, operation => operation.Stage == "write"));
    }

    [Fact]
    public void SavingTheAppliedSpeedsPreservesTheConnectionButOtherChangesRequireReconnect()
    {
        var native = new LocalCameraMotorTests.FakeMotor { ActiveVidSpeedParameters = DriveValues };
        var config = CreateConfig();
        using var session = CreateCamera(native, config);
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        var snapshot = session.ReadVidMotorSpeedParameters();
        var requested = ConfiguredValues with { RunSpeed = 290000, HomeLowSpeed = 650 };

        session.CompleteVidMotorSpeedChange(snapshot, requested, approved: true, confirmationElapsed: TimeSpan.Zero);
        Assert.Equal(ConfiguredValues.RunSpeed, config.RunSpeed);
        Assert.Equal(ConfiguredValues.HomeLowSpeed, config.HomeLowSpeed);
        config.RunSpeed = requested.RunSpeed;
        config.HomeLowSpeed = requested.HomeLowSpeed;

        Assert.Equal(80, session.UseMotor(motor => motor.Move(80, absolute: true)));
        session.Open("camera", TakeImageMode.Measure_Normal, 16);
        Assert.Single(native.Events, stage => stage == "open");
        Assert.Equal(new[] { ("read", DriveValues), ("read", DriveValues), ("write", requested), ("read", requested) }, native.VidOperations);

        config.DwTimeOut++;
        Assert.Throws<InvalidOperationException>(() => session.UseMotor(motor => motor.Move(81, absolute: true)));
        Assert.Equal(1, native.Moves);
    }

    [Fact]
    public void MissingWriteAcknowledgmentDisablesTheMotorWithoutRetrying()
    {
        var unacknowledged = new InvalidOperationException("drive write was not acknowledged");
        var native = new LocalCameraMotorTests.FakeMotor { ActiveVidSpeedParameters = DriveValues, VidWriteResponse = _ => throw unacknowledged };
        var session = new LocalCameraMotorSession(native);
        try
        {
            session.Open(CreateConfig());
            var snapshot = session.ReadVidMotorSpeedParameters();

            var error = Assert.Throws<InvalidOperationException>(() => session.CompleteVidMotorSpeedChange(snapshot, ConfiguredValues, approved: true, confirmationElapsed: TimeSpan.Zero));

            Assert.Same(unacknowledged, error);
            Assert.Equal(new[] { ("read", DriveValues), ("read", DriveValues), ("write", ConfiguredValues) }, native.VidOperations);
            Assert.Throws<InvalidOperationException>(() => session.Move(80, absolute: true));
            Assert.Equal(0, native.Moves);
        }
        finally { session.Close(); }
    }

    [Fact]
    public void ReadbackMismatchDisablesTheMotorWithoutRetrying()
    {
        var readback = ConfiguredValues with { HomeHighSpeed = DriveValues.HomeHighSpeed };
        var native = new LocalCameraMotorTests.FakeMotor { ActiveVidSpeedParameters = DriveValues, VidWriteResponse = _ => readback };
        var session = new LocalCameraMotorSession(native);
        try
        {
            session.Open(CreateConfig());
            var snapshot = session.ReadVidMotorSpeedParameters();

            Assert.Throws<InvalidOperationException>(() => session.CompleteVidMotorSpeedChange(snapshot, ConfiguredValues, approved: true, confirmationElapsed: TimeSpan.Zero));

            Assert.Equal(new[] { ("read", DriveValues), ("read", DriveValues), ("write", ConfiguredValues), ("read", readback) }, native.VidOperations);
            Assert.Throws<InvalidOperationException>(() => session.Move(80, absolute: true));
            Assert.Equal(0, native.Moves);
        }
        finally { session.Close(); }
    }

    [Fact]
    public void FailedEditorReadLeavesTheExistingMotorUsableWithoutWriting()
    {
        var native = new LocalCameraMotorTests.FakeMotor { BeforeVidRead = () => throw new InvalidOperationException("drive read failed") };
        var session = new LocalCameraMotorSession(native);
        try
        {
            session.Open(CreateConfig());

            var error = Assert.Throws<InvalidOperationException>(() => session.ReadVidMotorSpeedParameters());

            Assert.Contains("drive read failed", error.ToString());
            Assert.Equal(new[] { "open", "configure" }, native.Events);
            Assert.Empty(native.VidOperations);
            Assert.Equal(80, session.Move(80, absolute: true));
        }
        finally { session.Close(); }
    }

    private static LocalCameraSession CreateCamera(LocalCameraMotorTests.FakeMotor native, MotorConfig? motorConfig = null)
    {
        var config = LocalCameraMotorTests.Configuration();
        config.MotorConfig = motorConfig ?? CreateConfig();
        return new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true), config, motorNative: native);
    }

    private static MotorConfig CreateConfig() => new()
    {
        IsUseMotor = true,
        IsCameraLinkage = true,
        SzComName = "COM792",
        RunSpeed = ConfiguredValues.RunSpeed,
        RunAcceleration = ConfiguredValues.RunAcceleration,
        Deceleration = ConfiguredValues.Deceleration,
        HomeAcceleration = ConfiguredValues.HomeAcceleration,
        HomeHightSpeed = ConfiguredValues.HomeHighSpeed,
        HomeLowSpeed = ConfiguredValues.HomeLowSpeed,
    };

    private static string LogValue(string message, string key) => Regex.Match(message, $@"\b{key}=(\S+)").Groups[1].Value;
}
