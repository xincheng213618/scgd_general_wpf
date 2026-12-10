using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras.Configs;

namespace ColorVision.UI.Tests;

public class LocalAutoFocusSearchTests
{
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

    [Fact]
    public void MaximumDifferenceUsesTheMasterScanAndMovesToTheTruncatedFineFit()
    {
        var settings = LocalCameraMotorTests.Settings() with
        {
            Minimum = 0, Maximum = 650, InitialStep = 100, FineStep = 100, Reduction = 0.3, StopStep = 40,
            EarlyStopRatio = 0.95, EarlyStopCount = 2
        };
        var sampled = new List<int>();
        int finalPosition = -1;
        var result = LocalAutoFocusSearch.Run(settings, (position, remaining) =>
        {
            Assert.InRange(remaining, 1, settings.Timeout);
            sampled.Add(position);
            double score = 1000 - Math.Pow(position - 183.75, 2) / 100;
            // The last fine sample shifts the fit away from the three points around the peak.
            return position == 280 ? score + 40 : score;
        }, (position, _) => finalPosition = position, initialPosition: 650);

        Assert.Equal([0, 100, 200, 300, 400, 500, 600, 100, 130, 160, 190, 220, 250, 280], sampled);
        Assert.Equal(sampled.Count, result.Samples);
        Assert.Equal(191, result.Position);
        Assert.DoesNotContain(result.Position, sampled);
        Assert.Equal(result.Position, finalPosition);
        Assert.Equal(995.810354, result.Score, precision: 6);
    }

    [Fact]
    public void MaximumDifferenceKeepsTheCoarsePeakWhenTheFitIsOutsideTheFineRange()
    {
        var settings = LocalCameraMotorTests.Settings() with
        {
            Minimum = 0, Maximum = 650, InitialStep = 100, FineStep = 100, Reduction = 0.3
        };
        int finalPosition = -1;
        var result = LocalAutoFocusSearch.Run(settings, (position, _) => 1000 - Math.Pow(position - 700, 2) / 1000,
            (position, _) => finalPosition = position);

        Assert.Equal(600, result.Position);
        Assert.Equal(990, result.Score);
        Assert.Equal(result.Position, finalPosition);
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
