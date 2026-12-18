using ColorVision.Engine.Services.Devices.Camera.Local;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class AutoFocusVidHistoryTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"cv-vid-{Guid.NewGuid():N}.db");
    private readonly TestClock clock = new();
    private readonly JObject map = JObject.Parse("""{"a":0,"b":0,"c":1,"d":10}""");
    private static readonly LocalAutoFocusSettings Enabled = LocalCameraMotorTests.Settings() with { UseUniqueAutoFocusPosition = true };

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now = new(2026, 12, 17, 23, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // Each call opens a new store, as after a restart.
    private LocalAutoFocusResult Finish(int target = 500, int? actual = null, string camera = "camera-A",
        LocalAutoFocusSettings? settings = null, JObject? calibration = null, CancellationToken token = default) =>
        new AutoFocusVidHistory(path, clock).ResolveAndRecord(camera, settings ?? Enabled,
            new(target, 123, 27, 500) { ActualPosition = actual }, calibration ?? map, token);

    [Fact]
    public void OffKeepsRepeatedReadbacksAndSavesBothOffsetsAndFinalVid()
    {
        var off = Enabled with { UseUniqueAutoFocusPosition = false };
        Assert.Equal(504, Finish(actual: 504, settings: off).ResultPosition);
        Assert.Equal(504, Finish(actual: 504, settings: off).ResultPosition);
        var result = Finish(actual: 504);
        Assert.Equal(500, result.Position);
        Assert.Equal(504, result.MotorPosition);
        Assert.Equal(505, result.ResultPosition);
        Assert.Equal(515, result.VidPosition);

        using var db = new SqliteConnection($"Data Source={path};Pooling=False;Mode=ReadOnly");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT * FROM AutoFocusVid ORDER BY rowid";
        using var row = cmd.ExecuteReader();
        Assert.Equal("VidMm", row.GetName(row.FieldCount - 1));
        for (int i = 0; i < 3; i++)
        {
            Assert.True(row.Read());
            int offset = i == 2 ? 1 : 0;
            Assert.Equal((long)offset, row["Enabled"]);
            Assert.Equal(500L, row["TargetPosition"]);
            Assert.Equal(504L, row["ActualPosition"]);
            Assert.Equal(4L, row["ReadbackOffset"]);
            Assert.Equal(504L, row["SourcePosition"]);
            Assert.Equal(514d, row["OriginalVidMm"]);
            Assert.Equal(504L + offset, row["ResultPosition"]);
            Assert.Equal((long)offset, row["OffsetPulses"]);
            Assert.Equal((double)offset, row["VidOffsetMm"]);
            Assert.Equal(514d + offset, row["VidMm"]);
        }
        Assert.False(row.Read());
    }

    [Fact]
    public void NearestPositionsArePerCameraAndExpireIndividuallyAfter24Hours()
    {
        Assert.Equal(500, Finish().ResultPosition);
        clock.Now = clock.Now.AddHours(23);
        Assert.Equal(500, Finish(camera: "camera-b").ResultPosition);
        Assert.Equal(501, Finish(camera: "CAMERA-A").ResultPosition);
        Assert.Equal(499, Finish().ResultPosition);
        Assert.Equal(502, Finish().ResultPosition);
        Assert.Equal(498, Finish().ResultPosition);
        clock.Now = clock.Now.AddHours(1);
        Assert.Equal(500, Finish().ResultPosition);
        Assert.Equal(503, Finish().ResultPosition);
        Assert.Equal(501, Finish(camera: "camera-b").ResultPosition);
    }

    [Theory]
    [InlineData(0, 0, 2, 1, 2)]
    [InlineData(1000, 998, 1000, 999, 998)]
    [InlineData(int.MaxValue, int.MaxValue - 2, int.MaxValue, int.MaxValue - 1, int.MaxValue - 2)]
    [InlineData(int.MinValue, int.MinValue, int.MinValue + 2, int.MinValue + 1, int.MinValue + 2)]
    public void StaysInsideScanEvenAtIntegerLimitsAndCyclesOldestOffsets(int target, int min, int max, int next, int last)
    {
        var settings = Enabled with { Minimum = min, Maximum = max };
        Assert.Equal(target, Finish(target, settings: settings).ResultPosition);
        Assert.Equal(next, Finish(target, settings: settings).ResultPosition);
        Assert.Equal(last, Finish(target, settings: settings).ResultPosition);
        Assert.Equal(target, Finish(target, settings: settings).ResultPosition);
        Assert.Equal(next, Finish(target, settings: settings).ResultPosition);
        Assert.Equal(target, Finish(target, settings: settings with { UseUniqueAutoFocusPosition = false }).ResultPosition);
    }

    [Fact]
    public void DistinctPositionsWithEqualVidAreNotMoved()
    {
        Assert.Equal(510, Finish().VidPosition);
        var updated = JObject.Parse("""{"a":0,"b":0,"c":1,"d":9}""");
        var next = Finish(501, calibration: updated);
        Assert.Equal(501, next.ResultPosition);
        Assert.Equal(510, next.VidPosition);
        var repeated = Finish(501, calibration: updated);
        Assert.Equal(502, repeated.ResultPosition);
        Assert.Equal(511, repeated.VidPosition);
    }

    [Fact]
    public void ConversionFailureDoesNotReselectOrReserveAnotherPoint()
    {
        var pole = JObject.Parse("""{"a":0,"b":1,"c":-501,"d":0}""");
        Assert.Equal(500, Finish(calibration: pole).ResultPosition);
        Assert.Throws<InvalidOperationException>(() => Finish(calibration: pole));
        Assert.Equal(501, Finish().ResultPosition);
    }

    [Fact]
    public void NeverCrossesTheCalibrationSplitEvenIfTheOtherSideIsCloser()
    {
        var split = JObject.Parse("""
            {"VidNewVision":{"positionValue":500,
             "shortSighted":{"a":0,"b":0,"c":1,"d":10},
             "longSighted":{"a":0,"b":0,"c":-1,"d":0}}}
            """);
        var limits = Enabled with { Minimum = 498, Maximum = 503 };
        LocalAutoFocusResult Run(int target, int actual) => Finish(target, actual, settings: limits, calibration: split);
        Assert.Equal(510, Run(501, 500).VidPosition);
        Assert.Equal(499, Run(501, 500).ResultPosition);
        Assert.Equal(498, Run(501, 500).ResultPosition);
        Assert.Equal(500, Run(501, 500).ResultPosition);
        Assert.Equal(499, Run(501, 500).ResultPosition);
        Assert.Equal(-501, Run(500, 501).VidPosition);
        Assert.Equal(-502, Run(500, 501).VidPosition);
        Assert.Equal(-503, Run(500, 501).VidPosition);
        Assert.Equal(-501, Run(500, 501).VidPosition);
        Assert.Equal(-502, Run(500, 501).VidPosition);
    }

    [Fact]
    public void ExhaustionReappliesOldestSignedOffsetToCurrentSourceAndRefreshesItsAge()
    {
        var settings = Enabled with { Minimum = 500, Maximum = 509 };
        for (int offset = 0; offset <= 9; offset++)
        {
            Assert.Equal(500 + offset, Finish(500, settings: settings).ResultPosition);
            clock.Now = clock.Now.AddMinutes(1);
        }
        for (int offset = 0; offset < 8; offset++)
        {
            Assert.Equal(500 + offset, Finish(500, settings: settings).ResultPosition);
            clock.Now = clock.Now.AddMinutes(1);
        }
        // +8 now has the earliest last use. The previous result was 508, but the new origin is 501.
        Assert.Equal(509, Finish(501, settings: settings).ResultPosition);
        Assert.Equal(509, Finish(500, settings: settings).ResultPosition);
        Assert.Equal(500, Finish(500, settings: settings).ResultPosition);
    }

    [Fact]
    public void SelectedPositionIsIndependentOfZeroVid()
    {
        var zero = JObject.Parse("""{"a":0,"b":0,"c":1,"d":-501}""");
        Assert.Equal(-1, Finish(calibration: zero).VidPosition);
        var repeated = Finish(calibration: zero);
        Assert.Equal(501, repeated.ResultPosition);
        Assert.Equal(0, repeated.VidPosition);
    }

    [Fact]
    public void SkipsOldOffsetsThatWouldLeaveTheCurrentRange()
    {
        var settings = Enabled with { Minimum = 500, Maximum = 503 };
        for (int offset = 0; offset < 4; offset++)
            Assert.Equal(500 + offset, Finish(500, settings: settings).ResultPosition);
        Assert.Equal(500, Finish(500, settings: settings).ResultPosition);
        // +1 is the oldest offset, but the new source is already at the upper limit.
        Assert.Equal(503, Finish(503, settings: settings).ResultPosition);
        Assert.Equal(501, Finish(500, settings: settings).ResultPosition);
    }

    [Fact]
    public void UnwritableHistoryDoesNotBlockStandardFocusButCannotPromiseAUniquePoint()
    {
        using (File.Create(path)) { }
        var history = new AutoFocusVidHistory(Path.Combine(path, "unwritable.db"));
        var sample = new LocalAutoFocusResult(500, 123, 27, 500);
        var original = history.ResolveAndRecord("cam", Enabled with { UseUniqueAutoFocusPosition = false }, sample, map, default);
        Assert.Equal(500, original.ResultPosition);
        Assert.Equal(510, original.VidPosition);
        Assert.ThrowsAny<IOException>(() => history.ResolveAndRecord("cam", Enabled, sample, map, default));
    }

    [Fact]
    public void CanceledFocusDoesNotReserveAnyPoint()
    {
        Assert.Throws<OperationCanceledException>(() => Finish(token: new CancellationToken(true)));
        Assert.False(File.Exists(path));
        Assert.Equal(500, Finish().ResultPosition);
    }

    [Fact]
    public async Task ConcurrentReservationsCannotReturnTheSamePoint()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => Finish())));
        Assert.Equal(new[] { 498, 499, 500, 501, 502, 503 }, results.Select(r => r.ResultPosition).Order());
    }

    public void Dispose() => File.Delete(path);
}
