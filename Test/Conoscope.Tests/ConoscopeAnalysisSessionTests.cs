using Conoscope.Analysis;
using Conoscope.ApplicationServices.Analysis;
using Conoscope.Core;
using Conoscope.Properties;
using System.Globalization;

namespace Conoscope.Tests;

public class ConoscopeAnalysisSessionTests
{
    [Fact]
    public void SessionComputesAlignedFocusPointContrast()
    {
        ConoscopeAnalysisSession session = new();
        session.RecordCapture(CaptureSlot.ContrastWhite, Capture("W", ("center", 100), ("edge", 40)));
        session.RecordCapture(CaptureSlot.ContrastBlack, Capture("B", ("center", 2), ("edge", 1)));

        var (result, error) = session.ComputeContrast();

        Assert.Null(error);
        Assert.NotNull(result);
        Assert.Null(result.AlignmentNotice);
        Assert.Collection(
            result.Points,
            center => Assert.Equal(50, center.Ratio, precision: 6),
            edge => Assert.Equal(40, edge.Ratio, precision: 6));
    }

    [Fact]
    public void SinglePointReferenceBroadcastsAcrossNamedFocusPoints()
    {
        MeasurementCapture white = Capture("W", ("center", 100), ("edge", 40));
        MeasurementCapture black = Capture("B", ("reference", 2));

        ContrastComputationResult result = ConoscopeAnalysis.CalculateContrast(white, black);

        Assert.Equal(string.Format(Resources.MsgMeasurementSinglePoint, "B"), result.AlignmentNotice);
        Assert.Collection(
            result.Points,
            center => Assert.Equal(50, center.Ratio, precision: 6),
            edge => Assert.Equal(20, edge.Ratio, precision: 6));
    }

    [Fact]
    public void DuplicateKeyIsRejectedBeforeRecordingAndWhenComputingAnExistingCapture()
    {
        MeasurementCapture white = Capture("WhiteSlot", ("Center", 100), ("Center", 40));
        MeasurementCapture black = Capture("BlackSlot", ("Center", 2), ("Center", 1));
        Assert.False(MeasurementCaptureAlignment.TryIndex(white, out _, out string? message));
        Assert.NotNull(message);
        Assert.Contains("WhiteSlot", message);
        Assert.Contains("Center", message);

        ConoscopeAnalysisSession session = new();
        session.RecordCapture(CaptureSlot.ContrastWhite, white);
        session.RecordCapture(CaptureSlot.ContrastBlack, black);
        var (result, error) = session.ComputeContrast();

        Assert.Null(result);
        Assert.Equal(message, error);
    }

    [Theory]
    [InlineData("zh-CN", "重名")]
    [InlineData("en", "unique")]
    [InlineData("zh-Hant", "請")]
    public void DuplicatePointMessageIdentifiesSlotAndPointInEachLanguage(string language, string expected)
    {
        CultureInfo culture = CultureInfo.GetCultureInfo(language);
        string format = Assert.IsType<string>(Resources.ResourceManager.GetString(nameof(Resources.MsgMeasurementDuplicateFocusPoint), culture));
        string message = string.Format(culture, format, "WhiteSlot", "EdgePoint");
        Assert.Contains(expected, message);
        Assert.Contains("WhiteSlot", message);
        Assert.Contains("EdgePoint", message);
    }

    [Fact]
    public void ExactNamesMatchInAnyOrderAndRemainCaseSensitive()
    {
        MeasurementCapture white = Capture("W", ("A", 100), ("a", 40));
        MeasurementCapture black = Capture("B", ("a", 1), ("A", 2));

        ContrastComputationResult result = ConoscopeAnalysis.CalculateContrast(white, black);

        Assert.Null(result.AlignmentNotice);
        Assert.Equal(new[] { 50d, 40d }, result.Points.Select(point => point.Ratio));
    }

    [Fact]
    public void PartialMatchReportsTheSharedAndOmittedNamesWithoutFallingBackToOrder()
    {
        MeasurementCapture white = Capture("W", ("A", 100), ("B", 40));
        MeasurementCapture black = Capture("B", ("A", 2), ("C", 1));

        ContrastComputationResult result = ConoscopeAnalysis.CalculateContrast(white, black);

        ContrastPointResult point = Assert.Single(result.Points);
        Assert.Equal("A", point.PointKey);
        Assert.Equal(50d, point.Ratio);
        Assert.StartsWith(string.Format(Resources.MsgMeasurementPartialMatch, 1, 2), result.AlignmentNotice);
        Assert.EndsWith("B, C", result.AlignmentNotice);
    }

    [Fact]
    public void EqualCountsWithNoSharedNameUseRecordedOrder()
    {
        MeasurementCapture white = Capture("W", ("A", 100), ("B", 40));
        MeasurementCapture black = Capture("B", ("D", 2), ("C", 1));

        ContrastComputationResult result = ConoscopeAnalysis.CalculateContrast(white, black);

        Assert.Equal(Resources.MsgMeasurementOrderMatch, result.AlignmentNotice);
        Assert.Equal(new[] { 50d, 40d }, result.Points.Select(point => point.Ratio));
    }

    [Fact]
    public void GamutReportsBothOrderMatchingAndSinglePointReuseAndRejectsDuplicatesInLaterSlots()
    {
        ColorGamutStandard standard = new("Test", new(1, 0), new(0, 1), new(0, 0));
        MeasurementCapture red = Capture("R", ("A", 10), ("B", 20));
        MeasurementCapture green = Capture("G", ("C", 30), ("D", 40));
        MeasurementCapture blue = Capture("BlueSlot", ("Ref", 50));

        ColorGamutComputationResult result = ConoscopeAnalysis.CalculateColorGamut(red, green, blue, standard);

        Assert.Contains(Resources.MsgMeasurementOrderMatch, result.AlignmentNotice);
        Assert.Contains(string.Format(Resources.MsgMeasurementSinglePoint, "BlueSlot"), result.AlignmentNotice);
        Assert.Equal(new[] { 30d, 40d }, result.Points.Select(point => point.Green.Y));
        Assert.All(result.Points, point => Assert.Equal(50d, point.Blue.Y));

        MeasurementCapture invalidBlue = Capture("BlueSlot", ("Ref", 50), ("Ref", 60));
        var error = Assert.Throws<InvalidOperationException>(() => ConoscopeAnalysis.CalculateColorGamut(red, green, invalidBlue, standard));
        Assert.Contains("BlueSlot", error.Message);
        Assert.Contains("Ref", error.Message);
    }

    [Fact]
    public void SinglePointCapturesNeedNoBroadcastNotice()
    {
        var result = ConoscopeAnalysis.CalculateContrast(Capture("W", ("A", 100)), Capture("B", ("B", 2)));

        Assert.Null(result.AlignmentNotice);
        Assert.Equal(50d, Assert.Single(result.Points).Ratio);
    }

    [Fact]
    public void FailedReplacementIdentifiesOnlyThePreviousCaptureOfThatSlot()
    {
        ConoscopeAnalysisSession session = new();
        const string reason = "No valid pixels.";
        var white = Capture("W", ("A", 100)) with { SourceLabel = "white-1.cvcie" };
        session.RecordCapture(CaptureSlot.ContrastWhite, white);
        Assert.Equal(reason, session.DescribeRecordFailure(CaptureSlot.ContrastBlack, reason));
        session.RecordCapture(CaptureSlot.ContrastBlack, Capture("B", ("A", 2)));

        Assert.Equal(reason + Environment.NewLine + string.Format(Resources.MsgSlotNotUpdated, "W", "white-1.cvcie"),
            session.DescribeRecordFailure(CaptureSlot.ContrastWhite, reason));
        Assert.Same(white, session.ContrastWhiteCapture);
        Assert.Equal(50d, Assert.Single(session.ComputeContrast().Result!.Points).Ratio);

        session.ClearContrast();
        Assert.Equal(reason, session.DescribeRecordFailure(CaptureSlot.ContrastWhite, reason));
    }

    [Fact]
    public void MissingSlotsReturnFriendlyErrorInsteadOfThrowing()
    {
        ConoscopeAnalysisSession session = new();

        var (result, error) = session.ComputeContrast();

        Assert.Null(result);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    private static MeasurementCapture Capture(string slotName, params (string Key, double Y)[] values)
    {
        MeasurementPoint[] points = values.Select(value => new MeasurementPoint(
            value.Key,
            value.Key,
            new ImageMeasurement(value.Key, value.Y, value.Y, value.Y, ConoscopeColorimetry.Calculate(value.Y, value.Y, value.Y)),
            null,
            null,
            null)).ToArray();
        return new MeasurementCapture(slotName, "test", points);
    }
}
