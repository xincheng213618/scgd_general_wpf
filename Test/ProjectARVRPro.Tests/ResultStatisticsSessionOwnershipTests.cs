using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.OpticCenter;
using System.IO;
using System.Security.Cryptography;

namespace ProjectARVRPro.Tests;

public sealed class ResultStatisticsSessionOwnershipTests
{
    private static readonly DateTime Day = new(2026, 11, 25);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedHistoryUsesSessionOwnershipForDashboardsDetailsAndCsv(bool readOnly)
    {
        using var database = new ResultJsonPayloadStorageTests.TemporaryPayloadDatabase();
        var local = new ResultStatisticsDataStore(database.Path);
        local.InitializeSchema();
        const string leftSn = "BODY_L_120000";
        const string rightSn = "BODY_R_120030";
        string leftKey = Guid.NewGuid().ToString("N");
        string rightKey = Guid.NewGuid().ToString("N");
        string foreignKey = Guid.NewGuid().ToString("N");
        DateTime noon = Day.AddHours(12);
        int previousLegacy, currentLegacy, leftEarly, leftLate, rightStep, legacyRecord, leftRecord, rightRecord;
        using (var db = database.CreateClient())
        {
            previousLegacy = Step(leftSn, null, Day.AddHours(-3), 9_000, 91);
            leftEarly = Step(leftSn, leftKey, Day.AddHours(-2), 1_000);
            currentLegacy = Step(leftSn, string.Empty, noon, 3_000, 31);
            Step(leftSn, foreignKey, noon, 8_000, 81);
            Step("other product", leftKey, noon, 7_000, 71);
            leftLate = Step(leftSn, leftKey, Day.AddDays(1), 2_000, 23);
            rightStep = Step(rightSn, rightKey, noon, 4_000, 43);

            Batch(leftSn, null, previousLegacy, Day.AddHours(-1));
            // The keyed predecessor endpoint is above the next legacy endpoint.
            Batch(leftSn, foreignKey, leftLate, noon.AddMinutes(-1), finalized: false);
            legacyRecord = Batch(leftSn, null, currentLegacy, noon.AddMinutes(1));
            // The left endpoint is earlier than one of its own steps. The right endpoint was never written.
            leftRecord = Batch(leftSn, leftKey, leftEarly, noon.AddMinutes(2));
            rightRecord = Batch(rightSn, rightKey, 0, noon.AddMinutes(3));

            int Step(string sn, string? key, DateTime created, long runTime, int? metric = null)
            {
                var result = new ProjectARVRReuslt
                {
                    SN = sn, ObjectiveSessionKey = key, Model = "PG", CreateTime = created, RunTime = runTime,
                };
                if (metric.HasValue)
                    ResultProcessResolver.Capture(result, new OpticCenterProcess());
                int id = db.Insertable(result).ExecuteReturnIdentity();
                if (metric.HasValue)
                {
                    var payload = new OpticCenterTestResult
                    {
                        OptCenterRotation = new() { Name = "OptCenterRotation", Value = metric.Value },
                    };
                    ResultJsonPayloadStorage.SaveViewResultJson(db, id, JsonConvert.SerializeObject(payload));
                }
                return id;
            }

            int Batch(string sn, string? key, int resultId, DateTime completed, bool finalized = true) =>
                db.Insertable(new ObjectiveTestResultRecord
                {
                    SN = sn, ObjectiveSessionKey = key, ResultId = resultId, IsFinalized = finalized, TotalResult = true,
                    CreateTime = completed.AddSeconds(-30), UpdateTime = completed,
                }).ExecuteReturnIdentity();
        }

        var store = readOnly ? new ResultStatisticsDataStore(database.Path, readOnly: true) : local;
        byte[]? original = readOnly ? ReadDatabaseHash(database.Path) : null;
        var query = new ResultStatisticsQuery { From = Day, ToExclusive = Day.AddDays(1), PageSize = 10 };
        var page = store.QueryRecordPage(query);
        Assert.Equal(3, page.TotalCount);
        var rows = page.Rows.ToDictionary(row => row.Id);
        Assert.Equal(previousLegacy, rows[legacyRecord].PreviousResultId);
        Assert.Equal(1, rows[legacyRecord].FlowCount);
        Assert.Equal(2, rows[leftRecord].FlowCount);
        Assert.Equal(3_000, rows[leftRecord].FlowRunTimeMilliseconds);
        Assert.Equal(1, rows[rightRecord].FlowCount);
        Assert.Equal(new[] { leftEarly, leftLate }, store.QueryFlowDetailsForExport(rows[leftRecord]).Select(step => step.Id));

        ResultStatistics dashboard = store.QueryDashboard(query, ResultStatisticsPeriodMode.Day, noon).Summary;
        Assert.Equal(3, dashboard.FlowRunTimeSampleCount);
        Assert.Equal(10_000d / 3, dashboard.AverageFlowRunTimeMilliseconds, 5);

        ResultStatisticsCombinedRecordRow pair = Assert.Single(store.QueryCombinedRecords(query).Rows);
        Assert.Equal(3, pair.FlowCount);
        Assert.Equal(7_000, pair.FlowRunTimeMilliseconds);
        Assert.Equal(new[] { leftEarly, leftLate, rightStep }, store.QueryFlowDetails(pair).Select(step => step.Id));
        ResultStatistics combined = store.QueryCombinedDashboard(query, ResultStatisticsPeriodMode.Day, noon).Summary;
        Assert.Equal(1, combined.FlowRunTimeSampleCount);
        Assert.Equal(7_000, combined.AverageFlowRunTimeMilliseconds);

        var legacyTimeRequest = new ResultStatisticsRecordRow
        {
            Id = 999, SN = leftSn, StartTime = noon.AddSeconds(-1), EndTime = noon.AddSeconds(1),
        };
        Assert.Equal(currentLegacy, Assert.Single(store.QueryFlowDetails(legacyTimeRequest)).Id);
        var flowGroups = store.QueryFlowDetailsForBatchExport([rows[legacyRecord], rows[leftRecord], rows[rightRecord], legacyTimeRequest]);
        Assert.Equal(currentLegacy, Assert.Single(flowGroups[legacyRecord]).Id);
        Assert.Equal(new[] { leftEarly, leftLate }, flowGroups[leftRecord].Select(step => step.Id));
        Assert.Equal(rightStep, Assert.Single(flowGroups[rightRecord]).Id);
        Assert.Equal(currentLegacy, Assert.Single(flowGroups[legacyTimeRequest.Id]).Id);

        string csv = Path.ChangeExtension(database.Path, ".csv");
        try
        {
            Assert.Equal(3, store.ExportBatchCsv([rows[legacyRecord], rows[leftRecord], rows[rightRecord]], csv));
            string[] lines = File.ReadAllLines(csv);
            Assert.Equal(4, lines.Length);
            Assert.EndsWith(",Optical_Center_OptCenterRotation", lines[0]);
            Assert.EndsWith(",31", lines[1]);
            Assert.EndsWith(",23", lines[2]);
            Assert.EndsWith(",43", lines[3]);
        }
        finally
        {
            File.Delete(csv);
        }

        if (original != null)
            Assert.Equal(original, ReadDatabaseHash(database.Path));
    }

    [Theory]
    [InlineData(false, false, 1)]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    public void OfflineHistoryKeepsLegacyOnlyWhenNeitherSideHasAKey(bool objectiveHasColumn, bool stepHasColumn, int ownedCount)
    {
        using var database = new ResultJsonPayloadStorageTests.TemporaryPayloadDatabase();
        string objectiveColumn = objectiveHasColumn ? ", ObjectiveSessionKey TEXT" : string.Empty;
        string objectiveKey = objectiveHasColumn ? ", '11111111111111111111111111111111'" : string.Empty;
        string stepColumn = stepHasColumn ? ", ObjectiveSessionKey TEXT" : string.Empty;
        string stepKey = stepHasColumn ? ", '22222222222222222222222222222222'" : string.Empty;
        using (var db = database.CreateClient())
        {
            db.Ado.ExecuteCommand($"""
                CREATE TABLE ObjectiveTestResultRecord (Id INTEGER PRIMARY KEY, SN TEXT, ResultId INTEGER, BatchId INTEGER,
                    CreateTime TEXT, UpdateTime TEXT, TotalResult INTEGER{objectiveColumn});
                CREATE TABLE ARVRReuslt (Id INTEGER PRIMARY KEY, SN TEXT, BatchId INTEGER, Model TEXT,
                    CreateTime TEXT, RunTime INTEGER{stepColumn});
                INSERT INTO ObjectiveTestResultRecord
                VALUES (1, 'same', 1, 1, '2026-11-25 12:00:00', '2026-11-25 12:00:02', 1{objectiveKey});
                INSERT INTO ARVRReuslt VALUES (1, 'same', 1, 'PG', '2026-11-25 12:00:01', 1500{stepKey});
                """);
        }

        byte[] original = ReadDatabaseHash(database.Path);
        var store = new ResultStatisticsDataStore(database.Path, readOnly: true);
        var query = new ResultStatisticsQuery { From = Day, ToExclusive = Day.AddDays(1) };
        ResultStatisticsRecordRow row = Assert.Single(store.QueryRecords(query));
        Assert.Equal(ownedCount, row.FlowCount);
        Assert.Equal(ownedCount, store.QueryFlowDetails(row).Count);
        Assert.Equal(ownedCount, store.QueryFlowDetailsForBatchExport([row])[row.Id].Count);
        Assert.Equal(ownedCount, store.QueryDashboard(query, ResultStatisticsPeriodMode.Day, Day).Summary.FlowRunTimeSampleCount);
        Assert.Equal(original, ReadDatabaseHash(database.Path));
    }

    private static byte[] ReadDatabaseHash(string path)
    {
        using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return SHA256.HashData(input);
    }
}
