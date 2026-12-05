using ColorVision.Database;
using Microsoft.Data.Sqlite;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using static ColorVision.Engine.FlowProcessing.Diagnostics.FlowNodeComparisonHistory;

namespace ColorVision.Engine.FlowProcessing.Diagnostics;

/// <summary>Scopes every analysis query, including history and lazy payloads, to one source.</summary>
internal sealed class FlowAnalysisDataSource
{
    private readonly ReadOnlySqliteDatabase? _database;
    internal bool IsReadOnly => _database != null;
    internal string Label { get; }

    internal FlowAnalysisDataSource(string? path = null, string? label = null)
    {
        Label = label ?? string.Empty;
        if (path != null)
        {
            _database = new ReadOnlySqliteDatabase(path);
            _database.RequireColumns("FlowNodeRecord", "id", "batch_id", "serial_number", "node_id", "start_time", "elapsed_ms");
        }
    }

    private List<T> Read<T>(Func<ISugarQueryable<T>, ISugarQueryable<T>> filter, Func<List<T>> live,
        SqlSugarClient? readClient = null) where T : class, new()
    {
        if (readClient != null) return ReadFromClient(readClient, filter);
        if (_database == null) return live();
        if (!_database.HasTable(typeof(T).Name)) return [];
        using var ownedClient = _database.OpenClient();
        return filter(_database.Query<T>(ownedClient)).ToList();
    }

    private List<T> ReadFromClient<T>(SqlSugarClient readClient, Func<ISugarQueryable<T>, ISugarQueryable<T>> filter)
        where T : class, new()
    {
        if (_database == null) return filter(readClient.Queryable<T>()).ToList();
        return _database.HasTable(typeof(T).Name) ? filter(_database.Query<T>(readClient)).ToList() : [];
    }

    internal (List<FlowNodeRecord> Records, List<FlowNodeMessage> Messages, FlowRunRecord? Run, List<FlowExecutionEvent> Events)
        GetRunDetails(int batchId, string? serialNumber, int? runRecordId = null, int? nodeRecordId = null,
            SqlSugarClient? readClient = null) =>
        ReadSnapshot(db => ReadRunDetails(db, batchId, serialNumber, runRecordId, nodeRecordId), ([], [], null, []), readClient);

    private SqlSugarClient? OpenAnalysisReadClient() => _database?.OpenClient() ?? FlowNodeRecordDataBaseHelper.OpenAnalysisReadClient();

    private T ReadSnapshot<T>(Func<SqlSugarClient, T> read, T unavailable, SqlSugarClient? readClient)
    {
        using var ownedClient = readClient == null ? OpenAnalysisReadClient() : null;
        readClient ??= ownedClient;
        if (readClient == null)
            return unavailable;

        var ado = readClient.Ado;
        ado.Open();
        // Keep all queries for one analysis view on the same SQLite snapshot.
        using var transaction = ((SqliteConnection)ado.Connection).BeginTransaction(deferred: true);
        ado.Transaction = transaction;
        try
        {
            return read(readClient);
        }
        finally
        {
            ado.Transaction = null;
        }
    }

    private (List<FlowNodeRecord> Records, List<FlowNodeMessage> Messages, FlowRunRecord? Run, List<FlowExecutionEvent> Events)
        ReadRunDetails(SqlSugarClient readClient, int batchId, string? serialNumber, int? runRecordId, int? nodeRecordId)
    {
        FlowRunRecord? run;
        List<FlowRunRecord>? matchingRuns = null;
        if (runRecordId is int exactId)
        {
            run = ReadJournal<FlowRunRecord>(
                q => FlowNodeRecordDataBaseHelper.SelectFlowRunPair(q, batchId, serialNumber)
                    .Where(row => row.Id == exactId).Take(1),
                readClient).FirstOrDefault();
            if (run == null)
                return ([], [], null, []);
        }
        else if (nodeRecordId is > 0)
        {
            matchingRuns = ReadJournal<FlowRunRecord>(
                q => FlowNodeRecordDataBaseHelper.SelectFlowRunPair(q, batchId, serialNumber), readClient);
            run = ResolveRunForNode(nodeRecordId.Value, matchingRuns, readClient);
        }
        else
            run = GetFlowRun(batchId, serialNumber, readClient);

        int[]? recordIds = null;
        if (run == null && matchingRuns is { Count: > 1 })
        {
            // The individual legacy node is still inspectable when its run cannot be proven.
            recordIds = [nodeRecordId!.Value];
        }
        else if (run != null)
        {
            bool needsOwnership = !run.BatchId.HasValue || matchingRuns is { Count: > 1 };
            if (!needsOwnership && matchingRuns == null)
            {
                needsOwnership = ReadJournal<FlowRunRecord>(q => FlowNodeRecordDataBaseHelper
                    .SelectFlowRunPair(q, batchId, serialNumber)
                    .Where(row => row.Id != run.Id).Take(1), readClient).Count != 0;
            }
            if (needsOwnership)
            {
                // Only a journal attempt can identify which of the shared legacy rows belongs to this run.
                recordIds = GetOwnedNodeRecordIds([run.Id], readClient).ToArray();
            }
        }

        List<FlowNodeRecord> records = [];
        List<FlowNodeMessage> messages = [];
        if (recordIds == null)
        {
            records = GetByRun(batchId, serialNumber, readClient);
            messages = GetMessagesByRun(batchId, serialNumber, readClient);
        }
        else if (recordIds.Length > 0)
        {
            records = ReadFromClient<FlowNodeRecord>(readClient,
                q => SelectRunRecords(q, batchId, serialNumber).Where(row => recordIds.Contains(row.Id)));
            messages = ReadFromClient<FlowNodeMessage>(readClient,
                q => SelectRunMessages(q, batchId, serialNumber).Where(row => row.NodeRecordId.HasValue && recordIds.Contains(row.NodeRecordId.Value)));
        }
        if (string.IsNullOrWhiteSpace(serialNumber))
        {
            records.RemoveAll(row => !string.IsNullOrWhiteSpace(row.SerialNumber));
            messages.RemoveAll(row => !string.IsNullOrWhiteSpace(row.SerialNumber));
        }
        List<FlowExecutionEvent> events = run == null ? [] : GetExecutionEvents(run.Id, readClient);
        return (records, messages, run, events);
    }

    private List<T> ReadJournal<T>(Func<ISugarQueryable<T>, ISugarQueryable<T>> filter, SqlSugarClient? readClient)
        where T : class, new()
        => Read(filter, () => FlowNodeRecordDataBaseHelper.ReadAnalysisJournal(filter), readClient);

    private FlowRunRecord? ResolveRunForNode(int nodeRecordId, List<FlowRunRecord> matchingRuns, SqlSugarClient? readClient)
    {
        if (matchingRuns.Count == 0)
            return null;
        if (matchingRuns.Count == 1 && matchingRuns[0].BatchId.HasValue)
            return matchingRuns[0];

        int[] matchingIds = matchingRuns.Select(run => run.Id).ToArray();
        int[] owners = ReadJournal<FlowNodeAttempt>(q => q.Where(row => matchingIds.Contains(row.RunRecordId)
                && row.LegacyNodeRecordId == nodeRecordId).Select(row => new FlowNodeAttempt { RunRecordId = row.RunRecordId }), readClient)
            .Select(row => row.RunRecordId).Distinct().ToArray();
        return owners.Length == 1 ? matchingRuns.Find(run => run.Id == owners[0]) : null;
    }

    private HashSet<int> GetOwnedNodeRecordIds(int[] runIds, SqlSugarClient? readClient)
    {
        if (runIds.Length == 0)
            return [];

        return ReadJournal<FlowNodeAttempt>(
            q => q.Where(row => runIds.Contains(row.RunRecordId) && row.LegacyNodeRecordId > 0)
                .Select(row => new FlowNodeAttempt { LegacyNodeRecordId = row.LegacyNodeRecordId }),
            readClient).Select(row => row.LegacyNodeRecordId!.Value).ToHashSet();
    }

    internal bool FlushPendingWrites(TimeSpan timeout) => IsReadOnly || FlowNodeRecordDataBaseHelper.FlushPendingWrites(timeout);
    internal List<FlowNodeRecord> GetByRun(int batchId, string? serialNumber, SqlSugarClient? readClient = null) => Read<FlowNodeRecord>(
        q => SelectRunRecords(q, batchId, serialNumber),
        () => FlowNodeRecordDataBaseHelper.GetByRun(batchId, serialNumber), readClient);
    private static ISugarQueryable<FlowNodeRecord> SelectRunRecords(ISugarQueryable<FlowNodeRecord> query, int batchId, string? serialNumber) =>
        query.Where(x => x.BatchId == batchId).WhereIF(!string.IsNullOrWhiteSpace(serialNumber), x => x.SerialNumber == serialNumber).OrderBy(x => x.StartTime);
    internal FlowNodeRecord? GetLatestRecord() => Read<FlowNodeRecord>(
        q => q.OrderByDescending(x => x.StartTime).Take(1), () => One(FlowNodeRecordDataBaseHelper.GetLatestRecord())).FirstOrDefault();
    internal FlowNodeRecord? GetLastByNodeId(string nodeId) => _database == null
        ? FlowNodeRecordDataBaseHelper.GetLastByNodeId(nodeId) : GetByNodeId(nodeId, 1).FirstOrDefault();
    internal List<FlowNodeRecord> GetByNodeId(string nodeId, int limit) => Read<FlowNodeRecord>(
        q => q.Where(x => x.NodeId == nodeId).OrderByDescending(x => x.StartTime).Take(limit), () => FlowNodeRecordDataBaseHelper.GetByNodeId(nodeId, limit));
    internal List<FlowRunRecord> GetRecentJournalRuns(int limit) => ReadJournal<FlowRunRecord>(
        q => q.Where(run => run.BatchId >= 0
                || (run.BatchId == null && (run.StartedTimeUtc != null || run.SnapshotId != null)))
            .OrderByDescending(run => run.CompletedTime).OrderByDescending(run => run.Id).Take(limit)
            .Select(run => new FlowRunRecord
            {
                Id = run.Id, BatchId = run.BatchId, SerialNumber = run.SerialNumber,
                StartedTimeUtc = run.StartedTimeUtc, CompletedTime = run.CompletedTime, SnapshotId = run.SnapshotId,
            }), null);

    internal List<FlowRunNavigationSummary> GetRecentRunSummaries(int batchLimit, CancellationToken cancellationToken)
        => ReadRunNavigation(db => FlowRunNavigationReader.ReadRecent(db, batchLimit, cancellationToken));

    internal List<FlowRunNavigationSummary> GetRunSummariesForFlowRuns(IReadOnlyList<FlowRunRecord> runs, CancellationToken cancellationToken)
    {
        FlowRunRecord[] namedRuns = runs.Where(run => !string.IsNullOrWhiteSpace(run.SerialNumber)).ToArray();
        if (namedRuns.Length == 0)
            return [];

        string[] serials = namedRuns.Select(run => run.SerialNumber!).Distinct(StringComparer.Ordinal).ToArray();
        // Runs with explicit batches cannot match a node run elsewhere. Legacy runs
        // still need every matching serial to find the latest node run.
        int[]? batchIds = namedRuns.Any(run => !run.BatchId.HasValue)
            ? null : namedRuns.Select(run => run.BatchId!.Value).Distinct().ToArray();
        return ReadRunNavigation(db => FlowRunNavigationReader.ReadBySerials(db, serials, batchIds, cancellationToken));
    }

    private List<FlowRunNavigationSummary> ReadRunNavigation(Func<SqlSugarClient, List<FlowRunNavigationSummary>> read)
    {
        if (_database == null)
            return FlowNodeRecordDataBaseHelper.ReadRunNavigation(read);
        using var db = _database.OpenClient();
        return read(db);
    }

    internal List<FlowNodeMessage> GetMessagesByRun(int batchId, string? serialNumber, SqlSugarClient? readClient = null) => Read<FlowNodeMessage>(
        q => SelectRunMessages(q, batchId, serialNumber),
        () => FlowNodeRecordDataBaseHelper.GetMessagesByRun(batchId, serialNumber), readClient);
    private static ISugarQueryable<FlowNodeMessage> SelectRunMessages(ISugarQueryable<FlowNodeMessage> query, int batchId, string? serialNumber) =>
        query.Where(x => x.BatchId == batchId).WhereIF(!string.IsNullOrWhiteSpace(serialNumber), x => x.SerialNumber == serialNumber).OrderBy(x => x.SendTime);
    internal List<FlowNodeMessage> GetHistoryMessagesByNodeId(string nodeId, IEnumerable<int> batchIds, SqlSugarClient? readClient = null)
    {
        int[] ids = batchIds.Distinct().ToArray();
        return Read<FlowNodeMessage>(q => q.Where(x => x.NodeId == nodeId && ids.Contains(x.BatchId)).OrderByDescending(x => x.SendTime),
            () => FlowNodeRecordDataBaseHelper.GetHistoryMessagesByNodeId(nodeId, ids), readClient);
    }
    internal FlowNodeMessagePayloads GetMessagePayloads(int id)
    {
        if (_database == null)
            return FlowNodeRecordDataBaseHelper.GetMessagePayloads(id);

        var (send, recv) = _database.ReadPayloadPair(FlowNodeMessagePayloadStorage.TableName, FlowNodeMessagePayloadStorage.IdColumnName, id,
            (FlowNodeMessagePayloadStorage.SendLegacyColumnName, FlowNodeMessagePayloadStorage.SendGzipColumnName),
            (FlowNodeMessagePayloadStorage.RecvLegacyColumnName, FlowNodeMessagePayloadStorage.RecvGzipColumnName));
        return new(send, recv);
    }
    internal FlowNodeComparisonHistory GetNodeComparisonHistory(FlowExecutionAnalysisSession session, FlowNodeRecord record,
        SqlSugarClient? readClient = null)
    {
        var currentOnly = new FlowNodeComparisonHistory([record], session.GetMessages(record), false);
        return string.IsNullOrWhiteSpace(record.NodeId)
            ? currentOnly
            : ReadSnapshot(db => ReadNodeComparisonHistory(session, record, db, currentOnly), currentOnly, readClient);
    }

    private FlowNodeComparisonHistory ReadNodeComparisonHistory(FlowExecutionAnalysisSession session, FlowNodeRecord record,
        SqlSugarClient readClient, FlowNodeComparisonHistory currentOnly)
    {
        FlowRunRecord? run = session.Run;
        if (run == null && !string.IsNullOrWhiteSpace(record.SerialNumber))
            run = GetUniqueLegacyFlowRun(record.SerialNumber, readClient);
        int? nodeBatchId = run?.NodeBatchId;
        bool isCurrentRun = run != null && (!nodeBatchId.HasValue || nodeBatchId == record.BatchId)
            && RunPair(record.BatchId, run.SerialNumber) == RunPair(record.BatchId, record.SerialNumber);
        var identity = !isCurrentRun ? default : new FlowIdentity(run!.TemplateId, run.FlowKey, run.FlowName);
        if (identity.IsEmpty)
            return currentOnly;

        // Keep Batch + SN together: batch numbers and SNs can each be reused.
        List<FlowRunRecord> runs = GetFlowRuns(identity, readClient);
        runs.Add(run!); // Include the opened run even when it is outside the recent-history limit.
        int[] batchIds = runs.Select(run => run.NodeBatchId).Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToArray();
        string[] legacySerials = runs.Where(item => !item.NodeBatchId.HasValue && !string.IsNullOrWhiteSpace(item.SerialNumber))
            .Select(item => item.SerialNumber!).Distinct(StringComparer.Ordinal).ToArray();
        List<FlowNodeRecord> records = Read<FlowNodeRecord>(
            q => FlowNodeRecordDataBaseHelper.SelectNodeRecordsForRuns(q, record.NodeId, batchIds, legacySerials),
            () => FlowNodeRecordDataBaseHelper.GetNodeRecordsForRuns(record.NodeId, batchIds, legacySerials), readClient);
        records.AddRange(session.Records.Where(item => item.NodeId == record.NodeId));
        FlowNodeRecord[] selectedRecords = FlowNodeComparisonHistory.SelectRunRecords(record.NodeId, runs, records);
        var (scopedPairs, ownedRecordIds) = GetHistoryOwnershipScope(selectedRecords, runs, readClient);
        if (scopedPairs.Contains(RunPair(record.BatchId, record.SerialNumber)) && !ownedRecordIds.Contains(record.Id))
            return currentOnly;

        selectedRecords = selectedRecords.Where(item => !scopedPairs.Contains(RunPair(item.BatchId, item.SerialNumber))
            || ownedRecordIds.Contains(item.Id)).ToArray();

        List<FlowNodeMessage> messages = GetHistoryMessagesByNodeId(record.NodeId, selectedRecords.Select(item => item.BatchId), readClient);
        messages.AddRange(session.Messages.Where(item => item.NodeId == record.NodeId));
        // A blank serial on a linked message is resolved against the admitted execution below.
        messages.RemoveAll(item => (!string.IsNullOrWhiteSpace(item.SerialNumber) || !item.NodeRecordId.HasValue)
            && scopedPairs.Contains(RunPair(item.BatchId, item.SerialNumber))
            && (item.NodeRecordId is not int id || !ownedRecordIds.Contains(id)));
        return FlowNodeComparisonHistory.FromSelectedRecords(record.NodeId, selectedRecords, messages);
    }

    private (HashSet<(int BatchId, string SerialNumber)> ScopedPairs, HashSet<int> OwnedRecordIds) GetHistoryOwnershipScope(
        IReadOnlyList<FlowNodeRecord> records, IReadOnlyList<FlowRunRecord> runs, SqlSugarClient readClient)
    {
        if (records.Count == 0)
            return ([], []);

        var candidatePairs = records.Select(row => RunPair(row.BatchId, row.SerialNumber)).ToHashSet();
        int[] candidateBatches = candidatePairs.Select(pair => pair.BatchId).Distinct().ToArray();
        bool includeUnbatched = candidateBatches.Contains(0);
        var flowRunIds = runs.Select(run => run.Id).ToHashSet();
        var scopedGroups = ReadJournal<FlowRunRecord>(q => q.Where(row =>
                (row.BatchId.HasValue && candidateBatches.Contains(row.BatchId.Value))
                || (includeUnbatched && row.BatchId == null && (row.StartedTimeUtc != null || row.SnapshotId != null)))
            .Select(row => new FlowRunRecord
            {
                Id = row.Id, BatchId = row.BatchId, SerialNumber = row.SerialNumber,
                StartedTimeUtc = row.StartedTimeUtc, SnapshotId = row.SnapshotId,
            }), readClient)
            .GroupBy(row => RunPair(row.NodeBatchId!.Value, row.SerialNumber))
            .Where(group => candidatePairs.Contains(group.Key)
                && (group.Key.BatchId == 0 || group.Count() > 1 || !flowRunIds.Contains(group.First().Id)))
            .ToArray();
        // A shared pair or an exact run from another flow takes precedence over a legacy SN match.
        int[] runIds = scopedGroups.SelectMany(group => group).Select(run => run.Id).Where(flowRunIds.Contains).ToArray();
        return (scopedGroups.Select(group => group.Key).ToHashSet(), GetOwnedNodeRecordIds(runIds, readClient));
    }

    internal FlowRunRecord? GetFlowRun(int batchId, string? serialNumber, SqlSugarClient? readClient = null) => Read<FlowRunRecord>(
        q => FlowNodeRecordDataBaseHelper.SelectFlowRun(q, batchId, serialNumber),
        () => One(FlowNodeRecordDataBaseHelper.GetFlowRun(batchId, serialNumber)), readClient).FirstOrDefault();
    internal List<FlowExecutionEvent> GetExecutionEvents(int runId, SqlSugarClient? readClient = null) => Read<FlowExecutionEvent>(
        q => q.Where(x => x.RunRecordId == runId).OrderBy(x => x.SequenceNo),
        () => FlowNodeRecordDataBaseHelper.GetExecutionEvents(runId), readClient);
    internal List<FlowRunRecord> GetSameFlowRuns(FlowExecutionAnalysisSession session)
    {
        FlowRunRecord? run = session.Run ?? GetUniqueLegacyFlowRun(session.SerialNumber);
        if (run == null)
            return [];
        var identity = new FlowIdentity(run.TemplateId, run.FlowKey, run.FlowName);
        if (identity.IsEmpty)
            return [];

        List<FlowRunRecord> runs = GetFlowRuns(identity);
        if (!runs.Any(candidate => candidate.Id == run.Id))
            runs.Add(run);
        return runs;
    }

    private FlowRunRecord? GetUniqueLegacyFlowRun(string? serialNumber, SqlSugarClient? readClient = null)
    {
        if (string.IsNullOrWhiteSpace(serialNumber))
            return null;

        List<FlowRunRecord> candidates = Read<FlowRunRecord>(
            q => FlowNodeRecordDataBaseHelper.SelectLegacyFlowRuns(q, serialNumber),
            () => FlowNodeRecordDataBaseHelper.GetLegacyFlowRuns(serialNumber), readClient);
        return candidates.Count == 1 ? candidates[0] : null;
    }
    internal List<FlowRunRecord> GetFlowRuns(FlowIdentity identity, SqlSugarClient? readClient = null) => Read<FlowRunRecord>(
        q => FlowNodeRecordDataBaseHelper.ApplyFlowIdentityFilter(q, identity)
            .OrderByDescending(x => x.CompletedTime).Take(500),
        () => FlowNodeRecordDataBaseHelper.GetFlowRuns(identity), readClient);

    private static List<T> One<T>(T? value) where T : class => value == null ? [] : [value];
}
