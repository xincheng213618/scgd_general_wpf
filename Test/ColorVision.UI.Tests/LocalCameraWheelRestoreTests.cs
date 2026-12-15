using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.Devices.Camera.Local;
using cvColorVision;
using System.IO;
using System.Runtime.CompilerServices;

namespace ColorVision.UI.Tests;

public sealed class LocalCameraWheelRestoreTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void DisabledRestoreOrNonSerialWheelRunsCaptureOnceWithoutQueryingHardware(bool restore, bool serial)
    {
        var device = (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));
        device.Config = new ConfigCamera
        {
            CameraMode = CameraMode.CV_MODE,
            CFW = new() { IsUseCFW = true, IsCOM = serial, SzComName = "COM32", BaudRate = 9600, RestorePositionAfterCapture = restore }
        };
        int captures = 0;
        LocalCameraWheelRestore.Run(device, IntPtr.Zero, null, () => captures++);
        Assert.Equal(1, captures);
    }

    [Theory]
    [InlineData(9, 9)] // Spectra
    [InlineData(2, 9)] // The controller last reported the ND wheel.
    [InlineData(6, 6)] // The original position is itself a camera filter.
    public void ExposureAndCaptureRestoreOnlyTheCameraWheelAndVerifyItsPosition(int observed, int expected)
    {
        int current = observed;
        int? lastRead = null;
        List<int> moves = [];
        int Read() { lastRead = current; return current; }
        void Move(int port) { lastRead = null; moves.Add(port); current = port; }

        LocalCameraWheelRestore.Run(Read, Move, () =>
        {
            Assert.Equal(observed, lastRead);
            foreach (int port in new[] { 5, 6, 7, 5 }) Move(port);
        }, port => LocalCameraWheelRestore.SelectReturnPort(port, 12, 5, [5, 6, 7], (start, end) =>
        {
            Assert.Equal(2, observed);
            Assert.Equal((5, 12), (start, end));
            return 9;
        }));

        Assert.Equal(new[] { 5, 6, 7, 5, expected }, moves);
        Assert.Equal(expected, lastRead);
    }

    [Fact]
    public void SplitHoleBelongsToSecondWheelAndFirstWheelCanRestorePortZero()
    {
        Assert.Equal(5, LocalCameraWheelRestore.SelectReturnPort(5, 12, 5, [5, 6, 7],
            (_, _) => throw new InvalidOperationException("The current position is already known.")));
        Assert.Equal(0, LocalCameraWheelRestore.SelectReturnPort(5, 12, 5, [1, 2, 4], (start, end) =>
        {
            Assert.Equal((0, 5), (start, end));
            return 0;
        }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(4)]
    [InlineData(12)]
    public void MissingOrInvalidCameraWheelHistoryPreventsCaptureAndMovement(int? previous)
    {
        bool captured = false, moved = false;
        Assert.Throws<InvalidOperationException>(() => LocalCameraWheelRestore.Run(() => 2, _ => moved = true,
            () => captured = true, port => LocalCameraWheelRestore.SelectReturnPort(port, 12, 5, [5, 6, 7], (_, _) => previous)));
        Assert.False(captured);
        Assert.False(moved);
    }

    [Theory]
    [InlineData(9, 4, 5, 6)]
    [InlineData(9, 5, 6, 12)]
    [InlineData(9, -1, 1, 2)]
    [InlineData(-1, 5, 6, 7)]
    [InlineData(12, 5, 6, 7)]
    public void InvalidPortsOrChannelsSpanningBothWheelsCannotSelectAReturnPosition(int observed, int x, int y, int z)
    {
        Assert.Throws<InvalidOperationException>(() =>
            LocalCameraWheelRestore.SelectReturnPort(observed, 12, 5, [x, y, z], (_, _) => 9));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(12)]
    [InlineData(null)]
    public void InvalidOrUnreadableInitialPositionPreventsCaptureAndMovement(int? observed)
    {
        bool captured = false, moved = false;
        var error = Record.Exception(() => LocalCameraWheelRestore.Run(() => observed ?? throw new TimeoutException(),
            _ => moved = true, () => captured = true));
        Assert.NotNull(error);
        Assert.False(captured);
        Assert.False(moved);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(12)]
    public void AnInvalidResolvedTargetCannotStartCapture(int target)
    {
        bool captured = false, moved = false;
        Assert.Throws<InvalidOperationException>(() =>
            LocalCameraWheelRestore.Run(() => 2, _ => moved = true, () => captured = true, _ => target));
        Assert.False(captured);
        Assert.False(moved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedOrCanceledCaptureRestoresPositionAndPreservesTheOriginalException(bool canceled)
    {
        Exception failure = canceled ? new OperationCanceledException() : new IOException("Capture failed");
        int current = 9;
        var error = Record.Exception(() => LocalCameraWheelRestore.Run(() => current, port => current = port, () =>
        {
            current = 7;
            throw failure;
        }));
        Assert.Same(failure, error);
        Assert.Equal(9, current);
    }

    [Fact]
    public void RestoreFailureDoesNotHideCaptureFailure()
    {
        var capture = new IOException("Capture failed");
        var restore = new TimeoutException("Restore failed");
        int current = 9;
        var error = Assert.Throws<AggregateException>(() => LocalCameraWheelRestore.Run(() => current, _ => throw restore, () =>
        {
            current = 7;
            throw capture;
        }));
        Assert.Contains(capture, error.Flatten().InnerExceptions);
        Assert.Contains(error.Flatten().InnerExceptions, failure => ReferenceEquals(restore, failure.GetBaseException()));
    }

    [Fact]
    public void AcknowledgedMoveWithWrongReadbackFailsTheCapture()
    {
        int current = 9;
        int? requested = null;
        Assert.Throws<InvalidOperationException>(() =>
            LocalCameraWheelRestore.Run(() => current, target => requested = target, () => current = 7));
        Assert.Equal(9, requested);
    }
}
