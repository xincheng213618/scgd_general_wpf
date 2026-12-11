using ColorVision.Engine.FlowProcessing;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using ProjectKB;
using SqlSugar;
using System.IO;
using System.Runtime.CompilerServices;
using Xunit;

namespace ProjectKB.Tests;

public class KBProductionStatisticsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StoredStatisticsRowsKeepRangeOrderAndLegacySessionBounds(bool useOutOfOrderRows)
    {
        DateTime from = new(2026, 8, 1);
        DateTime to = from.AddMonths(2);
        DateTime first = DateTime.SpecifyKind(from, DateTimeKind.Utc);
        DateTime last = DateTime.SpecifyKind(from.AddMonths(1), DateTimeKind.Utc);
        List<KBProductionStatisticsInput> rows =
        [
            new() { Id = 1, CreateTime = first, FlowStatus = FlowStatus.Completed, Result = true, RunTime = 100 },
            new() { Id = 2, CreateTime = from, FlowStatus = FlowStatus.Failed },
            new() { Id = 3, CreateTime = last, FlowStatus = FlowStatus.Completed, Result = false, RunTime = 300, ProductionSessionId = 13 },
            new() { Id = 4, CreateTime = from.AddMonths(1), FlowStatus = FlowStatus.Completed, Result = true, RunTime = 200, ProductionSessionId = 7 },
            new() { Id = 5, CreateTime = from.AddMonths(1), FlowStatus = FlowStatus.Canceled },
        ];
        if (useOutOfOrderRows)
        {
            rows.Reverse();
            rows.Add(new() { Id = 6, CreateTime = to, FlowStatus = FlowStatus.Completed, Result = true, RunTime = 9000 });
        }

        var statistics = KBProductionStatisticsCalculator.CalculateRows(
            rows, [new KBProductionSession { Id = 7, StartTime = first, TargetProduction = 2 }], from, to, last,
            KBProductionPeriodMode.All);

        Assert.Equal(5, statistics.TotalRuns);
        Assert.Equal([1, 2], statistics.TrendRows.Select(row => row.ProductionCount));
        Assert.Equal([100d, 250d], statistics.TrendRows.Select(row => row.AverageCtMilliseconds));
        var legacy = Assert.Single(statistics.SessionRows, row => row.SessionId == 0);
        Assert.Equal(first, legacy.StartTime);
        Assert.Equal(DateTimeKind.Utc, legacy.StartTime.Kind);
        Assert.Equal(last, legacy.EndTime);
        Assert.Equal(DateTimeKind.Utc, legacy.EndTime!.Value.Kind);
        Assert.Equal(2, legacy.ProductionCount);
        Assert.Equal(2, legacy.ExecutionFailureCount);
        Assert.Equal(200, legacy.AverageCtMilliseconds);
    }

    [Fact]
    public void NewStatisticsStateDefaultsToTodayFirstTabFirstPageAndEmptyFilters()
    {
        DateTime today = DateTime.Today;
        var previousState = new KBProductionStatisticsWindowState
        {
            SelectedTabIndex = 2,
            PeriodMode = KBProductionPeriodMode.Month,
            AnchorDate = today.AddMonths(-2),
            Model = "previous-model",
            SN = "previous-sn",
            ResultIndex = 2,
            PageNumber = 7
        };

        var newState = new KBProductionStatisticsWindowState();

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
              "TemplateSelectedIndex": 7,
              "ProductionStatisticsWindowState": {
                "SelectedTabIndex": 2,
                "PeriodMode": 2,
                "AnchorDate": "2001-01-01T00:00:00",
                "Model": "legacy-model",
                "SN": "legacy-sn",
                "ResultIndex": 2,
                "PageNumber": 9
              }
            }
            """;

        ProjectKBConfig restored = JsonConvert.DeserializeObject<ProjectKBConfig>(legacyJson, settings)!;

        Assert.Equal(7, restored.TemplateSelectedIndex);
        AssertDefaultStatisticsState(restored.ProductionStatisticsWindowState, today);
        string rewritten = JsonConvert.SerializeObject(restored, settings);
        Assert.Contains(nameof(ProjectKBConfig.TemplateSelectedIndex), rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(ProjectKBConfig.ProductionStatisticsWindowState), rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("legacy-sn", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public void SessionConfigurationReusesStatisticsStateButRecreatedConfigurationStartsFresh()
    {
        DateTime today = DateTime.Today;
        ProjectKBConfig configuration = CreateStatisticsOnlyConfiguration();
        KBProductionStatisticsWindowState firstAccess = configuration.ProductionStatisticsWindowState;
        firstAccess.SelectedTabIndex = 2;
        firstAccess.PeriodMode = KBProductionPeriodMode.Week;
        firstAccess.AnchorDate = new DateTime(2026, 7, 20);
        firstAccess.Model = "session-model";
        firstAccess.SN = "session-sn";
        firstAccess.ResultIndex = 1;
        firstAccess.PageNumber = 4;

        KBProductionStatisticsWindowState nextAccess = configuration.ProductionStatisticsWindowState;

        Assert.Same(firstAccess, nextAccess);
        Assert.Equal(2, nextAccess.SelectedTabIndex);
        Assert.Equal(KBProductionPeriodMode.Week, nextAccess.PeriodMode);
        Assert.Equal(new DateTime(2026, 7, 20), nextAccess.AnchorDate);
        Assert.Equal("session-model", nextAccess.Model);
        Assert.Equal("session-sn", nextAccess.SN);
        Assert.Equal(1, nextAccess.ResultIndex);
        Assert.Equal(4, nextAccess.PageNumber);

        var settings = new JsonSerializerSettings { ContractResolver = new StatisticsConfigContractResolver() };
        string savedConfiguration = JsonConvert.SerializeObject(configuration, settings);
        ProjectKBConfig recreated = JsonConvert.DeserializeObject<ProjectKBConfig>(savedConfiguration, settings)!;
        Assert.NotSame(firstAccess, recreated.ProductionStatisticsWindowState);
        AssertDefaultStatisticsState(recreated.ProductionStatisticsWindowState, today);
    }

    [Fact]
    public void CalculateSeparatesProductNgFromExecutionFailuresAndUsesCompletedCt()
    {
        DateTime day = new(2026, 8, 5);
        var sessions = new[]
        {
            new KBProductionSession
            {
                Id = 11,
                StartTime = day.AddHours(8),
                Model = "AOI TEMP",
                Stage = "F100",
                LineNo = "L1",
                TargetProduction = 100
            }
        };
        var results = new[]
        {
            CreateResult(1, 11, day.AddHours(10).AddMinutes(5), FlowStatus.Completed, true, 1_000),
            CreateResult(2, 11, day.AddHours(10).AddMinutes(20), FlowStatus.Completed, false, 3_000),
            CreateResult(3, 11, day.AddHours(10).AddMinutes(30), FlowStatus.Failed, false, 500),
            CreateResult(4, 11, day.AddHours(11), FlowStatus.Completed, true, 2_000)
        };

        KBProductionStatistics statistics = KBProductionStatisticsCalculator.CalculateRows(
            results,
            sessions,
            day,
            day.AddDays(1),
            day.AddHours(10).AddMinutes(45),
            KBProductionPeriodMode.Day);

        Assert.Equal(4, statistics.TotalRuns);
        Assert.Equal(3, statistics.ProductionCount);
        Assert.Equal(2, statistics.GoodCount);
        Assert.Equal(1, statistics.DefectiveCount);
        Assert.Equal(1, statistics.ExecutionFailureCount);
        Assert.Equal(2_000, statistics.AverageCtMilliseconds);
        Assert.Equal(1_000, statistics.MinimumCtMilliseconds);
        Assert.Equal(3_000, statistics.MaximumCtMilliseconds);
        Assert.Equal(2, statistics.CurrentHourProduction);
        Assert.Equal(3, statistics.TodayProduction);

        KBHourlyProductionRow tenOClock = Assert.Single(statistics.HourlyRows, item => item.Hour.Hour == 10);
        Assert.Equal(2, tenOClock.ProductionCount);
        Assert.Equal(1, tenOClock.DefectiveCount);
        Assert.Equal(1, tenOClock.ExecutionFailureCount);
        Assert.Equal(2_000, tenOClock.AverageCtMilliseconds);

        KBDailyProductionRow daily = Assert.Single(statistics.DailyRows);
        Assert.Equal(100, daily.TargetProduction);
        Assert.Equal(3, daily.ProductionCount);
        Assert.Equal(0.03, daily.AchievementRate, 10);
    }

    [Fact]
    public void CalculateKeepsLegacyRowsInAnUnlinkedSession()
    {
        DateTime now = new(2026, 8, 5, 12, 0, 0);
        KBItemMaster legacy = CreateResult(1, null, now.AddMinutes(-1), FlowStatus.Completed, true, 1_500);

        KBProductionStatistics statistics = KBProductionStatisticsCalculator.CalculateRows(
            [legacy],
            [],
            now.Date,
            now.Date.AddDays(1),
            now,
            KBProductionPeriodMode.Day);

        KBProductionSessionRow session = Assert.Single(statistics.SessionRows);
        Assert.Equal(0, session.SessionId);
        Assert.Equal("未关联", session.SessionText);
        Assert.Equal(1, session.ProductionCount);
    }

    [Fact]
    public void CalculateKeepsSameTimeTrendOrderAndExcludesNonpositiveCycleTimesFromMonthlyAverages()
    {
        DateTime start = new(2026, 1, 1);
        DateTime january = start.AddDays(4);
        DateTime february = start.AddMonths(1);
        KBItemMaster[] results =
        [
            CreateResult(4, null, february, FlowStatus.Completed, true, 2700),
            CreateResult(3, null, january, FlowStatus.Completed, false, 1900),
            CreateResult(1, null, january, FlowStatus.Completed, true, 0),
            CreateResult(2, null, january, FlowStatus.Completed, true, 1101),
            CreateResult(5, null, january, FlowStatus.Canceled, false, 800),
        ];

        KBProductionStatistics trend = KBProductionStatisticsCalculator.CalculateRows(
            results, [], start, start.AddMonths(2), february, KBProductionPeriodMode.Month);
        Assert.Equal([0d, 1101d, 1900d, 2700d], trend.TrendRows.Select(point => point.AverageCtMilliseconds));

        KBProductionStatistics monthly = KBProductionStatisticsCalculator.CalculateRows(
            results, [], start, start.AddMonths(2), february, KBProductionPeriodMode.All);
        Assert.Collection(monthly.TrendRows,
            point =>
            {
                Assert.Equal(start, point.Time);
                Assert.Equal(3, point.ProductionCount);
                Assert.Equal(1500.5, point.AverageCtMilliseconds);
            },
            point =>
            {
                Assert.Equal(february, point.Time);
                Assert.Equal(1, point.ProductionCount);
                Assert.Equal(2700, point.AverageCtMilliseconds);
            });
    }

    [Fact]
    public void DataStoreReusesMatchingSessionAndStartsANewOneWhenProductionInfoChanges()
    {
        string databasePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-{Guid.NewGuid():N}.db");
        try
        {
            var store = new KBProductionDataStore(databasePath);
            var summary = new Summary
            {
                Stage = "F100",
                LineNO = "L1",
                WorkerNO = "W1",
                Opno = "OP1",
                MachineNO = "M1",
                TargetProduction = 120
            };
            DateTime start = new(2026, 8, 5, 8, 0, 0);

            int firstId = store.EnsureCurrentSession(summary, "AOI TEMP", start);
            int reusedId = store.EnsureCurrentSession(summary, "AOI TEMP", start.AddMinutes(1));
            summary.WorkerNO = "W2";
            int secondId = store.EnsureCurrentSession(summary, "AOI TEMP", start.AddMinutes(2));
            int secondReusedId = store.EnsureCurrentSession(summary, "AOI TEMP", start.AddMinutes(3));

            Assert.True(firstId > 0);
            Assert.Equal(firstId, reusedId);
            Assert.NotEqual(firstId, secondId);
            Assert.Equal(secondId, secondReusedId);

            KBProductionStatistics statistics = store.QueryStatisticsPage(new KBProductionQuery
            {
                From = start.Date,
                ToExclusive = start.Date.AddDays(1)
            }, start.AddHours(1)).Statistics;
            Assert.Collection(
                statistics.SessionRows,
                current =>
                {
                    Assert.Equal(secondId, current.SessionId);
                    Assert.Null(current.EndTime);
                    Assert.Equal("AOI TEMP", current.Model);
                    Assert.Equal("W2", current.WorkerNo);
                },
                previous =>
                {
                    Assert.Equal(firstId, previous.SessionId);
                    Assert.Equal(start.AddMinutes(2), previous.EndTime);
                    Assert.Equal("W1", previous.WorkerNo);
                });

            KBProductionStatistics otherModel = store.QueryStatisticsPage(new KBProductionQuery
            {
                From = start.Date,
                ToExclusive = start.Date.AddDays(1),
                Model = "OTHER"
            }, start.AddHours(1)).Statistics;
            Assert.Empty(otherModel.SessionRows);
            Assert.Equal(0, otherModel.TargetProduction);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(databasePath))
                File.Delete(databasePath);
        }
    }

    [Fact]
    public void PeriodUsesMondayBasedWeeksAndSupportsCurrentMonthNavigation()
    {
        DateTime anchor = new(2026, 8, 5);

        KBProductionPeriodRange week = KBProductionPeriod.GetRange(KBProductionPeriodMode.Week, anchor);
        KBProductionPeriodRange month = KBProductionPeriod.GetRange(KBProductionPeriodMode.Month, anchor);

        Assert.Equal(new DateTime(2026, 8, 3), week.From);
        Assert.Equal(new DateTime(2026, 8, 10), week.ToExclusive);
        Assert.Equal(new DateTime(2026, 8, 1), month.From);
        Assert.Equal(new DateTime(2026, 9, 1), month.ToExclusive);
        Assert.Equal(new DateTime(2026, 7, 5), KBProductionPeriod.ShiftAnchor(KBProductionPeriodMode.Month, anchor, -1));
    }

    [Fact]
    public void DataStoreSerialSuggestionsPreserveCanonicalValuesAndMostRecentOrder()
    {
        string databasePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-SerialSuggestions-{Guid.NewGuid():N}.db");
        try
        {
            var store = new KBProductionDataStore(databasePath);
            Assert.Empty(store.QuerySerialNumbers());
            using var db = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={databasePath};Pooling=False",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true,
                InitKeyType = InitKeyType.Attribute
            });
            DateTime day = new(2026, 8, 5);
            string[] serialNumbers = [" SN-A ", "sn-b", "Sn-C", " sn-a ", "   ", "SN-B ", " Ä-Z", "ä-z "];
            db.Insertable(serialNumbers.Select(sn => CreateResult(0, null, day, FlowStatus.Completed, true, 1000, sn)).ToArray())
                .ExecuteCommand();

            IReadOnlyList<string> values = store.QuerySerialNumbers();
            Assert.Equal(new[] { "ä-z", "Ä-Z", "SN-B", "SN-A", "Sn-C" }, values);
            var suggestions = new KBProductionSuggestions(values);
            Assert.Equal(new[] { "ä-z", "SN-B", "SN-A", "Sn-C" }, suggestions.Filter("", 20));
            Assert.Equal(new[] { "SN-A", "SN-B" }, suggestions.Filter("sn-", 2));
            Assert.Equal(new[] { "ä-z" }, suggestions.Filter(" Ä ", 20));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }

    [Fact]
    public void ProductionSuggestionsPutPrefixesBeforeOrdinalSubstringMatchesAndKeepRecentSpelling()
    {
        var suggestions = new KBProductionSuggestions(["  b-sn ", "A-SN", "sn2", " SN ", "Sn1", "b-SN", "", "   "]);

        Assert.Equal(new[] { "b-sn", "A-SN", "sn2" }, suggestions.Filter(" ", 3));
        Assert.Equal(new[] { "SN", "Sn1", "sn2", "A-SN" }, suggestions.Filter(" sn ", 4));
        Assert.Equal(new[] { "A-SN", "b-sn" }, suggestions.Filter("-sn", 4));
        Assert.Empty(suggestions.Filter("missing", 4));
        Assert.Empty(suggestions.Filter(null, 0));
    }

    [Fact]
    public void DataStoreFiltersAndPagesIndividualDetectionRecordsWithoutGrouping()
    {
        string databasePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-Records-{Guid.NewGuid():N}.db");
        try
        {
            var store = new KBProductionDataStore(databasePath);
            store.InitializeSchema();
            DateTime day = new(2026, 8, 5);
            using (var db = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={databasePath}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true,
                InitKeyType = InitKeyType.Attribute
            }))
            {
                db.Insertable(new[]
                {
                    CreateResult(0, null, day.AddHours(8), FlowStatus.Completed, true, 1_000, "SN-A1", "AOI TEMP"),
                    CreateResult(0, null, day.AddHours(9), FlowStatus.Completed, false, 2_000, "SN-A2", "AOI TEMP"),
                    CreateResult(0, null, day.AddHours(10), FlowStatus.Completed, true, 3_000, "SN-B1", "OTHER")
                }).ExecuteCommand();
            }

            KBProductionQuery Query(int pageNumber, string sn = "A") => new()
            {
                From = day,
                ToExclusive = day.AddDays(1),
                PeriodMode = KBProductionPeriodMode.Day,
                Model = "AOI",
                SN = sn,
                PageNumber = pageNumber,
                PageSize = 1
            };

            KBProductionQuery query = Query(1);
            KBProductionStatisticsPage page = store.QueryStatisticsPage(query, day.AddHours(11));
            Assert.Equal(2, page.TotalRecordCount);
            KBProductionRecordRow firstPage = Assert.Single(page.Records);
            Assert.Equal("SN-A2", firstPage.SN);
            KBProductionRecordRow secondPage = Assert.Single(store.QueryStatisticsPage(Query(2), day.AddHours(11)).Records);
            Assert.Equal("SN-A1", secondPage.SN);

            KBProductionStatistics statistics = page.Statistics;
            Assert.Equal(2, statistics.TotalRuns);
            Assert.Equal(2, statistics.ProductionCount);
            Assert.Equal(2, statistics.TrendRows.Count);
            Assert.All(statistics.TrendRows, point => Assert.Equal(1, point.ProductionCount));

            KBProductionStatisticsPage clamped = store.QueryStatisticsPage(Query(20), day.AddHours(11));
            Assert.Equal(2, clamped.PageNumber);
            Assert.Equal(2, clamped.TotalRecordCount);
            Assert.Equal(2, clamped.Statistics.ProductionCount);
            Assert.Equal("SN-A1", Assert.Single(clamped.Records).SN);

            KBProductionStatisticsPage empty = store.QueryStatisticsPage(Query(20, sn: "B"), day.AddHours(11));
            Assert.Equal(1, empty.PageNumber);
            Assert.Equal(0, empty.TotalRecordCount);
            Assert.Equal(0, empty.Statistics.ProductionCount);
            Assert.Empty(empty.Records);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(databasePath))
                File.Delete(databasePath);
        }
    }

    [Fact]
    public void ProductResultFiltersKeepExecutionFailuresSeparate()
    {
        string databasePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-ResultFilters-{Guid.NewGuid():N}.db");
        DateTime day = new(2026, 8, 5);
        try
        {
            var store = new KBProductionDataStore(databasePath);
            store.InitializeSchema();
            using (var db = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={databasePath}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true,
                InitKeyType = InitKeyType.Attribute
            }))
            {
                db.Insertable(new[]
                {
                    CreateResult(0, null, day, FlowStatus.Completed, true, 100, "measured pass"),
                    CreateResult(0, null, day, FlowStatus.Completed, false, 110, "measured fail"),
                    CreateResult(0, null, day, FlowStatus.Ready, false, 0, "legacy fail"),
                    CreateResult(0, null, day, FlowStatus.Failed, false, 80, "execution failed"),
                    CreateResult(0, null, day, FlowStatus.OverTime, false, 900, "timed out"),
                    CreateResult(0, null, day, FlowStatus.Canceled, false, 60, "canceled"),
                }).ExecuteCommand();
            }

            KBProductionQuery Query(bool? result) => new() { From = day, ToExclusive = day.AddDays(1), Result = result };

            KBProductionStatisticsPage all = store.QueryStatisticsPage(Query(null), day);
            Assert.Equal(6, all.TotalRecordCount);
            Assert.Equal(3, all.Records.Count(row => row.ResultText == string.Empty));
            Assert.Equal(3, all.Statistics.ExecutionFailureCount);

            KBProductionStatisticsPage failed = store.QueryStatisticsPage(Query(false), day);
            Assert.Equal(2, failed.TotalRecordCount);
            var failedRows = failed.Records;
            Assert.Contains(failedRows, row => row.SN == "measured fail" && row.ResultText == "FAIL");
            Assert.Contains(failedRows, row => row.SN == "legacy fail" && row.ResultText == "FAIL");
            var failedStatistics = failed.Statistics;
            Assert.Equal(1, failedStatistics.DefectiveCount);
            Assert.Equal(0, failedStatistics.ExecutionFailureCount);

            KBProductionStatisticsPage passed = store.QueryStatisticsPage(Query(true), day);
            Assert.Equal(1, passed.TotalRecordCount);
            var passedRow = Assert.Single(passed.Records);
            Assert.Equal("measured pass", passedRow.SN);
            Assert.Equal("PASS", passedRow.ResultText);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(databasePath))
                File.Delete(databasePath);
        }
    }

    [Theory]
    [InlineData("SN_01", "SNA01", "KB_X", "KBAX")]
    [InlineData("SN%02", "SN-long-02", "KB%Y", "KB-long-Y")]
    [InlineData(@"SN\03", "SN03", @"KB\Z", "KBZ")]
    [InlineData(@"SN\_%04", "SN_-04", @"KB\_%P", "KB_-P")]
    [InlineData("SN'05", "SN05", "KB'Q", "KBQ")]
    [InlineData("SN06", "SN07", "KBR", "KBS")]
    public void ProductionFiltersUseLiteralContainsAcrossReportsAndPages(
        string sn, string otherSn, string model, string otherModel)
    {
        string databasePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-LiteralFilters-{Guid.NewGuid():N}.db");
        DateTime day = new(2026, 8, 5);
        string matchingSn = $"LEFT-{sn}-RIGHT";
        string matchingModel = $"LEFT-{model}-RIGHT";
        try
        {
            var store = new KBProductionDataStore(databasePath);
            store.InitializeSchema();
            int overnightSessionId;
            int currentSessionId;
            using (var db = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={databasePath}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true,
                InitKeyType = InitKeyType.Attribute
            }))
            {
                overnightSessionId = db.Insertable(new KBProductionSession
                {
                    Model = matchingModel, StartTime = day.AddHours(-1), EndTime = day.AddMinutes(10), TargetProduction = 900
                }).ExecuteReturnIdentity();
                currentSessionId = db.Insertable(new KBProductionSession
                {
                    Model = matchingModel, StartTime = day.AddMinutes(10), TargetProduction = 120
                }).ExecuteReturnIdentity();
                int otherSessionId = db.Insertable(new KBProductionSession
                {
                    Model = otherModel, StartTime = day.AddMinutes(20), TargetProduction = 500
                }).ExecuteReturnIdentity();
                db.Insertable(new[]
                {
                    CreateResult(0, overnightSessionId, day.AddMinutes(5), FlowStatus.Completed, true, 100, matchingSn, matchingModel),
                    CreateResult(0, currentSessionId, day.AddMinutes(15), FlowStatus.Completed, true, 100, matchingSn, matchingModel),
                    CreateResult(0, otherSessionId, day.AddMinutes(25), FlowStatus.Completed, true, 100, otherSn, otherModel)
                }).ExecuteCommand();
            }

            KBProductionQuery Query(string? modelFilter, string? snFilter, int pageNumber = 1) => new()
            {
                From = day,
                ToExclusive = day.AddDays(1),
                Model = modelFilter,
                SN = snFilter,
                PageNumber = pageNumber,
                PageSize = 1
            };
            string modelFilter = $" {model.ToLowerInvariant()} ";
            string snFilter = $" {sn.ToLowerInvariant()} ";
            DateTime now = day.AddHours(1);

            Assert.Equal(new[] { matchingSn }, new KBProductionSuggestions(store.QuerySerialNumbers()).Filter(snFilter, 10));
            Assert.Equal(new[] { matchingModel }, new KBProductionSuggestions(store.QueryModels()).Filter(modelFilter, 10));
            Assert.Equal(2, store.QueryStatisticsPage(Query(modelFilter, null), now).TotalRecordCount);
            Assert.Equal(2, store.QueryStatisticsPage(Query(null, snFilter), now).TotalRecordCount);
            KBProductionStatisticsPage filtered = store.QueryStatisticsPage(Query(modelFilter, snFilter), now);
            Assert.Equal(matchingSn, Assert.Single(filtered.Records).SN);
            Assert.Equal(120, filtered.Statistics.TargetProduction);

            KBProductionStatisticsPage page = store.QueryStatisticsPage(Query(modelFilter, snFilter, pageNumber: 20), now);
            Assert.Equal(2, page.TotalRecordCount);
            Assert.Equal(2, page.PageNumber);
            KBProductionRecordRow record = Assert.Single(page.Records);
            Assert.Equal(matchingSn, record.SN);
            Assert.Equal(day.AddMinutes(5), record.CreateTime);
            Assert.Equal(2, page.Statistics.ProductionCount);
            Assert.Equal(120, page.Statistics.TargetProduction);
            Assert.Equal(120, Assert.Single(page.Statistics.DailyRows).TargetProduction);
            Assert.Collection(page.Statistics.SessionRows,
                session => Assert.Equal(currentSessionId, session.SessionId),
                session => Assert.Equal(overnightSessionId, session.SessionId));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(databasePath))
                File.Delete(databasePath);
        }
    }

    [Fact]
    public void ReportKeepsOvernightRunsInTheOriginalSessionWithoutCountingItsTargetAgain()
    {
        string databasePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-Overnight-{Guid.NewGuid():N}.db");
        DateTime day = new(2026, 8, 5);
        try
        {
            var store = new KBProductionDataStore(databasePath);
            store.InitializeSchema();
            int overnightSessionId;
            int currentSessionId;
            using (var db = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={databasePath}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true,
                InitKeyType = InitKeyType.Attribute
            }))
            {
                overnightSessionId = db.Insertable(new KBProductionSession
                {
                    Model = "AOI TEMP", StartTime = day.AddHours(-1), EndTime = day.AddMinutes(10), TargetProduction = 900,
                }).ExecuteReturnIdentity();
                currentSessionId = db.Insertable(new KBProductionSession
                {
                    Model = "AOI TEMP", StartTime = day.AddMinutes(10), TargetProduction = 150,
                }).ExecuteReturnIdentity();
                db.Insertable(new[]
                {
                    CreateResult(0, overnightSessionId, day.AddMinutes(-5), FlowStatus.Completed, true, 100, "PREVIOUS-DAY"),
                    CreateResult(0, overnightSessionId, day.AddMinutes(5), FlowStatus.Completed, true, 110, "OVERNIGHT"),
                    CreateResult(0, currentSessionId, day.AddMinutes(15), FlowStatus.Completed, false, 120, "CURRENT"),
                    CreateResult(0, int.MaxValue, day.AddMinutes(30), FlowStatus.Completed, true, 130, "LOST-SESSION"),
                }).ExecuteCommand();
            }

            var page = store.QueryStatisticsPage(new KBProductionQuery
            {
                From = day, ToExclusive = day.AddDays(1), PeriodMode = KBProductionPeriodMode.Day, Model = "AOI",
            }, day.AddHours(1));

            Assert.Equal(3, page.TotalRecordCount);
            Assert.DoesNotContain(page.Records, record => record.SN == "PREVIOUS-DAY");
            Assert.Equal(150, page.Statistics.TargetProduction);
            Assert.Equal(150, Assert.Single(page.Statistics.DailyRows).TargetProduction);
            Assert.Equal(3, page.Statistics.ProductionCount);
            Assert.Equal(3, page.Statistics.SessionRows.Count);
            Assert.Equal(1, page.Statistics.SessionRows.Single(row => row.SessionId == overnightSessionId).GoodCount);
            Assert.Equal(1, page.Statistics.SessionRows.Single(row => row.SessionId == currentSessionId).DefectiveCount);
            Assert.Equal(1, page.Statistics.SessionRows.Single(row => row.SessionId == 0).ProductionCount);
            Assert.Equal(3, page.Statistics.SessionRows.Sum(row => row.ProductionCount));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(databasePath))
                File.Delete(databasePath);
        }
    }

    [Fact]
    public void DayQueriesIncludeMidnightAndExcludeNextMidnightForRecordsAndProductionTargets()
    {
        string databasePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-Midnight-{Guid.NewGuid():N}.db");
        try
        {
            var store = new KBProductionDataStore(databasePath);
            store.InitializeSchema();
            DateTime day = new(2026, 8, 5);
            KBProductionPeriodRange range = KBProductionPeriod.GetRange(KBProductionPeriodMode.Day, day.AddHours(12));
            Assert.Equal(day, range.From);
            Assert.Equal(day.AddDays(1), range.ToExclusive);
            int currentSessionId;
            using (var db = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={databasePath}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true,
                InitKeyType = InitKeyType.Attribute
            }))
            {
                currentSessionId = db.Insertable(new KBProductionSession
                {
                    StartTime = day,
                    Model = "AOI TEMP",
                    TargetProduction = 120
                }).ExecuteReturnIdentity();
                db.Insertable(new[]
                {
                    new KBProductionSession { StartTime = day.AddSeconds(-1), TargetProduction = 900 },
                    new KBProductionSession { StartTime = day.AddDays(1), TargetProduction = 900 }
                }).ExecuteCommand();
                db.Insertable(new[]
                {
                    CreateResult(0, null, day.AddSeconds(-1), FlowStatus.Completed, true, 9_000, "BEFORE"),
                    CreateResult(0, currentSessionId, day, FlowStatus.Completed, true, 1_000, "SAME-SN"),
                    CreateResult(0, currentSessionId, day.AddDays(1).AddSeconds(-1), FlowStatus.Completed, false, 2_000, "SAME-SN"),
                    CreateResult(0, null, day.AddDays(1), FlowStatus.Completed, true, 9_000, "NEXT-MIDNIGHT")
                }).ExecuteCommand();
            }

            var query = new KBProductionQuery
            {
                From = range.From,
                ToExclusive = range.ToExclusive,
                PeriodMode = KBProductionPeriodMode.Day
            };

            KBProductionStatisticsPage page = store.QueryStatisticsPage(query, day.AddHours(12));
            Assert.Equal(2, page.TotalRecordCount);
            IReadOnlyList<KBProductionRecordRow> records = page.Records;
            Assert.Equal(2, records.Count);
            Assert.Contains(records, record => record.CreateTime == day);
            Assert.Contains(records, record => record.CreateTime == day.AddDays(1).AddSeconds(-1));
            Assert.All(records, record => Assert.Equal("SAME-SN", record.SN));

            KBProductionStatistics statistics = page.Statistics;
            Assert.Equal(2, statistics.TotalRuns);
            Assert.Equal(2, statistics.ProductionCount);
            Assert.Equal(2, statistics.TodayProduction);
            Assert.Equal(1, statistics.GoodCount);
            Assert.Equal(1, statistics.DefectiveCount);
            Assert.Equal(1_500, statistics.AverageCtMilliseconds);
            Assert.Equal(120, statistics.TargetProduction);
            Assert.Equal(2, statistics.TrendRows.Count);
            Assert.All(statistics.TrendRows, point => Assert.Equal(1, point.ProductionCount));
            KBDailyProductionRow daily = Assert.Single(statistics.DailyRows);
            Assert.Equal(day, daily.Date);
            Assert.Equal(120, daily.TargetProduction);
            KBProductionSessionRow session = Assert.Single(statistics.SessionRows);
            Assert.Equal(currentSessionId, session.SessionId);
            Assert.Equal(2, session.ProductionCount);
            Assert.Equal(120, session.TargetProduction);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(databasePath))
                File.Delete(databasePath);
        }
    }

    [Fact]
    public void InitializeSchemaUpgradesALegacyResultTableWithoutLosingRows()
    {
        string databasePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-Legacy-{Guid.NewGuid():N}.db");
        string connectionString = $"Data Source={databasePath};Pooling=False";
        try
        {
            using (var connection = new SqliteConnection(connectionString))
            {
                connection.Open();
                using SqliteCommand command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE KBItemMaster (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        BatchId INTEGER NOT NULL DEFAULT 0,
                        Model TEXT NOT NULL DEFAULT '',
                        Result INTEGER NOT NULL DEFAULT 0,
                        FlowStatus INTEGER NOT NULL DEFAULT 0,
                        RunTime INTEGER NOT NULL DEFAULT 0,
                        CreateTime TEXT NOT NULL
                    );
                    INSERT INTO KBItemMaster (Model, Result, FlowStatus, RunTime, CreateTime)
                    VALUES ('AOI TEMP', 1, 6, 1250, '2026-08-05 08:00:00');
                    """;
                command.ExecuteNonQuery();
            }

            var store = new KBProductionDataStore(databasePath);
            store.InitializeSchema();

            using var verificationConnection = new SqliteConnection(connectionString);
            verificationConnection.Open();
            using SqliteCommand columnCommand = verificationConnection.CreateCommand();
            columnCommand.CommandText = "PRAGMA table_info('KBItemMaster')";
            using SqliteDataReader reader = columnCommand.ExecuteReader();
            var columns = new List<string>();
            while (reader.Read())
                columns.Add(reader.GetString(1));
            reader.Close();

            Assert.Contains(columns, column => string.Equals(column, "ProductionSessionId", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(columns, column => string.Equals(column, "ImageWidth", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(columns, column => string.Equals(column, "ImageHeight", StringComparison.OrdinalIgnoreCase));

            using SqliteCommand countCommand = verificationConnection.CreateCommand();
            countCommand.CommandText = "SELECT COUNT(*) FROM KBItemMaster";
            Assert.Equal(1L, (long)countCommand.ExecuteScalar()!);

            using SqliteCommand sessionTableCommand = verificationConnection.CreateCommand();
            sessionTableCommand.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'KBProductionSession'";
            Assert.Equal(1L, (long)sessionTableCommand.ExecuteScalar()!);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(databasePath))
                File.Delete(databasePath);
        }
    }

    private static void AssertDefaultStatisticsState(KBProductionStatisticsWindowState state, DateTime today)
    {
        Assert.Equal(0, state.SelectedTabIndex);
        Assert.Equal(KBProductionPeriodMode.Day, state.PeriodMode);
        Assert.Equal(today, state.AnchorDate);
        Assert.Empty(state.Model);
        Assert.Empty(state.SN);
        Assert.Equal(0, state.ResultIndex);
        Assert.Equal(1, state.PageNumber);
    }

    private static ProjectKBConfig CreateStatisticsOnlyConfiguration()
    {
        // The real constructor loads TemplateFlow metadata and the auth manager.
        // Keep this fixture independent of runtime configuration and services.
        var configuration = (ProjectKBConfig)RuntimeHelpers.GetUninitializedObject(typeof(ProjectKBConfig));
        configuration.ProductionStatisticsWindowState = new KBProductionStatisticsWindowState();
        return configuration;
    }

    private sealed class StatisticsConfigContractResolver : DefaultContractResolver
    {
        protected override JsonObjectContract CreateObjectContract(Type objectType)
        {
            JsonObjectContract contract = base.CreateObjectContract(objectType);
            if (objectType == typeof(ProjectKBConfig))
                contract.DefaultCreator = CreateStatisticsOnlyConfiguration;
            return contract;
        }

        protected override IList<JsonProperty> CreateProperties(Type type, MemberSerialization memberSerialization)
        {
            IList<JsonProperty> properties = base.CreateProperties(type, memberSerialization);
            // Preserve real JsonIgnore metadata while excluding unrelated getters
            // that could initialize devices, auth, or runtime services.
            return type == typeof(ProjectKBConfig)
                ? properties.Where(property => property.PropertyName is nameof(ProjectKBConfig.ProductionStatisticsWindowState) or nameof(ProjectKBConfig.TemplateSelectedIndex)).ToList()
                : properties;
        }
    }

    private static KBItemMaster CreateResult(
        int id,
        int? sessionId,
        DateTime createTime,
        FlowStatus status,
        bool result,
        long runTime,
        string sn = "",
        string model = "AOI TEMP")
    {
        return new KBItemMaster
        {
            Id = id,
            ProductionSessionId = sessionId,
            CreateTime = createTime,
            FlowStatus = status,
            Result = result,
            RunTime = runTime,
            Model = model,
            SN = sn,
            KeyLcNeighborhoodRadiusMm = 0,
            KeyLcPixelsPerMillimeter = 0,
            KeyLcNeighborhoodVersion = 0
        };
    }
}
