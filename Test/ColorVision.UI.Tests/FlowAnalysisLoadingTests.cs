using ColorVision.Database;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using FlowEngineLib;
using Microsoft.Data.Sqlite;
using SqlSugar;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class FlowAnalysisLoadingTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("ColorVision-AnalysisLoading-").FullName;

    [Theory]
    [InlineData("reused-product", true)]
    [InlineData("\t\u3000", false)]
    public void BatchAnalysisSeparatesReusedRuns(string serial, bool latestHasNode)
    {
        string path = CreateDatabase();
        const int batch = 203;
        DateTime start = new(2026, 10, 4, 8, 0, 0, DateTimeKind.Local);
        int olderRunId, newestRunId;
        int[] newestNodeIds;
        using (var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite }))
        {
            olderRunId = AddRun("older-batch-run", start);
            newestRunId = AddRun("newest-batch-run", start.AddMinutes(1));
            AddNode(start, serial, olderRunId);
            newestNodeIds = latestHasNode ? [AddNode(start.AddMinutes(1), serial, newestRunId)] : [];
            AddNode(start.AddSeconds(-30), "unrelated-serial", null);
            db.Insertable(new FlowNodeMessage
            {
                BatchId = batch, SerialNumber = serial, NodeId = "camera", SendTime = start,
            }).ExecuteCommand();

            int AddRun(string key, DateTime time)
            {
                int id = db.Insertable(new FlowRunRecord
                {
                    BatchId = batch, SerialNumber = serial, FlowKey = "batch-flow", RunKey = key,
                    StartedTimeUtc = time.ToUniversalTime(), CompletedTime = time.AddSeconds(1), Status = FlowStatus.Completed,
                }).ExecuteReturnIdentity();
                db.Insertable(new FlowExecutionEvent { RunRecordId = id, EventKey = key, Message = key, OccurredTimeUtc = time.ToUniversalTime() })
                    .ExecuteCommand();
                return id;
            }

            int AddNode(DateTime time, string nodeSerial, int? runId)
            {
                int id = db.Insertable(new FlowNodeRecord
                {
                    BatchId = batch, SerialNumber = nodeSerial, NodeId = "camera", StartTime = time, EndTime = time.AddSeconds(1),
                }).ExecuteReturnIdentity();
                if (runId.HasValue)
                    db.Insertable(new FlowNodeAttempt
                    {
                        RunRecordId = runId.Value, LegacyNodeRecordId = id, NodeId = "camera", InvocationId = $"camera-{id}",
                        AttemptNo = 1, StartedTimeUtc = time.ToUniversalTime(),
                    }).ExecuteCommand();
                db.Insertable(new FlowNodeMessage
                {
                    BatchId = batch, SerialNumber = nodeSerial, NodeId = "camera", NodeRecordId = id, SendTime = time,
                }).ExecuteCommand();
                return id;
            }
        }

        byte[] before = File.ReadAllBytes(path);
        var source = new FlowAnalysisDataSource(path);
        var direct = source.GetRunDetails(batch, serial);
        Assert.Equal(newestRunId, direct.Run?.Id);
        Assert.Equal(newestNodeIds, direct.Records.Select(item => item.Id));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("FlowNodeAttempt", null, false)]
    [InlineData("FlowNodeAttempt", "legacy_node_record_id", false)]
    [InlineData("FlowNodeMessage", null, true)]
    [InlineData("FlowNodeMessage", "node_record_id", true)]
    public void ExactSharedRunToleratesMissingOfflineOwnershipSchema(string table, string? column, bool canReadNode)
    {
        string path = CreateDatabase();
        const int batch = 205;
        const string serial = "partial-ownership-schema";
        DateTime time = new(2026, 10, 4, 8, 0, 0, DateTimeKind.Local);
        int requestedRun, requestedNode;
        using (var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite }))
        {
            (requestedRun, requestedNode) = AddRun("requested", time);
            AddRun("unrelated", time.AddSeconds(1));
            db.Ado.ExecuteCommand(column == null ? $"DROP TABLE [{table}]" : $"ALTER TABLE [{table}] DROP COLUMN [{column}]");

            (int RunId, int NodeId) AddRun(string key, DateTime started)
            {
                int runId = db.Insertable(new FlowRunRecord
                {
                    BatchId = batch, SerialNumber = serial, RunKey = key,
                    StartedTimeUtc = started.ToUniversalTime(), CompletedTime = started.AddMilliseconds(100), Status = FlowStatus.Completed,
                }).ExecuteReturnIdentity();
                int nodeId = db.Insertable(new FlowNodeRecord
                {
                    BatchId = batch, SerialNumber = serial, NodeId = "camera", StartTime = started,
                }).ExecuteReturnIdentity();
                db.Insertable(new FlowNodeAttempt
                {
                    RunRecordId = runId, LegacyNodeRecordId = nodeId, NodeId = "camera", InvocationId = key,
                    AttemptNo = 1, StartedTimeUtc = started.ToUniversalTime(),
                }).ExecuteCommand();
                db.Insertable(new FlowNodeMessage
                {
                    BatchId = batch, SerialNumber = serial, NodeRecordId = nodeId, SendTime = started,
                }).ExecuteCommand();
                return (runId, nodeId);
            }
        }

        byte[] before = File.ReadAllBytes(path);
        var details = new FlowAnalysisDataSource(path).GetRunDetails(batch, serial, requestedRun);

        Assert.Equal(requestedRun, details.Run?.Id);
        Assert.Equal(canReadNode ? new[] { requestedNode } : Array.Empty<int>(), details.Records.Select(item => item.Id));
        Assert.Empty(details.Messages);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task ConcurrentOfflineBatchDetailsKeepMessageAndEventOrderWithoutLoadingPayloads()
    {
        string path = CreateDatabase();
        using (var db = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={path};Pooling=False",
            DbType = DbType.Sqlite,
        }))
        {
            FlowRunRecord run = db.Queryable<FlowRunRecord>().Where(item => item.BatchId == 101).First();
            DateTime time = new(2026, 10, 3, 8, 1, 0);
            foreach (int sequence in new[] { 2, 1 })
            {
                int messageId = db.Insertable(new FlowNodeMessage
                {
                    BatchId = 101, SerialNumber = "second", MsgId = $"message-{sequence}", SendTime = time.AddSeconds(sequence),
                }).ExecuteReturnIdentity();
                FlowNodeMessagePayloadStorage.SaveSendPayload(db, messageId, $"payload-{sequence}");
                db.Insertable(new FlowExecutionEvent
                {
                    RunRecordId = run.Id, SequenceNo = sequence, EventKey = $"event-{sequence}",
                    EventType = "NodeExecuted", OccurredTimeUtc = time.AddSeconds(sequence),
                }).ExecuteCommand();
            }
        }
        byte[] before = File.ReadAllBytes(path);
        var source = new FlowAnalysisDataSource(path);

        var requests = await Task.WhenAll(
            Task.Run(() => source.GetRunDetails(101, "second")),
            Task.Run(() => source.GetRunDetails(100, "first")));
        var current = requests[0];
        var previous = requests[1];

        Assert.Equal("second", Assert.Single(current.Records).SerialNumber);
        Assert.Equal("second", current.Run?.SerialNumber);
        Assert.Equal(new[] { "message-1", "message-2" }, current.Messages.Select(item => item.MsgId));
        Assert.Equal(new long[] { 1, 2 }, current.Events.Select(item => item.SequenceNo));
        Assert.All(current.Messages, item => Assert.Null(item.SendPayload));
        Assert.Equal("payload-1", source.GetMessagePayloads(current.Messages[0].Id).SendPayload);
        Assert.Equal("first", Assert.Single(previous.Records).SerialNumber);
        Assert.Null(previous.Run);
        Assert.Empty(previous.Messages);
        Assert.Empty(previous.Events);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunDetailsStayCoherentWhenCleanupCommitsDuringLoad(bool offline)
    {
        string path = CreateDatabase();
        const int batchId = 101;
        const string serial = "second";
        string connectionString = $"Data Source={path};Pooling=False";
        using var writer = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = connectionString, DbType = DbType.Sqlite, IsAutoCloseConnection = true,
        });
        writer.Ado.ExecuteCommand("PRAGMA journal_mode=WAL");
        int runId = writer.Queryable<FlowRunRecord>().Where(run => run.BatchId == batchId).First().Id;
        FlowNodeRecord record = writer.Queryable<FlowNodeRecord>().Where(node => node.BatchId == batchId).First();
        int messageId = writer.Insertable(new FlowNodeMessage
        {
            BatchId = batchId, SerialNumber = serial, NodeRecordId = record.Id, SendTime = record.StartTime,
        }).ExecuteReturnIdentity();
        long eventId = writer.Insertable(new FlowExecutionEvent
        {
            RunRecordId = runId, SequenceNo = 1, EventKey = "before-cleanup", OccurredTimeUtc = record.StartTime.ToUniversalTime(),
        }).ExecuteReturnBigIdentity();

        var source = new FlowAnalysisDataSource(offline ? path : null);
        using var reader = offline ? new ReadOnlySqliteDatabase(path).OpenClient() : new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = connectionString, DbType = DbType.Sqlite, IsAutoCloseConnection = true,
        });
        bool cleanupCommitted = false;
        reader.Aop.OnLogExecuting = (sql, _) =>
        {
            if (cleanupCommitted || !sql.Contains("FlowNodeRecord", StringComparison.OrdinalIgnoreCase))
                return;

            using var cleanup = new SqliteConnection(connectionString);
            cleanup.Open();
            using var transaction = cleanup.BeginTransaction();
            using var command = cleanup.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM FlowExecutionEvent WHERE run_record_id = $runId;
                DELETE FROM FlowNodeMessage WHERE batch_id = $batchId;
                DELETE FROM FlowNodeRecord WHERE batch_id = $batchId;
                DELETE FROM FlowRunRecord WHERE id = $runId;
                """;
            command.Parameters.AddWithValue("$runId", runId);
            command.Parameters.AddWithValue("$batchId", batchId);
            command.ExecuteNonQuery();
            transaction.Commit();
            cleanupCommitted = true;
        };

        var details = source.GetRunDetails(batchId, serial, runId, readClient: reader);

        Assert.True(cleanupCommitted);
        Assert.Equal(runId, details.Run?.Id);
        Assert.Equal(record.Id, Assert.Single(details.Records).Id);
        Assert.Equal(messageId, Assert.Single(details.Messages).Id);
        Assert.Equal(eventId, Assert.Single(details.Events).Id);
        Assert.Null(reader.Ado.Transaction);

        var refreshed = source.GetRunDetails(batchId, serial, runId, readClient: reader);
        Assert.Null(refreshed.Run);
        Assert.Empty(refreshed.Records);
    }

    [Theory]
    [InlineData(true, "invalid JSON")]
    [InlineData(false, """{"elapsedMs":null}""")]
    [InlineData(true, """{"elapsedMs":"2"}""")]
    public void SessionKeepsChronologicalEventSnapshotAndStablePhaseTies(bool disordered, string postProcessData)
    {
        DateTime start = new(2026, 10, 3, 8, 0, 0, DateTimeKind.Utc);
        FlowExecutionEvent[] chronological =
        [
            MakeEvent(1, 1, 0, "PreProcessStarted"),
            MakeEvent(2, 2, 100, "PreProcessCompleted", """{"elapsedMs":90}"""),
            MakeEvent(3, 3, 100, "PreProcessCompleted", """{"elapsedMs":17}"""),
            MakeEvent(4, 3, 100, "PreProcessCompleted", """{"elapsedMs":29}"""),
            MakeEvent(5, 5, 200, "PostProcessStarted"),
            MakeEvent(6, 6, 340, "PostProcessCompleted", postProcessData),
            MakeEvent(7, 7, 500, "PostProcessStarted"),
        ];
        List<FlowExecutionEvent> events = disordered
            ? [chronological[5], chronological[0], chronological[2], chronological[6], chronological[4], chronological[1], chronological[3]]
            : [.. chronological];

        var session = new FlowExecutionAnalysisSession(1, "SN", null, null, [], [], events, start, 0);
        events.Clear();

        Assert.Equal(chronological, session.Events);
        Assert.Equal(new FlowExecutionPhaseSummary(29, 140), session.PhaseSummary);

        FlowExecutionEvent MakeEvent(long id, long sequence, int offsetMs, string type, string? data = null) => new()
        {
            Id = id,
            SequenceNo = sequence,
            OccurredTimeUtc = start.AddMilliseconds(offsetMs),
            EventType = type,
            DataJson = data,
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SessionMergesOnlyValidActivityAndKeepsMessageOwnership(bool disordered)
    {
        DateTime start = new(2026, 10, 3, 8, 0, 0);
        var first = Node(1, 0, 200, 180);
        var second = Node(2, 0, 300, 180);
        var invalid = Node(3, 400, 399, 70);
        var open = Node(4, 500, null, 0);
        var timedOut = Node(5, 600, 650, 20);
        var shortRun = Node(6, 800, 801.9, 0);
        var last = Node(7, 950, 999.9, 30);
        List<FlowNodeRecord> nodes = [first, second, invalid, open, timedOut, shortRun, last];
        var exact = Message(1, first, first.Id, "sn", FlowMessageState.Success);
        var ignored = Message(2, first, null, "sn", FlowMessageState.Timeout);
        var wrongSerial = Message(3, timedOut, timedOut.Id, "unrelated", FlowMessageState.Success);
        var legacy = Message(4, timedOut, null, "sn", FlowMessageState.Success);
        legacy.StatusCode = -2;
        List<FlowNodeMessage> messages = [exact, ignored, wrongSerial, legacy];
        if (disordered)
        {
            nodes.Reverse();
            messages.Reverse();
        }

        var session = new FlowExecutionAnalysisSession(1, "sn", null, null, nodes, messages, [], start, 100);
        nodes.Clear();
        messages.Clear();

        Assert.Equal(new[] { first, second, invalid, open, timedOut, shortRun, last }, session.Records);
        Assert.Equal(new[] { exact, ignored, wrongSerial, legacy }, session.Messages);
        Assert.Equal(new[] { first, second, invalid, last, open, timedOut, shortRun }, session.DurationItems.Select(item => item.Record));
        Assert.Same(exact, Assert.Single(session.GetMessages(first)));
        Assert.Same(legacy, Assert.Single(session.GetMessages(timedOut)));
        Assert.Equal(new FlowExecutionAnalysisSummary(999, 350, 649, 110, 460, 7, 2, 2, first.NodeName, 180), session.Summary);
        Assert.Equal(new[] { false, false, false, true, true, false, false }, session.EnumerateExportRecords().Select(row => row.IsTimedOut));

        FlowNodeRecord Node(int id, int startMs, double? endMs, long elapsed) => new()
        {
            Id = id, BatchId = 1, SerialNumber = "sn", NodeId = $"node-{id}", NodeName = $"Node {id}",
            StartTime = start.AddMilliseconds(startMs), EndTime = endMs.HasValue ? start.AddMilliseconds(endMs.Value) : null,
            ElapsedMs = elapsed,
        };

        static FlowNodeMessage Message(int id, FlowNodeRecord node, int? nodeId, string serial, FlowMessageState state) => new()
        {
            Id = id, BatchId = node.BatchId, SerialNumber = serial, NodeRecordId = nodeId, NodeId = node.NodeId,
            SendTime = node.StartTime, State = state,
        };
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ExportRecordsKeepFirstDurationMatchForDuplicateIdentities(int repeatedId)
    {
        DateTime start = new(2026, 10, 3, 8, 0, 0);
        var completed = new FlowNodeRecord { Id = repeatedId, BatchId = 1, SerialNumber = "sn", NodeId = "a", StartTime = start, EndTime = start.AddSeconds(1), ElapsedMs = 1000 };
        var open = new FlowNodeRecord { Id = repeatedId, BatchId = 1, SerialNumber = "sn", NodeId = "a", StartTime = start };
        var other = new FlowNodeRecord { Id = 2, BatchId = 1, SerialNumber = "sn", NodeId = "b", StartTime = start.AddSeconds(1) };
        var session = new FlowExecutionAnalysisSession(1, "sn", null, null, [open, completed, other], [], [], start.AddSeconds(2), 0);

        Assert.Equal(new[] { (open, false), (completed, false), (other, true) }, session.EnumerateExportRecords());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JournalLookupKeepsReusedBatchSerialsSeparate(bool offline)
    {
        string path = ConfigService.Instance.GetRequiredService<FlowNodeRecordConfig>().SqliteDbPath;
        string tempDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
        Assert.StartsWith(tempDirectory, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
        using var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite, IsAutoCloseConnection = true });
        FlowDiagnosticsMaintenanceGate.RunExclusive(() => FlowDiagnosticsSchemaMigrator.EnsureSchema(db));
        const int batchId = int.MaxValue - 763;
        string prefix = Guid.NewGuid().ToString("N");
        DateTime started = new(2026, 10, 3, 8, 0, 0);
        var inserted = new List<int>();
        try
        {
            InsertRun("same", started);
            int matching = InsertRun("same", started);
            int blank = InsertRun("\t\u3000", started.AddMinutes(1));
            InsertRun("other", started.AddMinutes(2));
            var source = new FlowAnalysisDataSource(offline ? path : null);

            Assert.Null(source.GetFlowRun(batchId, "missing"));
            Assert.Null(source.GetFlowRun(batchId, "SAME"));
            Assert.Equal(blank, source.GetFlowRun(batchId, null)?.Id);
            Assert.Equal(blank, source.GetFlowRun(batchId, "")?.Id);
            Assert.Equal(matching, source.GetFlowRun(batchId, "same")?.Id);
        }
        finally
        {
            db.Deleteable<FlowRunRecord>().Where(run => inserted.Contains(run.Id)).ExecuteCommand();
        }

        int InsertRun(string serial, DateTime timestamp)
        {
            int id = db.Insertable(new FlowRunRecord
            {
                BatchId = batchId,
                SerialNumber = serial,
                TemplateId = 1,
                RunKey = prefix + inserted.Count,
                StartedTimeUtc = timestamp,
                CompletedTime = timestamp.AddSeconds(1),
            }).ExecuteReturnIdentity();
            inserted.Add(id);
            return id;
        }
    }

    private string CreateDatabase()
    {
        string path = Path.Combine(_directory, "analysis.db");
        using var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite, IsAutoCloseConnection = false });
        FlowDiagnosticsSchemaMigrator.EnsureSchema(db);
        DateTime time = new(2026, 10, 3, 8, 0, 0);
        for (int i = 0; i < 2; i++)
        {
            string serial = i == 0 ? "first" : "second";
            DateTime start = time.AddMinutes(i);
            db.Insertable(new FlowRunRecord { BatchId = i == 0 ? null : 101, SerialNumber = serial, TemplateId = 1, FlowKey = "flow", FlowName = "Test flow", RunKey = serial, StartedTimeUtc = i == 0 ? null : start.ToUniversalTime(), CompletedTime = start.AddSeconds(1) }).ExecuteCommand();
            db.Insertable(new FlowNodeRecord { BatchId = 100 + i, SerialNumber = serial, NodeId = "node", NodeName = "Camera", NodeType = "Camera", StartTime = start, EndTime = start.AddSeconds(1), ElapsedMs = 1000 }).ExecuteCommand();
        }
        return path;
    }

    public void Dispose()
    {
        string path = Path.GetFullPath(_directory);
        if (!path.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected test directory.");
        Directory.Delete(path, recursive: true);
    }
}
