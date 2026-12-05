using ColorVision.Database;
using ColorVision.Engine.FlowProcessing;
using Microsoft.Data.Sqlite;
using SqlSugar;
using System.Runtime.InteropServices;

namespace ProjectKB
{
    public enum KBProductionPeriodMode
    {
        Day,
        Week,
        Month,
        All
    }

    public readonly record struct KBProductionPeriodRange(DateTime From, DateTime ToExclusive)
    {
        public string ToDisplayText(KBProductionPeriodMode mode)
        {
            return mode switch
            {
                KBProductionPeriodMode.All => "全部记录",
                KBProductionPeriodMode.Week => $"{From:yyyy/MM/dd} - {ToExclusive.AddDays(-1):MM/dd}",
                KBProductionPeriodMode.Month => From.ToString("yyyy/MM"),
                _ => From.ToString("yyyy/MM/dd"),
            };
        }
    }

    public static class KBProductionPeriod
    {
        public static KBProductionPeriodRange GetRange(KBProductionPeriodMode mode, DateTime anchor)
        {
            DateTime day = anchor.Date;
            return mode switch
            {
                KBProductionPeriodMode.All => new KBProductionPeriodRange(DateTime.MinValue, DateTime.MaxValue),
                KBProductionPeriodMode.Week => CreateWeekRange(day),
                KBProductionPeriodMode.Month => new KBProductionPeriodRange(
                    new DateTime(day.Year, day.Month, 1),
                    new DateTime(day.Year, day.Month, 1).AddMonths(1)),
                _ => new KBProductionPeriodRange(day, day.AddDays(1)),
            };
        }

        public static DateTime ShiftAnchor(KBProductionPeriodMode mode, DateTime anchor, int offset)
        {
            return mode switch
            {
                KBProductionPeriodMode.All => anchor.Date,
                KBProductionPeriodMode.Week => anchor.Date.AddDays(checked(offset * 7)),
                KBProductionPeriodMode.Month => anchor.Date.AddMonths(offset),
                _ => anchor.Date.AddDays(offset),
            };
        }

        private static KBProductionPeriodRange CreateWeekRange(DateTime day)
        {
            int daysAfterMonday = ((int)day.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
            DateTime monday = day.AddDays(-daysAfterMonday);
            return new KBProductionPeriodRange(monday, monday.AddDays(7));
        }
    }

    public sealed class KBProductionQuery
    {
        public DateTime From { get; init; } = DateTime.Today;
        public DateTime ToExclusive { get; init; } = DateTime.Today.AddDays(1);
        public KBProductionPeriodMode PeriodMode { get; init; } = KBProductionPeriodMode.Day;
        public string? Model { get; init; }
        public string? SN { get; init; }
        public bool? Result { get; init; }
        public int PageNumber { get; init; } = 1;
        public int PageSize { get; init; } = 1000;
    }

    [SugarTable("KBProductionSession")]
    public sealed class KBProductionSession : EntityBase
    {
        public DateTime StartTime { get; set; } = DateTime.Now;

        [SugarColumn(IsNullable = true)]
        public DateTime? EndTime { get; set; }

        public string Model { get; set; } = string.Empty;
        public string Stage { get; set; } = string.Empty;
        public string LineNo { get; set; } = string.Empty;
        public string WorkerNo { get; set; } = string.Empty;
        public string OpNo { get; set; } = string.Empty;
        public string MachineNo { get; set; } = string.Empty;
        public int TargetProduction { get; set; }
        public DateTime UpdatedTime { get; set; } = DateTime.Now;
    }

    public sealed class KBProductionStatistics
    {
        public int TotalRuns { get; init; }
        public int ProductionCount { get; init; }
        public int GoodCount { get; init; }
        public int DefectiveCount { get; init; }
        public int ExecutionFailureCount { get; init; }
        public int TargetProduction { get; init; }
        public int CurrentHourProduction { get; init; }
        public int TodayProduction { get; init; }
        public double GoodRate { get; init; }
        public double AverageCtMilliseconds { get; init; }
        public long MinimumCtMilliseconds { get; init; }
        public long MaximumCtMilliseconds { get; init; }
        public IReadOnlyList<KBHourlyProductionRow> HourlyRows { get; init; } = [];
        public IReadOnlyList<KBDailyProductionRow> DailyRows { get; init; } = [];
        public IReadOnlyList<KBProductionSessionRow> SessionRows { get; init; } = [];
        public IReadOnlyList<KBProductionTrendPoint> TrendRows { get; init; } = [];

        public string GoodRateText => $"{GoodRate:P2}";
        public string AverageCtText => KBProductionStatisticsCalculator.FormatMilliseconds(AverageCtMilliseconds);
        public string MinimumCtText => KBProductionStatisticsCalculator.FormatMilliseconds(MinimumCtMilliseconds);
        public string MaximumCtText => KBProductionStatisticsCalculator.FormatMilliseconds(MaximumCtMilliseconds);
    }

    public sealed class KBProductionTrendPoint
    {
        public DateTime Time { get; init; }
        public string Label { get; init; } = string.Empty;
        public int ProductionCount { get; init; }
        public double AverageCtMilliseconds { get; init; }
    }

    public sealed class KBProductionRecordRow
    {
        public int Id { get; set; }
        public string SN { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public DateTime CreateTime { get; set; }
        public FlowStatus FlowStatus { get; set; }
        public bool Result { get; set; }
        public long RunTimeMilliseconds { get; set; }
        public int NbrFailPoints { get; set; }
        public string Msg { get; set; } = string.Empty;

        public string ResultText => FlowStatus is FlowStatus.Failed or FlowStatus.OverTime or FlowStatus.Canceled
            ? string.Empty
            : Result ? "PASS" : "FAIL";
        public string CycleTimeText => KBProductionStatisticsCalculator.FormatMilliseconds(RunTimeMilliseconds);
    }

    internal sealed record KBProductionStatisticsPage(KBProductionStatistics Statistics, IReadOnlyList<KBProductionRecordRow> Records,
        int TotalRecordCount, int PageNumber);

    internal interface IKBProductionStatisticsInput
    {
        int Id { get; }
        int? ProductionSessionId { get; }
        FlowStatus FlowStatus { get; }
        bool Result { get; }
        long RunTime { get; }
        DateTime CreateTime { get; }
    }

    internal sealed class KBProductionStatisticsInput : IKBProductionStatisticsInput
    {
        public int Id { get; set; }
        public int? ProductionSessionId { get; set; }
        public FlowStatus FlowStatus { get; set; }
        public bool Result { get; set; }
        public long RunTime { get; set; }
        public DateTime CreateTime { get; set; }
    }

    public sealed class KBHourlyProductionRow
    {
        public DateTime Hour { get; init; }
        public int ProductionCount { get; init; }
        public int GoodCount { get; init; }
        public int DefectiveCount { get; init; }
        public int ExecutionFailureCount { get; init; }
        public double GoodRate { get; init; }
        public double AverageCtMilliseconds { get; init; }

        public string HourText => Hour.ToString("yyyy/MM/dd HH:00");
        public string GoodRateText => $"{GoodRate:P2}";
        public string AverageCtText => KBProductionStatisticsCalculator.FormatMilliseconds(AverageCtMilliseconds);
    }

    public sealed class KBDailyProductionRow
    {
        public DateTime Date { get; init; }
        public int TargetProduction { get; init; }
        public int ProductionCount { get; init; }
        public int GoodCount { get; init; }
        public int DefectiveCount { get; init; }
        public int ExecutionFailureCount { get; init; }
        public double GoodRate { get; init; }
        public double AchievementRate { get; init; }
        public double AverageCtMilliseconds { get; init; }

        public string DateText => Date.ToString("yyyy/MM/dd");
        public string GoodRateText => $"{GoodRate:P2}";
        public string AchievementRateText => TargetProduction > 0 ? $"{AchievementRate:P2}" : "-";
        public string AverageCtText => KBProductionStatisticsCalculator.FormatMilliseconds(AverageCtMilliseconds);
    }

    public sealed class KBProductionSessionRow
    {
        public int SessionId { get; init; }
        public DateTime StartTime { get; init; }
        public DateTime? EndTime { get; init; }
        public string Model { get; init; } = string.Empty;
        public string Stage { get; init; } = string.Empty;
        public string LineNo { get; init; } = string.Empty;
        public string WorkerNo { get; init; } = string.Empty;
        public string OpNo { get; init; } = string.Empty;
        public string MachineNo { get; init; } = string.Empty;
        public int TargetProduction { get; init; }
        public int ProductionCount { get; init; }
        public int GoodCount { get; init; }
        public int DefectiveCount { get; init; }
        public int ExecutionFailureCount { get; init; }
        public double GoodRate { get; init; }
        public double AverageCtMilliseconds { get; init; }

        public string SessionText => SessionId > 0 ? $"#{SessionId}" : "未关联";
        public string GoodRateText => $"{GoodRate:P2}";
        public string AverageCtText => KBProductionStatisticsCalculator.FormatMilliseconds(AverageCtMilliseconds);
    }

    public static class KBProductionStatisticsCalculator
    {
        public static KBProductionStatistics Calculate(
            IEnumerable<KBItemMaster> sourceResults,
            IEnumerable<KBProductionSession> sourceSessions,
            DateTime from,
            DateTime toExclusive,
            DateTime now,
            KBProductionPeriodMode periodMode) => CalculateRows(sourceResults, sourceSessions, from, toExclusive, now, periodMode);

        internal static KBProductionStatistics CalculateRows(
            IEnumerable<IKBProductionStatisticsInput> sourceResults,
            IEnumerable<KBProductionSession> sourceSessions,
            DateTime from,
            DateTime toExclusive,
            DateTime now,
            KBProductionPeriodMode periodMode)
        {
            ArgumentNullException.ThrowIfNull(sourceResults);
            ArgumentNullException.ThrowIfNull(sourceSessions);
            if (toExclusive <= from)
                throw new ArgumentOutOfRangeException(nameof(toExclusive), "结束时间必须晚于开始时间。");

            IReadOnlyList<IKBProductionStatisticsInput> results =
                sourceResults is List<KBProductionStatisticsInput> storedRows && IsWithinRangeAndOrdered(storedRows, from, toExclusive)
                    ? storedRows
                    : sourceResults.Where(item => item.CreateTime >= from && item.CreateTime < toExclusive)
                        .OrderBy(item => item.CreateTime).ThenBy(item => item.Id).ToList();
            Dictionary<int, ProductionMetricsAccumulator> metricsBySession = [];
            Dictionary<DateTime, ProductionMetricsAccumulator> metricsByHour = [];
            Dictionary<DateTime, ProductionMetricsAccumulator> metricsByDate = [];
            ProductionMetricsAccumulator overallMetrics = default;
            foreach (IKBProductionStatisticsInput item in results)
            {
                overallMetrics.Add(item);
                if (item.ProductionSessionId is int sessionId && sessionId > 0)
                    AddMetrics(metricsBySession, sessionId, item);
                DateTime time = item.CreateTime;
                AddMetrics(metricsByHour, new DateTime(time.Year, time.Month, time.Day, time.Hour, 0, 0), item);
                AddMetrics(metricsByDate, time.Date, item);
            }
            bool BeganInPeriod(KBProductionSession session) => session.StartTime >= from && session.StartTime < toExclusive;
            List<KBProductionSession> sessions = sourceSessions
                .Where(item => BeganInPeriod(item) || metricsBySession.ContainsKey(item.Id))
                .OrderBy(item => item.StartTime)
                .ThenBy(item => item.Id)
                .ToList();
            List<KBProductionSession> sessionsStartedInPeriod = sessions.Where(BeganInPeriod).ToList();

            ProductionMetrics overall = overallMetrics.ToMetrics();
            List<KBHourlyProductionRow> hourlyRows = metricsByHour
                .OrderByDescending(pair => pair.Key)
                .Select(pair =>
                {
                    ProductionMetrics metrics = pair.Value.ToMetrics();
                    return new KBHourlyProductionRow
                    {
                        Hour = pair.Key,
                        ProductionCount = metrics.ProductionCount,
                        GoodCount = metrics.GoodCount,
                        DefectiveCount = metrics.DefectiveCount,
                        ExecutionFailureCount = metrics.ExecutionFailureCount,
                        GoodRate = metrics.GoodRate,
                        AverageCtMilliseconds = metrics.AverageCtMilliseconds
                    };
                })
                .ToList();

            Dictionary<DateTime, int> dailyTargets = sessionsStartedInPeriod
                .GroupBy(item => item.StartTime.Date)
                .ToDictionary(group => group.Key, group => group.Sum(item => Math.Max(0, item.TargetProduction)));
            IEnumerable<DateTime> dailyKeys = metricsByDate.Keys
                .Concat(dailyTargets.Keys)
                .Distinct()
                .OrderByDescending(date => date);
            List<KBDailyProductionRow> dailyRows = dailyKeys
                .Select(date =>
                {
                    ProductionMetrics metrics = metricsByDate.GetValueOrDefault(date).ToMetrics();
                    int target = dailyTargets.GetValueOrDefault(date);
                    return new KBDailyProductionRow
                    {
                        Date = date,
                        TargetProduction = target,
                        ProductionCount = metrics.ProductionCount,
                        GoodCount = metrics.GoodCount,
                        DefectiveCount = metrics.DefectiveCount,
                        ExecutionFailureCount = metrics.ExecutionFailureCount,
                        GoodRate = metrics.GoodRate,
                        AchievementRate = target > 0 ? metrics.ProductionCount / (double)target : 0,
                        AverageCtMilliseconds = metrics.AverageCtMilliseconds
                    };
                })
                .ToList();

            var sessionRows = new List<KBProductionSessionRow>();
            foreach (KBProductionSession session in sessions.OrderByDescending(item => item.StartTime))
            {
                ProductionMetrics metrics = metricsBySession.GetValueOrDefault(session.Id).ToMetrics();
                sessionRows.Add(CreateSessionRow(session, metrics));
            }

            var visibleSessionIds = sessions.Select(item => item.Id).ToHashSet();
            ProductionMetricsAccumulator unlinkedMetrics = default;
            DateTime? unlinkedStart = null;
            DateTime unlinkedEnd = default;
            foreach (IKBProductionStatisticsInput item in results)
            {
                if (item.ProductionSessionId is int id && id > 0 && visibleSessionIds.Contains(id))
                    continue;

                DateTime time = item.CreateTime;
                if (unlinkedStart == null || time > unlinkedEnd)
                    unlinkedEnd = time;
                unlinkedStart ??= time;
                unlinkedMetrics.Add(item);
            }
            if (unlinkedStart is DateTime start)
            {
                ProductionMetrics metrics = unlinkedMetrics.ToMetrics();
                sessionRows.Add(new KBProductionSessionRow
                {
                    SessionId = 0,
                    StartTime = start,
                    EndTime = unlinkedEnd,
                    Stage = "历史数据",
                    ProductionCount = metrics.ProductionCount,
                    GoodCount = metrics.GoodCount,
                    DefectiveCount = metrics.DefectiveCount,
                    ExecutionFailureCount = metrics.ExecutionFailureCount,
                    GoodRate = metrics.GoodRate,
                    AverageCtMilliseconds = metrics.AverageCtMilliseconds
                });
            }

            DateTime currentHour = new(now.Year, now.Month, now.Day, now.Hour, 0, 0);
            int targetProduction = sessionsStartedInPeriod.Sum(item => Math.Max(0, item.TargetProduction));
            return new KBProductionStatistics
            {
                TotalRuns = results.Count,
                ProductionCount = overall.ProductionCount,
                GoodCount = overall.GoodCount,
                DefectiveCount = overall.DefectiveCount,
                ExecutionFailureCount = overall.ExecutionFailureCount,
                TargetProduction = targetProduction,
                CurrentHourProduction = hourlyRows.FirstOrDefault(item => item.Hour == currentHour)?.ProductionCount ?? 0,
                TodayProduction = dailyRows.FirstOrDefault(item => item.Date == now.Date)?.ProductionCount ?? 0,
                GoodRate = overall.GoodRate,
                AverageCtMilliseconds = overall.AverageCtMilliseconds,
                MinimumCtMilliseconds = overall.MinimumCtMilliseconds,
                MaximumCtMilliseconds = overall.MaximumCtMilliseconds,
                HourlyRows = hourlyRows,
                DailyRows = dailyRows,
                SessionRows = sessionRows
                    .OrderByDescending(item => item.StartTime)
                    .ThenByDescending(item => item.SessionId)
                    .ToList(),
                TrendRows = BuildTrendRows(results, periodMode)
            };
        }

        public static string FormatMilliseconds(double milliseconds)
        {
            return milliseconds > 0 ? $"{milliseconds / 1000d:F3} s" : "-";
        }

        private static KBProductionSessionRow CreateSessionRow(KBProductionSession session, ProductionMetrics metrics)
        {
            return new KBProductionSessionRow
            {
                SessionId = session.Id,
                StartTime = session.StartTime,
                EndTime = session.EndTime,
                Model = session.Model,
                Stage = session.Stage,
                LineNo = session.LineNo,
                WorkerNo = session.WorkerNo,
                OpNo = session.OpNo,
                MachineNo = session.MachineNo,
                TargetProduction = session.TargetProduction,
                ProductionCount = metrics.ProductionCount,
                GoodCount = metrics.GoodCount,
                DefectiveCount = metrics.DefectiveCount,
                ExecutionFailureCount = metrics.ExecutionFailureCount,
                GoodRate = metrics.GoodRate,
                AverageCtMilliseconds = metrics.AverageCtMilliseconds
            };
        }

        private static void AddMetrics<TKey>(Dictionary<TKey, ProductionMetricsAccumulator> metrics, TKey key, IKBProductionStatisticsInput item)
            where TKey : notnull
        {
            ref ProductionMetricsAccumulator bucket = ref CollectionsMarshal.GetValueRefOrAddDefault(metrics, key, out _);
            bucket.Add(item);
        }

        private static bool IsWithinRangeAndOrdered(List<KBProductionStatisticsInput> rows, DateTime from, DateTime toExclusive)
        {
            // The database projection owns its list. Its access plan can still yield rows in a different order.
            DateTime previousTime = from;
            int previousId = int.MinValue;
            foreach (KBProductionStatisticsInput row in rows)
            {
                DateTime time = row.CreateTime;
                if (time >= toExclusive || time < previousTime || (time == previousTime && row.Id < previousId))
                    return false;
                previousTime = time;
                previousId = row.Id;
            }
            return true;
        }

        private struct ProductionMetricsAccumulator
        {
            private int _completedCount;
            private int _goodCount;
            private int _executionFailureCount;
            private int _cycleTimeCount;
            private long _cycleTimeSum;
            private long _minimumCycleTime;
            private long _maximumCycleTime;

            internal void Add(IKBProductionStatisticsInput item)
            {
                if (item.FlowStatus == FlowStatus.Completed)
                {
                    _completedCount++;
                    if (item.Result) _goodCount++;
                    long cycleTime = item.RunTime;
                    if (cycleTime > 0)
                    {
                        _minimumCycleTime = _cycleTimeCount == 0 ? cycleTime : Math.Min(_minimumCycleTime, cycleTime);
                        _maximumCycleTime = Math.Max(_maximumCycleTime, cycleTime);
                        _cycleTimeCount++;
                        _cycleTimeSum = checked(_cycleTimeSum + cycleTime);
                    }
                }
                else if (item.FlowStatus is FlowStatus.Failed or FlowStatus.OverTime or FlowStatus.Canceled)
                {
                    _executionFailureCount++;
                }
            }

            internal readonly ProductionMetrics ToMetrics() => new(
                _completedCount,
                _goodCount,
                _completedCount - _goodCount,
                _executionFailureCount,
                _completedCount > 0 ? _goodCount / (double)_completedCount : 0,
                _cycleTimeCount > 0 ? (double)_cycleTimeSum / _cycleTimeCount : 0,
                _minimumCycleTime,
                _maximumCycleTime);
        }

        private static List<KBProductionTrendPoint> BuildTrendRows(
            IEnumerable<IKBProductionStatisticsInput> orderedResults,
            KBProductionPeriodMode periodMode)
        {
            IEnumerable<IKBProductionStatisticsInput> completed = orderedResults.Where(item => item.FlowStatus == FlowStatus.Completed);
            if (periodMode == KBProductionPeriodMode.All)
            {
                Dictionary<DateTime, ProductionMetricsAccumulator> metricsByMonth = [];
                foreach (IKBProductionStatisticsInput item in completed)
                {
                    DateTime time = item.CreateTime;
                    AddMetrics(metricsByMonth, new DateTime(time.Year, time.Month, 1), item);
                }

                return metricsByMonth.OrderBy(pair => pair.Key)
                    .Select(pair =>
                    {
                        ProductionMetrics metrics = pair.Value.ToMetrics();
                        return new KBProductionTrendPoint
                        {
                            Time = pair.Key,
                            Label = pair.Key.ToString("yyyy/MM"),
                            ProductionCount = metrics.ProductionCount,
                            AverageCtMilliseconds = metrics.AverageCtMilliseconds
                        };
                    })
                    .ToList();
            }

            return completed.Select(item => new KBProductionTrendPoint
            {
                Time = item.CreateTime,
                Label = periodMode == KBProductionPeriodMode.Day
                    ? item.CreateTime.ToString("HH:mm:ss")
                    : item.CreateTime.ToString("MM/dd HH:mm:ss"),
                ProductionCount = 1,
                AverageCtMilliseconds = Math.Max(0, item.RunTime)
            }).ToList();
        }

        private readonly record struct ProductionMetrics(
            int ProductionCount,
            int GoodCount,
            int DefectiveCount,
            int ExecutionFailureCount,
            double GoodRate,
            double AverageCtMilliseconds,
            long MinimumCtMilliseconds,
            long MaximumCtMilliseconds);
    }

    public sealed class KBProductionDataStore
    {
        private static readonly Lazy<KBProductionDataStore> LazyInstance = new(() => new KBProductionDataStore());
        private static readonly object SessionGate = new();
        private readonly string? _databasePath;
        private readonly object _schemaGate = new();
        private bool _schemaInitialized;

        public static KBProductionDataStore Instance => LazyInstance.Value;

        public KBProductionDataStore(string? databasePath = null)
        {
            _databasePath = databasePath;
        }

        private string DatabasePath => _databasePath ?? ViewResultManager.SqliteDbPath;

        public void InitializeSchema()
        {
            if (_schemaInitialized)
                return;

            lock (_schemaGate)
            {
                if (_schemaInitialized)
                    return;

                using SqlSugarClient db = CreateClient();
                db.CodeFirst.InitTables<KBItemMaster, KBProductionSession>();
                db.Ado.ExecuteCommand("CREATE INDEX IF NOT EXISTS \"IX_KBItemMaster_CreateTime\" ON \"KBItemMaster\" (\"CreateTime\");");
                db.Ado.ExecuteCommand("CREATE INDEX IF NOT EXISTS \"IX_KBItemMaster_Model\" ON \"KBItemMaster\" (\"Model\");");
                db.Ado.ExecuteCommand("CREATE INDEX IF NOT EXISTS \"IX_KBItemMaster_SN\" ON \"KBItemMaster\" (\"SN\");");
                db.Ado.ExecuteCommand("CREATE INDEX IF NOT EXISTS \"IX_KBItemMaster_Result\" ON \"KBItemMaster\" (\"Result\");");
                db.Ado.ExecuteCommand(
                    "CREATE INDEX IF NOT EXISTS \"IX_KBItemMaster_StatisticsCover\" ON \"KBItemMaster\" " +
                    "(\"CreateTime\", \"Id\", \"ProductionSessionId\", \"FlowStatus\", \"Result\", \"RunTime\", \"Model\", \"SN\");");
                _schemaInitialized = true;
            }
        }

        public int EnsureCurrentSession(Summary summary, string model, DateTime now)
        {
            ArgumentNullException.ThrowIfNull(summary);
            ArgumentException.ThrowIfNullOrWhiteSpace(model);
            InitializeSchema();

            lock (SessionGate)
            {
                using SqlSugarClient db = CreateClient();
                db.Ado.BeginTran();
                try
                {
                    List<KBProductionSession> activeSessions = db.Queryable<KBProductionSession>()
                        .Where(item => item.EndTime == null)
                        .OrderBy(item => item.Id, OrderByType.Desc)
                        .ToList();
                    KBProductionSession? matchingSession = activeSessions.FirstOrDefault(item =>
                        item.StartTime.Date == now.Date && Matches(item, summary, model));

                    foreach (KBProductionSession activeSession in activeSessions.Where(item => item.Id != matchingSession?.Id))
                    {
                        activeSession.EndTime = now;
                        activeSession.UpdatedTime = now;
                        db.Updateable(activeSession).ExecuteCommand();
                    }

                    if (matchingSession != null)
                    {
                        db.Ado.CommitTran();
                        return matchingSession.Id;
                    }

                    var session = new KBProductionSession
                    {
                        StartTime = now,
                        Model = Normalize(model),
                        Stage = Normalize(summary.Stage),
                        LineNo = Normalize(summary.LineNO),
                        WorkerNo = Normalize(summary.WorkerNO),
                        OpNo = Normalize(summary.Opno),
                        MachineNo = Normalize(summary.MachineNO),
                        TargetProduction = Math.Max(0, summary.TargetProduction),
                        UpdatedTime = now
                    };
                    session.Id = db.Insertable(session).ExecuteReturnIdentity();
                    db.Ado.CommitTran();
                    return session.Id;
                }
                catch
                {
                    db.Ado.RollbackTran();
                    throw;
                }
            }
        }

        public IReadOnlyList<string> QueryModels()
        {
            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            return db.Queryable<KBItemMaster>()
                .Where(item => item.Model != string.Empty)
                .Select(item => item.Model)
                .Distinct()
                .ToList()
                .Where(model => !string.IsNullOrWhiteSpace(model))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(model => model, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public IReadOnlyList<string> QuerySerialNumbers()
        {
            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            using var reader = db.Ado.GetDataReader(
                "SELECT MIN(TRIM(\"SN\")) AS \"Value\" " +
                "FROM \"KBItemMaster\" " +
                "WHERE \"SN\" IS NOT NULL AND TRIM(\"SN\") <> '' " +
                "GROUP BY TRIM(\"SN\") COLLATE NOCASE " +
                "ORDER BY MAX(\"Id\") DESC;");
            List<string> serialNumbers = [];
            while (reader.Read())
            {
                string serialNumber = reader.GetString(0);
                if (serialNumber.Length > 0)
                    serialNumbers.Add(serialNumber);
            }
            return serialNumbers;
        }

        public KBProductionStatistics QueryStatistics(KBProductionQuery query, DateTime now)
        {
            ValidateQuery(query);
            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            var (results, sessions) = ReadStatisticsRows(db, query);
            return KBProductionStatisticsCalculator.CalculateRows(results, sessions, query.From, query.ToExclusive, now, query.PeriodMode);
        }

        internal KBProductionStatisticsPage QueryStatisticsPage(KBProductionQuery query, DateTime now)
        {
            ValidateQuery(query);
            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            db.Ado.Open();
            // The count, clamped page and statistics must see the same rows while measurements are being saved.
            db.Ado.Transaction = ((SqliteConnection)db.Ado.Connection).BeginTransaction(deferred: true);
            List<KBProductionStatisticsInput> results;
            List<KBProductionSession> sessions;
            IReadOnlyList<KBProductionRecordRow> records;
            int totalCount;
            int pageNumber;
            try
            {
                totalCount = ApplyResultFilters(db.Queryable<KBItemMaster>(), query).Count();
                int pageCount = Math.Max(1, (int)Math.Ceiling(totalCount / (double)query.PageSize));
                pageNumber = Math.Min(query.PageNumber, pageCount);
                records = ReadRecords(db, query, pageNumber);
                (results, sessions) = ReadStatisticsRows(db, query);
                db.Ado.CommitTran();
            }
            catch
            {
                db.Ado.RollbackTran();
                throw;
            }

            var statistics = KBProductionStatisticsCalculator.CalculateRows(results, sessions, query.From, query.ToExclusive, now, query.PeriodMode);
            return new(statistics, records, totalCount, pageNumber);
        }

        private static (List<KBProductionStatisticsInput> Results, List<KBProductionSession> Sessions) ReadStatisticsRows(SqlSugarClient db, KBProductionQuery query)
        {
            List<KBProductionStatisticsInput> results = ApplyResultFilters(db.Queryable<KBItemMaster>(), query)
                .Select(item => new KBProductionStatisticsInput
                {
                    Id = item.Id,
                    ProductionSessionId = item.ProductionSessionId,
                    FlowStatus = item.FlowStatus,
                    Result = item.Result,
                    RunTime = item.RunTime,
                    CreateTime = item.CreateTime,
                })
                .ToList();

            string? modelPattern = CreateLiteralContainsPattern(query.Model);
            ISugarQueryable<KBProductionSession> SessionQuery() => modelPattern is null
                ? db.Queryable<KBProductionSession>()
                : db.Queryable<KBProductionSession>().Where(ModelFilterSql, new { Model = modelPattern });

            List<KBProductionSession> sessions = SessionQuery()
                .Where(item => item.StartTime >= query.From && item.StartTime < query.ToExclusive).ToList();
            var loadedSessionIds = sessions.Select(item => item.Id).ToHashSet();
            var missingSessionIds = results.Select(item => item.ProductionSessionId.GetValueOrDefault())
                .Where(id => id > 0 && !loadedSessionIds.Contains(id)).Distinct();
            foreach (int[] ids in missingSessionIds.Chunk(500))
                sessions.AddRange(SessionQuery().Where(item => ids.Contains(item.Id)).ToList());

            return (results, sessions);
        }

        public IReadOnlyList<KBProductionRecordRow> QueryRecords(KBProductionQuery query)
        {
            ValidateQuery(query);
            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            return ReadRecords(db, query, query.PageNumber);
        }

        private static IReadOnlyList<KBProductionRecordRow> ReadRecords(SqlSugarClient db, KBProductionQuery query, int pageNumber) =>
            ApplyResultFilters(db.Queryable<KBItemMaster>(), query)
                .OrderBy(item => item.Id, OrderByType.Desc)
                .Select(item => new KBProductionRecordRow
                {
                    Id = item.Id,
                    SN = item.SN,
                    Model = item.Model,
                    CreateTime = item.CreateTime,
                    FlowStatus = item.FlowStatus,
                    Result = item.Result,
                    RunTimeMilliseconds = item.RunTime,
                    NbrFailPoints = item.NbrFailPoints,
                    Msg = item.Msg
                })
                .ToPageList(pageNumber, query.PageSize);

        public int QueryRecordCount(KBProductionQuery query)
        {
            ValidateQuery(query);
            InitializeSchema();
            using SqlSugarClient db = CreateClient();
            return ApplyResultFilters(db.Queryable<KBItemMaster>(), query).Count();
        }

        private SqlSugarClient CreateClient()
        {
            return new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={DatabasePath};Default Timeout=5",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true,
                InitKeyType = InitKeyType.Attribute
            });
        }

        private static bool Matches(KBProductionSession session, Summary summary, string model)
        {
            return string.Equals(session.Model, Normalize(model), StringComparison.OrdinalIgnoreCase)
                && string.Equals(session.Stage, Normalize(summary.Stage), StringComparison.Ordinal)
                && string.Equals(session.LineNo, Normalize(summary.LineNO), StringComparison.Ordinal)
                && string.Equals(session.WorkerNo, Normalize(summary.WorkerNO), StringComparison.Ordinal)
                && string.Equals(session.OpNo, Normalize(summary.Opno), StringComparison.Ordinal)
                && string.Equals(session.MachineNo, Normalize(summary.MachineNO), StringComparison.Ordinal)
                && session.TargetProduction == Math.Max(0, summary.TargetProduction);
        }

        private const string ModelFilterSql = "\"Model\" LIKE @Model ESCAPE '\\'";

        private static ISugarQueryable<KBItemMaster> ApplyResultFilters(
            ISugarQueryable<KBItemMaster> resultQuery,
            KBProductionQuery query)
        {
            if (query.PeriodMode != KBProductionPeriodMode.All || query.From != DateTime.MinValue || query.ToExclusive != DateTime.MaxValue)
                resultQuery = resultQuery.Where(item => item.CreateTime >= query.From && item.CreateTime < query.ToExclusive);
            if (CreateLiteralContainsPattern(query.Model) is string modelPattern)
                resultQuery = resultQuery.Where(ModelFilterSql, new { Model = modelPattern });
            if (CreateLiteralContainsPattern(query.SN) is string snPattern)
                resultQuery = resultQuery.Where("\"SN\" LIKE @SN ESCAPE '\\'", new { SN = snPattern });
            if (query.Result.HasValue)
            {
                bool result = query.Result.Value;
                resultQuery = resultQuery.Where(item => item.Result == result
                    && item.FlowStatus != FlowStatus.Failed
                    && item.FlowStatus != FlowStatus.OverTime
                    && item.FlowStatus != FlowStatus.Canceled);
            }
            return resultQuery;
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

        private static void ValidateQuery(KBProductionQuery query)
        {
            ArgumentNullException.ThrowIfNull(query);
            if (query.ToExclusive <= query.From)
                throw new ArgumentOutOfRangeException(nameof(query), "结束时间必须晚于开始时间。");
            if (query.PageNumber <= 0)
                throw new ArgumentOutOfRangeException(nameof(query), query.PageNumber, "页码必须大于零。");
            if (query.PageSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(query), query.PageSize, "每页数量必须大于零。");
        }

        private static string Normalize(string? value) => value?.Trim() ?? string.Empty;
    }

    internal sealed class KBProductionSuggestions
    {
        private static readonly IComparer<(string Value, bool IsPrefix)> WorstMatchFirst =
            Comparer<(string Value, bool IsPrefix)>.Create(static (first, second) => first.IsPrefix != second.IsPrefix
                ? first.IsPrefix.CompareTo(second.IsPrefix)
                : StringComparer.OrdinalIgnoreCase.Compare(second.Value, first.Value));

        private readonly string[] _recent;

        public KBProductionSuggestions(IEnumerable<string> suggestions)
        {
            ArgumentNullException.ThrowIfNull(suggestions);
            _recent = suggestions
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        public IReadOnlyList<string> Filter(string? text, int limit)
        {
            if (limit <= 0)
                return [];

            string filter = text?.Trim() ?? string.Empty;
            if (filter.Length == 0)
                return _recent[..Math.Min(limit, _recent.Length)];

            // The queue keeps the lowest-ranked match at its head so a better match can replace it.
            PriorityQueue<string, (string Value, bool IsPrefix)> ranked = new(WorstMatchFirst);
            foreach (string item in _recent)
            {
                if (!item.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    continue;

                var priority = (item, item.StartsWith(filter, StringComparison.OrdinalIgnoreCase));
                if (ranked.Count < limit)
                    ranked.Enqueue(item, priority);
                else
                    ranked.EnqueueDequeue(item, priority);
            }

            var matches = new string[ranked.Count];
            for (int i = matches.Length - 1; i >= 0; i--)
                matches[i] = ranked.Dequeue();
            return matches;
        }
    }
}
