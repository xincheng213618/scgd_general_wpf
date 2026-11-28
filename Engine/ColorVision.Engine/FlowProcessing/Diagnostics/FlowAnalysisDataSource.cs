using ColorVision.Database;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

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
        if (_database == null) return live();
        string table = typeof(T).Name;
        if (!_database.HasTable(table)) return [];
        using var ownedClient = readClient == null ? _database.OpenClient() : null;
        return filter(_database.Query<T>(readClient ?? ownedClient!)).ToList();
    }

    internal (List<FlowNodeRecord> Records, List<FlowNodeMessage> Messages, FlowRunRecord? Run, List<FlowExecutionEvent> Events)
        GetRunDetails(int batchId, string? serialNumber, int? runRecordId = null, int? nodeRecordId = null)
    {
        // Share the offline connection for this page load while retaining each query's existing scope.
        using var readClient = _database?.OpenClient();
        FlowRunRecord? run;
        List<FlowRunRecord>? matchingRuns = null;
        if (runRecordId is int exactId)
        {
            run = ReadJournal<FlowRunRecord>(
                q => FlowNodeRecordDataBaseHelper.SelectFlowRunPair(q, batchId, serialNumber, includeUnbatched: true)
                    .Where(row => row.Id == exactId).Take(1),
                readClient).FirstOrDefault();
            if (run == null)
                return ([], [], null, []);
        }
        else if (nodeRecordId is > 0)
        {
            matchingRuns = ReadJournal<FlowRunRecord>(
                q => FlowNodeRecordDataBaseHelper.SelectFlowRunPair(q, batchId, serialNumber, includeUnbatched: true), readClient);
            run = ResolveRunForNode(nodeRecordId.Value, matchingRuns, readClient);
        }
        else
            run = GetFlowRun(batchId, serialNumber, readClient);

        List<FlowNodeRecord> records = GetByRun(batchId, serialNumber, readClient);
        List<FlowNodeMessage> messages = GetMessagesByRun(batchId, serialNumber, readClient);
        if (run == null && matchingRuns is { Count: > 1 })
        {
            // The individual legacy node is still inspectable when its run cannot be proven.
            records.RemoveAll(row => row.Id != nodeRecordId);
            messages.RemoveAll(row => row.NodeRecordId != nodeRecordId);
        }
        else if (run != null && (runRecordId.HasValue || matchingRuns != null) && (records.Count != 0 || messages.Count != 0))
        {
            bool needsOwnership = !run.BatchId.HasValue || matchingRuns is { Count: > 1 };
            if (!needsOwnership && matchingRuns == null)
            {
                needsOwnership = ReadJournal<FlowRunRecord>(q => FlowNodeRecordDataBaseHelper
                    .SelectFlowRunPair(q, batchId, serialNumber, includeUnbatched: true)
                    .Where(row => row.Id != run.Id).Take(1), readClient).Count != 0;
            }
            if (needsOwnership)
            {
                // Only a journal attempt can identify which of the shared legacy rows belongs to this run.
                var ownedRecords = GetOwnedNodeRecordIds([run.Id], readClient);
                records.RemoveAll(row => !ownedRecords.Contains(row.Id));
                messages.RemoveAll(row => row.NodeRecordId is not int recordId || !ownedRecords.Contains(recordId));
            }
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
        q => q.Where(x => x.BatchId == batchId).WhereIF(!string.IsNullOrWhiteSpace(serialNumber), x => x.SerialNumber == serialNumber).OrderBy(x => x.StartTime),
        () => FlowNodeRecordDataBaseHelper.GetByRun(batchId, serialNumber), readClient);
    internal FlowNodeRecord? GetLatestRecord() => Read<FlowNodeRecord>(
        q => q.OrderByDescending(x => x.StartTime).Take(1), () => One(FlowNodeRecordDataBaseHelper.GetLatestRecord())).FirstOrDefault();
    internal FlowNodeRecord? GetLastByNodeId(string nodeId) => _database == null
        ? FlowNodeRecordDataBaseHelper.GetLastByNodeId(nodeId) : GetByNodeId(nodeId, 1).FirstOrDefault();
    internal List<FlowNodeRecord> GetByNodeId(string nodeId, int limit) => Read<FlowNodeRecord>(
        q => q.Where(x => x.NodeId == nodeId).OrderByDescending(x => x.StartTime).Take(limit), () => FlowNodeRecordDataBaseHelper.GetByNodeId(nodeId, limit));
    internal List<FlowRunRecord> GetRecentJournalRuns(int limit) => ReadJournal<FlowRunRecord>(
        q => q.Where(run => run.BatchId > 0)
            .OrderByDescending(run => run.CompletedTime).OrderByDescending(run => run.Id).Take(limit)
            .Select(run => new FlowRunRecord
            {
                Id = run.Id, BatchId = run.BatchId, SerialNumber = run.SerialNumber,
                StartedTimeUtc = run.StartedTimeUtc, CompletedTime = run.CompletedTime,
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
        q => q.Where(x => x.BatchId == batchId).WhereIF(!string.IsNullOrWhiteSpace(serialNumber), x => x.SerialNumber == serialNumber).OrderBy(x => x.SendTime),
        () => FlowNodeRecordDataBaseHelper.GetMessagesByRun(batchId, serialNumber), readClient);
    internal List<FlowNodeMessage> GetHistoryMessagesByNodeId(string nodeId, IEnumerable<int> batchIds)
    {
        int[] ids = batchIds.Distinct().ToArray();
        return Read<FlowNodeMessage>(q => q.Where(x => x.NodeId == nodeId && ids.Contains(x.BatchId)).OrderByDescending(x => x.SendTime),
            () => FlowNodeRecordDataBaseHelper.GetHistoryMessagesByNodeId(nodeId, ids));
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
    internal FlowNodeComparisonHistory GetNodeComparisonHistory(FlowExecutionAnalysisSession session, FlowNodeRecord record)
    {
        FlowRunRecord? run = session.Run;
        if (run == null && !string.IsNullOrWhiteSpace(record.SerialNumber))
            run = GetUniqueLegacyFlowRun(record.SerialNumber);
        bool isCurrentRun = run != null && (!run.BatchId.HasValue || run.BatchId == record.BatchId)
            && string.Equals(run.SerialNumber ?? string.Empty, record.SerialNumber ?? string.Empty, StringComparison.Ordinal);
        var identity = !isCurrentRun ? default : new FlowIdentity(run!.TemplateId, run.FlowKey, run.FlowName);
        if (identity.IsEmpty || string.IsNullOrWhiteSpace(record.NodeId))
            return new([record], session.GetMessages(record), false);

        // Keep Batch + SN together: batch numbers and SNs can each be reused.
        List<FlowRunRecord> runs = GetFlowRuns(identity);
        runs.Add(run!); // Include the opened run even when it is outside the recent-history limit.
        int[] batchIds = runs.Where(item => item.BatchId.HasValue).Select(item => item.BatchId!.Value).Distinct().ToArray();
        string[] legacySerials = runs.Where(item => !item.BatchId.HasValue && !string.IsNullOrWhiteSpace(item.SerialNumber))
            .Select(item => item.SerialNumber!).Distinct(StringComparer.Ordinal).ToArray();
        List<FlowNodeRecord> records = Read<FlowNodeRecord>(
            q => FlowNodeRecordDataBaseHelper.SelectNodeRecordsForRuns(q, record.NodeId, batchIds, legacySerials),
            () => FlowNodeRecordDataBaseHelper.GetNodeRecordsForRuns(record.NodeId, batchIds, legacySerials));
        records.AddRange(session.Records.Where(item => item.NodeId == record.NodeId));
        FlowNodeRecord[] selectedRecords = FlowNodeComparisonHistory.SelectRunRecords(record.NodeId, runs, records);
        var ambiguousPairs = GetAmbiguousHistoryPairs(selectedRecords, runs, out HashSet<int> ownedRecordIds);
        selectedRecords = selectedRecords.Where(item => !ambiguousPairs.Contains(RunPair(item.BatchId, item.SerialNumber))
            || ownedRecordIds.Contains(item.Id)).ToArray();

        List<FlowNodeMessage> messages = GetHistoryMessagesByNodeId(record.NodeId, selectedRecords.Select(item => item.BatchId));
        messages.AddRange(session.Messages.Where(item => item.NodeId == record.NodeId));
        messages.RemoveAll(item => ambiguousPairs.Contains(RunPair(item.BatchId, item.SerialNumber))
            && (item.NodeRecordId is not int id || !ownedRecordIds.Contains(id)));
        return FlowNodeComparisonHistory.FromSelectedRecords(record.NodeId, selectedRecords, messages);
    }

    private HashSet<(int BatchId, string SerialNumber)> GetAmbiguousHistoryPairs(
        IReadOnlyList<FlowNodeRecord> records, IReadOnlyList<FlowRunRecord> runs, out HashSet<int> ownedRecordIds)
    {
        ownedRecordIds = [];
        if (records.Count == 0)
            return [];

        var candidatePairs = records.Select(row => RunPair(row.BatchId, row.SerialNumber)).ToHashSet();
        int[] candidateBatches = candidatePairs.Select(pair => pair.BatchId).Distinct().ToArray();
        using var readClient = _database?.OpenClient();
        var ambiguousPairs = ReadJournal<FlowRunRecord>(q => q
                .Where(row => row.BatchId.HasValue && candidateBatches.Contains(row.BatchId.Value))
                .Select(row => new FlowRunRecord { BatchId = row.BatchId, SerialNumber = row.SerialNumber }), readClient)
            .Select(row => RunPair(row.BatchId!.Value, row.SerialNumber))
            .Where(candidatePairs.Contains)
            .GroupBy(pair => pair).Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet();
        // A shared batch/SN alone cannot associate a node or a message with this flow.
        int[] runIds = runs.Where(run => run.Id > 0 && run.BatchId is int batchId
                && ambiguousPairs.Contains(RunPair(batchId, run.SerialNumber)))
            .Select(run => run.Id).Distinct().ToArray();
        ownedRecordIds = GetOwnedNodeRecordIds(runIds, readClient);
        return ambiguousPairs;
    }

    private static (int BatchId, string SerialNumber) RunPair(int batchId, string? serialNumber)
        => (batchId, string.IsNullOrWhiteSpace(serialNumber) ? string.Empty : serialNumber);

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
        return identity.IsEmpty ? [] : GetFlowRuns(identity);
    }

    private FlowRunRecord? GetUniqueLegacyFlowRun(string? serialNumber)
    {
        if (string.IsNullOrWhiteSpace(serialNumber))
            return null;

        List<FlowRunRecord> candidates = Read<FlowRunRecord>(
            q => FlowNodeRecordDataBaseHelper.SelectLegacyFlowRuns(q, serialNumber),
            () => FlowNodeRecordDataBaseHelper.GetLegacyFlowRuns(serialNumber));
        return candidates.Count == 1 ? candidates[0] : null;
    }
    internal List<FlowRunRecord> GetFlowRuns(FlowIdentity identity) => Read<FlowRunRecord>(
        q => FlowNodeRecordDataBaseHelper.ApplyFlowIdentityFilter(q, identity)
            .OrderByDescending(x => x.CompletedTime).Take(500),
        () => FlowNodeRecordDataBaseHelper.GetFlowRuns(identity));

    private static List<T> One<T>(T? value) where T : class => value == null ? [] : [value];
}
