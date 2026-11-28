using Microsoft.Data.Sqlite;
using SqlSugar;
using ColorVision.Database;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ProjectARVRPro
{
    public enum ResultStatisticsPeriodMode
    {
        Day,
        Week,
        Month,
        All,
    }

    public readonly record struct ResultStatisticsPeriodRange(DateTime From, DateTime ToExclusive)
    {
        public string ToDisplayText(ResultStatisticsPeriodMode mode)
        {
            return mode switch
            {
                ResultStatisticsPeriodMode.All => "全部记录",
                ResultStatisticsPeriodMode.Week => $"{From:yyyy/MM/dd} - {ToExclusive.AddDays(-1):MM/dd}",
                ResultStatisticsPeriodMode.Month => From.ToString("yyyy/MM"),
                _ => From.ToString("yyyy/MM/dd"),
            };
        }
    }

    public static class ResultStatisticsPeriod
    {
        public static ResultStatisticsPeriodRange GetRange(ResultStatisticsPeriodMode mode, DateTime anchor)
        {
            DateTime day = anchor.Date;
            return mode switch
            {
                ResultStatisticsPeriodMode.All => new ResultStatisticsPeriodRange(DateTime.MinValue, DateTime.MaxValue),
                ResultStatisticsPeriodMode.Week => CreateWeekRange(day),
                ResultStatisticsPeriodMode.Month => new ResultStatisticsPeriodRange(
                    new DateTime(day.Year, day.Month, 1),
                    new DateTime(day.Year, day.Month, 1).AddMonths(1)),
                _ => new ResultStatisticsPeriodRange(day, day.AddDays(1)),
            };
        }

        public static DateTime ShiftAnchor(ResultStatisticsPeriodMode mode, DateTime anchor, int offset)
        {
            return mode switch
            {
                ResultStatisticsPeriodMode.All => anchor.Date,
                ResultStatisticsPeriodMode.Week => anchor.Date.AddDays(checked(offset * 7)),
                ResultStatisticsPeriodMode.Month => anchor.Date.AddMonths(offset),
                _ => anchor.Date.AddDays(offset),
            };
        }

        private static ResultStatisticsPeriodRange CreateWeekRange(DateTime day)
        {
            int daysSinceMonday = ((int)day.DayOfWeek + 6) % 7;
            DateTime from = day.AddDays(-daysSinceMonday);
            return new ResultStatisticsPeriodRange(from, from.AddDays(7));
        }
    }

    public sealed class ResultStatisticsQuery
    {
        public DateTime From { get; init; } = DateTime.Today;
        public DateTime ToExclusive { get; init; } = DateTime.Today.AddDays(1);
        public string? SN { get; init; }
        public bool? Result { get; init; }
        public int PageNumber { get; init; } = 1;
        public int PageSize { get; init; } = 1000;
    }

    public sealed class FlowExecutionQuery
    {
        public DateTime From { get; init; } = DateTime.Today;
        public DateTime ToExclusive { get; init; } = DateTime.Today.AddDays(1);
        public string? Model { get; init; }
        public bool? Result { get; init; }
        public int PageNumber { get; init; } = 1;
        public int PageSize { get; init; } = 1000;
    }

    public sealed class FlowExecutionRecordRow
    {
        public int Id { get; set; }
        public string SN { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public DateTime CreateTime { get; set; }
        public long RunTimeMilliseconds { get; set; }
        public bool Result { get; set; }

        public string RunTimeText => ResultStatisticsCalculator.FormatMilliseconds(RunTimeMilliseconds);
        public string ResultText => Result ? "PASS" : "FAIL";
    }

    public sealed class ResultStatisticsSample
    {
        public int Id { get; set; }
        public string SN { get; set; } = string.Empty;
        public bool Result { get; set; }
        public DateTime StartTime { get; set; }
        public DateTime EndTime { get; set; }
        public double? FlowRunTimeMilliseconds { get; set; }

        public double CycleTimeMilliseconds => Math.Max(0, (EndTime - StartTime).TotalMilliseconds);
        public DateTime ProductionTime => EndTime == default ? StartTime : EndTime;
    }

    public sealed class ResultStatistics
    {
        public int TotalCount { get; init; }
        public int PassCount { get; init; }
        public int FailCount { get; init; }
        public double PassRate { get; init; }
        public double FailRate { get; init; }
        public double AverageCtMilliseconds { get; init; }
        public double MinimumCtMilliseconds { get; init; }
        public double MaximumCtMilliseconds { get; init; }
        public int FlowRunTimeSampleCount { get; init; }
        public double AverageFlowRunTimeMilliseconds { get; init; }
        public int CurrentHourCount { get; init; }
        public int TodayCount { get; init; }
        public IReadOnlyList<ResultStatisticsHourlyRow> HourlyRows { get; init; } = [];
        public IReadOnlyList<ResultStatisticsDailyRow> DailyRows { get; init; } = [];

        public int TotalProduction => TotalCount;
        public int SuccessCount => PassCount;
        public int FailureCount => FailCount;
        public double SuccessRate => PassRate;
        public double FailureRate => FailRate;
        public int CurrentHourProduction => CurrentHourCount;
        public int TodayProduction => TodayCount;
        public string PassRateText => ResultStatisticsCalculator.FormatRate(PassRate);
        public string FailRateText => ResultStatisticsCalculator.FormatRate(FailRate);
        public string AverageCtText => TotalCount > 0 ? ResultStatisticsCalculator.FormatMilliseconds(AverageCtMilliseconds) : "-";
        public string MinimumCtText => TotalCount > 0 ? ResultStatisticsCalculator.FormatMilliseconds(MinimumCtMilliseconds) : "-";
        public string MaximumCtText => TotalCount > 0 ? ResultStatisticsCalculator.FormatMilliseconds(MaximumCtMilliseconds) : "-";
        public string AverageFlowRunTimeText => FlowRunTimeSampleCount > 0 ? ResultStatisticsCalculator.FormatMilliseconds(AverageFlowRunTimeMilliseconds) : "-";
    }

    public sealed class ResultStatisticsHourlyRow
    {
        public DateTime Hour { get; init; }
        public int TotalCount { get; init; }
        public int PassCount { get; init; }
        public int FailCount { get; init; }
        public double PassRate { get; init; }
        public double FailRate { get; init; }
        public double AverageCtMilliseconds { get; init; }

        public string HourText => Hour.ToString("yyyy/MM/dd HH:00");
        public string PassRateText => ResultStatisticsCalculator.FormatRate(PassRate);
        public string FailRateText => ResultStatisticsCalculator.FormatRate(FailRate);
        public string AverageCtText => ResultStatisticsCalculator.FormatMilliseconds(AverageCtMilliseconds);
    }

    public sealed class ResultStatisticsDailyRow
    {
        public DateTime Date { get; init; }
        public int TotalCount { get; init; }
        public int PassCount { get; init; }
        public int FailCount { get; init; }
        public double PassRate { get; init; }
        public double FailRate { get; init; }
        public double AverageCtMilliseconds { get; init; }

        public string DateText => Date.ToString("yyyy/MM/dd");
        public string PassRateText => ResultStatisticsCalculator.FormatRate(PassRate);
        public string FailRateText => ResultStatisticsCalculator.FormatRate(FailRate);
        public string AverageCtText => ResultStatisticsCalculator.FormatMilliseconds(AverageCtMilliseconds);
    }

    public sealed class ResultStatisticsTrendPoint
    {
        public DateTime Time { get; init; }
        public string Label { get; init; } = string.Empty;
        public int TotalCount { get; init; }
        public double AverageCtMilliseconds { get; init; }
    }

    public sealed class ResultStatisticsDashboard
    {
        public ResultStatistics Summary { get; init; } = new();
        public IReadOnlyList<ResultStatisticsTrendPoint> Trend { get; init; } = [];
    }

    public sealed class ResultStatisticsCombinedDashboard
    {
        public ResultStatistics Summary { get; init; } = new();
        public IReadOnlyList<ResultStatisticsTrendPoint> Trend { get; init; } = [];
        public double AverageTransitionMilliseconds { get; init; }

        public string AverageTransitionText => Summary.TotalCount > 0
            ? ResultStatisticsCalculator.FormatMilliseconds(AverageTransitionMilliseconds)
            : "-";
    }

    public static class ResultStatisticsTrendBuilder
    {
        public static IReadOnlyList<ResultStatisticsTrendPoint> BuildHourly(
            IReadOnlyList<ResultStatisticsTrendPoint> details,
            DateTime from,
            DateTime toExclusive)
        {
            ArgumentNullException.ThrowIfNull(details);
            ResultStatisticsCalculator.ValidateRange(from, toExclusive);
            var hourly = new Dictionary<long, (int Count, double WeightedCtMilliseconds)>();
            foreach (ResultStatisticsTrendPoint item in details)
            {
                if (item.TotalCount <= 0 || item.Time < from || item.Time >= toExclusive)
                    continue;

                long hourIndex = item.Time.Ticks / TimeSpan.TicksPerHour;
                ref var bucket = ref CollectionsMarshal.GetValueRefOrAddDefault(hourly, hourIndex, out _);
                bucket.Count = checked(bucket.Count + item.TotalCount);
                bucket.WeightedCtMilliseconds += item.AverageCtMilliseconds * item.TotalCount;
            }

            List<ResultStatisticsTrendPoint> points = [];
            DateTime firstHour = new(from.Ticks - from.Ticks % TimeSpan.TicksPerHour);
            for (DateTime hour = firstHour; hour < toExclusive; hour = hour.AddHours(1))
            {
                hourly.TryGetValue(hour.Ticks / TimeSpan.TicksPerHour, out var bucket);
                points.Add(new ResultStatisticsTrendPoint
                {
                    Time = hour,
                    TotalCount = bucket.Count,
                    AverageCtMilliseconds = bucket.Count == 0 ? 0 : bucket.WeightedCtMilliseconds / bucket.Count,
                });
            }
            return points;
        }

        public static IReadOnlyList<ResultStatisticsTrendPoint> BuildMonthly(ResultStatistics statistics)
        {
            ArgumentNullException.ThrowIfNull(statistics);

            Dictionary<DateTime, ResultStatisticsTrendPoint> monthly = statistics.DailyRows
                .GroupBy(item => new DateTime(item.Date.Year, item.Date.Month, 1))
                .ToDictionary(group => group.Key, group => CreatePoint(group.Key, group));
            if (monthly.Count == 0)
                return [];

            DateTime firstMonth = monthly.Keys.Min();
            DateTime lastMonth = monthly.Keys.Max();
            int monthCount = checked((lastMonth.Year - firstMonth.Year) * 12 + lastMonth.Month - firstMonth.Month + 1);
            return Enumerable.Range(0, monthCount)
                .Select(firstMonth.AddMonths)
                .Select(month => monthly.TryGetValue(month, out ResultStatisticsTrendPoint? point)
                    ? point
                    : new ResultStatisticsTrendPoint { Time = month, Label = month.ToString("yyyy/MM") })
                .ToList();
        }

        public static IReadOnlyList<ResultStatisticsTrendPoint> BuildDetails(
            IEnumerable<ResultStatisticsSample> samples,
            ResultStatisticsPeriodMode mode)
        {
            ArgumentNullException.ThrowIfNull(samples);
            if (mode == ResultStatisticsPeriodMode.All)
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "全部周期必须使用月度聚合趋势。");

            return samples
                .OrderBy(item => item.EndTime)
                .ThenBy(item => item.Id)
                .Select(item => new ResultStatisticsTrendPoint
                {
                    Time = item.EndTime,
                    Label = mode == ResultStatisticsPeriodMode.Day
                        ? item.EndTime.ToString("HH:mm:ss")
                        : item.EndTime.ToString("MM/dd HH:mm:ss"),
                    TotalCount = 1,
                    AverageCtMilliseconds = Math.Max(0, (item.EndTime - item.StartTime).TotalMilliseconds),
                })
                .ToList();
        }

        private static ResultStatisticsTrendPoint CreatePoint(DateTime month, IEnumerable<ResultStatisticsDailyRow> rows)
        {
            List<ResultStatisticsDailyRow> values = rows.ToList();
            int totalCount = values.Sum(item => item.TotalCount);
            double averageCtMilliseconds = totalCount == 0
                ? 0
                : values.Sum(item => item.AverageCtMilliseconds * item.TotalCount) / totalCount;
            return new ResultStatisticsTrendPoint
            {
                Time = month,
                Label = month.ToString("yyyy/MM"),
                TotalCount = totalCount,
                AverageCtMilliseconds = averageCtMilliseconds,
            };
        }
    }

    public sealed class ResultStatisticsRecordRow
    {
        public int Id { get; set; }
        public int ExecutionIndex { get; set; }
        public string SN { get; set; } = string.Empty;
        public DateTime StartTime { get; set; }
        public DateTime EndTime { get; set; }
        public bool Result { get; set; }
        public string LastModel { get; set; } = string.Empty;
        public int BatchId { get; set; }
        public int ResultId { get; set; }
        public string? ObjectiveSessionKey { get; set; }
        public string Msg { get; set; } = string.Empty;
        public int PreviousResultId { get; set; }
        public int FlowCount { get; set; }
        public long FlowRunTimeMilliseconds { get; set; }
        public int PreviousObjectiveId { get; set; }

        public double CycleTimeMilliseconds => Math.Max(0, (EndTime - StartTime).TotalMilliseconds);
        public string ExecutionText => $"第 {ExecutionIndex} 次";
        public string CycleTimeText => ResultStatisticsCalculator.FormatMilliseconds(CycleTimeMilliseconds);
        public string FlowCountText => FlowCount > 0 ? FlowCount.ToString(CultureInfo.InvariantCulture) : "-";
        public string FlowRunTimeText => FlowCount > 0 ? ResultStatisticsCalculator.FormatMilliseconds(FlowRunTimeMilliseconds) : "-";
        public string ResultText => Result ? "PASS" : "FAIL";
    }

    public enum ResultStatisticsSide
    {
        Left,
        Right,
    }

    public sealed class ResultStatisticsCombinedRecordRow
    {
        public required string SN { get; init; }
        public required ResultStatisticsRecordRow Left { get; init; }
        public required ResultStatisticsRecordRow Right { get; init; }

        public int Id => Right.Id;
        public DateTime StartTime => Left.StartTime;
        public DateTime LeftEndTime => Left.EndTime;
        public DateTime RightStartTime => Right.StartTime;
        public DateTime EndTime => Right.EndTime;
        public bool Result => Left.Result && Right.Result;
        public int FlowCount => Left.FlowCount + Right.FlowCount;
        public long FlowRunTimeMilliseconds => Left.FlowRunTimeMilliseconds + Right.FlowRunTimeMilliseconds;
        public double CycleTimeMilliseconds => Math.Max(0, (EndTime - StartTime).TotalMilliseconds);
        public double TransitionMilliseconds => Math.Max(0, (RightStartTime - LeftEndTime).TotalMilliseconds);
        public string CycleTimeText => ResultStatisticsCalculator.FormatMilliseconds(CycleTimeMilliseconds);
        public string TransitionText => ResultStatisticsCalculator.FormatMilliseconds(TransitionMilliseconds);
        public string SideCycleTimeText => $"L {Left.CycleTimeText} / R {Right.CycleTimeText}";
        public string FlowCountText => FlowCount > 0 ? FlowCount.ToString(CultureInfo.InvariantCulture) : "-";
        public string FlowRunTimeText => FlowCount > 0 ? ResultStatisticsCalculator.FormatMilliseconds(FlowRunTimeMilliseconds) : "-";
        public string ResultText => Result ? "PASS" : "FAIL";
    }

    public sealed class ResultStatisticsCombinedPage
    {
        public int TotalCount { get; init; }
        public IReadOnlyList<ResultStatisticsCombinedRecordRow> Rows { get; init; } = [];
    }

    public static class ResultStatisticsLrPairMatcher
    {
        public static IReadOnlyList<ResultStatisticsCombinedRecordRow> MatchAdjacent(IEnumerable<ResultStatisticsRecordRow> source)
        {
            ArgumentNullException.ThrowIfNull(source);
            return MatchInIdOrder(source.OrderBy(item => item.Id).ToList());
        }

        internal static List<ResultStatisticsCombinedRecordRow> MatchInIdOrder(IReadOnlyList<ResultStatisticsRecordRow> rows)
        {
            var result = new List<ResultStatisticsCombinedRecordRow>();
            for (int index = 1; index < rows.Count; index++)
            {
                ResultStatisticsRecordRow left = rows[index - 1];
                ResultStatisticsRecordRow right = rows[index];
                if (right.PreviousObjectiveId != left.Id
                    || !TryParse(left.SN.AsSpan(), out ReadOnlySpan<char> leftBaseSn, out ResultStatisticsSide leftSide)
                    || !TryParse(right.SN.AsSpan(), out ReadOnlySpan<char> rightBaseSn, out ResultStatisticsSide rightSide)
                    || leftSide != ResultStatisticsSide.Left
                    || rightSide != ResultStatisticsSide.Right
                    || !leftBaseSn.Equals(rightBaseSn, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                result.Add(new ResultStatisticsCombinedRecordRow
                {
                    SN = leftBaseSn.ToString(),
                    Left = left,
                    Right = right,
                });
            }

            return result;
        }

        public static bool TryParse(string? sn, out string baseSn, out ResultStatisticsSide side)
        {
            bool parsed = TryParse(sn.AsSpan(), out ReadOnlySpan<char> value, out side);
            baseSn = parsed ? value.ToString() : string.Empty;
            return parsed;
        }

        private static bool TryParse(ReadOnlySpan<char> sn, out ReadOnlySpan<char> baseSn, out ResultStatisticsSide side)
        {
            baseSn = default;
            side = default;
            ReadOnlySpan<char> value = sn.Trim();
            int timeSeparator = value.LastIndexOf('_');
            if (timeSeparator <= 0 || value.Length - timeSeparator - 1 != 6)
                return false;
            if (!value[(timeSeparator + 1)..].ContainsAnyExceptInRange('0', '9'))
            {
                int sideSeparator = value[..timeSeparator].LastIndexOf('_');
                if (sideSeparator <= 0 || timeSeparator - sideSeparator != 2)
                    return false;

                char sideToken = char.ToUpperInvariant(value[sideSeparator + 1]);
                if (sideToken is not ('L' or 'R'))
                    return false;

                baseSn = value[..sideSeparator].Trim();
                side = sideToken == 'L' ? ResultStatisticsSide.Left : ResultStatisticsSide.Right;
                return baseSn.Length > 0;
            }

            return false;
        }
    }

    public sealed class ResultStatisticsSnSummary
    {
        public string SN { get; init; } = string.Empty;
        public int TotalCount { get; init; }
        public int PassCount { get; init; }
        public int FailCount { get; init; }
        public double PassRate { get; init; }
        public DateTime FirstTime { get; init; }
        public DateTime LastTime { get; init; }

        public string PassRateText => ResultStatisticsCalculator.FormatRate(PassRate);
    }

    public static class ResultStatisticsCalculator
    {
        public static ResultStatistics Calculate(
            IEnumerable<ResultStatisticsSample> source,
            DateTime from,
            DateTime toExclusive,
            DateTime now)
        {
            ArgumentNullException.ThrowIfNull(source);
            ValidateRange(from, toExclusive);

            var samples = source
                .Where(item => item.ProductionTime >= from && item.ProductionTime < toExclusive)
                .OrderBy(item => item.ProductionTime)
                .ThenBy(item => item.Id);
            var overall = new ResultStatisticsMetrics();
            var hourly = new ResultStatisticsMetrics();
            var daily = new ResultStatisticsMetrics();
            List<ResultStatisticsHourlyRow> hourlyRows = [];
            List<ResultStatisticsDailyRow> dailyRows = [];
            DateTime hour = default, day = default;
            int flowRunTimeCount = 0;
            double flowRunTimeSum = 0;

            foreach (ResultStatisticsSample sample in samples)
            {
                DateTime time = sample.ProductionTime;
                long hourTicks = time.Ticks - time.Ticks % TimeSpan.TicksPerHour;
                if (hourly.TotalCount == 0 || hour.Ticks != hourTicks)
                {
                    AddHourlyRow();
                    hour = new DateTime(hourTicks, time.Kind);
                    hourly = default;

                    if (daily.TotalCount == 0 || day != time.Date)
                    {
                        AddDailyRow();
                        day = time.Date;
                        daily = default;
                    }
                }

                double cycleTime = sample.CycleTimeMilliseconds;
                overall.Add(sample.Result, cycleTime);
                hourly.Add(sample.Result, cycleTime);
                daily.Add(sample.Result, cycleTime);

                if (sample.FlowRunTimeMilliseconds is double flowRunTime)
                {
                    flowRunTimeCount++;
                    flowRunTimeSum += Math.Max(0, flowRunTime);
                }
            }

            AddHourlyRow();
            AddDailyRow();
            hourlyRows.Reverse();
            dailyRows.Reverse();

            DateTime currentHour = new(now.Year, now.Month, now.Day, now.Hour, 0, 0, now.Kind);
            return new ResultStatistics
            {
                TotalCount = overall.TotalCount,
                PassCount = overall.PassCount,
                FailCount = overall.FailCount,
                PassRate = overall.PassRate,
                FailRate = overall.FailRate,
                AverageCtMilliseconds = overall.AverageCtMilliseconds,
                MinimumCtMilliseconds = overall.MinimumCtMilliseconds,
                MaximumCtMilliseconds = overall.MaximumCtMilliseconds,
                FlowRunTimeSampleCount = flowRunTimeCount,
                AverageFlowRunTimeMilliseconds = flowRunTimeCount > 0 ? flowRunTimeSum / flowRunTimeCount : 0,
                CurrentHourCount = hourlyRows.FirstOrDefault(item => item.Hour == currentHour)?.TotalCount ?? 0,
                TodayCount = dailyRows.FirstOrDefault(item => item.Date == now.Date)?.TotalCount ?? 0,
                HourlyRows = hourlyRows,
                DailyRows = dailyRows,
            };

            void AddHourlyRow()
            {
                if (hourly.TotalCount == 0)
                    return;

                hourlyRows.Add(new ResultStatisticsHourlyRow
                {
                    Hour = hour,
                    TotalCount = hourly.TotalCount,
                    PassCount = hourly.PassCount,
                    FailCount = hourly.FailCount,
                    PassRate = hourly.PassRate,
                    FailRate = hourly.FailRate,
                    AverageCtMilliseconds = hourly.AverageCtMilliseconds,
                });
            }

            void AddDailyRow()
            {
                if (daily.TotalCount == 0)
                    return;

                dailyRows.Add(new ResultStatisticsDailyRow
                {
                    Date = day,
                    TotalCount = daily.TotalCount,
                    PassCount = daily.PassCount,
                    FailCount = daily.FailCount,
                    PassRate = daily.PassRate,
                    FailRate = daily.FailRate,
                    AverageCtMilliseconds = daily.AverageCtMilliseconds,
                });
            }
        }

        public static IReadOnlyList<ResultStatisticsSnSummary> CalculateSnSummaries(IEnumerable<ResultStatisticsSample> source)
        {
            ArgumentNullException.ThrowIfNull(source);

            return source
                .Where(item => !string.IsNullOrWhiteSpace(item.SN))
                .GroupBy(item => item.SN.Trim(), StringComparer.Ordinal)
                .Select(group =>
                {
                    ResultStatisticsMetrics metrics = CalculateMetrics(group);
                    return new ResultStatisticsSnSummary
                    {
                        SN = group.Key,
                        TotalCount = metrics.TotalCount,
                        PassCount = metrics.PassCount,
                        FailCount = metrics.FailCount,
                        PassRate = metrics.PassRate,
                        FirstTime = group.Min(item => item.StartTime),
                        LastTime = group.Max(item => item.EndTime),
                    };
                })
                .OrderByDescending(item => item.LastTime)
                .ThenBy(item => item.SN, StringComparer.Ordinal)
                .ToList();
        }

        public static string FormatMilliseconds(double milliseconds) => $"{Math.Max(0, milliseconds) / 1000d:F3} s";

        public static string FormatRate(double rate) => $"{Math.Clamp(rate, 0, 1):P2}";

        internal static void ValidateRange(DateTime from, DateTime toExclusive)
        {
            if (toExclusive <= from)
                throw new ArgumentOutOfRangeException(nameof(toExclusive), "结束时间必须晚于开始时间。");
        }

        private static ResultStatisticsMetrics CalculateMetrics(IEnumerable<ResultStatisticsSample> source)
        {
            var metrics = new ResultStatisticsMetrics();
            foreach (ResultStatisticsSample sample in source)
                metrics.Add(sample.Result, sample.CycleTimeMilliseconds);
            return metrics;
        }

        private struct ResultStatisticsMetrics
        {
            private double _cycleTimeSum;
            public int TotalCount { get; private set; }
            public int PassCount { get; private set; }
            public double MinimumCtMilliseconds { get; private set; }
            public double MaximumCtMilliseconds { get; private set; }
            public int FailCount => TotalCount - PassCount;
            public double PassRate => TotalCount > 0 ? PassCount / (double)TotalCount : 0;
            public double FailRate => TotalCount > 0 ? FailCount / (double)TotalCount : 0;
            public double AverageCtMilliseconds => TotalCount > 0 ? _cycleTimeSum / TotalCount : 0;

            public void Add(bool passed, double cycleTime)
            {
                MinimumCtMilliseconds = TotalCount == 0 ? cycleTime : Math.Min(MinimumCtMilliseconds, cycleTime);
                MaximumCtMilliseconds = Math.Max(MaximumCtMilliseconds, cycleTime);
                _cycleTimeSum += cycleTime;
                TotalCount++;
                if (passed)
                    PassCount++;
            }
        }
    }

    internal sealed class ResultStatisticsSuggestions
    {
        private readonly string[] _recent;
        private readonly string[] _alphabetical;

        public int Count => _recent.Length;

        public ResultStatisticsSuggestions(IEnumerable<string> suggestions)
        {
            ArgumentNullException.ThrowIfNull(suggestions);
            _recent = suggestions
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            _alphabetical = (string[])_recent.Clone();
            Array.Sort(_alphabetical, StringComparer.OrdinalIgnoreCase);
        }

        public IReadOnlyList<string> Filter(string? text, int limit)
        {
            if (limit <= 0)
                return [];
            string filter = text?.Trim() ?? string.Empty;
            if (filter.Length == 0)
                return _recent.Take(limit).ToArray();

            // A partial surrogate can split a character while the user is entering a search.
            if (char.IsHighSurrogate(filter[^1]))
                return FilterPartialPrefix(filter, limit);

            int first = Array.BinarySearch(_alphabetical, filter, StringComparer.OrdinalIgnoreCase);
            if (first < 0)
                first = ~first;

            // Prefix matches are consecutive in the ordinal sort.
            if (first <= _alphabetical.Length - limit
                && _alphabetical[first].StartsWith(filter, StringComparison.OrdinalIgnoreCase)
                && _alphabetical[first + limit - 1].StartsWith(filter, StringComparison.OrdinalIgnoreCase))
                return _alphabetical.AsSpan(first, limit).ToArray();

            var matches = new List<string>();
            int end = first;
            while (end < _alphabetical.Length && _alphabetical[end].StartsWith(filter, StringComparison.OrdinalIgnoreCase))
                matches.Add(_alphabetical[end++]);

            AddSubstringMatches(_alphabetical.AsSpan(0, first), filter, limit, matches);
            if (matches.Count < limit)
                AddSubstringMatches(_alphabetical.AsSpan(end), filter, limit, matches);
            return matches;
        }

        private static void AddSubstringMatches(ReadOnlySpan<string> candidates, string filter, int limit, List<string> matches)
        {
            foreach (string candidate in candidates)
            {
                if (candidate.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(candidate);
                    if (matches.Count == limit)
                        return;
                }
            }
        }

        private IReadOnlyList<string> FilterPartialPrefix(string filter, int limit)
        {
            var matches = new List<string>();
            var substringMatches = new List<string>();
            foreach (string item in _alphabetical)
            {
                if (item.StartsWith(filter, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(item);
                    if (matches.Count == limit)
                        return matches;
                }
                else if (substringMatches.Count < limit && item.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    substringMatches.Add(item);
                }
            }

            matches.AddRange(substringMatches.Take(limit - matches.Count));
            return matches;
        }
    }

    public sealed class ResultStatisticsDataStore
    {
        private const string SerialNumberFilterSql = "\"SN\" LIKE @SN ESCAPE '\\'";
        private const string AllCompletionTimesInRangeSql = """
            NOT EXISTS (SELECT 1 FROM "ObjectiveTestResultRecord" WHERE "UpdateTime" < @From)
            AND NOT EXISTS (SELECT 1 FROM "ObjectiveTestResultRecord" WHERE "UpdateTime" >= @ToExclusive)
            AND NOT EXISTS (SELECT 1 FROM "ObjectiveTestResultRecord" WHERE "UpdateTime" IS NULL)
            """;
        private static readonly Lazy<ResultStatisticsDataStore> LazyInstance = new(() => new ResultStatisticsDataStore());
        private readonly string? _databasePath;
        private readonly ReadOnlySqliteDatabase? _readOnlyDatabase;
        private readonly object _schemaGate = new();
        private bool _schemaInitialized;
        private int _readOnlyFlowIndexState;

        public static ResultStatisticsDataStore Instance => ViewResultManager.GetPreparedStatisticsStore() ?? LazyInstance.Value;

        // The result writer has finished schema preparation for this database.
        internal static ResultStatisticsDataStore FromPreparedDatabase(string databasePath) =>
            new(databasePath) { _schemaInitialized = true };

        public ResultStatisticsDataStore(string? databasePath = null) : this(databasePath, readOnly: false) { }

        public ResultStatisticsDataStore(string? databasePath, bool readOnly)
        {
            _databasePath = databasePath;
            if (readOnly)
            {
                _readOnlyDatabase = new ReadOnlySqliteDatabase(databasePath ?? throw new ArgumentNullException(nameof(databasePath)));
                _readOnlyDatabase.RequireColumns("ObjectiveTestResultRecord", "Id", "SN", "ResultId", "BatchId", "CreateTime", "UpdateTime", "TotalResult");
                _readOnlyDatabase.RequireColumns("ARVRReuslt", "Id", "SN", "BatchId", "Model", "CreateTime", "RunTime");
            }
        }

        private string DatabasePath => _databasePath ?? ViewResultManager.SqliteDbPath;
        private bool HasFlowBoundaryTable => _readOnlyDatabase?.HasTable(ResultFlowBoundaries.TableName) != false;

        private SessionSchema ReadSessionSchema(SqlSugarClient db)
        {
            const string column = ResultFlowBoundaries.SessionKeyColumn;
            if (_readOnlyDatabase != null)
                return new SessionSchema
                {
                    HasObjectiveKey = _readOnlyDatabase.HasColumn("ObjectiveTestResultRecord", column),
                    HasFlowKey = _readOnlyDatabase.HasColumn("ARVRReuslt", column),
                };

            const string sql = """
                SELECT EXISTS(SELECT 1 FROM temp.pragma_table_info('ObjectiveTestResultRecord', 'main') WHERE name = @Column COLLATE NOCASE) AS HasObjectiveKey,
                       EXISTS(SELECT 1 FROM temp.pragma_table_info('ARVRReuslt', 'main') WHERE name = @Column COLLATE NOCASE) AS HasFlowKey;
                """;
            return db.Ado.SqlQuery<SessionSchema>(sql, new SugarParameter("@Column", column)).Single();
        }

        private string PreviousStatisticsResultIdSql(string row, SessionSchema schema, bool useVisibleWindow)
        {
            if (schema.HasObjectiveKey)
            {
                string previous = ResultFlowBoundaries.PreviousResultIdSql(row, includeRetired: HasFlowBoundaryTable, excludeKeyedPredecessors: true);
                return $"CASE WHEN {ResultFlowBoundaries.LegacyRowSql(row)} THEN {previous} ELSE 0 END";
            }
            return useVisibleWindow ? ResultFlowBoundaries.IncludeRetiredBoundsSql(row, HasFlowBoundaryTable)
                : ResultFlowBoundaries.PreviousResultIdSql(row, includeRetired: HasFlowBoundaryTable);
        }

        private static string FlowAggregateSql(string source, string row, SessionSchema schema, string aggregate,
            bool exists = false, string startTimeColumn = "StartTime", string endTimeColumn = "EndTime")
        {
            string prefix = $"{(exists ? "EXISTS " : string.Empty)}(SELECT {aggregate} FROM {source} AS F WHERE";
            string legacyPrefix = $"{prefix} F.\"SN\" = {row}.\"SN\"";
            if (schema.HasFlowKey)
                legacyPrefix += $" AND {ResultFlowBoundaries.LegacyRowSql("F")}";

            string startTime = $"COALESCE({DateTimeParameterTextSql(row, startTimeColumn)}, '0001-01-01 00:00:00')";
            string endTime = DateTimeParameterTextSql(row, endTimeColumn);
            // Match the historical detail query's bounds for records without a usable ID range.
            // SQLite's default TRIM removes only spaces. Include the Unicode whitespace recognized by .NET.
            const string whitespace = "char(9,10,11,12,13,32,133,160,5760,8192,8193,8194,8195,8196,8197,8198,8199,8200,8201,8202,8232,8233,8239,8287,12288)";
            string legacy = $$"""
                CASE WHEN {{row}}."ResultId" > {{row}}."PreviousResultId"
                    THEN {{legacyPrefix}} AND F."Id" > {{row}}."PreviousResultId" AND F."Id" <= {{row}}."ResultId")
                    ELSE {{legacyPrefix}} AND TRIM({{row}}."SN", {{whitespace}}) <> ''
                         AND F."CreateTime" >= {{startTime}}
                         AND F."CreateTime" <= CASE WHEN {{endTime}} >= {{startTime}} THEN {{endTime}} ELSE {{startTime}} END
                         AND (COALESCE({{row}}."ResultId", 0) <= 0 OR F."Id" <= {{row}}."ResultId"))
                END
                """;
            if (!schema.HasObjectiveKey)
                return legacy;

            string keyed = schema.HasFlowKey ? $"{prefix} {ExactFlowOwnerSql("F", row)})" : "NULL";
            return $"CASE WHEN {ResultFlowBoundaries.LegacyRowSql(row)} THEN {legacy} ELSE {keyed} END";
        }

        private static string DateTimeParameterTextSql(string row, string column)
        {
            // Bulk-inserted SQLite dates can have padded fractional seconds. Microsoft.Data.Sqlite
            // binds the DateTime used by the detail query without those trailing zeroes.
            string value = $"{row}.\"{column}\"";
            return $"(CASE WHEN substr({value}, 20, 1) = '.' AND substr({value}, 21) NOT GLOB '*[^0-9]*' THEN rtrim(rtrim({value}, '0'), '.') ELSE {value} END)";
        }

        private static string ExactFlowOwnerSql(string flow, string objective) =>
            $"{flow}.\"{ResultFlowBoundaries.SessionKeyColumn}\" = {objective}.\"{ResultFlowBoundaries.SessionKeyColumn}\" COLLATE BINARY AND {flow}.\"SN\" = {objective}.\"SN\" COLLATE BINARY";

        public void InitializeSchema()
        {
            if (_readOnlyDatabase != null)
                return;
            if (_schemaInitialized)
                return;

            lock (_schemaGate)
            {
                if (_schemaInitialized)
                    return;

                using SqlSugarClient db = CreateClient();
                db.Ado.ExecuteCommand("PRAGMA busy_timeout = 5000;");
                db.Ado.ExecuteCommand("PRAGMA journal_mode = WAL;");
                ResultSqliteSchema.EnsureCreated(db);
                _schemaInitialized = true;
            }
        }

        public ResultStatistics QueryStatistics(ResultStatisticsQuery query, DateTime now)
        {
            ArgumentNullException.ThrowIfNull(query);
            ResultStatisticsCalculator.ValidateRange(query.From, query.ToExclusive);
            InitializeSchema();

            using SqlSugarClient db = CreateClient();
            List<ResultStatisticsSample> samples = ApplyFilters(Query<ObjectiveTestResultRecord>(db), query)
                .Select(item => new ResultStatisticsSample
                {
                    Id = item.Id,
                    SN = item.SN,
                    Result = item.TotalResult,
                    StartTime = item.CreateTime,
                    EndTime = item.UpdateTime,
                })
                .ToList();

            return ResultStatisticsCalculator.Calculate(samples, query.From, query.ToExclusive, now);
        }

        public ResultStatisticsDashboard QueryDashboard(
            ResultStatisticsQuery query,
            ResultStatisticsPeriodMode mode,
            DateTime now) => QueryDashboard(query, mode, now, includeTrend: true);

        internal ResultStatisticsDashboard QueryDashboard(
            ResultStatisticsQuery query,
            ResultStatisticsPeriodMode mode,
            DateTime now,
            bool includeTrend)
        {
            ArgumentNullException.ThrowIfNull(query);
            ResultStatisticsCalculator.ValidateRange(query.From, query.ToExclusive);
            InitializeSchema();

            using SqlSugarClient db = CreateClient();
            // Share a read snapshot across the summary and trend without reserving SQLite's writer lock.
            db.Ado.Open();
            db.Ado.Transaction = ((SqliteConnection)db.Ado.Connection).BeginTransaction(deferred: true);
            try
            {
                SessionSchema schema = ReadSessionSchema(db);
                const string cycleTimeExpression = "CASE WHEN julianday(\"UpdateTime\") >= julianday(\"CreateTime\") THEN (julianday(\"UpdateTime\") - julianday(\"CreateTime\")) * 86400000.0 ELSE 0.0 END";
                string optionalFilter = string.Empty;
                if (!string.IsNullOrWhiteSpace(query.SN))
                    optionalFilter += " AND " + SerialNumberFilterSql;
                if (query.Result.HasValue)
                    optionalFilter += " AND \"TotalResult\" = @Result";
                string resultFilter = $$"""
                    "UpdateTime" >= @From AND "UpdateTime" < @ToExclusive
                    AND ("IsFinalized" = 1 OR "IsFinalized" IS NULL)
                    {{optionalFilter}}
                    """;
                bool restrictHistory = ShouldRestrictDashboardHistory(db, query, optionalFilter.Length > 0);
                // Local schema preparation guarantees the TRIM(SN), Id index.
                bool seekHistory = restrictHistory && _readOnlyDatabase == null;
                string selectedSerialNumbers = restrictHistory && !seekHistory ? $$"""
                    SelectedSerialNumbers AS
                    (
                        SELECT DISTINCT TRIM("SN") AS "NormalizedSerialNumber"
                        FROM "ObjectiveTestResultRecord"
                        WHERE {{resultFilter}}
                    ),
                    """ : string.Empty;
                const string selectedHistoryFilter = """
                    WHERE TRIM("SN") IN (SELECT "NormalizedSerialNumber" FROM SelectedSerialNumbers)
                       OR ("SN" IS NULL AND EXISTS (SELECT 1 FROM SelectedSerialNumbers WHERE "NormalizedSerialNumber" IS NULL))
                    """;
                var (flowSource, flowCte) = GetStatisticsFlowSource(db, schema, $$"""
                    SELECT DISTINCT "SN" FROM "ObjectiveTestResultRecord" WHERE {{resultFilter}}
                    """);
                string sessionKey = schema.HasObjectiveKey ? $", \"{ResultFlowBoundaries.SessionKeyColumn}\"" : string.Empty;
                string visibleBounds = schema.HasObjectiveKey ? string.Empty : $", {ResultFlowBoundaries.PreviousVisibleBoundsSql("SerialNumberHistory")}";
                string flowBoundaries = seekHistory ? $$"""
                    SELECT O."SN", O."ResultId", O."CreateTime", O."UpdateTime", O."TotalResult", O."IsFinalized"{{sessionKey}},
                           {{PreviousStatisticsResultIdSql("O", schema, useVisibleWindow: false)}} AS "PreviousResultId"
                    FROM "ObjectiveTestResultRecord" AS O
                    WHERE {{resultFilter}}
                    """ : $$"""
                    SELECT W.*, {{PreviousStatisticsResultIdSql("W", schema, useVisibleWindow: true)}} AS "PreviousResultId"
                    FROM (
                        SELECT "Id", "SN", "ResultId", "CreateTime", "UpdateTime", "TotalResult", "IsFinalized"{{sessionKey}}{{visibleBounds}}
                        FROM "ObjectiveTestResultRecord"
                        {{(restrictHistory ? selectedHistoryFilter : string.Empty)}}
                        WINDOW SerialNumberHistory AS (PARTITION BY TRIM("SN") ORDER BY "Id")
                    ) AS W
                    """;
                // Calculate each row's durations once for the summary aggregates below.
                string summarySql = $$"""
                    WITH {{selectedSerialNumbers}}{{flowCte}}
                    RecordFlowBoundaries AS
                    (
                        {{flowBoundaries}}
                    ),
                    TimedRecords AS MATERIALIZED
                    (
                        SELECT R."UpdateTime", R."TotalResult",
                               {{cycleTimeExpression}} AS "CycleTimeMilliseconds",
                               {{FlowAggregateSql(flowSource, "R", schema, "SUM(F.\"RunTime\")", startTimeColumn: "CreateTime", endTimeColumn: "UpdateTime")}} AS "FlowRunTimeMilliseconds"
                        FROM RecordFlowBoundaries AS R
                        WHERE {{resultFilter}}
                    )
                    SELECT COUNT(*) AS "TotalCount",
                           COALESCE(SUM(CASE WHEN "TotalResult" = 1 THEN 1 ELSE 0 END), 0) AS "PassCount",
                           COALESCE(AVG("CycleTimeMilliseconds"), 0.0) AS "AverageCtMilliseconds",
                           COALESCE(MIN("CycleTimeMilliseconds"), 0.0) AS "MinimumCtMilliseconds",
                           COALESCE(MAX("CycleTimeMilliseconds"), 0.0) AS "MaximumCtMilliseconds",
                           COUNT("FlowRunTimeMilliseconds") AS "FlowRunTimeSampleCount",
                           COALESCE(AVG("FlowRunTimeMilliseconds"), 0.0) AS "AverageFlowRunTimeMilliseconds",
                           COALESCE(SUM(CASE WHEN "UpdateTime" >= @CurrentHour AND "UpdateTime" < @NextHour THEN 1 ELSE 0 END), 0) AS "CurrentHourCount",
                           COALESCE(SUM(CASE WHEN "UpdateTime" >= @Today AND "UpdateTime" < @Tomorrow THEN 1 ELSE 0 END), 0) AS "TodayCount"
                    FROM TimedRecords;
                    """;
                ResultStatisticsAggregateRow aggregate = db.Ado.SqlQuery<ResultStatisticsAggregateRow>(
                    ReadSql(summarySql),
                    CreateDashboardParameters(query, now)).Single();

                IReadOnlyList<ResultStatisticsTrendPoint> trend = [];
                if (includeTrend && mode == ResultStatisticsPeriodMode.All)
                {
                    const string bucketExpression = "strftime('%Y-%m-01 00:00:00', \"UpdateTime\")";
                    string trendSql = $$"""
                        SELECT {{bucketExpression}} AS "Bucket",
                               COUNT(*) AS "TotalCount",
                               COALESCE(SUM(CASE WHEN "TotalResult" = 1 THEN 1 ELSE 0 END), 0) AS "PassCount",
                               COALESCE(AVG({{cycleTimeExpression}}), 0.0) AS "AverageCtMilliseconds"
                        FROM "ObjectiveTestResultRecord"
                        WHERE {{resultFilter}}
                        GROUP BY {{bucketExpression}}
                        ORDER BY {{bucketExpression}};
                        """;
                    List<ResultStatisticsAggregateBucketRow> buckets = db.Ado.SqlQuery<ResultStatisticsAggregateBucketRow>(
                        ReadSql(trendSql),
                        CreateDashboardParameters(query, now));
                    ResultStatistics bucketStatistics = CreateBucketStatistics(buckets, mode);
                    trend = ResultStatisticsTrendBuilder.BuildMonthly(bucketStatistics);
                }
                else if (includeTrend)
                {
                    List<ResultStatisticsSample> samples = ApplyFilters(Query<ObjectiveTestResultRecord>(db), query)
                        .OrderBy(item => item.UpdateTime)
                        .OrderBy(item => item.Id)
                        .Select(item => new ResultStatisticsSample
                        {
                            Id = item.Id,
                            StartTime = item.CreateTime,
                            EndTime = item.UpdateTime,
                        })
                        .ToList();
                    trend = ResultStatisticsTrendBuilder.BuildDetails(samples, mode);
                }

                ResultStatistics summary = CreateStatistics(aggregate);
                db.Ado.CommitTran();
                return new ResultStatisticsDashboard { Summary = summary, Trend = trend };
            }
            catch
            {
                db.Ado.RollbackTran();
                throw;
            }
        }

        public IReadOnlyList<ResultStatisticsRecordRow> QueryRecords(ResultStatisticsQuery query)
        {
            ValidateRecordPageQuery(query);
            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            return ReadRecordPageRows(db, query, checked((query.PageNumber - 1) * query.PageSize));
        }

        internal (int PageNumber, int TotalCount, IReadOnlyList<ResultStatisticsRecordRow> Rows) QueryRecordPage(ResultStatisticsQuery query)
        {
            ValidateRecordPageQuery(query);
            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            db.Ado.Open();
            // Count and hydrate the adjusted page from the same WAL snapshot.
            db.Ado.Transaction = ((SqliteConnection)db.Ado.Connection).BeginTransaction(deferred: true);
            try
            {
                int count = ReadRecordCount(db, query);
                int lastPage = count > 0 ? (count - 1) / query.PageSize + 1 : 1;
                int page = Math.Min(query.PageNumber, lastPage);
                IReadOnlyList<ResultStatisticsRecordRow> rows = count == 0
                    ? [] : ReadRecordPageRows(db, query, (page - 1) * query.PageSize);
                db.Ado.CommitTran();
                return (page, count, rows);
            }
            catch
            {
                db.Ado.RollbackTran();
                throw;
            }
        }

        private IReadOnlyList<ResultStatisticsRecordRow> ReadRecordPageRows(SqlSugarClient db, ResultStatisticsQuery query, int skip)
        {
            SessionSchema schema = ReadSessionSchema(db);
            // An unfiltered full-history page can stop in ID order as soon as the page is full.
            string pageScan = IsUnfilteredLocalHistory(query.From, query.ToExclusive, query.SN, query.Result)
                ? "NOT INDEXED"
                : string.Empty;
            // Only earlier executions can affect the displayed ordinal or the preceding result ID.
            // The prepared local database can seek each serial's prefix via the TRIM(SN), Id index.
            string historySource = _readOnlyDatabase == null ? """
                (
                    SELECT TRIM("SN") AS "NormalizedSerialNumber", MAX("Id") AS "LastId"
                    FROM PageRecords GROUP BY TRIM("SN")
                ) AS S
                CROSS JOIN "ObjectiveTestResultRecord" AS H
                    ON TRIM(H."SN") IS S."NormalizedSerialNumber" AND H."Id" <= S."LastId"
                """ : """
                "ObjectiveTestResultRecord" AS H
                WHERE H."Id" <= (SELECT MAX("Id") FROM PageRecords)
                  AND (TRIM(H."SN") IN (SELECT TRIM("SN") FROM PageRecords)
                       OR (TRIM(H."SN") IS NULL AND EXISTS (SELECT 1 FROM PageRecords WHERE "SN" IS NULL)))
                """;
            var (flowSource, flowCte) = GetStatisticsFlowSource(db, schema, """SELECT DISTINCT "SN" FROM PageRecords""");
            string sessionKey = schema.HasObjectiveKey ? $", \"{ResultFlowBoundaries.SessionKeyColumn}\"" : string.Empty;
            string visibleBounds = schema.HasObjectiveKey ? string.Empty : $"{ResultFlowBoundaries.PreviousVisibleBoundsSql("SerialNumberHistory")},";
            const string rankedBoundaryColumns = ", R.\"PreviousVisibleId\", R.\"PreviousVisibleResultId\"";
            string sql = $$"""
                WITH PageRecords AS
                (
                    SELECT "Id", "SN", "CreateTime" AS "StartTime", "UpdateTime" AS "EndTime", "TotalResult" AS "Result",
                           "LastModel", "BatchId", "ResultId", "Msg"{{sessionKey}}
                    FROM "ObjectiveTestResultRecord" {{pageScan}}
                    WHERE "UpdateTime" >= @From
                      AND "UpdateTime" < @ToExclusive
                      AND ("IsFinalized" = 1 OR "IsFinalized" IS NULL)
                      AND (@SN IS NULL OR {{SerialNumberFilterSql}})
                      AND (@Result IS NULL OR "TotalResult" = @Result)
                    ORDER BY "Id" DESC
                    LIMIT @PageSize OFFSET @Skip
                ),
                {{flowCte}}RankedRecords AS
                (
                    SELECT H."Id", {{visibleBounds}}
                           COUNT(CASE WHEN H."IsFinalized" = 1 OR H."IsFinalized" IS NULL THEN 1 END)
                               OVER SerialNumberHistory AS "ExecutionIndex"
                    FROM {{historySource}}
                    WINDOW SerialNumberHistory AS (PARTITION BY TRIM(H."SN") ORDER BY H."Id" ROWS UNBOUNDED PRECEDING)
                ),
                VisiblePage AS
                (
                    SELECT P.*, R."ExecutionIndex"{{(schema.HasObjectiveKey ? string.Empty : rankedBoundaryColumns)}}
                    FROM PageRecords AS P
                    JOIN RankedRecords AS R ON R."Id" = P."Id"
                ),
                PageBoundaries AS MATERIALIZED
                (
                    SELECT P.*, {{PreviousStatisticsResultIdSql("P", schema, useVisibleWindow: true)}} AS "PreviousResultId" FROM VisiblePage AS P
                )
                SELECT P."Id", P."ExecutionIndex", P."SN", P."StartTime", P."EndTime", P."Result",
                       P."LastModel", P."BatchId", P."ResultId", P."Msg", P."PreviousResultId"{{sessionKey}},
                       COALESCE({{FlowAggregateSql(flowSource, "P", schema, "COUNT(*)")}}, 0) AS "FlowCount",
                       COALESCE({{FlowAggregateSql(flowSource, "P", schema, "SUM(F.\"RunTime\")")}}, 0) AS "FlowRunTimeMilliseconds"
                FROM PageBoundaries AS P
                ORDER BY P."Id" DESC;
                """;
            return db.Ado.SqlQuery<ResultStatisticsRecordRow>(
                ReadSql(sql),
                new SugarParameter("@From", query.From),
                new SugarParameter("@ToExclusive", query.ToExclusive),
                new SugarParameter("@SN", (object?)CreateLiteralContainsPattern(query.SN) ?? DBNull.Value),
                new SugarParameter("@Result", query.Result.HasValue ? query.Result.Value : DBNull.Value),
                new SugarParameter("@PageSize", query.PageSize),
                new SugarParameter("@Skip", skip));
        }

        public int QueryRecordCount(ResultStatisticsQuery query)
        {
            ArgumentNullException.ThrowIfNull(query);
            ResultStatisticsCalculator.ValidateRange(query.From, query.ToExclusive);
            InitializeSchema();

            using SqlSugarClient db = CreateClient();
            return ReadRecordCount(db, query);
        }

        private int ReadRecordCount(SqlSugarClient db, ResultStatisticsQuery query)
        {
            if (IsUnfilteredLocalHistory(query.From, query.ToExclusive, query.SN, query.Result))
            {
                // Count the smallest index and subtract the two disjoint ranges of unfinished statuses.
                const string table = "\"ObjectiveTestResultRecord\"";
                string sql = $$"""
                    SELECT CASE WHEN {{AllCompletionTimesInRangeSql}}
                        THEN (SELECT COUNT(*) FROM {{table}})
                           - (SELECT COUNT(*) FROM {{table}} WHERE "IsFinalized" < 1)
                           - (SELECT COUNT(*) FROM {{table}} WHERE "IsFinalized" > 1)
                        ELSE (SELECT COUNT(*) FROM {{table}}
                              WHERE "UpdateTime" >= @From AND "UpdateTime" < @ToExclusive
                                AND ("IsFinalized" = 1 OR "IsFinalized" IS NULL))
                    END;
                    """;
                return db.Ado.GetInt(sql, new SugarParameter("@From", query.From), new SugarParameter("@ToExclusive", query.ToExclusive));
            }

            return ApplyFilters(Query<ObjectiveTestResultRecord>(db), query).Count();
        }

        private static void ValidateRecordPageQuery(ResultStatisticsQuery query)
        {
            ArgumentNullException.ThrowIfNull(query);
            ResultStatisticsCalculator.ValidateRange(query.From, query.ToExclusive);
            if (query.PageNumber <= 0)
                throw new ArgumentOutOfRangeException(nameof(query), query.PageNumber, "页码必须大于零。");
            if (query.PageSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(query), query.PageSize, "每页数量必须大于零。");
        }

        private bool IsUnfilteredLocalHistory(DateTime from, DateTime toExclusive, string? searchText, bool? result) =>
            _readOnlyDatabase == null && from == DateTime.MinValue && toExclusive == DateTime.MaxValue
            && string.IsNullOrWhiteSpace(searchText) && !result.HasValue;

        public ResultStatisticsCombinedDashboard QueryCombinedDashboard(
            ResultStatisticsQuery query,
            ResultStatisticsPeriodMode mode,
            DateTime now)
        {
            ArgumentNullException.ThrowIfNull(query);
            ResultStatisticsCalculator.ValidateRange(query.From, query.ToExclusive);

            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            bool restrictHistory = ShouldRestrictDashboardHistory(db, query, hasAdditionalFilter: false);
            bool fullHistory = query.From == DateTime.MinValue && query.ToExclusive == DateTime.MaxValue;
            var candidates = ReadCombinedRecords(db, CombinedCandidateRecordsSql, restrictHistory, includeRecordDetails: false, fullHistory,
                new SugarParameter("@From", query.From), new SugarParameter("@ToExclusive", query.ToExclusive));
            List<ResultStatisticsCombinedRecordRow> pairs = MatchCombinedRecords(candidates, query);
            List<ResultStatisticsSample> samples = pairs.Select(item => new ResultStatisticsSample
            {
                Id = item.Id,
                SN = item.SN,
                Result = item.Result,
                StartTime = item.StartTime,
                EndTime = item.EndTime,
                FlowRunTimeMilliseconds = item.Left.FlowCount > 0 && item.Right.FlowCount > 0 ? item.FlowRunTimeMilliseconds : null,
            }).ToList();
            ResultStatistics summary = ResultStatisticsCalculator.Calculate(samples, query.From, query.ToExclusive, now);
            IReadOnlyList<ResultStatisticsTrendPoint> trend = mode == ResultStatisticsPeriodMode.All
                ? ResultStatisticsTrendBuilder.BuildMonthly(summary)
                : ResultStatisticsTrendBuilder.BuildDetails(samples, mode);
            return new ResultStatisticsCombinedDashboard
            {
                Summary = summary,
                Trend = trend,
                AverageTransitionMilliseconds = pairs.Count > 0 ? pairs.Average(item => item.TransitionMilliseconds) : 0,
            };
        }

        public ResultStatisticsCombinedPage QueryCombinedRecords(ResultStatisticsQuery query)
        {
            ArgumentNullException.ThrowIfNull(query);
            ResultStatisticsCalculator.ValidateRange(query.From, query.ToExclusive);
            if (query.PageNumber <= 0)
                throw new ArgumentOutOfRangeException(nameof(query), query.PageNumber, "页码必须大于零。");
            if (query.PageSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(query), query.PageSize, "每页数量必须大于零。");

            int skip = checked((query.PageNumber - 1) * query.PageSize);
            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            db.Ado.Open();
            // Match sides from summary metadata and load details only for the requested page, using one snapshot.
            db.Ado.Transaction = ((SqliteConnection)db.Ado.Connection).BeginTransaction(deferred: true);
            try
            {
                string selectionSql = $$"""
                    WITH {{CombinedCandidateRecordsSql}}
                    SELECT O."Id", O."SN", O."TotalResult" AS "Result", O."UpdateTime" AS "EndTime",
                           COALESCE((SELECT P."Id" FROM "ObjectiveTestResultRecord" AS P
                                     WHERE P."Id" < O."Id" ORDER BY P."Id" DESC LIMIT 1), 0) AS "PreviousObjectiveId"
                    FROM "ObjectiveTestResultRecord" AS O
                    WHERE O."Id" IN (SELECT "Id" FROM CandidateRecords)
                    ORDER BY O."Id"
                    """;
                var candidates = db.Ado.SqlQuery<ResultStatisticsRecordRow>(ReadSql(selectionSql),
                    new SugarParameter("@From", query.From), new SugarParameter("@ToExclusive", query.ToExclusive));
                List<ResultStatisticsCombinedRecordRow> pairs = MatchCombinedRecords(candidates, query);
                var page = SliceCombinedPage(pairs, skip, query.PageSize);
                if (page.Count > 0)
                {
                    const string pageCandidatesSql = """
                        CandidateRecords AS
                        (
                            SELECT "Id", "SN" FROM "ObjectiveTestResultRecord"
                            WHERE "Id" IN (SELECT value FROM json_each(@PageIds))
                        )
                        """;
                    string pageIds = JsonSerializer.Serialize(page.SelectMany(item => new[] { item.Left.Id, item.Right.Id }));
                    var details = ReadCombinedRecords(db, pageCandidatesSql, restrictHistory: true, includeRecordDetails: true, fullHistory: false,
                        new SugarParameter("@PageIds", pageIds)).ToDictionary(item => item.Id);
                    for (int i = 0; i < page.Count; i++)
                    {
                        var pair = page[i];
                        page[i] = new ResultStatisticsCombinedRecordRow
                        {
                            SN = pair.SN,
                            Left = details[pair.Left.Id],
                            Right = details[pair.Right.Id],
                        };
                    }
                }
                db.Ado.CommitTran();
                return new ResultStatisticsCombinedPage { TotalCount = pairs.Count, Rows = page };
            }
            catch
            {
                db.Ado.RollbackTran();
                throw;
            }
        }

        private static List<ResultStatisticsCombinedRecordRow> SliceCombinedPage(List<ResultStatisticsCombinedRecordRow> pairs, int skip, int pageSize)
        {
            int end = Math.Max(0, pairs.Count - skip);
            int start = Math.Max(0, end - pageSize);
            var page = pairs.GetRange(start, end - start);
            page.Reverse();
            return page;
        }

        public IReadOnlyList<ProjectARVRReuslt> QueryFlowDetails(ResultStatisticsCombinedRecordRow record)
        {
            ArgumentNullException.ThrowIfNull(record);
            return QueryFlowDetails(record.Left).Concat(QueryFlowDetails(record.Right)).ToList();
        }

        public IReadOnlyList<ProjectARVRReuslt> QueryFlowDetails(ResultStatisticsRecordRow record)
        {
            ArgumentNullException.ThrowIfNull(record);
            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            SessionSchema schema = ReadSessionSchema(db);
            var owners = ReadObjectiveSessionOwners(db, schema, [record.Id]);
            if (!TryResolveObjectiveSession(record, owners, out string? sessionKey))
                return [];

            return QueryFlowDetails(db, record, schema, sessionKey);
        }

        private Dictionary<int, ObjectiveSessionOwner> ReadObjectiveSessionOwners(SqlSugarClient db, SessionSchema schema, IEnumerable<int> recordIds)
        {
            var owners = new Dictionary<int, ObjectiveSessionOwner>();
            if (!schema.HasObjectiveKey)
                return owners;

            string sql = $"""
                SELECT "Id", "SN", "{ResultFlowBoundaries.SessionKeyColumn}"
                FROM "ObjectiveTestResultRecord"
                WHERE "Id" IN (SELECT value FROM json_each(@RecordIds));
                """;
            foreach (int[] ids in recordIds.Where(id => id > 0).Distinct().Chunk(500))
            {
                var parameter = new SugarParameter("@RecordIds", JsonSerializer.Serialize(ids));
                foreach (ObjectiveSessionOwner owner in db.Ado.SqlQuery<ObjectiveSessionOwner>(sql, parameter))
                    owners.Add(owner.Id, owner);
            }
            return owners;
        }

        private static bool TryResolveObjectiveSession(ResultStatisticsRecordRow record,
            IReadOnlyDictionary<int, ObjectiveSessionOwner> owners, out string? sessionKey)
        {
            sessionKey = null;
            // Legacy requests can specify a range without a stored summary. A keyed request must still match its saved owner.
            if (!owners.TryGetValue(record.Id, out var owner))
                return string.IsNullOrEmpty(record.ObjectiveSessionKey);
            if (!string.Equals(owner.SN, record.SN, StringComparison.Ordinal)
                || (!string.IsNullOrEmpty(record.ObjectiveSessionKey)
                    && !string.Equals(owner.ObjectiveSessionKey, record.ObjectiveSessionKey, StringComparison.Ordinal)))
                return false;

            sessionKey = string.IsNullOrEmpty(owner.ObjectiveSessionKey) ? null : owner.ObjectiveSessionKey;
            return true;
        }

        private List<ProjectARVRReuslt> QueryFlowDetails(SqlSugarClient db, ResultStatisticsRecordRow record, SessionSchema schema, string? sessionKey)
        {
            string sn = record.SN;
            if (sessionKey != null)
            {
                if (!schema.HasFlowKey)
                    return [];

                return Query<ProjectARVRReuslt>(db)
                    .Where($"\"{ResultFlowBoundaries.SessionKeyColumn}\" = @SessionKey COLLATE BINARY AND \"SN\" = @SerialNumber COLLATE BINARY",
                        new { SessionKey = sessionKey, SerialNumber = sn })
                    .OrderBy(item => item.Id, OrderByType.Asc)
                    .ToList();
            }
            if (string.IsNullOrWhiteSpace(sn))
                return [];

            ISugarQueryable<ProjectARVRReuslt> query = Query<ProjectARVRReuslt>(db).Where(item => item.SN == sn);
            if (schema.HasFlowKey)
                query = query.Where(item => item.ObjectiveSessionKey == null || item.ObjectiveSessionKey == string.Empty);
            if (record.ResultId > record.PreviousResultId)
            {
                int previousResultId = Math.Max(0, record.PreviousResultId);
                int resultId = record.ResultId;
                return query.Where(item => item.Id > previousResultId && item.Id <= resultId)
                    .OrderBy(item => item.Id, OrderByType.Asc)
                    .ToList();
            }

            DateTime startTime = record.StartTime;
            DateTime endTime = record.EndTime >= startTime ? record.EndTime : startTime;
            query = query.Where(item => item.CreateTime >= startTime && item.CreateTime <= endTime);
            if (record.ResultId > 0)
            {
                int resultId = record.ResultId;
                query = query.Where(item => item.Id <= resultId);
            }

            return query.OrderBy(item => item.Id, OrderByType.Asc).ToList();
        }

        // Completion times can be out of ID order. Check the actual predecessor of each possible right side.
        private const string CombinedCandidateRecordsSql = """
            InRangeRecords AS
            (
                SELECT "Id", "SN"
                FROM "ObjectiveTestResultRecord"
                WHERE "UpdateTime" >= @From AND "UpdateTime" < @ToExclusive
                  AND ("IsFinalized" = 1 OR "IsFinalized" IS NULL)
            ),
            CandidateRecords AS
            (
                SELECT "Id", "SN" FROM InRangeRecords
                UNION ALL
                SELECT L."Id", L."SN"
                FROM InRangeRecords AS R
                CROSS JOIN
                (
                    SELECT "Id", "SN", "IsFinalized", "UpdateTime"
                    FROM "ObjectiveTestResultRecord"
                ) AS L
                WHERE instr(upper(R."SN"), '_R_') > 0
                  AND L."Id" = (SELECT P."Id"
                                FROM "ObjectiveTestResultRecord" AS P
                                WHERE P."Id" < R."Id"
                                ORDER BY P."Id" DESC LIMIT 1)
                  AND (L."IsFinalized" = 1 OR L."IsFinalized" IS NULL)
                  AND (L."UpdateTime" < @From OR L."UpdateTime" >= @ToExclusive OR L."UpdateTime" IS NULL)
            )
            """;

        private List<ResultStatisticsRecordRow> ReadCombinedRecords(SqlSugarClient db, string candidateRecordsSql,
            bool restrictHistory, bool includeRecordDetails, bool fullHistory, params SugarParameter[] parameters)
        {
            SessionSchema schema = ReadSessionSchema(db);
            // Keep a superset of possible sides. The matcher still validates the full suffix and global adjacency.
            const string candidateHistoryFilter = """
                WHERE TRIM("SN") IN (SELECT TRIM("SN") FROM CandidateRecords
                                    WHERE instr(upper("SN"), '_L_') > 0 OR instr(upper("SN"), '_R_') > 0)
                """;
            var (flowSource, flowCte) = GetStatisticsFlowSource(db, schema, """SELECT DISTINCT "SN" FROM CandidateRecords""");
            // The dashboard only tests whether each side has at least one flow record.
            string flowCount = includeRecordDetails
                ? FlowAggregateSql(flowSource, "R", schema, "COUNT(*)")
                : FlowAggregateSql(flowSource, "R", schema, "1", exists: true);
            string flowColumns = $$"""
                    COALESCE({{flowCount}}, 0) AS "FlowCount",
                    COALESCE({{FlowAggregateSql(flowSource, "R", schema, "SUM(F.\"RunTime\")")}}, 0) AS "FlowRunTimeMilliseconds"
                    """;
            // Unfinished batches delimit flow ownership, while only completed batches advance the execution index.
            string executionIndex = includeRecordDetails ? """
                , COUNT(CASE WHEN "IsFinalized" = 1 OR "IsFinalized" IS NULL THEN 1 END)
                    OVER SerialNumberHistory AS "ExecutionIndex"
                """ : string.Empty;
            string historyDetails = includeRecordDetails ? "\"LastModel\", \"BatchId\", \"Msg\"," : string.Empty;
            string rankedDetails = includeRecordDetails ? "\"LastModel\", \"BatchId\", \"Msg\", \"ExecutionIndex\"," : string.Empty;
            string rowDetails = includeRecordDetails ? """R."LastModel", R."BatchId", R."Msg", R."ExecutionIndex",""" : string.Empty;
            // The prepared local index can seek just the preceding execution for each dashboard candidate.
            // Materialize the boundaries once because both the flow count and runtime use them.
            bool seekHistory = restrictHistory && !includeRecordDetails && _readOnlyDatabase == null;
            bool scanLocalDashboardHistory = fullHistory && _readOnlyDatabase == null;
            string historyFilter = restrictHistory ? candidateHistoryFilter : string.Empty;
            if (scanLocalDashboardHistory)
            {
                // Rows without a side marker cannot supply a pair or share a trimmed SN with a side.
                // The global predecessor lookup still sees every row.
                historyFilter = """WHERE instr(upper("SN"), '_L_') > 0 OR instr(upper("SN"), '_R_') > 0""";
            }
            string sessionKey = schema.HasObjectiveKey ? $", \"{ResultFlowBoundaries.SessionKeyColumn}\"" : string.Empty;
            string visibleBounds = schema.HasObjectiveKey ? string.Empty : $", {ResultFlowBoundaries.PreviousVisibleBoundsSql("SerialNumberHistory")}";
            string flowBoundaries = seekHistory ? $$"""
                    SELECT O."Id", O."SN", O."ResultId", O."CreateTime", O."UpdateTime", O."TotalResult", O."IsFinalized"{{sessionKey}},
                           {{PreviousStatisticsResultIdSql("O", schema, useVisibleWindow: false)}} AS "PreviousResultId"
                    FROM "ObjectiveTestResultRecord" AS O
                    WHERE O."Id" IN (SELECT "Id" FROM CandidateRecords)
                """ : $$"""
                    SELECT W.*, {{PreviousStatisticsResultIdSql("W", schema, useVisibleWindow: true)}} AS "PreviousResultId"
                    FROM (
                        SELECT "Id", "SN", "ResultId", "CreateTime", "UpdateTime", "TotalResult",
                               {{historyDetails}} "IsFinalized"{{sessionKey}}{{visibleBounds}}{{executionIndex}}
                        FROM "ObjectiveTestResultRecord"
                        {{historyFilter}}
                        WINDOW SerialNumberHistory AS (PARTITION BY TRIM("SN") ORDER BY "Id" ROWS UNBOUNDED PRECEDING)
                    ) AS W
                """;
            string candidateFilter = seekHistory ? string.Empty : """WHERE R."Id" IN (SELECT "Id" FROM CandidateRecords)""";
            if (scanLocalDashboardHistory)
            {
                // With every completion time in range, all finalized rows are already candidates.
                // Check within this read so the shortcut and its fallback share one snapshot.
                candidateFilter = $$"""
                    WHERE ({{AllCompletionTimesInRangeSql}}) OR R."Id" IN (SELECT "Id" FROM CandidateRecords)
                    """;
            }
            string sql = $$"""
                WITH {{candidateRecordsSql}}, {{flowCte}}
                RecordFlowBoundaries AS {{(seekHistory ? "MATERIALIZED" : string.Empty)}}
                (
                    {{flowBoundaries}}
                ),
                RankedRecords AS
                (
                    SELECT "Id",
                           "SN",
                           "CreateTime" AS "StartTime",
                           "UpdateTime" AS "EndTime",
                           "TotalResult" AS "Result",
                           {{rankedDetails}}
                           "ResultId",
                           "PreviousResultId"{{sessionKey}},
                           COALESCE((SELECT P."Id"
                                     FROM "ObjectiveTestResultRecord" AS P
                                     WHERE P."Id" < B."Id"
                                     ORDER BY P."Id" DESC
                                     LIMIT 1), 0) AS "PreviousObjectiveId"
                    FROM RecordFlowBoundaries AS B
                    WHERE "IsFinalized" = 1 OR "IsFinalized" IS NULL
                )
                SELECT R."Id", R."SN", R."StartTime", R."EndTime", R."Result",
                       {{rowDetails}} R."ResultId", R."PreviousResultId", R."PreviousObjectiveId"{{sessionKey}},
                       {{flowColumns}}
                FROM RankedRecords AS R
                {{candidateFilter}}
                ORDER BY R."Id";
                """;
            return db.Ado.SqlQuery<ResultStatisticsRecordRow>(ReadSql(sql), parameters);
        }

        private static List<ResultStatisticsCombinedRecordRow> MatchCombinedRecords(
            List<ResultStatisticsRecordRow> candidates, ResultStatisticsQuery query)
        {
            List<ResultStatisticsCombinedRecordRow> pairs = ResultStatisticsLrPairMatcher.MatchInIdOrder(candidates);
            string? sn = string.IsNullOrWhiteSpace(query.SN) ? null : query.SN.Trim();
            pairs.RemoveAll(item => item.EndTime < query.From || item.EndTime >= query.ToExclusive
                || (query.Result.HasValue && item.Result != query.Result.Value)
                || (sn != null && !item.SN.Contains(sn, StringComparison.OrdinalIgnoreCase)
                    && !item.Left.SN.Contains(sn, StringComparison.OrdinalIgnoreCase)
                    && !item.Right.SN.Contains(sn, StringComparison.OrdinalIgnoreCase)));
            return pairs;
        }

        private (string Source, string Cte) GetStatisticsFlowSource(SqlSugarClient db, SessionSchema schema, string serialNumbersSql)
        {
            const string table = "\"ARVRReuslt\"";
            if (_readOnlyDatabase == null || HasReadOnlyFlowSerialIndex(db))
                return (table, string.Empty);

            // A legacy archive can lack the SN index. Scan the flow table once and keep
            // only the relevant bare serial numbers before applying each batch's ID bounds.
            string sessionKey = schema.HasFlowKey ? $", \"{ResultFlowBoundaries.SessionKeyColumn}\"" : string.Empty;
            return ("SelectedFlowRows", $$"""
                SelectedFlowRows AS MATERIALIZED
                (
                    SELECT "Id", "SN", "CreateTime", "RunTime"{{sessionKey}}
                    FROM {{table}}
                    WHERE "SN" IN ({{serialNumbersSql}})
                ),
                """);
        }

        private bool HasReadOnlyFlowSerialIndex(SqlSugarClient db)
        {
            int state = Volatile.Read(ref _readOnlyFlowIndexState);
            if (state == 0)
            {
                const string sql = """
                    SELECT EXISTS
                    (
                        SELECT 1
                        FROM temp.pragma_index_list('ARVRReuslt', 'main') AS i
                        CROSS JOIN temp.pragma_index_xinfo(i."name", 'main') AS k
                        WHERE i."partial" = 0 AND k."seqno" = 0 AND k."name" = 'SN' COLLATE NOCASE
                    );
                    """;
                state = db.Ado.GetInt(sql) != 0 ? 1 : -1;
                Volatile.Write(ref _readOnlyFlowIndexState, state);
            }
            return state > 0;
        }

        private bool ShouldRestrictDashboardHistory(SqlSugarClient db, ResultStatisticsQuery query, bool hasAdditionalFilter)
        {
            if (query.ToExclusive - query.From <= TimeSpan.FromDays(1))
                return hasAdditionalFilter || HasRecordsOutsideRange(db, query);

            if (_readOnlyDatabase != null || query.From == DateTime.MinValue && query.ToExclusive == DateTime.MaxValue)
                return false;

            // Probe the completion-time index up to a third of the history. Sparse weeks or months
            // can seek their preceding executions instead of ranking every stored serial number.
            const string sql = """
                SELECT NOT EXISTS (
                    SELECT 1 FROM "ObjectiveTestResultRecord"
                    WHERE "UpdateTime" >= @From AND "UpdateTime" < @ToExclusive
                    LIMIT 1 OFFSET (SELECT COUNT(*) / 3 FROM "ObjectiveTestResultRecord")
                );
                """;
            return db.Ado.GetInt(sql, new SugarParameter("@From", query.From),
                new SugarParameter("@ToExclusive", query.ToExclusive)) != 0;
        }

        private bool HasRecordsOutsideRange(SqlSugarClient db, ResultStatisticsQuery query)
        {
            const string sql = """
                SELECT EXISTS (SELECT 1 FROM "ObjectiveTestResultRecord" WHERE "UpdateTime" < @From)
                    OR EXISTS (SELECT 1 FROM "ObjectiveTestResultRecord" WHERE "UpdateTime" >= @ToExclusive);
                """;
            return db.Ado.GetInt(ReadSql(sql), new SugarParameter("@From", query.From),
                new SugarParameter("@ToExclusive", query.ToExclusive)) != 0;
        }

        public IReadOnlyList<ProjectARVRReuslt> QueryFlowDetailsForExport(ResultStatisticsRecordRow record)
        {
            List<ProjectARVRReuslt> results = QueryFlowDetails(record).ToList();
            if (results.Count == 0)
                return results;

            using SqlSugarClient db = CreateClient();
            ResultJsonPayloadStorage.LoadViewResultJsons(db, results, _readOnlyDatabase);
            return results;
        }

        internal IReadOnlyDictionary<int, IReadOnlyList<ProjectARVRReuslt>> QueryFlowDetailsForBatchExport(
            IReadOnlyList<ResultStatisticsRecordRow> records)
        {
            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            var results = QueryFlowDetailsForBatchExport(db, records);
            ResultJsonPayloadStorage.LoadViewResultJsons(db, results.Values.SelectMany(group => group), _readOnlyDatabase);
            return results;
        }

        // Both ownership queries use five parameters per request. Stay below SQLite's legacy 999-variable limit.
        private const int FlowOwnershipRequestChunkSize = 190;

        private IReadOnlyDictionary<int, IReadOnlyList<ProjectARVRReuslt>> QueryFlowDetailsForBatchExport(
            SqlSugarClient db, IReadOnlyList<ResultStatisticsRecordRow> records)
        {
            var idsByRecord = records.ToDictionary(record => record.Id, _ => new List<int>());
            if (idsByRecord.Count == 0)
                return new Dictionary<int, IReadOnlyList<ProjectARVRReuslt>>();

            SessionSchema schema = ReadSessionSchema(db);
            var owners = ReadObjectiveSessionOwners(db, schema, idsByRecord.Keys);
            var resultsById = new Dictionary<int, ProjectARVRReuslt>();
            var requested = new List<(ResultStatisticsRecordRow Record, string? SessionKey)>();
            var timeRequests = new List<ResultStatisticsRecordRow>();
            foreach (ResultStatisticsRecordRow record in records)
            {
                if (!TryResolveObjectiveSession(record, owners, out string? sessionKey))
                    continue;
                if (sessionKey != null)
                {
                    if (schema.HasFlowKey)
                        requested.Add((record, sessionKey));
                    continue;
                }
                if (string.IsNullOrWhiteSpace(record.SN))
                    continue;
                if (record.ResultId > record.PreviousResultId)
                {
                    requested.Add((record, null));
                    continue;
                }
                timeRequests.Add(record);
            }

            const string sessionKeyColumn = ResultFlowBoundaries.SessionKeyColumn;
            string legacyFilter = schema.HasFlowKey ? $" AND {ResultFlowBoundaries.LegacyRowSql("F")}" : string.Empty;
            string keyedQuery = schema.HasFlowKey ? $"""
                UNION ALL
                SELECT R.RecordId, F.Id FROM Requested AS R CROSS JOIN "ARVRReuslt" AS F
                WHERE R."{sessionKeyColumn}" IS NOT NULL AND {ExactFlowOwnerSql("F", "R")}
                """ : string.Empty;
            foreach (var chunk in requested.Chunk(FlowOwnershipRequestChunkSize))
            {
                var parameters = new List<SugarParameter>(chunk.Length * 5);
                string[] ranges = new string[chunk.Length];
                for (int index = 0; index < chunk.Length; index++)
                {
                    var (row, sessionKey) = chunk[index];
                    ranges[index] = $"(@record{index}, @sn{index}, @first{index}, @last{index}, @key{index})";
                    parameters.Add(new($"@record{index}", row.Id));
                    parameters.Add(new($"@sn{index}", row.SN));
                    parameters.Add(new($"@first{index}", Math.Max(0, row.PreviousResultId)));
                    parameters.Add(new($"@last{index}", row.ResultId));
                    parameters.Add(new($"@key{index}", (object?)sessionKey ?? DBNull.Value));
                }
                using var reader = db.Ado.GetDataReader($$"""
                    WITH Requested(RecordId, SN, FirstId, LastId, "{{sessionKeyColumn}}") AS (VALUES {{string.Join(", ", ranges)}})
                    SELECT R.RecordId, F.Id
                    FROM Requested AS R CROSS JOIN "ARVRReuslt" AS F
                    WHERE R."{{sessionKeyColumn}}" IS NULL AND F.SN = R.SN AND F.Id > R.FirstId AND F.Id <= R.LastId{{legacyFilter}}
                    {{keyedQuery}}
                    ORDER BY 1, 2;
                    """, parameters.ToArray());
                while (reader.Read())
                    idsByRecord[reader.GetInt32(0)].Add(reader.GetInt32(1));
            }

            ReadTimeBoundBatchFlowIds(db, timeRequests, legacyFilter, idsByRecord);

            foreach (int[] ids in idsByRecord.Values.SelectMany(ids => ids).Distinct().Chunk(500))
            {
                foreach (ProjectARVRReuslt result in Query<ProjectARVRReuslt>(db).Where(item => ids.Contains(item.Id)).ToList())
                    resultsById.Add(result.Id, result);
            }
            return idsByRecord.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<ProjectARVRReuslt>)pair.Value
                .Where(resultsById.ContainsKey).Select(id => resultsById[id]).ToArray());
        }

        private static void ReadTimeBoundBatchFlowIds(SqlSugarClient db, List<ResultStatisticsRecordRow> requests,
            string legacyFilter, Dictionary<int, List<int>> idsByRecord)
        {
            // Use the same inclusive DateTime parameters and positive endpoint cap as QueryFlowDetails.
            foreach (ResultStatisticsRecordRow[] chunk in requests.Chunk(FlowOwnershipRequestChunkSize))
            {
                var parameters = new List<SugarParameter>(chunk.Length * 5);
                var windows = new string[chunk.Length];
                for (int index = 0; index < chunk.Length; index++)
                {
                    ResultStatisticsRecordRow row = chunk[index];
                    windows[index] = $"(@record{index}, @sn{index}, @start{index}, @end{index}, @last{index})";
                    parameters.Add(new($"@record{index}", row.Id));
                    parameters.Add(new($"@sn{index}", row.SN));
                    parameters.Add(new($"@start{index}", row.StartTime));
                    parameters.Add(new($"@end{index}", row.EndTime >= row.StartTime ? row.EndTime : row.StartTime));
                    parameters.Add(new($"@last{index}", row.ResultId));
                }
                using var reader = db.Ado.GetDataReader($$"""
                    WITH Requested(RecordId, SN, StartTime, EndTime, LastId) AS (VALUES {{string.Join(", ", windows)}})
                    SELECT R.RecordId, F.Id
                    FROM Requested AS R CROSS JOIN "ARVRReuslt" AS F
                    WHERE F.SN = R.SN AND F.CreateTime >= R.StartTime AND F.CreateTime <= R.EndTime
                        AND (R.LastId <= 0 OR F.Id <= R.LastId){{legacyFilter}}
                    ORDER BY 1, 2;
                    """, parameters.ToArray());
                while (reader.Read())
                    idsByRecord[reader.GetInt32(0)].Add(reader.GetInt32(1));
            }
        }

        internal int ExportBatchCsv(IReadOnlyList<ResultStatisticsRecordRow> selectedRows, string filePath)
        {
            ArgumentNullException.ThrowIfNull(selectedRows);
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
            int[] ids = selectedRows.Select(row => row.Id).Where(id => id > 0).Distinct().ToArray();
            if (ids.Length == 0)
            {
                ObjectiveTestResultBatchCsvExporter.ExportToCsv([], filePath);
                return 0;
            }

            int exportedCount = 0;
            AtomicResultFile.Write(filePath, stagingPath =>
            {
                InitializeSchema();
                using SqlSugarClient db = CreateClient();
                // Use one snapshot for all reads, and close it before the staging file is published.
                db.Ado.Open();
                var connection = (SqliteConnection)db.Ado.Connection;
                var transaction = connection.BeginTransaction(deferred: true);
                db.Ado.Transaction = transaction;
                try
                {
                    var recordsById = new Dictionary<int, ObjectiveTestResultRecord>(ids.Length);
                    foreach (int[] chunk in ids.Chunk(500))
                    {
                        foreach (ObjectiveTestResultRecord record in Query<ObjectiveTestResultRecord>(db)
                            .Where(item => chunk.Contains(item.Id))
                            .Select(item => new ObjectiveTestResultRecord
                            {
                                Id = item.Id,
                                SN = item.SN,
                                CreateTime = item.CreateTime,
                                UpdateTime = item.UpdateTime,
                            }).ToList())
                            recordsById.Add(record.Id, record);
                    }
                    ResultStatisticsRecordRow[] rows = selectedRows.Where(row => recordsById.ContainsKey(row.Id)).ToArray();
                    ObjectiveTestResultRecord[] records = rows.Select(row => recordsById[row.Id]).ToArray();
                    const int maxFlowBatchRows = 64;
                    const int flowQueryBatchSize = 500;
                    IReadOnlyDictionary<int, IReadOnlyList<ProjectARVRReuslt>>? flowResults = null;
                    ProjectARVRResultCsvExporter.FlowCsvReader? flowReader = null;
                    ResultJsonPayloadStorage.BatchViewPayloads? flowPayloads = null;
                    int firstFlowIndex = 0, nextFlowIndex = 0;
                    ObjectiveTestResultBatchCsvExporter.FlowRow GetFlowRow(int index)
                    {
                        if (index < firstFlowIndex || index >= nextFlowIndex)
                        {
                            // Keep the previous row bound and avoid two SQL reads when the listed flow counts fit one.
                            // Flow counts are estimates. The ID-based queries still enforce their own limits.
                            int limit = index + Math.Min(maxFlowBatchRows, rows.Length - index);
                            int end = index + 1;
                            int expectedFlows = Math.Max(0, rows[index].FlowCount);
                            while (end < limit)
                            {
                                int nextCount = Math.Max(0, rows[end].FlowCount);
                                if (nextCount > flowQueryBatchSize - expectedFlows)
                                    break;
                                expectedFlows += nextCount;
                                end++;
                            }

                            // Release prior payloads before loading the next group.
                            flowResults = null;
                            flowReader = null;
                            flowPayloads = null;
                            var chunk = new ArraySegment<ResultStatisticsRecordRow>(rows, index, end - index);
                            flowResults = QueryFlowDetailsForBatchExport(db, chunk);
                            var flows = flowResults.Values.SelectMany(group => group);
                            flowReader = ProjectARVRResultCsvExporter.CreateReaderForTransientPayloads(flows);
                            if (flowReader != null)
                                flowPayloads = ResultJsonPayloadStorage.ReadBatchViewPayloads(db, flows, _readOnlyDatabase);
                            else
                                ResultJsonPayloadStorage.LoadViewResultJsons(db, flows, _readOnlyDatabase);
                            firstFlowIndex = index;
                            nextFlowIndex = end;
                        }
                        return new ObjectiveTestResultBatchCsvExporter.FlowRow(flowResults!.GetValueOrDefault(rows[index].Id), flowReader, flowPayloads);
                    }

                    using var fallbackSummary = connection.CreateCommand();
                    fallbackSummary.Transaction = transaction;
                    fallbackSummary.CommandTimeout = db.Ado.CommandTimeOut;
                    string? GetFallbackSummary(ObjectiveTestResultRecord record) =>
                        ResultJsonPayloadStorage.ReadObjectiveSummary(fallbackSummary, record.Id, _readOnlyDatabase);
                    ObjectiveTestResultBatchCsvExporter.WriteCsv(records, GetFlowRow, stagingPath, GetFallbackSummary);
                    db.Ado.CommitTran();
                    exportedCount = records.Length;
                }
                catch
                {
                    db.Ado.RollbackTran();
                    throw;
                }
            });
            return exportedCount;
        }

        public IReadOnlyList<FlowExecutionRecordRow> QueryFlowExecutions(FlowExecutionQuery query)
        {
            ValidateFlowExecutionQuery(query);
            InitializeSchema();

            using SqlSugarClient db = CreateClient();
            return ReadFlowExecutionRows(db, query, query.PageNumber);
        }

        private IReadOnlyList<FlowExecutionRecordRow> ReadFlowExecutionRows(SqlSugarClient db, FlowExecutionQuery query, int pageNumber)
        {
            if (IsUnfilteredLocalHistory(query.From, query.ToExclusive, query.Model, query.Result))
            {
                // Descending ID order allows SQLite to stop after reading the requested page.
                const string sql = """
                    SELECT "Id", "SN", "Model", "CreateTime", "RunTime" AS "RunTimeMilliseconds", "Result"
                    FROM "ARVRReuslt" NOT INDEXED
                    WHERE "CreateTime" >= @From AND "CreateTime" < @ToExclusive
                    ORDER BY "Id" DESC
                    LIMIT @PageSize OFFSET @Skip;
                    """;
                return db.Ado.SqlQuery<FlowExecutionRecordRow>(sql,
                    new SugarParameter("@From", query.From), new SugarParameter("@ToExclusive", query.ToExclusive),
                    new SugarParameter("@PageSize", query.PageSize), new SugarParameter("@Skip", (pageNumber - 1L) * query.PageSize));
            }

            return SelectFlowExecutionRows(ApplyFlowFilters(Query<ProjectARVRReuslt>(db), query))
                .ToPageList(pageNumber, query.PageSize);
        }

        internal (int PageNumber, int TotalCount, IReadOnlyList<FlowExecutionRecordRow> Rows) QueryFlowPage(FlowExecutionQuery query)
        {
            ValidateFlowExecutionQuery(query);
            InitializeSchema();

            using SqlSugarClient db = CreateClient();
            db.Ado.Open();
            // Keep count, page selection and hydration on one committed snapshot during cleanup or recording.
            db.Ado.Transaction = ((SqliteConnection)db.Ado.Connection).BeginTransaction(deferred: true);
            try
            {
                (int PageNumber, int TotalCount, IReadOnlyList<FlowExecutionRecordRow> Rows) page;
                if (string.IsNullOrWhiteSpace(query.Model))
                {
                    int count = ReadFlowExecutionCount(db, query);
                    int lastPage = count > 0 ? (count - 1) / query.PageSize + 1 : 1;
                    int pageNumber = Math.Min(query.PageNumber, lastPage);
                    page = (pageNumber, count, count == 0 ? [] : ReadFlowExecutionRows(db, query, pageNumber));
                }
                else
                {
                    page = ReadFlowSearchPage(db, query);
                }
                db.Ado.CommitTran();
                return page;
            }
            catch
            {
                db.Ado.RollbackTran();
                throw;
            }
        }

        private (int PageNumber, int TotalCount, IReadOnlyList<FlowExecutionRecordRow> Rows) ReadFlowSearchPage(
            SqlSugarClient db, FlowExecutionQuery query)
        {
            var matches = ApplyFlowFilters(Query<ProjectARVRReuslt>(db), query).Select(item => item.Id).ToSql();
            // A substring search must read the flow names. Count and page the matching IDs from the same scan.
            string sql = $$"""
                WITH MatchingIds AS MATERIALIZED ({{matches.Key}}),
                EffectivePage AS
                (
                    SELECT "TotalCount",
                           MIN(@RequestedPage, CASE WHEN "TotalCount" > 0 THEN 1 + ("TotalCount" - 1) / @SearchPageSize ELSE 1 END) AS "PageNumber"
                    FROM (SELECT COUNT(*) AS "TotalCount" FROM MatchingIds)
                )
                SELECT "TotalCount", "PageNumber",
                       (SELECT json_group_array("Id") FROM (
                            SELECT "Id" FROM MatchingIds ORDER BY "Id" DESC LIMIT @SearchPageSize
                            OFFSET (SELECT ("PageNumber" - 1) * @SearchPageSize FROM EffectivePage)
                       )) AS "PageIds"
                FROM EffectivePage;
                """;
            SugarParameter[] parameters =
            [
                .. matches.Value,
                new SugarParameter("@SearchPageSize", query.PageSize),
                new SugarParameter("@RequestedPage", query.PageNumber),
            ];

            FlowSearchSelection selection = db.Ado.SqlQuery<FlowSearchSelection>(sql, parameters).Single();
            IReadOnlyList<FlowExecutionRecordRow> rows = selection.PageIds == "[]" ? []
                : SelectFlowExecutionRows(Query<ProjectARVRReuslt>(db)
                    .Where("\"Id\" IN (SELECT value FROM json_each(@SearchPageIds))", new { SearchPageIds = selection.PageIds }))
                    .ToList();
            return (selection.PageNumber, selection.TotalCount, rows);
        }

        private static ISugarQueryable<FlowExecutionRecordRow> SelectFlowExecutionRows(ISugarQueryable<ProjectARVRReuslt> query) =>
            query.OrderBy(item => item.Id, OrderByType.Desc)
                .Select(item => new FlowExecutionRecordRow
                {
                    Id = item.Id,
                    SN = item.SN,
                    Model = item.Model,
                    CreateTime = item.CreateTime,
                    RunTimeMilliseconds = item.RunTime,
                    Result = item.Result,
                });

        public int QueryFlowExecutionCount(FlowExecutionQuery query)
        {
            ValidateFlowExecutionQuery(query);
            InitializeSchema();

            using SqlSugarClient db = CreateClient();
            return ReadFlowExecutionCount(db, query);
        }

        private int ReadFlowExecutionCount(SqlSugarClient db, FlowExecutionQuery query)
        {
            if (IsUnfilteredLocalHistory(query.From, query.ToExclusive, query.Model, query.Result))
            {
                const string sql = """
                    SELECT CASE WHEN
                        NOT EXISTS (SELECT 1 FROM "ARVRReuslt" WHERE "CreateTime" < @From)
                        AND NOT EXISTS (SELECT 1 FROM "ARVRReuslt" WHERE "CreateTime" >= @ToExclusive)
                        AND NOT EXISTS (SELECT 1 FROM "ARVRReuslt" WHERE "CreateTime" IS NULL)
                        THEN (SELECT COUNT(*) FROM "ARVRReuslt")
                        ELSE (SELECT COUNT(*) FROM "ARVRReuslt" WHERE "CreateTime" >= @From AND "CreateTime" < @ToExclusive)
                    END;
                    """;
                return db.Ado.GetInt(sql, new SugarParameter("@From", query.From), new SugarParameter("@ToExclusive", query.ToExclusive));
            }

            return ApplyFlowFilters(Query<ProjectARVRReuslt>(db), query).Count();
        }

        public IReadOnlyList<string> QueryFlowNames()
        {
            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            const string sql = """
                SELECT DISTINCT TRIM("Model") AS "Model"
                FROM "ARVRReuslt"
                WHERE TRIM("Model") <> ''
                ORDER BY TRIM("Model");
                """;
            return db.Ado.SqlQuery<FlowExecutionNameRow>(sql)
                .Select(item => item.Model)
                .ToList();
        }

        internal IReadOnlyList<string> QuerySnSuggestions()
        {
            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            const string sql = """
                SELECT TRIM("SN") AS "SN"
                FROM "ObjectiveTestResultRecord"
                WHERE TRIM("SN") <> '' AND ("IsFinalized" = 1 OR "IsFinalized" IS NULL)
                GROUP BY TRIM("SN")
                ORDER BY MAX("UpdateTime") DESC;
                """;
            return db.Ado.SqlQuery<string>(ReadSql(sql));
        }

        public IReadOnlyList<ResultStatisticsSnSummary> QuerySnSummaries()
        {
            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            List<ResultStatisticsSnAggregate> aggregates = Query<ObjectiveTestResultRecord>(db)
                .Where(item => item.SN.Trim() != string.Empty && (item.IsFinalized == true || item.IsFinalized == null))
                .GroupBy(item => item.SN.Trim())
                .Select(item => new ResultStatisticsSnAggregate
                {
                    SN = item.SN.Trim(),
                    TotalCount = SqlFunc.AggregateCount(item.Id),
                    PassCount = SqlFunc.AggregateSum(item.TotalResult ? 1 : 0),
                    FirstTime = SqlFunc.AggregateMin(item.CreateTime),
                    LastTime = SqlFunc.AggregateMax(item.UpdateTime),
                })
                .OrderBy(item => item.LastTime, OrderByType.Desc)
                .ToList();

            return aggregates.Select(item => new ResultStatisticsSnSummary
            {
                SN = item.SN,
                TotalCount = item.TotalCount,
                PassCount = item.PassCount,
                FailCount = item.TotalCount - item.PassCount,
                PassRate = item.TotalCount > 0 ? item.PassCount / (double)item.TotalCount : 0,
                FirstTime = item.FirstTime,
                LastTime = item.LastTime,
            }).ToList();
        }

        public ObjectiveTestResultRecord? GetRecord(int id)
        {
            if (id <= 0)
                return null;

            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            if (_readOnlyDatabase is { } offline)
                return ReadOfflineRecord(db, offline, id);

            ObjectiveTestResultRecord? record = db.Queryable<ObjectiveTestResultRecord>().Where(item => item.Id == id).First();
            if (record != null)
                record.ObjectiveTestResultJson = ResultJsonPayloadStorage.LoadObjectiveTestResultJson(db, record.Id) ?? string.Empty;
            return record;
        }

        private static ObjectiveTestResultRecord? ReadOfflineRecord(SqlSugarClient db, ReadOnlySqliteDatabase source, int id)
        {
            // Keep metadata and its payload on one read snapshot.
            var connection = (SqliteConnection)db.Ado.Connection;
            using var transaction = connection.BeginTransaction(deferred: true);
            db.Ado.Transaction = transaction;
            try
            {
                ObjectiveTestResultRecord? record = source.Query<ObjectiveTestResultRecord>(db).Where(item => item.Id == id).First();
                if (record != null)
                {
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandTimeout = db.Ado.CommandTimeOut;
                    record.ObjectiveTestResultJson = ResultJsonPayloadStorage.ReadObjectiveSummary(command, record.Id, source) ?? string.Empty;
                }
                db.Ado.CommitTran();
                return record;
            }
            catch
            {
                db.Ado.RollbackTran();
                throw;
            }
        }

        public IReadOnlyList<ObjectiveTestResultRecord> GetRecords(IEnumerable<int> ids)
        {
            ArgumentNullException.ThrowIfNull(ids);
            int[] recordIds = ids.Where(id => id > 0).Distinct().ToArray();
            if (recordIds.Length == 0)
                return [];

            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            List<ObjectiveTestResultRecord> records = Query<ObjectiveTestResultRecord>(db)
                .Where(item => recordIds.Contains(item.Id))
                .ToList();
            ResultJsonPayloadStorage.LoadObjectiveTestResultJsons(db, records, _readOnlyDatabase);
            foreach (ObjectiveTestResultRecord record in records.Where(item => item.ObjectiveTestResultJson == null))
                record.ObjectiveTestResultJson = string.Empty;
            return records;
        }

        public string? LoadViewResultJson(ProjectARVRReuslt result)
        {
            ArgumentNullException.ThrowIfNull(result);
            if (result.ViewResultJson != null || result.Id <= 0)
                return result.ViewResultJson;

            if (_readOnlyDatabase != null)
            {
                result.ViewResultJson = _readOnlyDatabase.ReadPayload("ARVRReuslt", "Id", result.Id, "ViewResultJson", "ViewResultJsonGzip") ?? string.Empty;
                return result.ViewResultJson;
            }

            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            result.ViewResultJson = ResultJsonPayloadStorage.LoadViewResultJson(db, result.Id) ?? string.Empty;
            return result.ViewResultJson;
        }

        private static ISugarQueryable<ObjectiveTestResultRecord> ApplyFilters(
            ISugarQueryable<ObjectiveTestResultRecord> queryable,
            ResultStatisticsQuery query)
        {
            DateTime from = query.From;
            DateTime toExclusive = query.ToExclusive;
            ISugarQueryable<ObjectiveTestResultRecord> queryResult = queryable
                .Where(item => item.UpdateTime >= from
                    && item.UpdateTime < toExclusive
                    && (item.IsFinalized == true || item.IsFinalized == null));
            if (CreateLiteralContainsPattern(query.SN) is string snPattern)
                queryResult = queryResult.Where(SerialNumberFilterSql, new { SN = snPattern });
            if (query.Result.HasValue)
            {
                bool expectedResult = query.Result.Value;
                queryResult = queryResult.Where(item => item.TotalResult == expectedResult);
            }

            return queryResult;
        }

        private static ISugarQueryable<ProjectARVRReuslt> ApplyFlowFilters(
            ISugarQueryable<ProjectARVRReuslt> queryable,
            FlowExecutionQuery query)
        {
            DateTime from = query.From;
            DateTime toExclusive = query.ToExclusive;
            ISugarQueryable<ProjectARVRReuslt> queryResult = queryable
                .Where(item => item.CreateTime >= from && item.CreateTime < toExclusive);
            if (CreateLiteralContainsPattern(query.Model) is string modelPattern)
                queryResult = queryResult.Where("\"Model\" LIKE @Model ESCAPE '\\'", new { Model = modelPattern });
            if (query.Result.HasValue)
            {
                bool expectedResult = query.Result.Value;
                queryResult = queryResult.Where(item => item.Result == expectedResult);
            }

            return queryResult;
        }

        private static string? CreateLiteralContainsPattern(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            string literal = value.Trim().Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal);
            return "%" + literal + "%";
        }

        private static void ValidateFlowExecutionQuery(FlowExecutionQuery query)
        {
            ArgumentNullException.ThrowIfNull(query);
            ResultStatisticsCalculator.ValidateRange(query.From, query.ToExclusive);
            if (query.PageNumber <= 0)
                throw new ArgumentOutOfRangeException(nameof(query), query.PageNumber, "页码必须大于零。");
            if (query.PageSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(query), query.PageSize, "每页数量必须大于零。");
        }

        private static SugarParameter[] CreateDashboardParameters(ResultStatisticsQuery query, DateTime now)
        {
            DateTime currentHour = new(now.Year, now.Month, now.Day, now.Hour, 0, 0, now.Kind);
            return
            [
                new SugarParameter("@From", query.From),
                new SugarParameter("@ToExclusive", query.ToExclusive),
                new SugarParameter("@SN", (object?)CreateLiteralContainsPattern(query.SN) ?? DBNull.Value),
                new SugarParameter("@Result", query.Result.HasValue ? query.Result.Value : DBNull.Value),
                new SugarParameter("@CurrentHour", currentHour),
                new SugarParameter("@NextHour", currentHour.AddHours(1)),
                new SugarParameter("@Today", now.Date),
                new SugarParameter("@Tomorrow", now.Date.AddDays(1)),
            ];
        }

        private static ResultStatistics CreateStatistics(ResultStatisticsAggregateRow aggregate)
        {
            int failCount = aggregate.TotalCount - aggregate.PassCount;
            return new ResultStatistics
            {
                TotalCount = aggregate.TotalCount,
                PassCount = aggregate.PassCount,
                FailCount = failCount,
                PassRate = aggregate.TotalCount > 0 ? aggregate.PassCount / (double)aggregate.TotalCount : 0,
                FailRate = aggregate.TotalCount > 0 ? failCount / (double)aggregate.TotalCount : 0,
                AverageCtMilliseconds = aggregate.AverageCtMilliseconds,
                MinimumCtMilliseconds = aggregate.MinimumCtMilliseconds,
                MaximumCtMilliseconds = aggregate.MaximumCtMilliseconds,
                FlowRunTimeSampleCount = aggregate.FlowRunTimeSampleCount,
                AverageFlowRunTimeMilliseconds = aggregate.AverageFlowRunTimeMilliseconds,
                CurrentHourCount = aggregate.CurrentHourCount,
                TodayCount = aggregate.TodayCount,
            };
        }

        private static ResultStatistics CreateBucketStatistics(
            IEnumerable<ResultStatisticsAggregateBucketRow> buckets,
            ResultStatisticsPeriodMode mode)
        {
            List<ResultStatisticsAggregateBucketRow> rows = buckets.ToList();
            if (mode == ResultStatisticsPeriodMode.Day)
            {
                return new ResultStatistics
                {
                    HourlyRows = rows.Select(item => new ResultStatisticsHourlyRow
                    {
                        Hour = ParseBucket(item.Bucket),
                        TotalCount = item.TotalCount,
                        PassCount = item.PassCount,
                        FailCount = item.TotalCount - item.PassCount,
                        PassRate = item.TotalCount > 0 ? item.PassCount / (double)item.TotalCount : 0,
                        FailRate = item.TotalCount > 0 ? (item.TotalCount - item.PassCount) / (double)item.TotalCount : 0,
                        AverageCtMilliseconds = item.AverageCtMilliseconds,
                    }).ToList(),
                };
            }

            return new ResultStatistics
            {
                DailyRows = rows.Select(item => new ResultStatisticsDailyRow
                {
                    Date = ParseBucket(item.Bucket).Date,
                    TotalCount = item.TotalCount,
                    PassCount = item.PassCount,
                    FailCount = item.TotalCount - item.PassCount,
                    PassRate = item.TotalCount > 0 ? item.PassCount / (double)item.TotalCount : 0,
                    FailRate = item.TotalCount > 0 ? (item.TotalCount - item.PassCount) / (double)item.TotalCount : 0,
                    AverageCtMilliseconds = item.AverageCtMilliseconds,
                }).ToList(),
            };
        }

        private static DateTime ParseBucket(string value)
        {
            return DateTime.ParseExact(value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }

        private SqlSugarClient CreateClient()
        {
            if (_readOnlyDatabase != null)
                return _readOnlyDatabase.OpenClient();
            return new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={DatabasePath};Default Timeout=5",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true,
                InitKeyType = InitKeyType.Attribute,
            });
        }

        private ISugarQueryable<T> Query<T>(SqlSugarClient db) where T : class, new()
            => _readOnlyDatabase?.Query<T>(db) ?? db.Queryable<T>();

        private string ReadSql(string sql) => _readOnlyDatabase == null ? sql
            : sql.Replace("FROM \"ObjectiveTestResultRecord\"", $"FROM ({_readOnlyDatabase.SelectSql<ObjectiveTestResultRecord>()})");

        private sealed class SessionSchema
        {
            public bool HasObjectiveKey { get; set; }
            public bool HasFlowKey { get; set; }
        }

        private sealed class ObjectiveSessionOwner
        {
            public int Id { get; set; }
            public string? SN { get; set; }
            public string? ObjectiveSessionKey { get; set; }
        }

        private sealed class FlowSearchSelection
        {
            public int TotalCount { get; set; }
            public int PageNumber { get; set; }
            public string PageIds { get; set; } = "[]";
        }

        private sealed class ResultStatisticsSnAggregate
        {
            public string SN { get; set; } = string.Empty;
            public int TotalCount { get; set; }
            public int PassCount { get; set; }
            public DateTime FirstTime { get; set; }
            public DateTime LastTime { get; set; }
        }

        private sealed class FlowExecutionNameRow
        {
            public string Model { get; set; } = string.Empty;
        }

        private sealed class ResultStatisticsAggregateRow
        {
            public int TotalCount { get; set; }
            public int PassCount { get; set; }
            public double AverageCtMilliseconds { get; set; }
            public double MinimumCtMilliseconds { get; set; }
            public double MaximumCtMilliseconds { get; set; }
            public int FlowRunTimeSampleCount { get; set; }
            public double AverageFlowRunTimeMilliseconds { get; set; }
            public int CurrentHourCount { get; set; }
            public int TodayCount { get; set; }
        }

        private sealed class ResultStatisticsAggregateBucketRow
        {
            public string Bucket { get; set; } = string.Empty;
            public int TotalCount { get; set; }
            public int PassCount { get; set; }
            public double AverageCtMilliseconds { get; set; }
        }
    }
}
