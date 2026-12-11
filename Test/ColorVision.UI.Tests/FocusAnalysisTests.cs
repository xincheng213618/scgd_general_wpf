using ColorVision.Core;
using ColorVision.Engine.Services.Devices.Camera.Diagnostics;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Video;
using cvColorVision;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public sealed class FocusAnalysisTests
{
    private static readonly FocusScan Scan = new(100, 500, 100, 3, 10, 1, default);

    [Fact]
    public async Task SameFrameHasSameScoreInVideoAndFocusForEachPersistedMethod()
    {
        const int width = 49, height = 21, stride = width * 6;
        using var image = OpenCVMediaHelper.AllocateHImage(width, height, 3, 16);
        var bytes = new byte[height * stride];
        new Random(142).NextBytes(bytes);
        Marshal.Copy(bytes, 0, image.pData, bytes.Length);
        var frame = new LocalAutoFocusFrame(image.pData, width, height, 16, 3, true);
        var roi = new RoiRect(3, 4, 41, 16);
        foreach (var (method, algorithm) in new[] { (EvaFunc.Variance, FocusAlgorithm.Variance),
            (EvaFunc.Tenengrad, FocusAlgorithm.Tenengrad), (EvaFunc.Laplace, FocusAlgorithm.Laplacian),
            (EvaFunc.CalResol, FocusAlgorithm.CalResol) })
        {
            var result = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var video = new CameraFocusFrameProcessor(value => result.TrySetResult(value.Articulation));
            video.SubmitFrame(image.pData, bytes.Length, width, height, 3, 16, stride,
                new CameraFocusFrameRequest(algorithm, roi, SourceIsRgb: true));
            double score = frame.Score(method, roi);
            Assert.True(score > 0);
            Assert.Equal(score, await result.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        var after = new byte[bytes.Length];
        Marshal.Copy(image.pData, after, 0, after.Length);
        Assert.Equal(bytes, after);
    }

    [Fact]
    public void OneExposurePerPositionPerPassAndNoFurtherMoveAfterStop()
    {
        var motor = new LocalCameraMotorTests.FakeMotor { Position = 75 };
        using var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), new CameraBackendState(true),
            LocalCameraMotorTests.Configuration("COM879"), motorNative: motor);
        session.Open("camera", TakeImageMode.Measure_Normal, 8);
        using var frame = OpenCVMediaHelper.AllocateHImage(20, 10, 1, 8);
        int exposures = 0;
        motor.OnPreview = callback =>
        {
            exposures++;
            var bytes = Enumerable.Range(0, 200).Select(i => (byte)(i % 20 < 10 ? 0 : 200 - Math.Abs(300 - motor.Position) / 2)).ToArray();
            Marshal.Copy(bytes, 0, frame.pData, bytes.Length);
            callback!(new(frame.pData, 20, 10, 8, 1));
        };
        Assert.Throws<ArgumentException>(() => session.AnalyzeFocus(Scan with { End = 1200 }, default, (_, _) => { }));
        Assert.Equal(0, motor.Moves);
        var analysis = session.AnalyzeFocus(Scan, default, (_, _) => { });
        Assert.Equal(Scan.Frames, exposures);
        Assert.Equal(75, motor.Position);
        Assert.All(analysis.Samples.Where(p => p.Position == 300), p =>
        {
            Assert.Equal(10000, p.Variance);
            Assert.Equal(64000, p.Tenengrad);
            Assert.Equal(80, p.Laplace);
            Assert.Equal(1, p.CalResol);
        });
        Assert.Equal("Flat", analysis.Curves.Single(c => c.Method == EvaFunc.CalResol).Warning);
        Assert.Equal(2, analysis.Recommendations.Length);
        Assert.All(analysis.Recommendations, c => Assert.Equal(300, c.Peak));
        var stuck = analysis.Samples.Select(s => s with { Readback = 100 }).ToArray();
        Assert.Empty(FocusAnalysis.Calculate(Scan, stuck).Recommendations);
        using var stop = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => session.AnalyzeFocus(Scan, stop.Token, (_, _) => stop.Cancel()));
        Assert.Equal(100, motor.Position);
        Assert.Equal(Scan.Frames + 1, exposures);
    }

    [Fact]
    public void FlatEdgeCompetingAndUnresolvedPeaksDoNotWinEvenAtLargeScale()
    {
        var data = (from pass in Enumerable.Range(1, 3)
                    from i in Enumerable.Range(0, 5)
                    select new FocusSample(pass, 100 + 100 * i, 102 + 100 * i, 1, i * 1e8,
                        new double[] { 0, 10, 3, 9, 0 }[i], (pass + (i == 2 ? 0.1 : 0)) / 4)).ToArray();
        var analysis = FocusAnalysis.Calculate(Scan, data);
        Assert.Empty(analysis.Recommendations);
        Assert.Equal(new[] { "Flat", "Boundary", "Multiple", "Weak" }, analysis.Curves.Select(c => c.Warning));
        Assert.Throws<ArgumentException>(() => FocusAnalysis.Calculate(Scan, data[..^1]));
    }
}
