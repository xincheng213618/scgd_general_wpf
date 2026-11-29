using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using SqlSugar;
using System.Data;
using System.IO;
using System.Runtime.CompilerServices;

namespace ProjectARVRPro.Tests;

public sealed class ResultStatisticsTests
{
    [Theory]
    [InlineData(ResultStatisticsPeriodMode.Day, "2026-08-09", "2026-08-10", "2026/08/09")]
    [InlineData(ResultStatisticsPeriodMode.Week, "2026-08-03", "2026-08-10", "2026/08/03 - 08/09")]
    [InlineData(ResultStatisticsPeriodMode.Month, "2026-08-01", "2026-09-01", "2026/08")]
    public void PeriodModesCreateStableCalendarRanges(
        ResultStatisticsPeriodMode mode,
        string expectedFrom,
        string expectedToExclusive,
        string expectedDisplayText)
    {
        ResultStatisticsPeriodRange range = ResultStatisticsPeriod.GetRange(mode, new DateTime(2026, 8, 9, 16, 30, 0));

        Assert.Equal(DateTime.Parse(expectedFrom), range.From);
        Assert.Equal(DateTime.Parse(expectedToExclusive), range.ToExclusive);
        Assert.Equal(expectedDisplayText, range.ToDisplayText(mode));
    }

    [Theory]
    [InlineData(ResultStatisticsPeriodMode.Day, 1, "2026-08-10")]
    [InlineData(ResultStatisticsPeriodMode.Week, -1, "2026-08-02")]
    [InlineData(ResultStatisticsPeriodMode.Month, 1, "2026-09-09")]
    public void PeriodNavigationUsesTheSelectedCalendarUnit(ResultStatisticsPeriodMode mode, int offset, string expected)
    {
        DateTime shifted = ResultStatisticsPeriod.ShiftAnchor(mode, new DateTime(2026, 8, 9), offset);

        Assert.Equal(DateTime.Parse(expected), shifted);
    }

    [Fact]
    public void AllPeriodUsesAnUnboundedRangeAndHasNoNavigationShift()
    {
        DateTime anchor = new(2026, 8, 9, 16, 30, 0);
        ResultStatisticsPeriodRange range = ResultStatisticsPeriod.GetRange(ResultStatisticsPeriodMode.All, anchor);

        Assert.Equal(DateTime.MinValue, range.From);
        Assert.Equal(DateTime.MaxValue, range.ToExclusive);
        Assert.Equal("全部记录", range.ToDisplayText(ResultStatisticsPeriodMode.All));
        Assert.Equal(anchor.Date, ResultStatisticsPeriod.ShiftAnchor(ResultStatisticsPeriodMode.All, anchor, 1));
        Assert.Equal(0, (int)ResultStatisticsPeriodMode.Day);
        Assert.Equal(1, (int)ResultStatisticsPeriodMode.Week);
        Assert.Equal(2, (int)ResultStatisticsPeriodMode.Month);
    }

    [Fact]
    public void MonthlyTrendBuilderFillsMissingMonthsAndUsesWeightedCt()
    {
        var statistics = new ResultStatistics
        {
            DailyRows =
            [
                new ResultStatisticsDailyRow { Date = new DateTime(2026, 1, 3), TotalCount = 2, AverageCtMilliseconds = 1_000 },
                new ResultStatisticsDailyRow { Date = new DateTime(2026, 1, 4), TotalCount = 1, AverageCtMilliseconds = 4_000 },
                new ResultStatisticsDailyRow { Date = new DateTime(2026, 3, 1), TotalCount = 1, AverageCtMilliseconds = 2_000 },
            ],
        };

        IReadOnlyList<ResultStatisticsTrendPoint> all = ResultStatisticsTrendBuilder.BuildMonthly(statistics);

        Assert.Equal(["2026/01", "2026/02", "2026/03"], all.Select(item => item.Label));
        Assert.Equal(new DateTime(2026, 1, 1), all[0].Time);
        Assert.Equal(3, all[0].TotalCount);
        Assert.Equal(2_000, all[0].AverageCtMilliseconds);
        Assert.Equal(0, all[1].TotalCount);
    }

    [Fact]
    public void DetailTrendBuilderKeepsEveryRecordInStableCompletionOrder()
    {
        DateTime completion = new(2026, 8, 9, 8, 0, 0);
        ResultStatisticsSample[] samples =
        [
            new() { Id = 2, StartTime = completion.AddSeconds(1), EndTime = completion },
            new() { Id = 3, StartTime = completion.AddMinutes(1).AddSeconds(-2), EndTime = completion.AddMinutes(1) },
            new() { Id = 1, StartTime = completion.AddSeconds(-1), EndTime = completion },
        ];

        IReadOnlyList<ResultStatisticsTrendPoint> points = ResultStatisticsTrendBuilder.BuildDetails(
            samples,
            ResultStatisticsPeriodMode.Day);

        Assert.Equal(3, points.Count);
        Assert.All(points, item => Assert.Equal(1, item.TotalCount));
        Assert.Equal([1_000d, 0d, 2_000d], points.Select(item => item.AverageCtMilliseconds));
        Assert.Equal([completion, completion, completion.AddMinutes(1)], points.Select(item => item.Time));
        Assert.Equal(["08:00:00", "08:00:00", "08:01:00"], points.Select(item => item.Label));
    }

    [Fact]
    public void DetailTrendBuilderKeepsTenThousandPointsWithoutSampling()
    {
        DateTime start = new(2026, 8, 1);
        ResultStatisticsSample[] samples = Enumerable.Range(0, 10_000)
            .Select(index => new ResultStatisticsSample
            {
                Id = index + 1,
                StartTime = start.AddSeconds(index * 10),
                EndTime = start.AddSeconds(index * 10 + 2),
            })
            .ToArray();

        IReadOnlyList<ResultStatisticsTrendPoint> points = ResultStatisticsTrendBuilder.BuildDetails(
            samples,
            ResultStatisticsPeriodMode.Month);

        Assert.Equal(10_000, points.Count);
        Assert.Equal(samples[^1].EndTime, points[^1].Time);
        Assert.All(points, item => Assert.Equal(2_000d, item.AverageCtMilliseconds));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(31)]
    public void HourlyTrendFillsEmptyHoursAndCountsCompletionBoundariesWithoutLosingRecords(int days)
    {
        DateTime from = new(2026, 8, 1);
        DateTime toExclusive = from.AddDays(days);
        ResultStatisticsSample[] samples =
        [
            new() { Id = 1, StartTime = from.AddSeconds(-20), EndTime = from },
            new() { Id = 2, StartTime = from.AddHours(1).AddSeconds(-40), EndTime = from.AddHours(1) },
            new() { Id = 3, StartTime = from.AddHours(1).AddSeconds(40), EndTime = from.AddHours(1).AddMinutes(1) },
            new() { Id = 4, StartTime = toExclusive.AddSeconds(-11), EndTime = toExclusive.AddSeconds(-1) },
            new() { Id = 5, StartTime = toExclusive.AddSeconds(-10), EndTime = toExclusive },
        ];
        IReadOnlyList<ResultStatisticsTrendPoint> details = ResultStatisticsTrendBuilder.BuildDetails(samples, ResultStatisticsPeriodMode.Day);
        IReadOnlyList<ResultStatisticsTrendPoint> points = ResultStatisticsTrendBuilder.BuildHourly(details, from, toExclusive);

        Assert.Equal(days * 24, points.Count);
        Assert.Equal(from, points[0].Time);
        Assert.Equal(toExclusive.AddHours(-1), points[^1].Time);
        Assert.Equal(4, points.Sum(item => item.TotalCount));
        Assert.Equal(1, points[0].TotalCount);
        Assert.Equal(20_000, points[0].AverageCtMilliseconds);
        Assert.Equal(2, points[1].TotalCount);
        Assert.Equal(30_000, points[1].AverageCtMilliseconds);
        Assert.Equal(1, points[^1].TotalCount);
        Assert.Equal(10_000, points[^1].AverageCtMilliseconds);
        Assert.All(points.Skip(2).SkipLast(1), point => Assert.Equal(0, point.TotalCount));
    }

    [Fact]
    public void HourlyTrendWeightsEachPointWithinTheExactRange()
    {
        DateTime hour = new(2026, 8, 1, 10, 0, 0);
        DateTime from = hour.AddMinutes(15);
        DateTime toExclusive = hour.AddMinutes(45);
        ResultStatisticsTrendPoint[] details =
        [
            new() { Time = toExclusive.AddTicks(-1), TotalCount = 3, AverageCtMilliseconds = 300 },
            new() { Time = from.AddTicks(-1), TotalCount = 9, AverageCtMilliseconds = 999 },
            new() { Time = from, TotalCount = 1, AverageCtMilliseconds = 100 },
            new() { Time = toExclusive, TotalCount = 9, AverageCtMilliseconds = 999 },
            new() { Time = from.AddMinutes(1), TotalCount = 0, AverageCtMilliseconds = double.NaN },
        ];

        ResultStatisticsTrendPoint bucket = Assert.Single(ResultStatisticsTrendBuilder.BuildHourly(details, from, toExclusive));

        Assert.Equal(hour, bucket.Time);
        Assert.Equal(4, bucket.TotalCount);
        Assert.Equal(250, bucket.AverageCtMilliseconds);
    }

    [Fact]
    public void TimelineBuilderUsesMeasuredPhaseBoundariesAndLeavesOnlyRealGapsUnknown()
    {
        DateTime start = new(2026, 9, 4, 21, 25, 9);
        var record = new ResultStatisticsRecordRow
        {
            StartTime = start,
            EndTime = start.AddSeconds(10),
        };
        ProjectARVRReuslt[] details =
        [
            new()
            {
                Id = 1,
                Model = "White51_Fast_Test",
                CreateTime = start.AddSeconds(7),
                RunTime = 4_000,
                SwitchRequestedAt = start,
                SwitchAcknowledgedAt = start.AddSeconds(1),
                PictureSwitchStartedAt = start.AddMilliseconds(1_500),
                PictureSwitchCompletedAt = start.AddMilliseconds(2_500),
                PreProcessingCompletedAt = start.AddSeconds(3),
                FlowStartedAt = start.AddSeconds(3),
                FlowCompletedAt = start.AddSeconds(7),
                ResultProcessingCompletedAt = start.AddSeconds(9),
            },
        ];

        ResultTimelinePresentation timeline = ResultTimelineBuilder.Build(record, details);

        ResultTimelineFlowRow row = Assert.Single(timeline.Rows);
        Assert.True(timeline.HasMeasuredPhases);
        Assert.Equal("White51_Fast_Test", row.FlowName);
        Assert.Equal("4.000 s", row.ExecutionTimeText);
        Assert.Equal(
            [
                ResultTimelinePhaseKind.ExternalPictureSwitch,
                ResultTimelinePhaseKind.FlowPreparation,
                ResultTimelinePhaseKind.DevicePictureSwitch,
                ResultTimelinePhaseKind.PreProcessing,
                ResultTimelinePhaseKind.FlowExecution,
                ResultTimelinePhaseKind.ResultProcessing,
                ResultTimelinePhaseKind.Unattributed,
            ],
            row.Segments.Select(item => item.Kind));
        Assert.Equal(1_000, row.Segments[^1].DurationMilliseconds);
        Assert.Contains("流程准备", row.Segments.Single(item => item.Kind == ResultTimelinePhaseKind.FlowPreparation).ToolTip, StringComparison.Ordinal);
        Assert.Contains("PG→执行结束 7.000 s（含执行 4.000 s）", timeline.SummaryText, StringComparison.Ordinal);
        Assert.Contains("执行后/空档 3.000 s", timeline.SummaryText, StringComparison.Ordinal);
        Assert.Contains("PG发送→应答", row.Segments.Single(item => item.Kind == ResultTimelinePhaseKind.ExternalPictureSwitch).ToolTip, StringComparison.Ordinal);
        Assert.Contains("执行后处理/保存", row.Segments.Single(item => item.Kind == ResultTimelinePhaseKind.ResultProcessing).ToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public void TimelineBuilderOrdersTiedPhasesAndPreservesLegacyRowsInAMeasuredBatch()
    {
        DateTime start = new(2026, 9, 4, 21, 25, 9);
        var record = new ResultStatisticsRecordRow { StartTime = start, EndTime = start.AddSeconds(10) };
        ProjectARVRReuslt[] details =
        [
            new() { Id = 2, Model = "Legacy", CreateTime = start.AddSeconds(8), RunTime = 1_000 },
            new()
            {
                Id = 1,
                Model = "Measured",
                SwitchRequestedAt = start.AddSeconds(1),
                SwitchAcknowledgedAt = start.AddSeconds(2),
                FlowStartedAt = start.AddSeconds(1),
                FlowCompletedAt = start.AddSeconds(4),
                ResultProcessingCompletedAt = start.AddSeconds(5),
            },
        ];

        ResultTimelinePresentation timeline = ResultTimelineBuilder.Build(record, details);

        Assert.True(timeline.HasMeasuredPhases);
        Assert.Equal(["Measured", "Legacy"], timeline.Rows.Select(row => row.FlowName));
        Assert.Equal(
            [ResultTimelinePhaseKind.Unattributed, ResultTimelinePhaseKind.ExternalPictureSwitch,
                ResultTimelinePhaseKind.FlowExecution, ResultTimelinePhaseKind.ResultProcessing],
            timeline.Rows[0].Segments.Select(segment => segment.Kind));
        Assert.Equal(timeline.Rows[0].Segments[1].StartUnits, timeline.Rows[0].Segments[2].StartUnits);
        Assert.Equal("3.000 s", timeline.Rows[0].ExecutionTimeText);
        Assert.Equal([2_000d, 1_000d, 2_000d], timeline.Rows[1].Segments.Select(segment => segment.DurationMilliseconds));
        Assert.Contains("已归因流程 4.000 s · PG应答/切图 1.000 s · 其余处理/空档 6.000 s", timeline.SummaryText, StringComparison.Ordinal);
    }

    [Fact]
    public void TimelineBuilderKeepsLegacyRowsOrderedByIdAndTime()
    {
        DateTime start = new(2026, 9, 4, 21, 25, 9);
        var record = new ResultStatisticsRecordRow { StartTime = start, EndTime = start.AddSeconds(10) };
        ProjectARVRReuslt[] details =
        [
            new() { Id = 2, Model = "Rerun", CreateTime = start.AddSeconds(7), RunTime = 1_000 },
            new() { Id = 1, Model = "Latest", CreateTime = start.AddSeconds(9), RunTime = 1_000 },
            new() { Id = 1, Model = "Earliest", CreateTime = start.AddSeconds(5), RunTime = 1_000 },
        ];

        ResultTimelinePresentation timeline = ResultTimelineBuilder.Build(record, details);

        Assert.False(timeline.HasMeasuredPhases);
        Assert.Equal(["Earliest", "Latest", "Rerun"], timeline.Rows.Select(row => row.FlowName));
        Assert.Equal([1, 2, 3], timeline.Rows.Select(row => row.FlowSequence));
    }

    [Fact]
    public void TimelineBuilderKeepsAnOutOfBatchPgRequestUnattributed()
    {
        DateTime start = new(2026, 9, 4, 21, 25, 9);
        var record = new ResultStatisticsRecordRow { StartTime = start, EndTime = start.AddSeconds(10) };
        var flow = new ProjectARVRReuslt
        {
            Id = 1,
            SwitchRequestedAt = start.AddSeconds(-3),
            SwitchAcknowledgedAt = start.AddSeconds(1),
            FlowStartedAt = start.AddSeconds(5),
            FlowCompletedAt = start.AddSeconds(9),
        };

        ResultTimelinePresentation timeline = ResultTimelineBuilder.Build(record, [flow]);

        Assert.True(timeline.HasMeasuredPhases);
        Assert.DoesNotContain("PG→执行结束", timeline.SummaryText, StringComparison.Ordinal);
        ResultTimelineFlowRow row = Assert.Single(timeline.Rows);
        Assert.DoesNotContain(row.Segments, item => item.Kind == ResultTimelinePhaseKind.ExternalPictureSwitch);
        Assert.Equal(4_000, row.Segments.Single(item => item.Kind == ResultTimelinePhaseKind.FlowExecution).DurationMilliseconds);
        Assert.Equal(6_000, row.Segments.Where(item => item.Kind == ResultTimelinePhaseKind.Unattributed).Sum(item => item.DurationMilliseconds));
    }

    [Fact]
    public void TimelineBuilderDoesNotInferExecutionOverARecordedOutOfBatchCompletion()
    {
        DateTime start = new(2026, 9, 4, 21, 25, 9);
        var record = new ResultStatisticsRecordRow { StartTime = start, EndTime = start.AddSeconds(10) };
        var flow = new ProjectARVRReuslt
        {
            Id = 1,
            Model = "White51_Fast_Test",
            CreateTime = start.AddSeconds(9),
            RunTime = 4_000,
            FlowStartedAt = start.AddSeconds(5),
            FlowCompletedAt = start.AddSeconds(11),
        };

        ResultTimelinePresentation timeline = ResultTimelineBuilder.Build(record, [flow]);

        Assert.False(timeline.HasMeasuredPhases);
        ResultTimelineFlowRow row = Assert.Single(timeline.Rows);
        Assert.Equal(flow.Model, row.FlowName);
        Assert.Equal("-", row.ExecutionTimeText);
        ResultTimelineSegment gap = Assert.Single(row.Segments);
        Assert.Equal(ResultTimelinePhaseKind.Unattributed, gap.Kind);
        Assert.Equal(10_000, gap.DurationMilliseconds);
    }

    [Theory]
    [InlineData(7, false)]
    [InlineData(8, true)]
    public void TimelineBuilderSummarizesConsecutiveButNotOverlappingPgCycles(int secondRequestOffset, bool hasCompleteCycles)
    {
        DateTime start = new(2026, 9, 4, 21, 25, 9);
        var record = new ResultStatisticsRecordRow { StartTime = start, EndTime = start.AddSeconds(10) };
        ProjectARVRReuslt[] details =
        [
            new() { Id = 1, SwitchRequestedAt = start, FlowStartedAt = start.AddSeconds(2), FlowCompletedAt = start.AddSeconds(8) },
            new() { Id = 2, SwitchRequestedAt = start.AddSeconds(secondRequestOffset), FlowStartedAt = start.AddSeconds(8), FlowCompletedAt = record.EndTime },
        ];

        ResultTimelinePresentation timeline = ResultTimelineBuilder.Build(record, details);

        Assert.Equal(hasCompleteCycles, timeline.SummaryText.Contains("PG→执行结束", StringComparison.Ordinal));
        Assert.True(timeline.HasMeasuredPhases);
        Assert.Equal(8_000, timeline.Rows.SelectMany(row => row.Segments).Where(item => item.Kind == ResultTimelinePhaseKind.FlowExecution).Sum(item => item.DurationMilliseconds));
        if (hasCompleteCycles)
            Assert.Contains("PG→执行结束 10.000 s（含执行 8.000 s）", timeline.SummaryText, StringComparison.Ordinal);
    }

    [Fact]
    public void TimelineBuilderKeepsLegacyNonFlowTimeUnattributed()
    {
        DateTime start = new(2026, 9, 4, 21, 25, 9);
        var record = new ResultStatisticsRecordRow
        {
            StartTime = start,
            EndTime = start.AddSeconds(10),
        };
        ProjectARVRReuslt[] details =
        [
            new()
            {
                Id = 1,
                Model = "White51_Fast_Test",
                CreateTime = start.AddSeconds(6),
                RunTime = 4_000,
            },
        ];

        ResultTimelinePresentation timeline = ResultTimelineBuilder.Build(record, details);

        ResultTimelineFlowRow row = Assert.Single(timeline.Rows);
        Assert.False(timeline.HasMeasuredPhases);
        Assert.Equal(4_000, row.Segments.Single(item => item.Kind == ResultTimelinePhaseKind.FlowExecution).DurationMilliseconds);
        Assert.Equal(6_000, row.Segments.Where(item => item.Kind == ResultTimelinePhaseKind.Unattributed).Sum(item => item.DurationMilliseconds));
        Assert.Contains("非流程间隔 6.000 s", timeline.SummaryText, StringComparison.Ordinal);
        Assert.Contains("不能再细分", timeline.NoteText, StringComparison.Ordinal);
    }

    [Fact]
    public void LrPairMatcherOnlyCombinesAdjacentLeftThenRightWithTheSameBaseSn()
    {
        DateTime start = new(2026, 9, 19, 10, 0, 0);
        ResultStatisticsRecordRow[] records =
        [
            new() { Id = 1, SN = "\u2003NZQD03BP1LJ05EX\t_l_100000\u00a0", StartTime = start, EndTime = start.AddSeconds(20) },
            new() { Id = 2, PreviousObjectiveId = 1, SN = "nzqd03bp1lj05ex_R_100025", StartTime = start.AddSeconds(25), EndTime = start.AddSeconds(45) },
            new() { Id = 3, PreviousObjectiveId = 2, SN = "OTHER_L_100100", StartTime = start.AddMinutes(1), EndTime = start.AddMinutes(1).AddSeconds(20) },
            new() { Id = 4, PreviousObjectiveId = 3, SN = "interleaved", StartTime = start.AddMinutes(2), EndTime = start.AddMinutes(2).AddSeconds(1) },
            new() { Id = 5, PreviousObjectiveId = 4, SN = "OTHER_R_100125", StartTime = start.AddMinutes(2).AddSeconds(5), EndTime = start.AddMinutes(2).AddSeconds(25) },
            new() { Id = 6, PreviousObjectiveId = 5, SN = "REVERSED_R_100200", StartTime = start.AddMinutes(3), EndTime = start.AddMinutes(3).AddSeconds(20) },
            new() { Id = 7, PreviousObjectiveId = 6, SN = "REVERSED_L_100225", StartTime = start.AddMinutes(3).AddSeconds(25), EndTime = start.AddMinutes(3).AddSeconds(45) },
        ];

        ResultStatisticsCombinedRecordRow pair = Assert.Single(ResultStatisticsLrPairMatcher.MatchAdjacent(records.Reverse()));
        ResultStatisticsCombinedRecordRow ordered = Assert.Single(ResultStatisticsLrPairMatcher.MatchInIdOrder(records));

        Assert.Equal("NZQD03BP1LJ05EX", pair.SN);
        Assert.Equal(45_000, pair.CycleTimeMilliseconds);
        Assert.Equal(5_000, pair.TransitionMilliseconds);
        Assert.Equal(pair.SN, ordered.SN);
        Assert.Same(pair.Left, ordered.Left);
        Assert.Same(pair.Right, ordered.Right);
        Assert.True(ResultStatisticsLrPairMatcher.TryParse("BODY_L_235959", out string baseSn, out ResultStatisticsSide side));
        Assert.Equal("BODY", baseSn);
        Assert.Equal(ResultStatisticsSide.Left, side);
        Assert.False(ResultStatisticsLrPairMatcher.TryParse("BODY_L_BAD", out _, out _));
    }

    [Fact]
    public void CombinedTimelineShowsLeftTransitionAndRightMilestones()
    {
        DateTime start = new(2026, 9, 19, 10, 0, 0);
        var combined = new ResultStatisticsCombinedRecordRow
        {
            SN = "BODY",
            Left = new ResultStatisticsRecordRow { Id = 1, SN = "BODY_L_100000", StartTime = start, EndTime = start.AddSeconds(10) },
            Right = new ResultStatisticsRecordRow { Id = 2, SN = "BODY_R_100015", StartTime = start.AddSeconds(15), EndTime = start.AddSeconds(25) },
        };

        ResultTimelinePresentation timeline = ResultTimelineBuilder.BuildCombined(combined, [], []);

        Assert.Equal("L/R 全批次时间轴", timeline.TitleText);
        Assert.Equal(3, timeline.Rows.Count);
        ResultTimelineFlowRow transition = timeline.Rows.Single(item => item.Segments.Any(segment => segment.Kind == ResultTimelinePhaseKind.SideTransition));
        Assert.Equal("L 完成 → R Init", transition.FlowName);
        Assert.Equal(5_000, transition.Segments.Single().DurationMilliseconds);
        Assert.Contains("全批次 CT 25.000 s", timeline.SummaryText, StringComparison.Ordinal);
        Assert.Contains("L 完成 10:00:10.000", timeline.NoteText, StringComparison.Ordinal);
        Assert.Contains("R Init 10:00:15.000", timeline.NoteText, StringComparison.Ordinal);
    }

    [Fact]
    public void StatisticsWindowStateRoundTripsAllIndependentSearches()
    {
        var state = new ResultStatisticsWindowState
        {
            SelectedTabIndex = 2,
            HomePeriodMode = ResultStatisticsPeriodMode.All,
            HomeAnchorDate = new DateTime(2026, 8, 1),
            RecordPeriodMode = ResultStatisticsPeriodMode.Week,
            RecordAnchorDate = new DateTime(2026, 7, 20),
            RecordSn = "SN-123",
            RecordResultIndex = 2,
            CombinedPeriodMode = ResultStatisticsPeriodMode.Month,
            CombinedAnchorDate = new DateTime(2026, 5, 1),
            CombinedSn = "BODY-123",
            CombinedResultIndex = 1,
            FlowPeriodMode = ResultStatisticsPeriodMode.Month,
            FlowAnchorDate = new DateTime(2026, 6, 1),
            FlowName = "White1_Fast_Test",
            FlowResultIndex = 1,
        };

        string json = Newtonsoft.Json.JsonConvert.SerializeObject(state);
        ResultStatisticsWindowState restored = Newtonsoft.Json.JsonConvert.DeserializeObject<ResultStatisticsWindowState>(json)!;

        Assert.Equal(state.SelectedTabIndex, restored.SelectedTabIndex);
        Assert.Equal(state.HomePeriodMode, restored.HomePeriodMode);
        Assert.Equal(state.RecordPeriodMode, restored.RecordPeriodMode);
        Assert.Equal(state.RecordAnchorDate, restored.RecordAnchorDate);
        Assert.Equal(state.RecordSn, restored.RecordSn);
        Assert.Equal(state.RecordResultIndex, restored.RecordResultIndex);
        Assert.Equal(state.CombinedPeriodMode, restored.CombinedPeriodMode);
        Assert.Equal(state.CombinedAnchorDate, restored.CombinedAnchorDate);
        Assert.Equal(state.CombinedSn, restored.CombinedSn);
        Assert.Equal(state.CombinedResultIndex, restored.CombinedResultIndex);
        Assert.Equal(state.FlowPeriodMode, restored.FlowPeriodMode);
        Assert.Equal(state.FlowAnchorDate, restored.FlowAnchorDate);
        Assert.Equal(state.FlowName, restored.FlowName);
        Assert.Equal(state.FlowResultIndex, restored.FlowResultIndex);
    }

    [Fact]
    public void NewStatisticsStateDefaultsAllThreePagesToTodayWithoutPreviousSelections()
    {
        DateTime today = DateTime.Today;
        var previousState = new ResultStatisticsWindowState
        {
            SelectedTabIndex = 2,
            HomePeriodMode = ResultStatisticsPeriodMode.All,
            RecordPeriodMode = ResultStatisticsPeriodMode.Week,
            RecordAnchorDate = today.AddDays(-14),
            RecordSn = "previous-session-sn",
            FlowPeriodMode = ResultStatisticsPeriodMode.Month,
            FlowAnchorDate = today.AddMonths(-2),
            FlowName = "previous-session-flow",
        };

        var newState = new ResultStatisticsWindowState();

        Assert.NotSame(previousState, newState);
        AssertDefaultStatisticsState(newState, today);
    }

    [Fact]
    public void SavedConfigurationIgnoresLegacyStatisticsStateAndDoesNotWriteItBack()
    {
        DateTime today = DateTime.Today;
        var settings = new JsonSerializerSettings { ContractResolver = new StatisticsConfigContractResolver() };
        const string legacyJson = """
            {
              "TryCountMax": 7,
              "ResultStatisticsWindowState": {
                "SelectedTabIndex": 2,
                "HomePeriodMode": 3,
                "HomeAnchorDate": "2001-01-01T00:00:00",
                "RecordPeriodMode": 1,
                "RecordAnchorDate": "2002-02-02T00:00:00",
                "RecordSn": "legacy-sn",
                "RecordResultIndex": 2,
                "FlowPeriodMode": 2,
                "FlowAnchorDate": "2003-03-03T00:00:00",
                "FlowName": "legacy-flow",
                "FlowResultIndex": 1
              }
            }
            """;

        ProjectARVRProConfig restored = JsonConvert.DeserializeObject<ProjectARVRProConfig>(legacyJson, settings)!;

        Assert.Equal(7, restored.TryCountMax);
        AssertDefaultStatisticsState(restored.ResultStatisticsWindowState, today);
        string rewritten = JsonConvert.SerializeObject(restored, settings);
        Assert.Contains(nameof(ProjectARVRProConfig.TryCountMax), rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(ProjectARVRProConfig.ResultStatisticsWindowState), rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("legacy-sn", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public void SessionConfigurationReusesItsStatisticsStateButARecreatedConfigurationStartsFresh()
    {
        DateTime today = DateTime.Today;
        ProjectARVRProConfig configuration = CreateStatisticsOnlyConfiguration();
        ResultStatisticsWindowState firstAccess = configuration.ResultStatisticsWindowState;
        firstAccess.SelectedTabIndex = 2;
        firstAccess.HomePeriodMode = ResultStatisticsPeriodMode.All;
        firstAccess.RecordPeriodMode = ResultStatisticsPeriodMode.Week;
        firstAccess.RecordAnchorDate = new DateTime(2026, 7, 20);
        firstAccess.RecordSn = "session-sn";
        firstAccess.RecordResultIndex = 2;
        firstAccess.FlowPeriodMode = ResultStatisticsPeriodMode.Month;
        firstAccess.FlowAnchorDate = new DateTime(2026, 6, 1);
        firstAccess.FlowName = "session-flow";
        firstAccess.FlowResultIndex = 1;

        ResultStatisticsWindowState nextAccess = configuration.ResultStatisticsWindowState;

        Assert.Same(firstAccess, nextAccess);
        Assert.Equal(2, nextAccess.SelectedTabIndex);
        Assert.Equal(ResultStatisticsPeriodMode.All, nextAccess.HomePeriodMode);
        Assert.Equal(ResultStatisticsPeriodMode.Week, nextAccess.RecordPeriodMode);
        Assert.Equal(new DateTime(2026, 7, 20), nextAccess.RecordAnchorDate);
        Assert.Equal("session-sn", nextAccess.RecordSn);
        Assert.Equal(2, nextAccess.RecordResultIndex);
        Assert.Equal(ResultStatisticsPeriodMode.Month, nextAccess.FlowPeriodMode);
        Assert.Equal(new DateTime(2026, 6, 1), nextAccess.FlowAnchorDate);
        Assert.Equal("session-flow", nextAccess.FlowName);
        Assert.Equal(1, nextAccess.FlowResultIndex);

        var settings = new JsonSerializerSettings { ContractResolver = new StatisticsConfigContractResolver() };
        string savedConfiguration = JsonConvert.SerializeObject(configuration, settings);
        ProjectARVRProConfig recreated = JsonConvert.DeserializeObject<ProjectARVRProConfig>(savedConfiguration, settings)!;
        Assert.NotSame(firstAccess, recreated.ResultStatisticsWindowState);
        AssertDefaultStatisticsState(recreated.ResultStatisticsWindowState, today);
    }

    [Fact]
    public void StatisticsWindowConfigPersistsCombinedPreferenceIndependently()
    {
        var configuration = new CycleTimeStatisticsWindowConfig { EnableCombinedStatistics = true };

        string json = JsonConvert.SerializeObject(configuration);
        CycleTimeStatisticsWindowConfig restored = JsonConvert.DeserializeObject<CycleTimeStatisticsWindowConfig>(json)!;

        Assert.True(restored.EnableCombinedStatistics);
        Assert.DoesNotContain(nameof(ProjectARVRProConfig.ResultStatisticsWindowState), json, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(CycleTimeStatisticsWindowConfig.EnableCombinedStatistics), JsonConvert.SerializeObject(new ResultStatisticsWindowState()), StringComparison.Ordinal);
    }

    [Fact]
    public void ObjectiveRecordUsesTheRealSessionStartTime()
    {
        DateTime sessionStart = DateTime.Now.AddSeconds(-5);
        var result = new ProjectARVRReuslt
        {
            Id = 10,
            BatchId = 20,
            SN = "SN-SESSION",
            Model = "W255",
            Result = true,
        };
        var objectiveResult = new ObjectiveTestResult
        {
            SessionStartTime = sessionStart,
            TotalResult = true,
        };

        ObjectiveTestResultRecord record = ObjectiveTestResultRecord.Create(result, objectiveResult);

        Assert.Equal(sessionStart, record.CreateTime);
        Assert.True(record.UpdateTime >= sessionStart);
        Assert.False(record.IsFinalized);
        Assert.DoesNotContain(nameof(ObjectiveTestResult.SessionStartTime), Newtonsoft.Json.JsonConvert.SerializeObject(objectiveResult));
    }

    [Fact]
    public void ProductionBucketsUseTheCompletionTime()
    {
        DateTime from = new(2026, 8, 9);
        ResultStatisticsSample sample = CreateSample(
            1,
            "SN-CROSS-HOUR",
            true,
            new DateTime(2026, 8, 9, 9, 59, 59, 500),
            1_000);

        ResultStatistics statistics = ResultStatisticsCalculator.Calculate(
            [sample],
            from,
            from.AddDays(1),
            new DateTime(2026, 8, 9, 10, 30, 0));

        ResultStatisticsHourlyRow row = Assert.Single(statistics.HourlyRows);
        Assert.Equal("2026/08/09 10:00", row.HourText);
        Assert.Equal(1, statistics.CurrentHourCount);
    }

    [Fact]
    public void CycleTimeGroupsExposeTheWholeExecutionResult()
    {
        CycleTimeResultSample[] samples =
        [
            new() { Id = 1, SN = "SN-A", TestType = 0, Result = true, RunTime = 100 },
            new() { Id = 2, SN = "SN-A", TestType = 1, Result = false, RunTime = 200 },
            new() { Id = 3, SN = "SN-A", TestType = 0, Result = true, RunTime = 300 },
        ];

        IReadOnlyList<CycleTimeGroup> groups = CycleTimeCalculator.Calculate(samples);

        Assert.Equal(2, groups.Count);
        Assert.False(groups[1].Result);
        Assert.Equal("FAIL", groups[1].ResultText);
        Assert.True(groups[0].Result);
    }

    [Fact]
    public void CalculatorBuildsOverallHourlyAndDailyStatistics()
    {
        DateTime now = new(2026, 8, 9, 10, 30, 0);
        DateTime from = new(2026, 8, 8);
        DateTime toExclusive = new(2026, 8, 10);
        ResultStatisticsSample[] samples =
        [
            CreateSample(1, "SN-1", true, new DateTime(2026, 8, 8, 23, 0, 0), 1_000),
            CreateSample(2, "SN-2", false, new DateTime(2026, 8, 9, 9, 0, 0), 2_000),
            CreateSample(3, "SN-3", true, new DateTime(2026, 8, 9, 10, 0, 0), 3_000),
            CreateSample(4, "SN-4", false, new DateTime(2026, 8, 9, 10, 15, 0), 4_000),
        ];
        samples[0].FlowRunTimeMilliseconds = -20;
        samples[1].FlowRunTimeMilliseconds = 3_000;
        Array.Reverse(samples);

        ResultStatistics statistics = ResultStatisticsCalculator.Calculate(samples, from, toExclusive, now);

        Assert.Equal(4, statistics.TotalCount);
        Assert.Equal(2, statistics.PassCount);
        Assert.Equal(2, statistics.FailCount);
        Assert.Equal(0.5, statistics.PassRate, 6);
        Assert.Equal(0.5, statistics.FailRate, 6);
        Assert.Equal(2_500, statistics.AverageCtMilliseconds);
        Assert.Equal(1_000, statistics.MinimumCtMilliseconds);
        Assert.Equal(4_000, statistics.MaximumCtMilliseconds);
        Assert.Equal(2, statistics.FlowRunTimeSampleCount);
        Assert.Equal(1_500, statistics.AverageFlowRunTimeMilliseconds);
        Assert.Equal(2, statistics.CurrentHourCount);
        Assert.Equal(3, statistics.TodayCount);

        Assert.Equal(3, statistics.HourlyRows.Count);
        ResultStatisticsHourlyRow currentHour = statistics.HourlyRows[0];
        Assert.Equal("2026/08/09 10:00", currentHour.HourText);
        Assert.Equal(2, currentHour.TotalCount);
        Assert.Equal(1, currentHour.PassCount);
        Assert.Equal(1, currentHour.FailCount);
        Assert.Equal("50.00%", currentHour.PassRateText);
        Assert.Equal("3.500 s", currentHour.AverageCtText);

        Assert.Equal(2, statistics.DailyRows.Count);
        Assert.Equal("2026/08/09", statistics.DailyRows[0].DateText);
        Assert.Equal(3, statistics.DailyRows[0].TotalCount);
    }

    [Fact]
    public void CalculatorFiltersRangeAndClampsNegativeCycleTime()
    {
        DateTime from = new(2026, 8, 9);
        DateTime toExclusive = from.AddDays(1);
        ResultStatisticsSample[] samples =
        [
            new ResultStatisticsSample
            {
                Id = 1,
                SN = "SN-1",
                Result = true,
                StartTime = from.AddHours(1),
                EndTime = from,
            },
            CreateSample(2, "outside", false, toExclusive, 5_000),
        ];

        ResultStatistics statistics = ResultStatisticsCalculator.Calculate(samples, from, toExclusive, from.AddHours(2));

        Assert.Equal(1, statistics.TotalCount);
        Assert.Equal(0, statistics.AverageCtMilliseconds);
        Assert.Equal("0.000 s", statistics.AverageCtText);
        Assert.Equal(from, Assert.Single(statistics.HourlyRows).Hour);
        Assert.Equal(from, new ResultStatisticsSample { StartTime = from }.ProductionTime);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ResultStatisticsCalculator.Calculate(samples, toExclusive, from, from));
    }

    [Fact]
    public void SnSummariesGroupRepeatedSerialNumbersAndIgnoreEmptyValues()
    {
        DateTime start = new(2026, 8, 9, 8, 0, 0);
        ResultStatisticsSample[] samples =
        [
            CreateSample(1, "SN-A", true, start, 1_000),
            CreateSample(2, " SN-A ", false, start.AddHours(1), 2_000),
            CreateSample(3, "SN-B", true, start.AddHours(2), 3_000),
            CreateSample(4, "  ", false, start.AddHours(3), 4_000),
        ];

        IReadOnlyList<ResultStatisticsSnSummary> summaries = ResultStatisticsCalculator.CalculateSnSummaries(samples);

        Assert.Equal(2, summaries.Count);
        ResultStatisticsSnSummary snB = summaries[0];
        Assert.Equal("SN-B", snB.SN);
        Assert.Equal(1, snB.TotalCount);
        ResultStatisticsSnSummary snA = summaries[1];
        Assert.Equal("SN-A", snA.SN);
        Assert.Equal(2, snA.TotalCount);
        Assert.Equal(1, snA.PassCount);
        Assert.Equal(1, snA.FailCount);
        Assert.Equal("50.00%", snA.PassRateText);
        Assert.Equal(start, snA.FirstTime);
        Assert.Equal(start.AddHours(1).AddMilliseconds(2_000), snA.LastTime);
    }

    [Fact]
    public void SnSuggestionFilterPrioritizesPrefixMatchesAndCapsTheDropdown()
    {
        var suggestions = new ResultStatisticsSuggestions(["ZZ-AB", " AB-20 ", "ab-10", "AB-30", "ab-20", "unrelated", "  "]);

        Assert.Equal(["ab-10", "AB-20", "AB-30"], suggestions.Filter("ab", 3));
        Assert.Equal(["ab-10", "AB-20", "AB-30", "ZZ-AB"], suggestions.Filter(" ab ", 4));
        Assert.Equal(["AB-20"], suggestions.Filter("ab-20", 1));
        Assert.Equal(["ZZ-AB", "AB-20"], suggestions.Filter(string.Empty, 2));
        Assert.Empty(suggestions.Filter("ab", 0));
        Assert.Empty(suggestions.Filter("missing", 20));
    }

    [Fact]
    public void SuggestionFilterFillsFromBothSidesOfThePrefixRangeInOrder()
    {
        var suggestions = new ResultStatisticsSuggestions(["z-PG", " PG-Z ", "pg-A", "a-PG", "b-PG", "a-other"]);

        Assert.Equal(["pg-A", "PG-Z", "a-PG"], suggestions.Filter(" PG ", 3));
        Assert.Equal(["pg-A", "PG-Z", "a-PG", "b-PG", "z-PG"], suggestions.Filter("pg", int.MaxValue));
        Assert.Equal(["a-PG", "b-PG", "z-PG"], suggestions.Filter("-PG", 5));
        Assert.Empty(suggestions.Filter("missing", 20));
    }

    [Fact]
    public void SuggestionFilterMatchesOrdinalSearchDuringSupplementaryCharacterEntry()
    {
        string[] names = ["Z-\U00010428", "\U00010400-C", "a-\U00010400", "\U00010428-A", "\uE001", "ascii"];
        var suggestions = new ResultStatisticsSuggestions(names);
        string[] ordered = names.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (string filter in new[] { "\uD801", "\U00010428" })
        {
            bool IsPrefix(string name) => name.StartsWith(filter, StringComparison.OrdinalIgnoreCase);
            bool Contains(string name) => name.Contains(filter, StringComparison.OrdinalIgnoreCase);
            string[] expected = ordered.Where(IsPrefix).Concat(ordered.Where(name => !IsPrefix(name) && Contains(name))).Take(3).ToArray();
            Assert.Equal(expected, suggestions.Filter(filter, 3));
        }
    }

    [Fact]
    public void DataStoreCreatesIndexesAndSeparatesStatisticsFromPagedRecords()
    {
        using var database = new TemporaryResultDatabase();
        ResultStatisticsDataStore store = new(database.Path);
        store.InitializeSchema();
        database.Insert(
            CreateRecord("SN-A", true, new DateTime(2026, 8, 9, 8, 0, 0), 1_000, "first"),
            CreateRecord("SN-A", false, new DateTime(2026, 8, 9, 9, 0, 0), 2_000, "second"),
            CreateRecord("SN-B", true, new DateTime(2026, 8, 9, 10, 0, 0), 3_000, "third"),
            CreateRecord("SN-A", true, new DateTime(2026, 8, 10, 8, 0, 0), 4_000, "outside"),
            CreateRecord("SN-A", false, new DateTime(2026, 8, 9, 11, 0, 0), 5_000, "in-progress", false));

        var query = new ResultStatisticsQuery
        {
            From = new DateTime(2026, 8, 9),
            ToExclusive = new DateTime(2026, 8, 10),
            SN = "SN-A",
            PageSize = 1,
        };

        ResultStatistics statistics = store.QueryStatistics(query, new DateTime(2026, 8, 9, 9, 30, 0));
        IReadOnlyList<ResultStatisticsRecordRow> records = store.QueryRecords(query);

        Assert.Equal(2, statistics.TotalCount);
        Assert.Equal(1, statistics.PassCount);
        Assert.Equal(1, statistics.FailCount);
        Assert.Equal(2, store.QueryRecordCount(query));
        ResultStatisticsRecordRow record = Assert.Single(records);
        Assert.Equal("second", record.LastModel);
        Assert.Equal(2, record.ExecutionIndex);
        Assert.Equal("第 2 次", record.ExecutionText);
        Assert.Equal("FAIL", record.ResultText);
        Assert.Equal("2.000 s", record.CycleTimeText);
        Assert.NotNull(store.GetRecord(record.Id));
        ObjectiveTestResultRecord selectedRecord = Assert.Single(store.GetRecords([record.Id, record.Id, -1]));
        Assert.Equal(record.Id, selectedRecord.Id);

        ResultStatistics passOnly = store.QueryStatistics(new ResultStatisticsQuery
        {
            From = query.From,
            ToExclusive = query.ToExclusive,
            SN = query.SN,
            Result = true,
            PageSize = 1,
        }, new DateTime(2026, 8, 9, 9, 30, 0));
        Assert.Equal(1, passOnly.TotalCount);
        Assert.Equal(1, passOnly.PassCount);

        IReadOnlyList<ResultStatisticsRecordRow> passRecords = store.QueryRecords(new ResultStatisticsQuery
        {
            From = query.From,
            ToExclusive = query.ToExclusive,
            SN = query.SN,
            Result = true,
            PageSize = 10,
        });
        ResultStatisticsRecordRow passRecord = Assert.Single(passRecords);
        Assert.Equal("first", passRecord.LastModel);
        Assert.Equal("第 1 次", passRecord.ExecutionText);

        IReadOnlyList<ResultStatisticsRecordRow> secondPage = store.QueryRecords(new ResultStatisticsQuery
        {
            From = query.From,
            ToExclusive = query.ToExclusive,
            SN = query.SN,
            PageNumber = 2,
            PageSize = 1,
        });
        ResultStatisticsRecordRow firstRecord = Assert.Single(secondPage);
        Assert.Equal("first", firstRecord.LastModel);
        Assert.Equal("第 1 次", firstRecord.ExecutionText);

        HashSet<string> indexNames = database.QueryIndexNames();
        Assert.Contains("IX_ObjectiveTestResultRecord_SN", indexNames);
        Assert.Contains("IX_ObjectiveTestResultRecord_TrimSN_Id", indexNames);
        Assert.Contains("IX_ObjectiveTestResultRecord_CreateTime", indexNames);
        Assert.Contains("IX_ObjectiveTestResultRecord_UpdateTime", indexNames);
        Assert.Contains("IX_ObjectiveTestResultRecord_TotalResult", indexNames);
        Assert.Contains("IX_ObjectiveTestResultRecord_IsFinalized_UpdateTime", indexNames);
        Assert.Contains("IX_ObjectiveTestResultRecord_Statistics", indexNames);
        Assert.Contains("IX_ARVRReuslt_CreateTime", indexNames);
        Assert.Contains("IX_ARVRReuslt_SN_CreateTime", indexNames);
        Assert.Contains("IX_ARVRReuslt_SN_Id", indexNames);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BatchPageUsesCommittedRowsAndReadsTheLastAvailablePageAfterDeletion(bool readOnly)
    {
        using var database = new TemporaryResultDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        DateTime day = new(2026, 9, 19);
        database.Insert(
            CreateRecord("SN-A", true, day.AddHours(8), 1_000, "first", null),
            CreateRecord("SN-A", true, day.AddHours(9), 1_000, "second", true),
            CreateRecord("SN-A", true, day.AddHours(10), 1_000, "third", true),
            CreateRecord("SN-A", true, day.AddHours(11), 1_000, "unfinished", false),
            CreateRecord("SN-A", false, day.AddHours(12), 1_000, "rejected", true),
            CreateRecord("OTHER", true, day.AddHours(13), 1_000, "other", true));
        var store = new ResultStatisticsDataStore(database.Path, readOnly);
        store.InitializeSchema();
        ResultStatisticsQuery Query(string sn) => new()
        {
            From = day, ToExclusive = day.AddDays(1), SN = sn, Result = true, PageNumber = 3, PageSize = 1,
        };

        using var writer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database.Path, Pooling = false }.ToString());
        writer.Open();
        using var transaction = writer.BeginTransaction();
        using var delete = writer.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = "DELETE FROM ObjectiveTestResultRecord WHERE LastModel = 'third'";
        Assert.Equal(1, delete.ExecuteNonQuery());

        var beforeCommit = store.QueryRecordPage(Query("SN-A"));
        Assert.Equal(3, beforeCommit.TotalCount);
        Assert.Equal(3, beforeCommit.PageNumber);
        Assert.Equal("first", Assert.Single(beforeCommit.Rows).LastModel);

        transaction.Commit();

        var afterCommit = store.QueryRecordPage(Query("SN-A"));
        Assert.Equal(2, afterCommit.TotalCount);
        Assert.Equal(2, afterCommit.PageNumber);
        Assert.Equal("first", Assert.Single(afterCommit.Rows).LastModel);

        var empty = store.QueryRecordPage(Query("missing"));
        Assert.Equal(1, empty.PageNumber);
        Assert.Equal(0, empty.TotalCount);
        Assert.Empty(empty.Rows);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FlowPageUsesCommittedRowsAndReadsTheLastAvailablePageAfterDeletion(bool readOnly, bool search)
    {
        using var database = new TemporaryResultDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        var store = new ResultStatisticsDataStore(database.Path, readOnly);
        store.InitializeSchema();
        DateTime day = new(2026, 11, 25);
        ProjectARVRReuslt first = Step("Test_%", day.AddHours(1), true);
        ProjectARVRReuslt second = Step("Test_%", day.AddHours(2), true);
        ProjectARVRReuslt third = Step("Test_%", day.AddHours(3), true);
        if (search)
        {
            Step("Test_AA", day.AddHours(4), true);
            Step("Test_%", day.AddHours(5), false);
            Step("Test_%", day.AddDays(1), true);
        }

        FlowExecutionQuery Query(int pageNumber = 3, int pageSize = 1) => new()
        {
            From = search ? day : DateTime.MinValue,
            ToExclusive = search ? day.AddDays(1) : DateTime.MaxValue,
            Model = search ? "_%" : null,
            Result = search ? true : null,
            PageNumber = pageNumber,
            PageSize = pageSize,
        };

        using var writer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database.Path, Pooling = false }.ToString());
        writer.Open();
        using var transaction = writer.BeginTransaction();
        using var delete = writer.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = "DELETE FROM ARVRReuslt WHERE Id = @Id";
        delete.Parameters.AddWithValue("@Id", third.Id);
        Assert.Equal(1, delete.ExecuteNonQuery());

        var before = store.QueryFlowPage(Query());
        Assert.Equal(3, before.TotalCount);
        Assert.Equal(3, before.PageNumber);
        Assert.Equal(first.Id, Assert.Single(before.Rows).Id);

        transaction.Commit();
        var after = store.QueryFlowPage(Query());
        Assert.Equal(2, after.TotalCount);
        Assert.Equal(2, after.PageNumber);
        Assert.Equal(first.Id, Assert.Single(after.Rows).Id);

        var oversized = store.QueryFlowPage(Query(int.MaxValue, pageSize: 2));
        Assert.Equal(1, oversized.PageNumber);
        Assert.Equal([second.Id, first.Id], oversized.Rows.Select(row => row.Id));

        delete.Transaction = null;
        delete.CommandText = "DELETE FROM ARVRReuslt WHERE Id = @FirstId OR Id = @SecondId";
        delete.Parameters.Clear();
        delete.Parameters.AddWithValue("@FirstId", first.Id);
        delete.Parameters.AddWithValue("@SecondId", second.Id);
        Assert.Equal(2, delete.ExecuteNonQuery());

        var empty = store.QueryFlowPage(Query(int.MaxValue, pageSize: 2));
        Assert.Equal(1, empty.PageNumber);
        Assert.Equal(0, empty.TotalCount);
        Assert.Empty(empty.Rows);

        ProjectARVRReuslt Step(string model, DateTime time, bool result) => database.InsertFlow(new()
        {
            SN = "SN-A", Model = model, CreateTime = time, Result = result,
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordPageAndDashboardUseTheSameBoundaryFromHistoryOutsideFilters(bool readOnly)
    {
        using var database = new TemporaryResultDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        var store = new ResultStatisticsDataStore(database.Path, readOnly);
        DateTime day = new(2026, 9, 19);
        var previous = CreateRecord("  SN-A", true, day.AddDays(-1), 1_000, "previous", true);
        previous.ResultId = InsertFlow(previous, 10_000);
        var failed = CreateRecord("SN-A  ", false, day.AddHours(8), 1_000, "filtered", true);
        failed.ResultId = InsertFlow(failed, 20_000);
        var interrupted = CreateRecord("SN-A", false, day.AddHours(9), 1_000, "unfinished", false);
        interrupted.ResultId = InsertFlow(interrupted, 30_000);
        var selected = CreateRecord("SN-A", true, day.AddHours(10), 1_000, "selected", true);
        selected.ResultId = InsertFlow(selected, 4_000);
        var later = CreateRecord(" SN-A  ", true, day.AddDays(1), 1_000, "later", true);
        later.ResultId = InsertFlow(later, 50_000);
        database.Insert(previous, failed, interrupted, selected, CreateRecord("OTHER", true, day.AddHours(11), 1_000, "other", true), later);

        var query = new ResultStatisticsQuery
        {
            From = day, ToExclusive = day.AddDays(1), SN = "SN-A", Result = true, PageSize = 1,
        };
        ResultStatisticsRecordRow row = Assert.Single(store.QueryRecords(query));

        Assert.Equal("selected", row.LastModel);
        Assert.Equal(3, row.ExecutionIndex);
        Assert.Equal(interrupted.ResultId, row.PreviousResultId);
        var summary = store.QueryDashboard(query, ResultStatisticsPeriodMode.Day, day).Summary;
        Assert.Equal(1, summary.FlowRunTimeSampleCount);
        Assert.Equal(4_000, summary.AverageFlowRunTimeMilliseconds);

        int InsertFlow(ObjectiveTestResultRecord record, long runTime) =>
            database.InsertFlow(new() { SN = "SN-A", CreateTime = record.CreateTime, RunTime = runTime }).Id;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SerialAndFlowNameFiltersTreatSqlWildcardCharactersAsLiteralText(bool readOnly)
    {
        using var database = new TemporaryResultDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        var store = new ResultStatisticsDataStore(database.Path, readOnly);
        DateTime day = new(2026, 9, 19);
        const string matchingSerial = "BODY_L_120000";
        const string unrelatedSerial = "BODYXLX120000";
        const string matchingModel = @"Mtf\_Fast%Test";
        const string unrelatedModel = @"Mtf\XFastYTest";
        database.Insert(
            CreateRecord(matchingSerial, true, day.AddHours(8), 1_000, "first", true),
            CreateRecord(unrelatedSerial, true, day.AddHours(9), 1_000, "second", true));
        database.InsertFlow(new() { SN = matchingSerial, Model = matchingModel, CreateTime = day.AddHours(8), RunTime = 500 });
        database.InsertFlow(new() { SN = unrelatedSerial, Model = unrelatedModel, CreateTime = day.AddHours(9), RunTime = 500 });
        var records = new ResultStatisticsQuery { From = day, ToExclusive = day.AddDays(1), SN = " body_l_120000 " };
        var flows = new FlowExecutionQuery { From = day, ToExclusive = day.AddDays(1), Model = @" mtf\_fast% " };

        ResultStatisticsDashboard dashboard = store.QueryDashboard(records, ResultStatisticsPeriodMode.Day, day);
        ResultStatisticsDashboard monthlyDashboard = store.QueryDashboard(records, ResultStatisticsPeriodMode.All, day);
        Assert.Equal(1, store.QueryRecordCount(records));
        Assert.Equal(matchingSerial, Assert.Single(store.QueryRecords(records)).SN);
        Assert.Equal(1, store.QueryStatistics(records, day).TotalCount);
        Assert.Equal(1, dashboard.Summary.TotalCount);
        Assert.Single(dashboard.Trend);
        Assert.Equal(1, monthlyDashboard.Summary.TotalCount);
        Assert.Equal(1, Assert.Single(monthlyDashboard.Trend).TotalCount);
        Assert.Equal(1, store.QueryFlowExecutionCount(flows));
        Assert.Equal(matchingModel, Assert.Single(store.QueryFlowExecutions(flows)).Model);
        var search = store.QueryFlowPage(flows);
        Assert.Equal(1, search.TotalCount);
        Assert.Equal(matchingModel, Assert.Single(search.Rows).Model);
    }

    [Fact]
    public void LiveDashboardReadsCommittedStatisticsWhileAResultWriterHoldsTheWriteTransaction()
    {
        using var database = new TemporaryResultDatabase();
        var store = new ResultStatisticsDataStore(database.Path);
        store.InitializeSchema();
        DateTime day = new(2026, 9, 19);
        database.Insert(CreateRecord("SN-A", true, day.AddHours(8), 1_000, "finished", true));
        var query = new ResultStatisticsQuery { From = day, ToExclusive = day.AddDays(1), Result = true };

        using var writer = new SqliteConnection($"Data Source={database.Path};Pooling=False");
        writer.Open();
        using SqliteTransaction pending = writer.BeginTransaction();
        using SqliteCommand command = writer.CreateCommand();
        command.Transaction = pending;
        command.CommandText = "UPDATE ObjectiveTestResultRecord SET TotalResult = 0;";
        Assert.Equal(1, command.ExecuteNonQuery());

        ResultStatisticsDashboard duringWrite = store.QueryDashboard(query, ResultStatisticsPeriodMode.Day, day.AddHours(10));
        Assert.Equal(1, duringWrite.Summary.PassCount);
        Assert.Single(duringWrite.Trend);

        pending.Commit();
        ResultStatisticsDashboard afterCommit = store.QueryDashboard(query, ResultStatisticsPeriodMode.Day, day.AddHours(10));
        Assert.Equal(0, afterCommit.Summary.TotalCount);
        Assert.Empty(afterCommit.Trend);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DashboardAveragesBatchFlowRuntimeWithoutPgOrPreviousExecutions(bool readOnly)
    {
        using var database = new TemporaryResultDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        ResultStatisticsDataStore store = new(database.Path, readOnly);
        DateTime day = new(2026, 9, 19);
        ProjectARVRReuslt previous = database.InsertFlow(new() { SN = "SN-A", CreateTime = day.AddSeconds(-20), RunTime = 5_000 });
        ObjectiveTestResultRecord previousRecord = CreateRecord("  SN-A  ", true, day.AddSeconds(-30), 10_000, "previous", true);
        previousRecord.ResultId = previous.Id;
        database.Insert(previousRecord);
        database.InsertFlow(new() { SN = "SN-A", CreateTime = day.AddSeconds(8), RunTime = 1_000 });
        ProjectARVRReuslt firstEnd = database.InsertFlow(new() { SN = "SN-A", CreateTime = day.AddSeconds(12), RunTime = 2_000 });
        ObjectiveTestResultRecord first = CreateRecord("SN-A", true, day, 24_000, "first", true);
        first.ResultId = firstEnd.Id;
        database.Insert(first);
        database.InsertFlow(new() { SN = "OTHER", CreateTime = day.AddMinutes(1), RunTime = 70_000 });
        ProjectARVRReuslt secondEnd = database.InsertFlow(new() { SN = "SN-A", CreateTime = day.AddMinutes(1).AddSeconds(15), RunTime = 9_000 });
        ObjectiveTestResultRecord second = CreateRecord("SN-A", false, day.AddMinutes(1), 20_000, "second", true);
        second.ResultId = secondEnd.Id;
        database.Insert(second, CreateRecord("MISSING", true, day.AddMinutes(2), 8_000, "missing", true));
        ProjectARVRReuslt pendingFlow = database.InsertFlow(new() { SN = "SN-A", CreateTime = day.AddMinutes(3), RunTime = 40_000 });
        ObjectiveTestResultRecord pending = CreateRecord("SN-A", true, day.AddMinutes(3), 5_000, "pending", false);
        pending.ResultId = pendingFlow.Id;
        database.Insert(pending);
        ProjectARVRReuslt nextFlow = database.InsertFlow(new() { SN = "NEXT", CreateTime = day.AddDays(1), RunTime = 99_000 });
        ObjectiveTestResultRecord next = CreateRecord("NEXT", true, day.AddDays(1), 5_000, "next", true);
        next.ResultId = nextFlow.Id;
        database.Insert(next);
        var query = new ResultStatisticsQuery { From = day, ToExclusive = day.AddDays(1), PageSize = 1 };

        foreach (ResultStatisticsPeriodMode mode in Enum.GetValues<ResultStatisticsPeriodMode>())
        {
            ResultStatisticsDashboard full = store.QueryDashboard(query, mode, day.AddDays(1));
            ResultStatisticsDashboard withoutTrend = store.QueryDashboard(query, mode, day.AddDays(1), includeTrend: false);
            Assert.NotEmpty(full.Trend);
            Assert.Empty(withoutTrend.Trend);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(full.Summary), System.Text.Json.JsonSerializer.Serialize(withoutTrend.Summary));
            ResultStatistics summary = withoutTrend.Summary;
            Assert.Equal(3, summary.TotalCount);
            Assert.Equal(2, summary.FlowRunTimeSampleCount);
            Assert.Equal(6_000, summary.AverageFlowRunTimeMilliseconds);
            Assert.Equal(ResultStatisticsCalculator.FormatMilliseconds(6_000), summary.AverageFlowRunTimeText);
            Assert.Equal(0, summary.TodayCount);
            Assert.Equal(52_000d / 3, summary.AverageCtMilliseconds, 1);
        }

        ResultStatistics filtered = store.QueryDashboard(new()
        {
            From = day, ToExclusive = day.AddDays(1), SN = "SN-A", Result = true,
        }, ResultStatisticsPeriodMode.Day, day).Summary;
        Assert.Equal(1, filtered.FlowRunTimeSampleCount);
        Assert.Equal(3_000, filtered.AverageFlowRunTimeMilliseconds);
        ResultStatistics missing = store.QueryDashboard(new()
        {
            From = day, ToExclusive = day.AddDays(1), SN = "MISSING",
        }, ResultStatisticsPeriodMode.Day, day).Summary;
        Assert.Equal(1, missing.TotalCount);
        Assert.Equal(0, missing.FlowRunTimeSampleCount);
        Assert.Equal("-", missing.AverageFlowRunTimeText);
    }

    [Fact]
    public void PreparedLiveStatisticsReadCommittedResultsWhileAWriterHoldsWalTransaction()
    {
        using var database = new TemporaryResultDatabase();
        using var manager = new ViewResultManager(database.Path, new ViewResultManagerConfig());
        DateTime day = new(2026, 9, 19);
        database.Insert(
            CreateRecord("LIVE_L_010000", true, day.AddHours(1), 20_000, "left", true),
            CreateRecord("LIVE_R_010030", true, day.AddHours(1).AddSeconds(30), 20_000, "right", true));

        using var writer = new SqliteConnection($"Data Source={database.Path};Pooling=False");
        writer.Open();
        using var pending = writer.BeginTransaction();
        using var command = writer.CreateCommand();
        command.Transaction = pending;
        command.CommandText = """UPDATE "ObjectiveTestResultRecord" SET "TotalResult" = 0;""";
        Assert.Equal(2, command.ExecuteNonQuery());

        var query = new ResultStatisticsQuery { From = day, ToExclusive = day.AddDays(1) };
        var summary = manager.StatisticsStore.QueryDashboard(query, ResultStatisticsPeriodMode.Day, day).Summary;
        Assert.Equal(2, summary.TotalCount);
        Assert.Equal(2, summary.PassCount);
        Assert.All(manager.StatisticsStore.QueryRecords(query), row => Assert.True(row.Result));
        var combined = Assert.Single(manager.StatisticsStore.QueryCombinedRecords(new()
        {
            From = day.AddDays(-6), ToExclusive = day.AddDays(1),
        }).Rows);
        Assert.True(combined.Result);
        Assert.Equal("left", combined.Left.LastModel);
        Assert.Equal("right", combined.Right.LastModel);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IndexlessOfflineStatisticsPreserveFlowBoundariesAndAcrossMidnightPairs(bool legacySchema)
    {
        using var database = new TemporaryResultDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        DateTime day = new(2026, 9, 19);
        const string left = "  FRAME_L_235940  ";
        const string right = "FRAME_R_000002";
        int earlierRight = InsertExecution(right, day.AddMinutes(-5), 2_000);
        database.InsertFlow(new() { SN = left.Trim(), CreateTime = day.AddSeconds(-30), RunTime = 99_000 });
        InsertExecution(left, day.AddSeconds(-40), 3_000);
        int firstRight = InsertExecution(right, day.AddSeconds(2), 5_000);
        database.InsertFlow(new() { SN = $" {right} ", CreateTime = day.AddSeconds(35), RunTime = 98_000 });
        InsertExecution(right, day.AddMinutes(1), 7_000);
        database.DropFlowSerialIndexes();
        if (legacySchema)
            database.DropFinalizedColumnForLegacySchema();
        HashSet<string> indexesBefore = database.QueryIndexNames();
        HashSet<string> columnsBefore = database.QueryColumnNames();

        var store = new ResultStatisticsDataStore(database.Path, readOnly: true);
        var query = new ResultStatisticsQuery { From = day, ToExclusive = day.AddDays(1), PageSize = 2 };
        foreach (ResultStatisticsPeriodMode mode in new[] { ResultStatisticsPeriodMode.Day, ResultStatisticsPeriodMode.All })
        {
            var dashboard = store.QueryDashboard(query, mode, day);
            Assert.Equal(2, dashboard.Summary.TotalCount);
            Assert.Equal(2, dashboard.Summary.FlowRunTimeSampleCount);
            Assert.Equal(6_000, dashboard.Summary.AverageFlowRunTimeMilliseconds);
            var combined = store.QueryCombinedDashboard(query, mode, day);
            Assert.Equal(1, combined.Summary.TotalCount);
            Assert.Equal(8_000, combined.Summary.AverageFlowRunTimeMilliseconds);
        }

        var page = store.QueryRecords(query);
        Assert.Equal([7_000L, 5_000L], page.Select(row => row.FlowRunTimeMilliseconds));
        Assert.Equal([firstRight, earlierRight], page.Select(row => row.PreviousResultId));
        var pair = Assert.Single(store.QueryCombinedRecords(query).Rows);
        Assert.Equal(3_000, pair.Left.FlowRunTimeMilliseconds);
        Assert.Equal(5_000, pair.Right.FlowRunTimeMilliseconds);
        Assert.True(indexesBefore.SetEquals(database.QueryIndexNames()));
        Assert.True(columnsBefore.SetEquals(database.QueryColumnNames()));

        int InsertExecution(string sn, DateTime start, long runtime)
        {
            var record = CreateRecord(sn, true, start, 20_000, "flow", true);
            record.ResultId = database.InsertFlow(new() { SN = sn, CreateTime = start.AddSeconds(10), RunTime = runtime }).Id;
            database.Insert(record);
            return record.ResultId;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyTimeBoundedStepsContributeToSingleAndCombinedStatistics(bool readOnly)
    {
        using var database = new TemporaryResultDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        DateTime day = new(2026, 11, 25);
        DateTime leftStart = day.AddSeconds(-40);
        DateTime rightEnd = day.AddMilliseconds(20_120);
        const string left = "FRAME_L_235920";
        const string right = "FRAME_R_000000";

        int leftFirst = Step(left, leftStart, 2_000);
        int leftLast = Step(left, leftStart.AddSeconds(20), 500);
        Step(left, leftStart.AddSeconds(21), 90_000);
        Step(left, leftStart.AddSeconds(1), 91_000, Guid.NewGuid().ToString("N"));
        Step("other SN", leftStart.AddSeconds(1), 92_000);

        Step(right, day.AddTicks(-1), 93_000);
        int rightFirst = Step(right, day, 5_000);
        Step(right, day.AddSeconds(1), 94_000, Guid.NewGuid().ToString("N"));
        Step(right, rightEnd.AddTicks(1), 95_000);
        int rightLast = Step(right, rightEnd, 1_000);
        Step(right, day.AddSeconds(1), 96_000);
        DateTime earlier = day.AddDays(-3);
        int predecessorId = Step(right, earlier.AddSeconds(1), 9_000);

        var predecessor = CreateRecord(right, true, earlier, 20_000, "old right", true);
        predecessor.ResultId = predecessorId;
        var leftRecord = CreateRecord(left, true, leftStart, 20_000, "left", true);
        var rightRecord = CreateRecord(right, true, day, 20_120, "right", true);
        rightRecord.ResultId = rightLast;
        database.Insert(predecessor, leftRecord, rightRecord);
        if (readOnly)
            database.DropFlowSerialIndexes();

        var store = new ResultStatisticsDataStore(database.Path, readOnly);
        var bothDays = new ResultStatisticsQuery { From = day.AddDays(-1), ToExclusive = day.AddDays(1) };
        var midnight = new ResultStatisticsQuery { From = day, ToExclusive = day.AddDays(1) };
        var rows = store.QueryRecords(bothDays).ToDictionary(row => row.SN);
        Assert.Equal(0, rows[left].ResultId);
        Assert.Equal(predecessorId, rows[right].PreviousResultId);
        Assert.Equal([leftFirst, leftLast], store.QueryFlowDetails(rows[left]).Select(step => step.Id));
        Assert.Equal([rightFirst, rightLast], store.QueryFlowDetails(rows[right]).Select(step => step.Id));
        Assert.Equal(2, rows[left].FlowCount);
        Assert.Equal(2_500, rows[left].FlowRunTimeMilliseconds);
        Assert.Equal(2, rows[right].FlowCount);
        Assert.Equal(6_000, rows[right].FlowRunTimeMilliseconds);

        var dashboard = store.QueryDashboard(bothDays, ResultStatisticsPeriodMode.Week, day);
        Assert.Equal(2, dashboard.Summary.FlowRunTimeSampleCount);
        Assert.Equal(4_250, dashboard.Summary.AverageFlowRunTimeMilliseconds);

        var pair = Assert.Single(store.QueryCombinedRecords(midnight).Rows);
        Assert.Equal(4, pair.FlowCount);
        Assert.Equal(8_500, pair.FlowRunTimeMilliseconds);
        var combined = store.QueryCombinedDashboard(midnight, ResultStatisticsPeriodMode.Day, day);
        Assert.Equal(1, combined.Summary.FlowRunTimeSampleCount);
        Assert.Equal(8_500, combined.Summary.AverageFlowRunTimeMilliseconds);

        int Step(string sn, DateTime time, long runTime, string? sessionKey = null) => database.InsertFlow(new()
        {
            SN = sn, CreateTime = time, RunTime = runTime, ObjectiveSessionKey = sessionKey,
        }).Id;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CombinedDashboardSumsBothSidesAcrossMidnightAndExcludesIncompleteFlowData(bool readOnly)
    {
        using var database = new TemporaryResultDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        ResultStatisticsDataStore store = new(database.Path, readOnly);
        DateTime day = new(2026, 9, 19);
        InsertSide("BODY_L_235935", day.AddSeconds(-25), true, [3_000, 2_000]);
        InsertSide("BODY_R_000002", day.AddSeconds(2), false, [9_000]);
        InsertSide("BODY_L_120000", day.AddHours(12), true, [1_000]);
        InsertSide("BODY_R_120030", day.AddHours(12).AddSeconds(30), true, [3_000]);
        InsertSide("MISSING_L_130000", day.AddHours(13), true, [2_000]);
        InsertSide("MISSING_R_130030", day.AddHours(13).AddSeconds(30), true, []);
        InsertSide("UNPAIRED_L_140000", day.AddHours(14), true, [50_000]);
        var query = new ResultStatisticsQuery { From = day, ToExclusive = day.AddDays(1), PageSize = 1 };

        foreach (ResultStatisticsPeriodMode mode in Enum.GetValues<ResultStatisticsPeriodMode>())
        {
            ResultStatistics summary = store.QueryCombinedDashboard(query, mode, day.AddDays(1)).Summary;
            Assert.Equal(3, summary.TotalCount);
            Assert.Equal(2, summary.FlowRunTimeSampleCount);
            Assert.Equal(9_000, summary.AverageFlowRunTimeMilliseconds);
            Assert.Equal(0, summary.TodayCount);
            Assert.True(summary.AverageCtMilliseconds > summary.AverageFlowRunTimeMilliseconds);
        }

        ResultStatistics filtered = store.QueryCombinedDashboard(new()
        {
            From = day, ToExclusive = day.AddDays(1), SN = "BODY", Result = true,
        }, ResultStatisticsPeriodMode.Day, day).Summary;
        Assert.Equal(1, filtered.TotalCount);
        Assert.Equal(4_000, filtered.AverageFlowRunTimeMilliseconds);
        ResultStatistics missing = store.QueryCombinedDashboard(new()
        {
            From = day, ToExclusive = day.AddDays(1), SN = "MISSING",
        }, ResultStatisticsPeriodMode.Day, day).Summary;
        Assert.Equal(1, missing.TotalCount);
        Assert.Equal("-", missing.AverageFlowRunTimeText);

        var page = store.QueryCombinedRecords(new()
        {
            From = day, ToExclusive = day.AddDays(1), SN = "BODY", Result = false, PageSize = 1,
        });
        var failedPair = Assert.Single(page.Rows);
        Assert.Equal(2, failedPair.Left.FlowCount);
        Assert.Equal(1, failedPair.Right.FlowCount);
        Assert.Equal(1, failedPair.Left.ExecutionIndex);
        Assert.Equal(1, failedPair.Right.ExecutionIndex);
        Assert.Equal("flow", failedPair.Right.LastModel);

        Assert.Equal("MISSING", Assert.Single(ReadPage(1).Rows).SN);
        var middle = ReadPage(2);
        Assert.Equal(3, middle.TotalCount);
        Assert.True(Assert.Single(middle.Rows).Result);
        Assert.False(Assert.Single(ReadPage(3).Rows).Result);
        var pastEnd = ReadPage(4);
        Assert.Equal(3, pastEnd.TotalCount);
        Assert.Empty(pastEnd.Rows);

        ResultStatisticsCombinedPage ReadPage(int pageNumber) => store.QueryCombinedRecords(new()
        {
            From = day, ToExclusive = day.AddDays(7), PageSize = 1, PageNumber = pageNumber,
        });

        void InsertSide(string sn, DateTime start, bool pass, long[] runtimes)
        {
            int resultId = 0;
            foreach (long runtime in runtimes)
                resultId = database.InsertFlow(new() { SN = sn, CreateTime = start.AddSeconds(10), RunTime = runtime }).Id;
            ObjectiveTestResultRecord record = CreateRecord(sn, pass, start, 20_000, "flow", true);
            record.ResultId = resultId;
            database.Insert(record);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CombinedDayPagingPreservesOwnershipAcrossDateAndPageBoundaries(bool readOnly)
    {
        using var database = new TemporaryResultDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        DateTime day = new(2026, 11, 29);
        InsertSide("LEGACY_L_235930", day.AddDays(-2), day.AddDays(-2).AddSeconds(5), 100);
        InsertSide("LEGACY_L_235930", day.AddSeconds(-30), day.AddSeconds(-5), 200);
        InsertSide("LEGACY_R_000000", day, day.AddSeconds(5), 300, pass: false);
        InsertSide("CLOCK_L_120010", day.AddHours(12).AddSeconds(10), day.AddHours(12).AddSeconds(20), 400, keyed: true);
        InsertSide("CLOCK_R_115959", day.AddHours(12).AddSeconds(-1), day.AddHours(12).AddSeconds(5), 500, keyed: true);
        InsertSide("ORPHAN_L_130000", day.AddHours(13), day.AddHours(13).AddSeconds(10), 600, saveSummary: false);
        InsertSide("ORPHAN_R_130010", day.AddHours(13).AddSeconds(10), day.AddHours(13).AddSeconds(20), 700);
        DateTime nextDay = day.AddDays(1);
        InsertSide("NEXT_L_235945", nextDay.AddSeconds(-15), nextDay.AddSeconds(-5), 800);
        InsertSide("NEXT_R_235955", nextDay.AddSeconds(-5), nextDay, 900);
        if (readOnly)
            database.DropFlowSerialIndexes();
        var store = new ResultStatisticsDataStore(database.Path, readOnly);

        ResultStatisticsCombinedPage all = ReadEquivalentPage(page: 1, size: 2);
        Assert.Equal(2, all.TotalCount);
        Assert.Equal(["CLOCK", "LEGACY"], all.Rows.Select(row => row.SN));
        Assert.Equal(900, all.Rows[0].FlowRunTimeMilliseconds);
        Assert.Equal(0, all.Rows[0].CycleTimeMilliseconds);
        Assert.NotNull(all.Rows[0].Right.ObjectiveSessionKey);
        Assert.Equal(500, all.Rows[1].FlowRunTimeMilliseconds);
        Assert.Equal(2, all.Rows[1].Left.ExecutionIndex);
        Assert.Equal(0, all.Rows[1].Right.ResultId);
        Assert.Equal(day.AddSeconds(-5), all.Rows[1].LeftEndTime);
        Assert.Equal("CLOCK", Assert.Single(ReadEquivalentPage(page: 1, size: 1).Rows).SN);
        Assert.Equal("LEGACY", Assert.Single(ReadEquivalentPage(page: 2, size: 1).Rows).SN);
        ResultStatisticsCombinedPage pastEnd = ReadEquivalentPage(page: 99, size: 1);
        Assert.Equal(2, pastEnd.TotalCount);
        Assert.Empty(pastEnd.Rows);
        Assert.Equal("LEGACY", Assert.Single(ReadEquivalentPage(page: 1, size: 1, sn: "legacy_R", result: false).Rows).SN);

        ResultStatisticsCombinedPage ReadEquivalentPage(int page, int size, string? sn = null, bool? result = null)
        {
            ResultStatisticsCombinedPage ReadFrom(DateTime from) => store.QueryCombinedRecords(new()
            {
                From = from, ToExclusive = nextDay, PageNumber = page, PageSize = size, SN = sn, Result = result,
            });
            var daily = ReadFrom(day);
            var extended = ReadFrom(day.AddSeconds(-1));
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(extended), System.Text.Json.JsonSerializer.Serialize(daily));
            return daily;
        }

        void InsertSide(string sn, DateTime start, DateTime end, long runtime, bool pass = true, bool keyed = false, bool saveSummary = true)
        {
            string? key = keyed ? Guid.NewGuid().ToString("N") : null;
            var step = database.InsertFlow(new() { SN = sn, ObjectiveSessionKey = key, CreateTime = start.AddSeconds(1), RunTime = runtime });
            if (!saveSummary)
                return;

            var row = CreateRecord(sn, pass, start, 0, "flow", true);
            row.UpdateTime = end;
            row.ObjectiveSessionKey = key;
            row.ResultId = keyed ? step.Id : 0;
            database.Insert(row);
        }
    }

    [Fact]
    public void DataStoreBuildsCombinedBatchAcrossTheQueryBoundaryAndKeepsUnmatchedRecordsOut()
    {
        using var database = new TemporaryResultDatabase();
        ResultStatisticsDataStore store = new(database.Path);
        store.InitializeSchema();
        DateTime day = new(2026, 9, 19);
        database.Insert(
            CreateRecord("\u00a0BODY_l_235935\t", true, day.AddSeconds(-25), 24_000, "left", true),
            CreateRecord("BODY_r_000002\u2003", false, day.AddSeconds(2), 20_000, "right", true),
            CreateRecord("UNMATCHED_L_000100", true, day.AddMinutes(1), 20_000, "left-only", true),
            CreateRecord("OTHER", true, day.AddMinutes(2), 1_000, "interleaved", true),
            CreateRecord("UNMATCHED_R_000125", true, day.AddMinutes(2).AddSeconds(5), 20_000, "right-only", true),
            CreateRecord("FUTURE_L_000000", true, day.AddDays(8), 20_000, "left", true),
            CreateRecord("FUTURE_R_000030", true, day.AddDays(8).AddSeconds(30), 20_000, "right", true));
        var query = new ResultStatisticsQuery { From = day, ToExclusive = day.AddDays(1), PageSize = 100 };

        ResultStatisticsCombinedPage page = store.QueryCombinedRecords(query);
        ResultStatisticsCombinedDashboard dashboard = store.QueryCombinedDashboard(query, ResultStatisticsPeriodMode.Day, day.AddHours(12));

        ResultStatisticsCombinedRecordRow pair = Assert.Single(page.Rows);
        Assert.Equal(1, page.TotalCount);
        Assert.Equal("BODY", pair.SN);
        Assert.Equal(47_000, pair.CycleTimeMilliseconds);
        Assert.Equal(3_000, pair.TransitionMilliseconds);
        Assert.False(pair.Result);
        Assert.Equal(1, dashboard.Summary.TotalCount);

        var bounded = store.QueryCombinedDashboard(new() { From = day, ToExclusive = day.AddDays(7) },
            ResultStatisticsPeriodMode.All, day);
        Assert.Equal(1, bounded.Summary.TotalCount);
        Assert.Equal(47_000, Assert.Single(bounded.Trend).AverageCtMilliseconds);

        var fullHistory = store.QueryCombinedDashboard(new() { From = DateTime.MinValue, ToExclusive = DateTime.MaxValue },
            ResultStatisticsPeriodMode.All, day);
        Assert.Equal(2, fullHistory.Summary.TotalCount);
        Assert.Equal(1, fullHistory.Summary.FailCount);
        Assert.Equal(1, dashboard.Summary.FailCount);
        Assert.Equal(47_000, dashboard.Summary.AverageCtMilliseconds);
        Assert.Equal(3_000, dashboard.AverageTransitionMilliseconds);
        Assert.Single(dashboard.Trend);
        Assert.Equal(day.AddSeconds(22), dashboard.Trend[0].Time);

        ResultStatisticsCombinedPage passOnly = store.QueryCombinedRecords(new ResultStatisticsQuery
        {
            From = day,
            ToExclusive = day.AddDays(1),
            Result = true,
            PageSize = 100,
        });
        Assert.Empty(passOnly.Rows);
    }

    [Theory]
    [InlineData(false, 1, false)]
    [InlineData(true, 1, false)]
    [InlineData(true, 1, true)]
    [InlineData(false, 7, false)]
    [InlineData(true, 7, false)]
    [InlineData(true, 7, true)]
    public void CombinedStatisticsFollowRecordAdjacencyWhenCompletionTimesAreOutOfOrder(bool readOnly, int rangeDays, bool legacySchema)
    {
        using var database = new TemporaryResultDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        DateTime day = new(2026, 9, 19);
        database.Insert(
            CreateRecord("EARLIER-ID", true, day, 1_000, "unpaired", true),
            CreateRecord("BODY_L_235935", true, day.AddSeconds(-25), 24_000, "left", true),
            CreateRecord("BODY_R_000002", false, day.AddSeconds(2), 20_000, "right", true));
        if (legacySchema)
            database.DropFinalizedColumnForLegacySchema();
        var store = new ResultStatisticsDataStore(database.Path, readOnly);
        var query = new ResultStatisticsQuery { From = day, ToExclusive = day.AddDays(rangeDays), PageSize = 10 };

        ResultStatisticsCombinedPage page = store.QueryCombinedRecords(query);
        Assert.Equal(1, page.TotalCount);
        ResultStatisticsCombinedRecordRow pair = Assert.Single(page.Rows);
        Assert.Equal("BODY", pair.SN);
        Assert.Equal(day.AddSeconds(22), pair.EndTime);

        ResultStatisticsPeriodMode mode = rangeDays == 1 ? ResultStatisticsPeriodMode.Day : ResultStatisticsPeriodMode.Week;
        ResultStatisticsCombinedDashboard dashboard = store.QueryCombinedDashboard(query, mode, day.AddHours(12));
        Assert.Equal(1, dashboard.Summary.TotalCount);
        Assert.Equal(1, dashboard.Summary.FailCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CombinedStatisticsUseRecordedRightCompletionEvenWhenClockMovedBack(bool readOnly)
    {
        using var database = new TemporaryResultDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        DateTime nextMonth = new(2026, 12, 1);
        var left = CreateRecord("BODY_L_000005", true, nextMonth.AddSeconds(5), 1_000, "left", true);
        var right = CreateRecord("BODY_R_235957", true, nextMonth.AddSeconds(-3), 1_000, "right", true);
        left.ResultId = database.InsertFlow(new() { SN = left.SN, CreateTime = left.UpdateTime, RunTime = 600 }).Id;
        right.ResultId = database.InsertFlow(new() { SN = right.SN, CreateTime = right.UpdateTime, RunTime = 700 }).Id;
        database.Insert(left, right);

        var store = new ResultStatisticsDataStore(database.Path, readOnly);
        var day = new ResultStatisticsQuery { From = right.UpdateTime.Date, ToExclusive = nextMonth };
        var daily = store.QueryCombinedDashboard(day, ResultStatisticsPeriodMode.Day, right.UpdateTime);
        var pair = Assert.Single(store.QueryCombinedRecords(day).Rows);

        Assert.Equal(right.UpdateTime, pair.EndTime);
        Assert.Equal(0, pair.CycleTimeMilliseconds);
        Assert.Equal(right.UpdateTime, Assert.Single(daily.Trend).Time);
        Assert.Equal(1, daily.Summary.TotalCount);
        Assert.Equal(1, daily.Summary.PassCount);
        Assert.Equal(1, daily.Summary.TodayCount);
        Assert.Equal(1, daily.Summary.CurrentHourCount);
        Assert.Equal(0, daily.Summary.AverageCtMilliseconds);
        Assert.Equal(1, daily.Summary.FlowRunTimeSampleCount);
        Assert.Equal(1_300, daily.Summary.AverageFlowRunTimeMilliseconds);

        var all = new ResultStatisticsQuery { From = DateTime.MinValue, ToExclusive = DateTime.MaxValue };
        var monthly = store.QueryCombinedDashboard(all, ResultStatisticsPeriodMode.All, right.UpdateTime);
        var point = Assert.Single(monthly.Trend);
        Assert.Equal(new DateTime(2026, 11, 1), point.Time);
        Assert.Equal(1, point.TotalCount);
        Assert.Equal(0, point.AverageCtMilliseconds);
    }

    [Fact]
    public void SparseWeekMatchesArchiveAndRetainsPreviousExecutionBoundaries()
    {
        using var database = new TemporaryResultDatabase();
        var local = new ResultStatisticsDataStore(database.Path);
        local.InitializeSchema();
        DateTime day = new(2026, 9, 19);
        const string leftSn = "BODY_L_235935", rightSn = "BODY_R_000002";
        database.Insert(Enumerable.Range(0, 32)
            .Select(index => CreateRecord($"prior-{index}", true, day.AddDays(-40), 1_000, "prior", true)).ToArray());
        var priorLeft = CreateRecord($" {leftSn} ", false, day.AddDays(-20), 1_000, "prior left", false);
        var priorRight = CreateRecord($" {rightSn} ", true, day.AddDays(-20), 1_000, "prior right", true);
        var left = CreateRecord(leftSn, true, day.AddSeconds(-25), 24_000, "left", true);
        var right = CreateRecord(rightSn, false, day.AddSeconds(2), 20_000, "right", true);
        priorLeft.ResultId = InsertFlow(leftSn, priorLeft.CreateTime, 8_000);
        priorRight.ResultId = InsertFlow(rightSn, priorRight.CreateTime, 9_000);
        left.ResultId = InsertFlow(leftSn, left.CreateTime, 300);
        right.ResultId = InsertFlow(rightSn, right.CreateTime, 700);
        database.Insert(priorLeft, priorRight, left, right);

        var archive = new ResultStatisticsDataStore(database.Path, readOnly: true);
        var query = new ResultStatisticsQuery { From = day, ToExclusive = day.AddDays(7) };
        var single = local.QueryDashboard(query, ResultStatisticsPeriodMode.Week, day);
        var combined = local.QueryCombinedDashboard(query, ResultStatisticsPeriodMode.Week, day);
        Assert.Equal(1, single.Summary.TotalCount);
        Assert.Equal(700, single.Summary.AverageFlowRunTimeMilliseconds);
        Assert.Equal(1, combined.Summary.TotalCount);
        Assert.Equal(1_000, combined.Summary.AverageFlowRunTimeMilliseconds);
        Assert.Equal(right.UpdateTime, Assert.Single(combined.Trend).Time);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(archive.QueryDashboard(query, ResultStatisticsPeriodMode.Week, day)),
            System.Text.Json.JsonSerializer.Serialize(single));
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(archive.QueryCombinedDashboard(query, ResultStatisticsPeriodMode.Week, day)),
            System.Text.Json.JsonSerializer.Serialize(combined));

        int InsertFlow(string sn, DateTime time, long runtime) => database.InsertFlow(new() { SN = sn, CreateTime = time, RunTime = runtime }).Id;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CombinedStatisticsDoNotPairAcrossAnUnfinishedRecord(bool readOnly)
    {
        using var database = new TemporaryResultDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        var store = new ResultStatisticsDataStore(database.Path, readOnly);
        DateTime day = new(2026, 9, 19);
        DateTime noon = day.AddHours(12);
        database.Insert(
            CreateRecord("CROSS_L_235935", true, day.AddSeconds(-25), 24_000, "left", true),
            CreateRecord("CROSS-INTERRUPTED", false, day.AddSeconds(-1), 500, "unfinished", false),
            CreateRecord("CROSS_R_000002", true, day.AddSeconds(2), 20_000, "right", true),
            CreateRecord("DAY_L_120000", true, noon, 20_000, "left", true),
            CreateRecord("DAY-INTERRUPTED", false, noon.AddSeconds(25), 500, "unfinished", false),
            CreateRecord("DAY_R_120030", true, noon.AddSeconds(30), 20_000, "right", true),
            CreateRecord("PAIR_L_120100", true, noon.AddMinutes(1), 20_000, "left"),
            CreateRecord("PAIR_R_120130", false, noon.AddMinutes(1.5), 20_000, "right", true));
        var query = new ResultStatisticsQuery { From = day, ToExclusive = day.AddDays(1), PageSize = 10 };

        ResultStatisticsCombinedPage page = store.QueryCombinedRecords(query);
        ResultStatisticsCombinedRecordRow pair = Assert.Single(page.Rows);
        Assert.Equal("PAIR", pair.SN);
        Assert.False(pair.Result);
        ResultStatisticsCombinedDashboard dashboard = store.QueryCombinedDashboard(query, ResultStatisticsPeriodMode.Day, noon);
        Assert.Equal(1, dashboard.Summary.TotalCount);
        Assert.Equal(0, dashboard.Summary.PassCount);
        Assert.Equal(1, dashboard.Summary.FailCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameSerialNumberRerunDoesNotInheritFlowsFromUnfinishedBatch(bool readOnly)
    {
        using var database = new TemporaryResultDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        var store = new ResultStatisticsDataStore(database.Path, readOnly);
        DateTime day = new(2026, 9, 19);
        const string leftSn = "BODY_L_120000";
        const string rightSn = "BODY_R_120030";
        int interruptedId = InsertBatch(leftSn, day.AddHours(-1), 9_000, false);
        int leftId = InsertBatch(leftSn, day.AddHours(12), 2_000, true);
        int rightId = InsertBatch(rightSn, day.AddHours(12).AddSeconds(30), 3_000, true);
        var query = new ResultStatisticsQuery { From = day, ToExclusive = day.AddDays(1), PageSize = 10 };

        var rows = store.QueryRecords(query);
        Assert.Equal(2, rows.Count);
        ResultStatisticsRecordRow left = Assert.Single(rows, row => row.SN == leftSn);
        Assert.Equal(interruptedId, left.PreviousResultId);
        Assert.Equal(1, left.ExecutionIndex);
        Assert.Equal(1, left.FlowCount);
        Assert.Equal(2_000, left.FlowRunTimeMilliseconds);
        Assert.Equal(leftId, Assert.Single(store.QueryFlowDetailsForExport(left)).Id);

        ResultStatisticsDashboard dashboard = store.QueryDashboard(query, ResultStatisticsPeriodMode.Day, day.AddHours(13));
        Assert.Equal(2, dashboard.Summary.TotalCount);
        Assert.Equal(2_500, dashboard.Summary.AverageFlowRunTimeMilliseconds);

        ResultStatisticsCombinedRecordRow combined = Assert.Single(store.QueryCombinedRecords(query).Rows);
        Assert.Equal(2, combined.FlowCount);
        Assert.Equal(5_000, combined.FlowRunTimeMilliseconds);
        Assert.Equal([leftId, rightId], store.QueryFlowDetails(combined).Select(row => row.Id));

        ResultStatistics combinedSummary = store.QueryCombinedDashboard(query, ResultStatisticsPeriodMode.Day, day.AddHours(13)).Summary;
        Assert.Equal(1, combinedSummary.FlowRunTimeSampleCount);
        Assert.Equal(5_000, combinedSummary.AverageFlowRunTimeMilliseconds);

        int InsertBatch(string sn, DateTime start, long runtime, bool isFinalized)
        {
            int resultId = database.InsertFlow(new() { SN = sn, CreateTime = start.AddSeconds(1), RunTime = runtime }).Id;
            ObjectiveTestResultRecord record = CreateRecord(isFinalized ? sn : $" {sn} ", true, start, 20_000, "flow", isFinalized);
            record.ResultId = resultId;
            database.Insert(record);
            return resultId;
        }
    }

    [Fact]
    public void DayQueriesIncludeMidnightAndExcludeNextMidnightAcrossAllThreePages()
    {
        using var database = new TemporaryResultDatabase();
        ResultStatisticsDataStore store = new(database.Path);
        store.InitializeSchema();
        DateTime today = new(2026, 9, 2);
        DateTime tomorrow = today.AddDays(1);
        ResultStatisticsPeriodRange range = ResultStatisticsPeriod.GetRange(ResultStatisticsPeriodMode.Day, today.AddHours(12));
        database.Insert(
            CreateRecord("before-day", true, today.AddSeconds(-2), 1_000, "before", true),
            CreateRecord("at-midnight", true, today.AddSeconds(-1), 1_000, "start", true),
            CreateRecord("last-second", false, tomorrow.AddSeconds(-2), 1_000, "end", true),
            CreateRecord("next-midnight", true, tomorrow.AddSeconds(-1), 1_000, "next", true));
        foreach ((string sn, DateTime time) in new[]
        {
            ("before-day", today.AddSeconds(-1)),
            ("at-midnight", today),
            ("last-second", tomorrow.AddSeconds(-1)),
            ("next-midnight", tomorrow),
        })
        {
            database.InsertFlow(new ProjectARVRReuslt
            {
                SN = sn,
                Model = "synthetic-flow",
                CreateTime = time,
                RunTime = 1_000,
                Result = true,
            });
        }
        var recordQuery = new ResultStatisticsQuery { From = range.From, ToExclusive = range.ToExclusive };
        var flowQuery = new FlowExecutionQuery { From = range.From, ToExclusive = range.ToExclusive };

        ResultStatisticsDashboard home = store.QueryDashboard(recordQuery, ResultStatisticsPeriodMode.Day, today.AddHours(12));
        IReadOnlyList<ResultStatisticsRecordRow> records = store.QueryRecords(recordQuery);
        IReadOnlyList<FlowExecutionRecordRow> flows = store.QueryFlowExecutions(flowQuery);

        Assert.Equal(today, range.From);
        Assert.Equal(tomorrow, range.ToExclusive);
        Assert.Equal(2, home.Summary.TotalCount);
        Assert.Equal([today, tomorrow.AddSeconds(-1)], home.Trend.Select(point => point.Time));
        Assert.Equal(2, store.QueryRecordCount(recordQuery));
        Assert.Equal(["last-second", "at-midnight"], records.Select(record => record.SN));
        Assert.Equal(today, records.Single(record => record.SN == "at-midnight").EndTime);
        Assert.Equal(2, store.QueryFlowExecutionCount(flowQuery));
        Assert.Equal(["last-second", "at-midnight"], flows.Select(flow => flow.SN));
        Assert.Equal(today, flows.Single(flow => flow.SN == "at-midnight").CreateTime);
    }

    [Fact]
    public void DashboardUsesDetailPointsExceptForTheAllPeriod()
    {
        using var database = new TemporaryResultDatabase();
        ResultStatisticsDataStore store = new(database.Path);
        store.InitializeSchema();
        database.Insert(
            CreateRecord("SN-C", true, new DateTime(2026, 3, 1, 8, 0, 0), 2_000, "third", null),
            CreateRecord("SN-A", true, new DateTime(2026, 1, 3, 8, 0, 0), 1_000, "first", true),
            CreateRecord("SN-B", false, new DateTime(2026, 1, 4, 8, 0, 0), 3_000, "second", true),
            CreateRecord("SN-D", true, new DateTime(2026, 4, 1, 8, 0, 0), 9_000, "unfinished", false));
        database.InsertFlow(new ProjectARVRReuslt
        {
            SN = "SN-A",
            Model = "White1_Fast_Test",
            CreateTime = new DateTime(2026, 3, 1),
            RunTime = 1_000,
            Result = true,
        });
        database.InsertFlow(new ProjectARVRReuslt
        {
            SN = "SN-C",
            Model = "White1_Fast_Test",
            CreateTime = new DateTime(2025, 12, 1),
            RunTime = 2_000,
            Result = false,
        });

        ResultStatisticsPeriodRange range = ResultStatisticsPeriod.GetRange(ResultStatisticsPeriodMode.All, DateTime.Today);
        var query = new ResultStatisticsQuery { From = range.From, ToExclusive = range.ToExclusive };
        ResultStatisticsDashboard dashboard = store.QueryDashboard(query, ResultStatisticsPeriodMode.All, new DateTime(2026, 3, 1, 8, 30, 0));

        Assert.Equal(3, dashboard.Summary.TotalCount);
        Assert.Equal(2, dashboard.Summary.PassCount);
        Assert.Equal(1, dashboard.Summary.FailCount);
        Assert.InRange(dashboard.Summary.AverageCtMilliseconds, 1_999.9, 2_000.1);
        Assert.Equal(1, dashboard.Summary.CurrentHourCount);
        Assert.Equal(1, dashboard.Summary.TodayCount);
        Assert.Equal(["2026/01", "2026/02", "2026/03"], dashboard.Trend.Select(item => item.Label));
        Assert.Equal([2, 0, 1], dashboard.Trend.Select(item => item.TotalCount));
        ResultStatisticsDashboard januaryDashboard = store.QueryDashboard(new ResultStatisticsQuery
        {
            From = new DateTime(2026, 1, 1),
            ToExclusive = new DateTime(2026, 2, 1),
        }, ResultStatisticsPeriodMode.Month, new DateTime(2026, 1, 5));
        Assert.Equal(2, januaryDashboard.Summary.TotalCount);
        Assert.Equal(2, januaryDashboard.Trend.Count);
        Assert.All(januaryDashboard.Trend, item => Assert.Equal(1, item.TotalCount));
        Assert.Equal([1_000d, 3_000d], januaryDashboard.Trend.Select(item => Math.Round(item.AverageCtMilliseconds)));
        Assert.Equal(
            [new DateTime(2026, 1, 3, 8, 0, 1), new DateTime(2026, 1, 4, 8, 0, 3)],
            januaryDashboard.Trend.Select(item => item.Time));
        Assert.Equal(3, store.QueryRecordCount(query));
        Assert.Equal(["SN-B", "SN-A", "SN-C"], store.QueryRecords(query).Select(row => row.SN));
        Assert.Equal("SN-C", Assert.Single(store.QueryRecords(new ResultStatisticsQuery
        {
            From = range.From,
            ToExclusive = range.ToExclusive,
            PageNumber = 2,
            PageSize = 2,
        })).SN);
        ResultStatisticsDashboard filteredDashboard = store.QueryDashboard(new ResultStatisticsQuery
        {
            From = range.From,
            ToExclusive = range.ToExclusive,
            SN = "SN-A",
            Result = true,
        }, ResultStatisticsPeriodMode.All, new DateTime(2026, 3, 1, 8, 30, 0));
        Assert.Equal(1, filteredDashboard.Summary.TotalCount);
        var flowQuery = new FlowExecutionQuery { From = range.From, ToExclusive = range.ToExclusive };
        Assert.Equal(["SN-C", "SN-A"], store.QueryFlowExecutions(flowQuery).Select(row => row.SN));

        database.InsertFlow(new ProjectARVRReuslt { SN = "END-BOUNDARY", CreateTime = DateTime.MaxValue });
        Assert.Equal(2, store.QueryFlowExecutionCount(flowQuery));
        Assert.Equal("SN-A", Assert.Single(store.QueryFlowExecutions(new FlowExecutionQuery
        {
            From = range.From,
            ToExclusive = range.ToExclusive,
            PageNumber = 2,
            PageSize = 1,
        })).SN);

        database.Insert(CreateRecord("END-BOUNDARY", true, DateTime.MaxValue.AddSeconds(-1), 1_000, "excluded", true));
        Assert.Equal(3, store.QueryRecordCount(query));
        Assert.Equal(["SN-B", "SN-A", "SN-C"], store.QueryRecords(query).Select(row => row.SN));
    }

    [Fact]
    public void DataStoreLoadsFlowCtDetailsForTheSelectedBatchRecord()
    {
        using var database = new TemporaryResultDatabase();
        ResultStatisticsDataStore store = new(database.Path);
        store.InitializeSchema();
        DateTime start = new(2026, 8, 9, 8, 0, 0);
        ProjectARVRReuslt before = database.InsertFlow(new ProjectARVRReuslt { SN = "SN-A", Model = "before", TestType = 1, CreateTime = start.AddSeconds(-1), RunTime = 50 });
        ProjectARVRReuslt first = database.InsertFlow(new ProjectARVRReuslt { SN = "SN-A", Model = "first", TestType = 0, CreateTime = start.AddSeconds(1), RunTime = 100 });
        ProjectARVRReuslt last = database.InsertFlow(new ProjectARVRReuslt { SN = "SN-A", Model = "last", TestType = 1, CreateTime = start.AddSeconds(2), RunTime = 200 });
        database.InsertFlow(new ProjectARVRReuslt { SN = "SN-A", Model = "next", TestType = 0, CreateTime = start.AddSeconds(2), RunTime = 300 });
        database.InsertFlow(new ProjectARVRReuslt { SN = "SN-B", Model = "other", CreateTime = start.AddSeconds(1), RunTime = 400 });

        IReadOnlyList<ProjectARVRReuslt> details = store.QueryFlowDetails(new ResultStatisticsRecordRow
        {
            SN = "SN-A",
            StartTime = start,
            EndTime = start.AddSeconds(3),
            PreviousResultId = before.Id,
            ResultId = last.Id,
        });

        Assert.Equal([first.Id, last.Id], details.Select(item => item.Id));
        Assert.Equal(300, details.Sum(item => item.RunTime));
    }

    [Fact]
    public void DataStoreIncludesTheFirstFlowBeforeTheObjectiveTimeWindow()
    {
        using var database = new TemporaryResultDatabase();
        ResultStatisticsDataStore store = new(database.Path);
        store.InitializeSchema();
        DateTime firstFlowTime = new(2026, 8, 9, 8, 0, 0);
        ProjectARVRReuslt previousFlow = database.InsertFlow(new ProjectARVRReuslt
        {
            SN = "SN-A",
            Model = "previous",
            TestType = 0,
            CreateTime = firstFlowTime.AddDays(-1),
            RunTime = 250,
        });
        ObjectiveTestResultRecord previousObjectiveRecord = CreateRecord(
            "SN-A",
            true,
            firstFlowTime.AddDays(-1),
            1_000,
            previousFlow.Model);
        previousObjectiveRecord.ResultId = previousFlow.Id;
        database.Insert(previousObjectiveRecord);

        ProjectARVRReuslt first = database.InsertFlow(new ProjectARVRReuslt
        {
            SN = "SN-A",
            Model = "White51_Test",
            TestType = 0,
            CreateTime = firstFlowTime,
            RunTime = 500,
        });
        ProjectARVRReuslt second = database.InsertFlow(new ProjectARVRReuslt
        {
            SN = "SN-A",
            Model = "White255_Fast_Test",
            TestType = 1,
            CreateTime = firstFlowTime.AddSeconds(1),
            RunTime = 1_000,
        });
        ProjectARVRReuslt last = database.InsertFlow(new ProjectARVRReuslt
        {
            SN = "SN-A",
            Model = "White1_Fast_Test",
            TestType = 2,
            CreateTime = firstFlowTime.AddSeconds(2),
            RunTime = 1_500,
        });
        ObjectiveTestResultRecord objectiveRecord = CreateRecord(
            "SN-A",
            false,
            second.CreateTime,
            5_000,
            last.Model);
        objectiveRecord.ResultId = last.Id;
        database.Insert(objectiveRecord);

        ResultStatisticsRecordRow row = Assert.Single(store.QueryRecords(new ResultStatisticsQuery
        {
            From = firstFlowTime.Date,
            ToExclusive = firstFlowTime.Date.AddDays(1),
            PageSize = 10,
        }));
        IReadOnlyList<ProjectARVRReuslt> details = store.QueryFlowDetails(row);

        Assert.Equal(3, row.FlowCount);
        Assert.Equal("3", row.FlowCountText);
        Assert.Equal(3_000, row.FlowRunTimeMilliseconds);
        Assert.Equal("3.000 s", row.FlowRunTimeText);
        Assert.Equal("5.000 s", row.CycleTimeText);
        Assert.Equal(previousFlow.Id, row.PreviousResultId);
        Assert.Equal([first.Id, second.Id, last.Id], details.Select(item => item.Id));
    }

    [Fact]
    public void DataStoreQueriesFlowExecutionsByPeriodModelResultAndPage()
    {
        using var database = new TemporaryResultDatabase();
        ResultStatisticsDataStore store = new(database.Path);
        store.InitializeSchema();
        DateTime start = new(2026, 8, 9, 8, 0, 0);
        ProjectARVRReuslt first = database.InsertFlow(new ProjectARVRReuslt
        {
            SN = "SN-A",
            Model = "White255_Fast_Test",
            CreateTime = start,
            RunTime = 1_250,
            Result = true,
        });
        ProjectARVRReuslt second = database.InsertFlow(new ProjectARVRReuslt
        {
            SN = "SN-B",
            Model = "White255_Fast_Test",
            CreateTime = start.AddHours(1),
            RunTime = 2_500,
            Result = false,
        });
        database.InsertFlow(new ProjectARVRReuslt
        {
            SN = "SN-C",
            Model = "Chessboard_Fast_Test",
            CreateTime = start.AddHours(2),
            RunTime = 3_000,
            Result = true,
        });
        database.InsertFlow(new ProjectARVRReuslt
        {
            SN = "SN-D",
            Model = "White255_Fast_Test",
            CreateTime = start.AddDays(1),
            RunTime = 4_000,
            Result = true,
        });

        var firstPageQuery = new FlowExecutionQuery
        {
            From = start.Date,
            ToExclusive = start.Date.AddDays(1),
            Model = "White255",
            PageSize = 1,
        };
        FlowExecutionRecordRow firstPage = Assert.Single(store.QueryFlowExecutions(firstPageQuery));
        var secondPageQuery = new FlowExecutionQuery
        {
            From = firstPageQuery.From,
            ToExclusive = firstPageQuery.ToExclusive,
            Model = firstPageQuery.Model,
            PageNumber = 2,
            PageSize = 1,
        };
        FlowExecutionRecordRow secondPage = Assert.Single(store.QueryFlowExecutions(secondPageQuery));
        var failedQuery = new FlowExecutionQuery
        {
            From = firstPageQuery.From,
            ToExclusive = firstPageQuery.ToExclusive,
            Model = firstPageQuery.Model,
            Result = false,
            PageSize = 10,
        };
        IReadOnlyList<FlowExecutionRecordRow> failed = store.QueryFlowExecutions(failedQuery);

        Assert.Equal(2, store.QueryFlowExecutionCount(firstPageQuery));
        Assert.Equal(second.Id, firstPage.Id);
        Assert.Equal("2.500 s", firstPage.RunTimeText);
        Assert.Equal("FAIL", firstPage.ResultText);
        Assert.Equal(first.Id, secondPage.Id);
        Assert.Equal(second.Id, Assert.Single(failed).Id);
        Assert.Equal(second.Id, Assert.Single(store.QueryFlowPage(firstPageQuery).Rows).Id);
        Assert.Equal(first.Id, Assert.Single(store.QueryFlowPage(secondPageQuery).Rows).Id);
        var failedSearch = store.QueryFlowPage(failedQuery);
        Assert.Equal(1, failedSearch.TotalCount);
        Assert.Equal(second.Id, Assert.Single(failedSearch.Rows).Id);
        var pastEnd = store.QueryFlowPage(new FlowExecutionQuery
        {
            From = firstPageQuery.From, ToExclusive = firstPageQuery.ToExclusive, Model = firstPageQuery.Model, PageNumber = 3, PageSize = 1,
        });
        Assert.Equal(2, pastEnd.TotalCount);
        Assert.Equal(2, pastEnd.PageNumber);
        Assert.Equal(first.Id, Assert.Single(pastEnd.Rows).Id);
        Assert.Equal(["Chessboard_Fast_Test", "White255_Fast_Test"], store.QueryFlowNames());
    }

    [Fact]
    public void DataStoreBuildsSnSuggestionsFromAllObjectiveRecords()
    {
        using var database = new TemporaryResultDatabase();
        ResultStatisticsDataStore store = new(database.Path);
        store.InitializeSchema();
        DateTime start = new(2026, 8, 9, 8, 0, 0);
        database.Insert(
            CreateRecord("SN-A", true, start, 1_000, "first"),
            CreateRecord(" SN-A ", false, start.AddHours(1), 2_000, "second"),
            CreateRecord("SN-B", true, start.AddHours(2), 3_000, "third"),
            CreateRecord("SN-C", false, start.AddHours(3), 4_000, "in-progress", false),
            CreateRecord("   ", true, start.AddHours(4), 5_000, "blank"));

        IReadOnlyList<ResultStatisticsSnSummary> summaries = store.QuerySnSummaries();

        Assert.Equal(2, summaries.Count);
        Assert.Equal("SN-B", summaries[0].SN);
        Assert.Equal("SN-A", summaries[1].SN);
        Assert.Equal(2, summaries[1].TotalCount);
        Assert.Equal(1, summaries[1].PassCount);
        Assert.Equal(1, summaries[1].FailCount);
        Assert.Equal(["SN-B", "SN-A"], store.QuerySnSuggestions());
        Assert.Equal(["SN-B", "SN-A"], new ResultStatisticsDataStore(database.Path, readOnly: true).QuerySnSuggestions());

        database.DropFinalizedColumnForLegacySchema();
        Assert.Equal(["SN-C", "SN-B", "SN-A"], new ResultStatisticsDataStore(database.Path, readOnly: true).QuerySnSuggestions());
    }

    [Fact]
    public void DataStoreUpgradesLegacyObjectiveTableWithFinalizationColumn()
    {
        using var database = new TemporaryResultDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        database.Insert(CreateRecord("SN-LEGACY", true, new DateTime(2026, 8, 8, 8, 0, 0), 1_000, "legacy"));
        database.DropFinalizedColumnForLegacySchema();

        Assert.DoesNotContain(nameof(ObjectiveTestResultRecord.IsFinalized), database.QueryColumnNames());

        new ResultStatisticsDataStore(database.Path).InitializeSchema();

        Assert.Contains(nameof(ObjectiveTestResultRecord.IsFinalized), database.QueryColumnNames());
        Assert.True(database.FirstFinalizationValueIsNull());
    }

    [Fact]
    public void DataStoreUpgradesLegacyFlowTableWithNullableImagePresentationColumns()
    {
        using var database = new TemporaryResultDatabase();
        new ResultStatisticsDataStore(database.Path).InitializeSchema();
        database.InsertFlow(new ProjectARVRReuslt
        {
            SN = "SN-LEGACY",
            Model = "White255_Fast_Test",
            FileName = @"C:\missing\legacy.cvraw",
        });
        database.DropFlowImagePresentationColumnsForLegacySchema();

        Assert.DoesNotContain(nameof(ProjectARVRReuslt.ImageWidth), database.QueryFlowColumnNames());
        Assert.DoesNotContain(nameof(ProjectARVRReuslt.ImageHeight), database.QueryFlowColumnNames());
        Assert.DoesNotContain(nameof(ProjectARVRReuslt.SavedSourceImageFileName), database.QueryFlowColumnNames());
        Assert.DoesNotContain(nameof(ProjectARVRReuslt.SavedResultImageFileName), database.QueryFlowColumnNames());

        new ResultStatisticsDataStore(database.Path).InitializeSchema();

        Assert.Contains(nameof(ProjectARVRReuslt.ImageWidth), database.QueryFlowColumnNames());
        Assert.Contains(nameof(ProjectARVRReuslt.ImageHeight), database.QueryFlowColumnNames());
        Assert.Contains(nameof(ProjectARVRReuslt.SavedSourceImageFileName), database.QueryFlowColumnNames());
        Assert.Contains(nameof(ProjectARVRReuslt.SavedResultImageFileName), database.QueryFlowColumnNames());
        Assert.True(database.FirstFlowImagePresentationValuesAreNull());
    }

    private static ResultStatisticsSample CreateSample(int id, string sn, bool result, DateTime start, double milliseconds)
    {
        return new ResultStatisticsSample
        {
            Id = id,
            SN = sn,
            Result = result,
            StartTime = start,
            EndTime = start.AddMilliseconds(milliseconds),
        };
    }

    private static ObjectiveTestResultRecord CreateRecord(
        string sn,
        bool result,
        DateTime start,
        int milliseconds,
        string model,
        bool? isFinalized = null)
    {
        return new ObjectiveTestResultRecord
        {
            SN = sn,
            LastModel = model,
            LastCode = model,
            LastFlowStatus = "Completed",
            Msg = string.Empty,
            LastResult = result,
            TotalResult = result,
            IsFinalized = isFinalized,
            CreateTime = start,
            UpdateTime = start.AddMilliseconds(milliseconds),
            ObjectiveTestResultJson = $"{{\"model\":\"{model}\"}}",
        };
    }

    private static void AssertDefaultStatisticsState(ResultStatisticsWindowState state, DateTime today)
    {
        Assert.Equal(0, state.SelectedTabIndex);
        Assert.Equal(ResultStatisticsPeriodMode.Day, state.HomePeriodMode);
        Assert.Equal(today, state.HomeAnchorDate);
        Assert.Equal(ResultStatisticsPeriodMode.Day, state.RecordPeriodMode);
        Assert.Equal(today, state.RecordAnchorDate);
        Assert.Empty(state.RecordSn);
        Assert.Equal(0, state.RecordResultIndex);
        Assert.Equal(ResultStatisticsPeriodMode.Day, state.CombinedPeriodMode);
        Assert.Equal(today, state.CombinedAnchorDate);
        Assert.Empty(state.CombinedSn);
        Assert.Equal(0, state.CombinedResultIndex);
        Assert.Equal(ResultStatisticsPeriodMode.Day, state.FlowPeriodMode);
        Assert.Equal(today, state.FlowAnchorDate);
        Assert.Empty(state.FlowName);
        Assert.Equal(0, state.FlowResultIndex);
    }

    private static ProjectARVRProConfig CreateStatisticsOnlyConfiguration()
    {
        // The real constructor loads TemplateFlow runtime metadata. This fixture
        // needs only the query-state property and must not initialize real services.
        var configuration = (ProjectARVRProConfig)RuntimeHelpers.GetUninitializedObject(typeof(ProjectARVRProConfig));
        configuration.ResultStatisticsWindowState = new ResultStatisticsWindowState();
        return configuration;
    }

    private sealed class StatisticsConfigContractResolver : DefaultContractResolver
    {
        protected override JsonObjectContract CreateObjectContract(Type objectType)
        {
            JsonObjectContract contract = base.CreateObjectContract(objectType);
            if (objectType == typeof(ProjectARVRProConfig))
                contract.DefaultCreator = CreateStatisticsOnlyConfiguration;
            return contract;
        }

        protected override IList<JsonProperty> CreateProperties(Type type, MemberSerialization memberSerialization)
        {
            IList<JsonProperty> properties = base.CreateProperties(type, memberSerialization);
            // Preserve the real JsonIgnore metadata; omit unrelated configuration
            // getters so this contract test cannot reach devices or runtime services.
            return type == typeof(ProjectARVRProConfig)
                ? properties.Where(property => property.PropertyName is nameof(ProjectARVRProConfig.ResultStatisticsWindowState) or nameof(ProjectARVRProConfig.TryCountMax)).ToList()
                : properties;
        }
    }

    private sealed class TemporaryResultDatabase : IDisposable
    {
        private readonly string _directory;

        public TemporaryResultDatabase()
        {
            _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ProjectARVRPro.ResultStatistics.{Guid.NewGuid():N}");
            Directory.CreateDirectory(_directory);
            Path = System.IO.Path.Combine(_directory, "results.db");
        }

        public string Path { get; }

        public void Insert(params ObjectiveTestResultRecord[] records)
        {
            using SqlSugarClient db = CreateClient();
            db.Insertable(records).ExecuteCommand();
        }

        public ProjectARVRReuslt InsertFlow(ProjectARVRReuslt result)
        {
            using SqlSugarClient db = CreateClient();
            result.Id = db.Insertable(result).ExecuteReturnIdentity();
            return result;
        }

        public HashSet<string> QueryIndexNames()
        {
            using SqlSugarClient db = CreateClient();
            DataTable table = db.Ado.GetDataTable("SELECT name FROM sqlite_master WHERE type = 'index';");
            return table.Rows.Cast<DataRow>()
                .Select(row => Convert.ToString(row["name"]) ?? string.Empty)
                .ToHashSet(StringComparer.Ordinal);
        }

        public HashSet<string> QueryColumnNames()
        {
            using SqlSugarClient db = CreateClient();
            DataTable table = db.Ado.GetDataTable("PRAGMA table_info('ObjectiveTestResultRecord');");
            return table.Rows.Cast<DataRow>()
                .Select(row => Convert.ToString(row["name"]) ?? string.Empty)
                .ToHashSet(StringComparer.Ordinal);
        }

        public HashSet<string> QueryFlowColumnNames()
        {
            using SqlSugarClient db = CreateClient();
            DataTable table = db.Ado.GetDataTable("PRAGMA table_info('ARVRReuslt');");
            return table.Rows.Cast<DataRow>()
                .Select(row => Convert.ToString(row["name"]) ?? string.Empty)
                .ToHashSet(StringComparer.Ordinal);
        }

        public void DropFinalizedColumnForLegacySchema()
        {
            using SqlSugarClient db = CreateClient();
            db.Ado.ExecuteCommand("DROP INDEX IF EXISTS \"IX_ObjectiveTestResultRecord_IsFinalized_UpdateTime\";");
            db.Ado.ExecuteCommand("DROP INDEX IF EXISTS \"IX_ObjectiveTestResultRecord_Statistics\";");
            db.Ado.ExecuteCommand("ALTER TABLE \"ObjectiveTestResultRecord\" DROP COLUMN \"IsFinalized\";");
        }

        public void DropFlowSerialIndexes()
        {
            using SqlSugarClient db = CreateClient();
            db.Ado.ExecuteCommand("DROP INDEX IF EXISTS \"IX_ARVRReuslt_SN_Id\";");
            db.Ado.ExecuteCommand("DROP INDEX IF EXISTS \"IX_ARVRReuslt_SN_CreateTime\";");
        }

        public void DropFlowImagePresentationColumnsForLegacySchema()
        {
            using SqlSugarClient db = CreateClient();
            db.Ado.ExecuteCommand("ALTER TABLE \"ARVRReuslt\" DROP COLUMN \"ImageWidth\";");
            db.Ado.ExecuteCommand("ALTER TABLE \"ARVRReuslt\" DROP COLUMN \"ImageHeight\";");
            db.Ado.ExecuteCommand("ALTER TABLE \"ARVRReuslt\" DROP COLUMN \"SavedSourceImageFileName\";");
            db.Ado.ExecuteCommand("ALTER TABLE \"ARVRReuslt\" DROP COLUMN \"SavedResultImageFileName\";");
        }

        public bool FirstFinalizationValueIsNull()
        {
            using SqlSugarClient db = CreateClient();
            DataTable table = db.Ado.GetDataTable(
                "SELECT \"IsFinalized\" FROM \"ObjectiveTestResultRecord\" ORDER BY \"Id\" LIMIT 1;");
            return table.Rows.Count == 1 && table.Rows[0].IsNull("IsFinalized");
        }

        public bool FirstFlowImagePresentationValuesAreNull()
        {
            using SqlSugarClient db = CreateClient();
            DataTable table = db.Ado.GetDataTable(
                "SELECT \"ImageWidth\", \"ImageHeight\", \"SavedSourceImageFileName\", \"SavedResultImageFileName\" "
                + "FROM \"ARVRReuslt\" ORDER BY \"Id\" LIMIT 1;");
            return table.Rows.Count == 1
                && table.Rows[0].IsNull("ImageWidth")
                && table.Rows[0].IsNull("ImageHeight")
                && table.Rows[0].IsNull("SavedSourceImageFileName")
                && table.Rows[0].IsNull("SavedResultImageFileName");
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            // Read-only queries can leave SQLite WAL and shared-memory sidecars.
            foreach (string path in new[] { Path, Path + "-wal", Path + "-shm" })
                File.Delete(path);
            if (Directory.Exists(_directory))
                Directory.Delete(_directory);
        }

        private SqlSugarClient CreateClient()
        {
            return new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={Path}",
                DbType = SqlSugar.DbType.Sqlite,
                IsAutoCloseConnection = true,
                InitKeyType = InitKeyType.Attribute,
            });
        }
    }
}
