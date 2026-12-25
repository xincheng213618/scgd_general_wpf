using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras.Configs;

namespace ColorVision.UI.Tests;

public class LocalAutoFocusSearchTests
{
    [Theory]
    [InlineData(360000, 400000, 356000, 360000, "Lower")]
    [InlineData(350000, 400000, 356000, 356000, "None")]
    [InlineData(350000, 400000, 405000, 400000, "Upper")]
    public void FocusBoundaryUsesSelectedTargetBeforeMotorReadback(int lower, int upper, int peak, int expected, string boundary)
    {
        var settings = LocalCameraMotorTests.Settings() with
        {
            Minimum = lower, Maximum = upper, InitialStep = 10000, FineStep = 2000, Reduction = 0.5, StopStep = 200
        };
        var result = LocalAutoFocusSearch.Run(settings, (position, _) => 10000 - Math.Pow((position - peak) / 1000d, 2), (_, _) => { });
        var withReadback = result with { ActualPosition = expected == lower ? lower + 4 : lower };
        Assert.Equal(expected, withReadback.Position);
        Assert.Equal(boundary, withReadback.Boundary.ToString());
    }

    [Theory]
    [InlineData(-1, 400, "Lower")]
    [InlineData(1, 600, "Upper")]
    public void FineFocusReportsTheLimitOfItsOwnSearchWindow(int direction, int expected, string boundary)
    {
        var settings = LocalCameraMotorTests.Settings() with { FineOnly = true };
        var result = LocalAutoFocusSearch.Run(settings, (position, _) => 2000 + direction * position,
            (_, _) => { }, initialPosition: 500);
        Assert.Equal(expected, result.Position);
        Assert.Equal(boundary, result.Boundary.ToString());
    }

    [Theory]
    [InlineData(FindFuncModel.FindDichotomy)]
    [InlineData(FindFuncModel.FindMaxSearch)]
    public void SearchStaysWithinTravelAndFinishesAtTheBestSample(FindFuncModel method)
    {
        var samples = new List<(int Position, double Score)>();
        int finalPosition = -1;
        var result = LocalAutoFocusSearch.Run(LocalCameraMotorTests.Settings(method), (position, remaining) =>
        {
            Assert.InRange(position, 0, 1000);
            Assert.InRange(remaining, 1, 10000);
            Assert.DoesNotContain(samples, point => point.Position == position);
            double score = 1000000 - Math.Pow(position - 463, 2);
            samples.Add((position, score));
            return score;
        }, (position, _) => finalPosition = position);
        Assert.Equal(result.Position, finalPosition);
        Assert.Equal(samples.Max(point => point.Score), result.Score);
        Assert.InRange(Math.Abs(result.Position - 463), 0, 1);
    }

    [Theory]
    [InlineData(480, 480)]
    [InlineData(-10, 0)]
    [InlineData(1010, 1000)]
    public void LocalPeakSearchStartsFromCurrentPositionWithinTheTemplateRange(int initialPosition, int expectedStart)
    {
        var positions = new List<int>();
        var result = LocalAutoFocusSearch.Run(LocalCameraMotorTests.Settings(FindFuncModel.FindDichotomy), (position, _) =>
        {
            positions.Add(position);
            return 1000000 - Math.Pow(position - 463, 2);
        }, (_, _) => { }, initialPosition: initialPosition);
        Assert.Equal(expectedStart, positions[0]);
        Assert.Equal(positions.Count, positions.Distinct().Count());
        Assert.InRange(Math.Abs(result.Position - 463), 0, 1);
    }

    [Theory]
    [InlineData(480, 380, 580, 463)]
    [InlineData(950, 850, 1000, 973)]
    public void FineFocusSamplesOnlyTheNeighborhoodOfTheCurrentPosition(int current, int minimum, int maximum, int peak)
    {
        var sampled = new List<int>();
        int? finalPosition = null;
        var settings = LocalCameraMotorTests.Settings() with { FineOnly = true };
        var result = LocalAutoFocusSearch.Run(settings, (position, _) =>
        {
            sampled.Add(position);
            return 1000000 - Math.Pow(position - peak, 2);
        }, (position, _) => finalPosition = position, initialPosition: current);

        Assert.Equal(current, sampled[0]);
        Assert.All(sampled, position => Assert.InRange(position, minimum, maximum));
        Assert.InRange(Math.Abs(result.Position - peak), 0, 1);
        Assert.Equal(result.Position, finalPosition);
    }

    [Theory]
    [InlineData(108900)]
    [InlineData(109100)]
    public void FineFocusNearThePeakProbesNeighborsAndConfirmsTheFitWithoutSweeping(int peak)
    {
        const int current = 109000;
        var settings = LocalCameraMotorTests.Settings() with
        {
            FineOnly = true, Minimum = 80000, Maximum = 180000, InitialStep = 5000, FineStep = 5000,
            Reduction = 0.3, StopStep = 200
        };
        var sampled = new List<int>();
        var result = LocalAutoFocusSearch.Run(settings, (position, _) =>
        {
            sampled.Add(position);
            return 100000000 - Math.Pow(position - peak, 2);
        }, (_, _) => { }, initialPosition: current);

        Assert.Equal([current, current + 1500, current - 1500, peak, peak - 200, peak + 200], sampled);
        Assert.Equal(peak, result.Position);
    }

    [Fact]
    public void FineFocusOutsideTheTemplateRangeDoesNotMoveOrSample()
    {
        var settings = LocalCameraMotorTests.Settings() with { FineOnly = true };
        Assert.Throws<InvalidOperationException>(() => LocalAutoFocusSearch.Run(settings,
            (_, _) => throw new Xunit.Sdk.XunitException("Sample started outside the template range."),
            (_, _) => throw new Xunit.Sdk.XunitException("Move started outside the template range."),
            initialPosition: 1001));
    }

    [Theory]
    [InlineData(1001, 0, 0, true)]
    [InlineData(1000, 0, 0, false)]
    [InlineData(990, 0, 1, true)]
    [InlineData(989.99, 0, 1, false)]
    [InlineData(995, 0, 0.5, true)]
    [InlineData(994.99, 0, 0.5, false)]
    [InlineData(990, 990, 1, false)]
    [InlineData(991, 995, 1, false)]
    [InlineData(0, 0, 100, false)]
    public void MaximumDifferenceChecksFitToleranceAndMinimumScore(double measured, double minimum, double tolerance, bool useFit)
    {
        var settings = LocalCameraMotorTests.Settings() with { MinimumScore = minimum, FitScoreTolerancePercent = tolerance };
        var finalMoves = new List<int>();
        var result = LocalAutoFocusSearch.Run(settings, (position, _) =>
        {
            // The fine grid peaks at 450 with score 1000. The fitted vertex is at 463.5.
            if (position == 463) return measured;
            return 1000 + (13.5 * 13.5 - Math.Pow(position - 463.5, 2)) / 1000;
        }, (position, _) => finalMoves.Add(position));

        var verification = Assert.IsType<LocalFocusVerification>(result.Verification);
        Assert.Equal(450, verification.ScanBestPosition);
        Assert.Equal(1000, verification.ScanBestScore);
        Assert.Equal(463, verification.Position);
        Assert.Equal(measured, verification.MeasuredScore);
        Assert.Equal(useFit ? 463 : 450, result.Position);
        Assert.Equal(useFit ? measured : 1000, result.Score);
        if (useFit) Assert.Empty(finalMoves);
        else Assert.Equal(450, Assert.Single(finalMoves));
    }

    [Theory]
    [InlineData(FocusFitMode.FullRangeQuadratic, 473, 473)]
    [InlineData(FocusFitMode.LocalFivePointQuadratic, 463, 463)]
    [InlineData(FocusFitMode.LocalFivePointQuadratic, 463, 460)]
    [InlineData(FocusFitMode.GaussianWeightedQuadratic, 463, 463)]
    [InlineData(FocusFitMode.GaussianWeightedQuadratic, 463, 460)]
    public void FitModeChangesOnlyTheQuadraticWindowAndKeepsVerification(FocusFitMode mode, int vertex, int expected)
    {
        var settings = LocalCameraMotorTests.Settings() with { MaxDiffStepOverride = 20, FitMode = mode };
        var samples = new List<int>();
        var result = LocalAutoFocusSearch.Run(settings, (position, _) =>
        {
            samples.Add(position);
            if (position == vertex && expected != vertex) return 800;
            // A drop far from the peak pulls the full-range fit away from the local parabola.
            return 1000 - Math.Pow(position - 463.5, 2) / 1000 - (position == 600 ? 350 : 0);
        }, (_, _) => { });

        Assert.Equal(Enumerable.Range(0, 11).Select(i => 100 * i)
            .Concat(Enumerable.Range(0, 11).Select(i => 400 + 20 * i)).Append(vertex), samples);
        var verification = Assert.IsType<LocalFocusVerification>(result.Verification);
        Assert.Equal(460, verification.ScanBestPosition);
        Assert.Equal(vertex, verification.Position);
        Assert.Equal(expected, result.Position);
    }

    [Theory]
    [InlineData(1, 513)]
    [InlineData(2, 519)]
    public void GaussianFitUsesPhysicalDistancesOnAnAsymmetricOffGridPeak(double sigma, int expected)
    {
        // The fine grid contains 490 and 520 plus the inserted coarse peak at 500.
        var settings = LocalCameraMotorTests.Settings() with
        {
            MaxDiffStepOverride = 30, FitMode = FocusFitMode.GaussianWeightedQuadratic, FitSigmaSteps = sigma
        };
        var result = LocalAutoFocusSearch.Run(settings,
            (p, _) => 2000 - (p < 500 ? 0.04 : 0.01) * Math.Pow(p - 500, 2), (_, _) => { });
        Assert.Equal(500, result.Verification!.ScanBestPosition);
        Assert.Equal(expected, result.Position);
    }

    [Fact]
    public void GaussianFitKeepsTheMeasuredEndpointAndRejectsInvalidWidths()
    {
        var settings = LocalCameraMotorTests.Settings() with { MaxDiffStepOverride = 30, FitMode = FocusFitMode.GaussianWeightedQuadratic };
        var result = LocalAutoFocusSearch.Run(settings, (p, _) => 1 + 1000 - p, (_, _) => { });
        Assert.Null(result.Verification);
        Assert.Equal(FocusBoundary.Lower, result.Boundary);
        Assert.Equal(0, result.Position);
        foreach (double width in new[] { 0, -1, double.NaN, double.PositiveInfinity })
            Assert.Throws<ArgumentException>(() => (settings with { FitSigmaSteps = width }).Validate());
    }

    [Fact]
    public void LocalFitUsesTheActualPositionsAroundAnOffGridCoarsePeak()
    {
        var settings = LocalCameraMotorTests.Settings() with { MaxDiffStepOverride = 30, FitMode = FocusFitMode.LocalFivePointQuadratic };
        var result = LocalAutoFocusSearch.Run(settings, (position, _) => 1000 - Math.Pow(position - 497.5, 2) / 1000, (_, _) => { });
        Assert.Equal(500, result.Verification!.ScanBestPosition);
        Assert.Equal(497, result.Position);
    }

    [Theory]
    [InlineData(0, 20, 0, "Lower")]
    [InlineData(1000, 20, 1000, "Upper")]
    [InlineData(510, 100, 500, "None")]
    public void LocalFitKeepsTheMeasuredBoundaryOrShortScan(int peak, int step, int expected, string boundary)
    {
        var settings = LocalCameraMotorTests.Settings() with { MaxDiffStepOverride = step, FitMode = FocusFitMode.LocalFivePointQuadratic };
        var result = LocalAutoFocusSearch.Run(settings, (position, _) => 2000000 - Math.Pow(position - peak, 2), (_, _) => { });
        Assert.Null(result.Verification);
        Assert.Equal(expected, result.Position);
        Assert.Equal(boundary, result.Boundary.ToString());
    }

    [Theory]
    [InlineData(18.5, 20, 18)]
    [InlineData(981.5, 980, 981)]
    public void LocalFitShiftsFiveSamplesToKeepAnInteriorPeakNearEitherEdge(double peak, int measured, int expected)
    {
        var settings = LocalCameraMotorTests.Settings() with { MaxDiffStepOverride = 20, FitMode = FocusFitMode.LocalFivePointQuadratic };
        var result = LocalAutoFocusSearch.Run(settings, (p, _) => 2000000 - Math.Pow(p - peak, 2), (_, _) => { });
        Assert.Equal(measured, result.Verification?.ScanBestPosition);
        Assert.Equal(expected, result.Position);
        Assert.Equal(FocusBoundary.None, result.Boundary);
    }

    [Theory]
    [InlineData(-1, 400, "Lower")]
    [InlineData(1, 580, "Upper")]
    [InlineData(0, 490, "None")]
    public void LocalFitMarksMonotoneFineScanEndsButCentersAnEntirelyFlatScan(int direction, int expected, string boundary)
    {
        var settings = LocalCameraMotorTests.Settings() with { MaxDiffStepOverride = 30, FitMode = FocusFitMode.LocalFivePointQuadratic };
        // First locate 500, then sweep 400..580 including the off-grid center.
        int frames = 0;
        var result = LocalAutoFocusSearch.Run(settings,
            (p, _) => ++frames <= 11 ? 1000 - Math.Abs(p - 500) : 1000 + direction * p, (_, _) => { });
        Assert.Null(result.Verification);
        Assert.Equal(expected, result.Position);
        Assert.Equal(boundary, result.Boundary.ToString());
    }

    [Theory]
    [InlineData(512, 15, 30, 70, 82, 100, 78, 99, 67, 40)] // Noisy five-point vertex at 534, resolved at seven.
    [InlineData(495, 40, 85, 100, 100, 100, 100, 100, 75, 50)]
    [InlineData(497, 70, 100, 100, 100, 100, 100, 100, 100, 62)]
    [InlineData(null, 99, 40, 99, 40, 100, 40, 99, 40, 99)]
    public void LocalFitWidensFlatPeaksOnlyAsNeededAndKeepsUnresolvedPeaks(int? candidate, params int[] scores)
    {
        var settings = LocalCameraMotorTests.Settings() with { MaxDiffStepOverride = 20, FitMode = FocusFitMode.LocalFivePointQuadratic };
        var result = LocalAutoFocusSearch.Run(settings, (p, _) =>
        {
            if (p % 20 != 0) return 100;
            return p is >= 420 and <= 580 ? scores[(p - 420) / 20] : 0;
        }, (_, _) => { });
        Assert.Equal(candidate ?? 500, result.Position);
        Assert.Equal(candidate, result.Verification?.Position);
        Assert.Equal(FocusBoundary.None, result.Boundary);
    }

    [Theory]
    [InlineData(1, 20, 99, 99, 580, 99, 580)]
    [InlineData(99, 99, 20, 1, 419, 99, 419)]
    [InlineData(1, 20, 99, 99, 580, 98, 500)]
    public void LocalFitVerifiesVerticesInTheOuterIntervals(int a, int b, int d, int e, int vertex, int measured, int expected)
    {
        var settings = LocalCameraMotorTests.Settings() with { FitMode = FocusFitMode.LocalFivePointQuadratic };
        int[] scores = [a, b, 100, d, e];
        var result = LocalAutoFocusSearch.Run(settings, (p, _) =>
        {
            if (p == vertex) return measured;
            return p is >= 400 and <= 600 ? scores[(p - 400) / 50] : 0;
        }, (_, _) => { });

        var verification = Assert.IsType<LocalFocusVerification>(result.Verification);
        Assert.Equal(500, verification.ScanBestPosition);
        Assert.Equal(vertex, verification.Position);
        Assert.Equal(measured, verification.MeasuredScore);
        Assert.Equal(expected, result.Position);
    }

    [Theory]
    [InlineData(99, 20, 100, 20, 99)]
    [InlineData(1, 1, 100, 99, 99)]
    [InlineData(99, 99, 100, 1, 1)]
    public void LocalFitRejectsConvexFitsOrVerticesOutsideTheFiveSamples(int a, int b, int c, int d, int e)
    {
        var settings = LocalCameraMotorTests.Settings() with { FitMode = FocusFitMode.LocalFivePointQuadratic };
        int[] scores = [a, b, c, d, e];
        var result = LocalAutoFocusSearch.Run(settings,
            (p, _) => p is >= 400 and <= 600 ? scores[(p - 400) / 50] : 0, (_, _) => { });
        Assert.Null(result.Verification);
        Assert.Equal(500, result.Position);
    }

    [Fact]
    public void InvalidFitModeIsRejectedOnlyWhenTheSearchUsesIt()
    {
        var settings = LocalCameraMotorTests.Settings() with { FitMode = (FocusFitMode)99 };
        Assert.Throws<ArgumentException>(() => settings.Validate());
        (settings with { FineOnly = true }).Validate();
        (settings with { Method = FindFuncModel.FindMaxSearch }).Validate();
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(100.1)]
    [InlineData(double.NaN)]
    public void InvalidFitToleranceIsRejectedBeforeScanning(double tolerance)
    {
        var settings = LocalCameraMotorTests.Settings() with { FitScoreTolerancePercent = tolerance };
        Assert.Throws<ArgumentException>(() => settings.Validate());
    }

    [Fact]
    public void MaximumDifferenceUsesMeasuredScoresForTheMinimumThreshold()
    {
        var settings = LocalCameraMotorTests.Settings() with
        {
            Maximum = 650, Reduction = 0.3, MinimumScore = 999.8
        };
        var sampled = new List<int>();
        var finalMoves = new List<int>();
        var exception = Assert.Throws<InvalidOperationException>(() => LocalAutoFocusSearch.Run(settings, (position, _) =>
        {
            sampled.Add(position);
            return position == 183 ? 999.7 : 1000 - Math.Pow(position - 183.75, 2) / 100;
        }, (position, _) => finalMoves.Add(position)));

        Assert.Contains("未达到最低评价值", exception.Message);
        Assert.Equal(183, sampled[^1]);
        Assert.Empty(finalMoves);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MaximumDifferenceDoesNotMoveAgainWhenVerificationIsInterrupted(bool canceled)
    {
        var settings = LocalCameraMotorTests.Settings() with { Maximum = 650, Reduction = 0.3 };
        using var stop = new CancellationTokenSource();
        long elapsed = 0;
        var sampled = new List<int>();
        var finalMoves = new List<int>();
        var exception = Record.Exception(() => LocalAutoFocusSearch.Run(settings, (position, _) =>
        {
            sampled.Add(position);
            if (position == 183)
            {
                if (canceled) stop.Cancel();
                else elapsed = settings.Timeout;
            }
            return 1000 - Math.Pow(position - 183.75, 2) / 100;
        }, (position, _) => finalMoves.Add(position), stop.Token, () => elapsed));

        if (canceled) Assert.IsType<OperationCanceledException>(exception);
        else Assert.IsType<TimeoutException>(exception);
        Assert.Equal(183, sampled[^1]);
        Assert.Empty(finalMoves);
    }

    [Theory]
    [InlineData(60000, 80000, 125000)]
    [InlineData(175000, 95000, 180000)]
    public void BracketedMaximumSearchPeakStopsTheCoarseScanFromTheNearerEnd(int start, int lowest, int highest)
    {
        const int peak = 110300;
        var settings = LocalCameraMotorTests.Settings(FindFuncModel.FindMaxSearch) with
        {
            Minimum = 80000, Maximum = 180000, InitialStep = 5000, FineStep = 2000, Reduction = 0.3, StopStep = 200,
            EarlyStopRatio = 0.5, EarlyStopCount = 2
        };
        var sampled = new List<int>();
        var result = LocalAutoFocusSearch.Run(settings, (position, _) =>
        {
            sampled.Add(position);
            return 1000 * Math.Exp(-Math.Pow((position - peak) / 6000.0, 2));
        }, (_, _) => { }, initialPosition: start);

        Assert.Equal(start < 130000 ? 80000 : 180000, sampled[0]);
        Assert.All(sampled, position => Assert.InRange(position, lowest, highest));
        Assert.InRange(Math.Abs(result.Position - peak), 0, settings.StopStep);
    }

    [Fact]
    public void EarlyStopKeepsFullCoverageWhenThePeakIsNotBracketed()
    {
        var settings = LocalCameraMotorTests.Settings(FindFuncModel.FindMaxSearch) with { EarlyStopRatio = 0.5, EarlyStopCount = 2 };
        var sampled = new List<int>();
        var result = LocalAutoFocusSearch.Run(settings, (position, _) =>
        {
            sampled.Add(position);
            return 1000 * Math.Exp(-Math.Pow(position / 150.0, 2));
        }, (_, _) => { }, initialPosition: 0);

        for (int position = settings.Minimum; position <= settings.Maximum; position += settings.InitialStep)
            Assert.Contains(position, sampled);
        Assert.InRange(result.Position, 0, 1);
    }

    [Fact]
    public void ReverseCoarseScanPreservesTheGridWhenTheLastIntervalIsShorter()
    {
        var settings = LocalCameraMotorTests.Settings(FindFuncModel.FindMaxSearch) with { Minimum = -100, Maximum = 175, InitialStep = 100 };
        var sampled = new List<int>();
        LocalAutoFocusSearch.Run(settings, (position, _) =>
        {
            sampled.Add(position);
            return 100000 - Math.Pow(position - 80, 2);
        }, (_, _) => { }, initialPosition: 175);

        Assert.Equal([175, 100, 0, -100], sampled.Take(4));
    }

    [Fact]
    public void TimeoutAndSampleFailureNeverSubmitAFinalMove()
    {
        long elapsed = 0;
        int moves = 0;
        Assert.Throws<TimeoutException>(() => LocalAutoFocusSearch.Run(LocalCameraMotorTests.Settings(), (_, _) =>
        {
            elapsed = 10000;
            return 5;
        }, (_, _) => moves++, elapsedMilliseconds: () => elapsed));
        Assert.Equal(0, moves);
        Assert.Throws<InvalidOperationException>(() => LocalAutoFocusSearch.Run(LocalCameraMotorTests.Settings(), (_, _) => throw new InvalidOperationException("native failed"), (_, _) => moves++));
        Assert.Equal(0, moves);
        Assert.Throws<InvalidOperationException>(() => LocalAutoFocusSearch.Run(LocalCameraMotorTests.Settings(), (_, _) => double.NaN, (_, _) => moves++));
    }

    [Fact]
    public void FailedThresholdDoesNotReportAFocusedPosition()
    {
        bool finalMove = false;
        Assert.Throws<InvalidOperationException>(() => LocalAutoFocusSearch.Run(LocalCameraMotorTests.Settings() with { MinimumScore = 10 }, (_, _) => 5, (_, _) => finalMove = true));
        Assert.False(finalMove);
    }
}
