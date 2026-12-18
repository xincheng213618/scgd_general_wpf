using ColorVision.Core;
using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Camera.Diagnostics;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Video;
using cvColorVision;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public sealed class FocusAnalysisTests
{
    private static readonly FocusScan Scan = new(100, 500, 100, 3, 10, 1, default);

    private static FocusSample[] Measure(FocusScan scan, Func<int, int, (double V, double T, double L, double C)> scores) =>
        (from round in Enumerable.Range(1, scan.Rounds)
         from index in Enumerable.Range(0, scan.Points)
         let position = checked((int)(scan.Start + (long)index * scan.Step))
         let score = scores(index, round - 2)
         select new FocusSample(round, position, position, score.V, score.T, score.L, score.C)).ToArray();

    [Fact]
    public void SteepRepeatablePeakBeatsQuieterFlatCurveAndGuidesAnIndependentFineScan()
    {
        var scan = new FocusScan(350000, 400000, 10000, 3, 150, 1, default) { AutoRefine = true };
        // Synthetic curves with known peak gaps and pooled noise. Each pass adds -σ, 0, +σ.
        var samples = Measure(scan, (i, offset) =>
        {
            double Score(double gap, double contrast) =>
                (i switch { 0 => 1.5, 1 => 2, 2 => 2 - gap, 3 => 1.4, 4 => 1.2, _ => 1 }) + offset * gap / contrast;
            return (Score(.1413, 475.85), Score(.3025, 485.62), Score(.3682, 266.67), Score(.031, 579.44));
        });
        var single = FocusAnalysis.Calculate(scan with { AutoRefine = false }, samples);
        Assert.Equal(EvaFunc.Laplace, Assert.Single(single.Recommendations).Method);
        var coarse = FocusAnalysis.Calculate(scan, samples);
        Assert.Empty(coarse.Recommendations);
        Assert.All(coarse.Curves, c => Assert.Equal(EngineLocalization.Get("FocusAnalysis_Candidate"), coarse.GetVerdict(c)));
        var fine = Assert.IsType<FocusScan>(coarse.FineScan);
        Assert.Equal((350000, 370000, 1000, 21, 63), (fine.Start, fine.LastTarget, fine.Step, fine.Points, fine.Frames));
        Assert.False(fine.AutoRefine);

        var fresh = Measure(fine, (i, _) =>
        {
            double distance = Math.Abs(i - 10) / 10d;
            // CalResol has the sharpest *local* shape, but only a tiny change on the full scale.
            return (2 - .5 * distance, 2 - distance, 2 - .7 * distance, i == 10 ? 2 : 1.99);
        });
        var final = FocusAnalysis.Calculate(fine, fresh, coarse);
        Assert.Same(coarse, final.Coarse);
        Assert.Same(fresh, final.Samples);
        Assert.Null(final.FineScan);
        Assert.Equal(EvaFunc.Tenengrad, Assert.Single(final.Recommendations).Method);
        var quiet = final.Curves.Single(c => c.Method == EvaFunc.CalResol);
        Assert.Equal(.01, quiet.RelativeDrop, 10);
        Assert.Equal(.99, quiet.Normalized[9], 10);
        Assert.Throws<ArgumentException>(() => FocusAnalysis.Calculate(fine with { Gain = 2 }, fresh, coarse));
    }

    [Fact]
    public void FineStepAdaptsToNoiseAndKeepsBothAdjacentCandidatesInsideTheMeasuredRange()
    {
        var scan = Scan with { AutoRefine = true, Start = -265, End = 199, Roi = new RoiRect(1, 2, 5, 7) };
        var data = Measure(scan, (i, z) => (i == 1 ? 60 + z : 10 + z, i == 2 ? 60 + z : 10 + z, 0, 0));
        var coarse = FocusAnalysis.Calculate(scan, data);
        var fine = Assert.IsType<FocusScan>(coarse.FineScan);
        Assert.Equal((-265, 35, 20), (fine.Start, fine.LastTarget, fine.Step));
        Assert.Equal(scan.Roi, fine.Roi);
        Assert.Equal((scan.Exposure, scan.Gain, scan.Rounds), (fine.Exposure, fine.Gain, fine.Rounds));
        // The coarse peaks are adjacent. The first method shifts past its own bracket. The last
        // two were flat in the coarse scan, so a convincing local shape cannot qualify them.
        var final = FocusAnalysis.Calculate(fine, Measure(fine, (i, _) =>
            (i == 12 ? 60 : 10, i == 10 ? 60 : 10, i == 5 ? 8 : 1, i == 0 ? 9 : 1)), coarse);
        Assert.Equal(new string?[] { "PeakMoved", null, "CoarseRejected", "Boundary" }, final.Curves.Select(c => c.Warning));
        Assert.Equal(EvaFunc.Tenengrad, Assert.Single(final.Recommendations).Method);
    }

    [Fact]
    public void NoRefinementWhenTheCoarseScanDoesNotBracketOneReliableRegion()
    {
        var scan = Scan with { AutoRefine = true };
        void Skip(FocusScan plan, FocusSample[] samples, string reason)
        {
            var result = FocusAnalysis.Calculate(plan, samples);
            Assert.Null(result.FineScan);
            Assert.Empty(result.Recommendations);
            Assert.Equal(reason, result.RefinementIssue);
            Assert.Equal(EngineLocalization.Get("FocusAnalysis_" + reason), result.RecommendationText);
        }
        Skip(scan, Measure(scan, (i, _) => (i, 5 - i, 1, 1)), "NoCandidate");
        Skip(scan, Measure(scan, (i, _) => (i == 1 ? 2 : 1, i == 3 ? 2 : 1, 1, 1)), "SeparatePeaks");
        var unordered = Measure(scan, (i, _) => (i == 2 ? 2 : 1, 0, 0, 0));
        unordered[0] = unordered[0] with { Readback = unordered[1].Readback };
        Skip(scan, unordered, "Unordered");
        var unit = scan with { Start = 0, End = 4, Step = 1 };
        Skip(unit, Measure(unit, (i, _) => (i == 2 ? 2 : 1, 0, 0, 0)), "MinimumStep");
        var full = scan with { Start = 0, End = 49900, Rounds = 20 };
        Skip(full, Measure(full, (i, _) => (i == 2 ? 2 : 1, 0, 0, 0)), "FrameBudget");
    }

    [Fact]
    public void BothActualEndpointsAreNamedAndAStalledFineScanCannotRecommendTheCoarseWinner()
    {
        var scan = new FocusScan(365237, 382525, 1100, 3, 150, 1, default) { AutoRefine = true };
        var coarse = FocusAnalysis.Calculate(scan, Measure(scan, (i, _) => (i, 20 - i, i == 9 ? 2 : 1, 0)));
        Assert.Equal(381737, coarse.Scan.LastTarget);
        Assert.Equal(EngineLocalization.Get("FocusAnalysis_RightBoundary"), coarse.GetVerdict(coarse.Curves[0]));
        Assert.Equal(EngineLocalization.Get("FocusAnalysis_LeftBoundary"), coarse.GetVerdict(coarse.Curves[1]));
        var fine = Assert.IsType<FocusScan>(coarse.FineScan);
        var data = Measure(fine, (i, _) => (i, 30 - i, i == 10 ? 2 : 1, 0));
        data[1] = data[1] with { Readback = data[0].Readback };
        var final = FocusAnalysis.Calculate(fine, data, coarse);
        Assert.Equal("Travel", final.Curves[2].Warning);
        Assert.Empty(final.Recommendations);
        Assert.Empty(coarse.Recommendations);
    }

    [Theory]
    [InlineData(0, 159, 37, 3)]
    [InlineData(-250000, 250000, 1011, 20)]
    [InlineData(int.MinValue, int.MaxValue, 1000000000, 3)]
    public void AutomaticGridIsIntegralBoundedAndWithinTheCombinedFrameBudget(int start, int end, int step, int rounds)
    {
        var scan = new FocusScan(start, end, step, rounds, 100, 1, default) { AutoRefine = true };
        scan.Validate(start, end);
        var data = Measure(scan, (i, _) => (i == 2 ? 2 : 1, 1, 1, 1));
        var coarse = FocusAnalysis.Calculate(scan, data);
        var fine = Assert.IsType<FocusScan>(coarse.FineScan);
        Assert.InRange(fine.Step, 1, step - 1);
        Assert.InRange(fine.Start, scan.Start, coarse.Curves[0].Peak - 1);
        Assert.InRange(fine.LastTarget, coarse.Curves[0].Peak + 1, scan.LastTarget);
        Assert.Equal(fine.LastTarget, fine.End);
        Assert.InRange(fine.Frames + scan.Frames, 1, 10000);
    }

    [Fact]
    public async Task SameFrameHasSameScoreInVideoMotorPreviewAndFocusForEachPersistedMethod()
    {
        const int width = 49, height = 21, stride = width * 6;
        using var image = OpenCVMediaHelper.AllocateHImage(width, height, 3, 16);
        var bytes = new byte[height * stride];
        new Random(142).NextBytes(bytes);
        Marshal.Copy(bytes, 0, image.pData, bytes.Length);
        using var preview = LocalFlowFrame.Allocate(new LocalFrameMetadata { Width = width, Height = height, SourceBpp = 16, Channels = 3 }, bytes.Length, 0);
        using var raw = preview.Acquire();
        Marshal.Copy(bytes, 0, raw.RawPointer, bytes.Length);
        var frame = new LocalAutoFocusFrame(image.pData, width, height, 16, 3, true);
        var roi = new RoiRect(3, 4, 41, 16);
        foreach (var (method, algorithm) in new[] { (EvaFunc.Variance, FocusAlgorithm.Variance),
            (EvaFunc.Tenengrad, FocusAlgorithm.Tenengrad), (EvaFunc.Laplace, FocusAlgorithm.Laplacian),
            (EvaFunc.CalResol, FocusAlgorithm.CalResol) })
        {
            Assert.Equal(frame.Score(method), MotorPreviewScore.Measure(preview, 123, method, sourceIsRgb: true).Score);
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
        Assert.Equal(bytes, raw.CopyRawToArray());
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
    public void SharedPeakCanHaveASingleWinnerWhenRelativeDropBreaksTheTie()
    {
        double[] sharp = [0, 2, 10, 4, 0], broad = [0, 6, 10, 8, 0];
        var data = (from pass in Enumerable.Range(1, Scan.Rounds)
                    from i in Enumerable.Range(0, Scan.Points)
                    select new FocusSample(pass, 100 + 100 * i, 102 + 100 * i, sharp[i], broad[i] * 1000, 1, i / 4d)).ToArray();
        var analysis = FocusAnalysis.Calculate(Scan, data);
        var best = Assert.Single(analysis.Recommendations);
        var other = analysis.Curves.Single(c => c.Method == EvaFunc.Tenengrad);
        Assert.Equal(EvaFunc.Variance, best.Method);
        Assert.Equal(best.Peak, other.Peak);
        Assert.Equal(EngineLocalization.Get("FocusAnalysis_NoScatter"), best.ContrastText);
        Assert.Equal(best.ContrastText, other.ContrastText);
        Assert.Equal(0.6.ToString("P2"), best.RelativeDropText);
        Assert.Equal(0.2.ToString("P2"), other.RelativeDropText);
        Assert.Equal(EngineLocalization.Get("FocusAnalysis_Best"), analysis.GetVerdict(best));
        Assert.Equal(EngineLocalization.Get("FocusAnalysis_Eligible"), analysis.GetVerdict(other));
        Assert.Contains(string.Format(EngineLocalization.Get("FocusAnalysis_SamePeak"), 2, 300), analysis.RecommendationText);
        Assert.Contains(best.RelativeDropText, analysis.RecommendationText);
        Assert.All(analysis.Curves.Where(c => c.Warning != null), c => Assert.Equal("—", c.RelativeDropText));
    }

    [Fact]
    public void TiedMethodsCanPeakAtDifferentMotorTargets()
    {
        double[] first = [0, 5, 10, 5, 0], second = [5, 10, 5, 2, 0];
        var data = (from pass in Enumerable.Range(1, Scan.Rounds)
                    from i in Enumerable.Range(0, Scan.Points)
                    select new FocusSample(pass, 100 + 100 * i, 100 + 100 * i, first[i], second[i], 1, 1)).ToArray();
        var analysis = FocusAnalysis.Calculate(Scan, data);
        Assert.Equal(2, analysis.Recommendations.Length);
        Assert.All(analysis.Recommendations, c => Assert.Equal(EngineLocalization.Get("FocusAnalysis_Tied"), analysis.GetVerdict(c)));
        Assert.Contains(analysis.RecommendedMethods, analysis.RecommendationText);
        Assert.Contains(EngineLocalization.Get("FocusAnalysis_DifferentPeaks"), analysis.RecommendationText);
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
        Assert.Equal(EngineLocalization.Get("FocusAnalysis_None"), analysis.RecommendationText);
        Assert.Equal(new[] { "Flat", "Boundary", "Multiple", "Weak" }, analysis.Curves.Select(c => c.Warning));
        Assert.Throws<ArgumentException>(() => FocusAnalysis.Calculate(Scan, data[..^1]));
    }
}
