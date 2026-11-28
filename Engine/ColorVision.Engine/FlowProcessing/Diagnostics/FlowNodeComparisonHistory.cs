using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.Engine.FlowProcessing.Diagnostics;

internal sealed record FlowNodeComparisonHistory(
    IReadOnlyList<FlowNodeRecord> Records,
    IReadOnlyList<FlowNodeMessage> Messages,
    bool HasFlowIdentity)
{
    // Shared journal runs without a business batch use zero on legacy node rows.
    // A pre-journal summary has no such mapping and can only fall back to SN.
    internal static int? GetNodeBatchId(FlowRunRecord run) => run.BatchId
        ?? (run.StartedTimeUtc.HasValue || run.SnapshotId.HasValue ? 0 : (int?)null);

    internal static (int BatchId, string SerialNumber) RunPair(int batchId, string? serialNumber)
        => (batchId, string.IsNullOrWhiteSpace(serialNumber) ? string.Empty : serialNumber);

    internal static FlowNodeRecord[] SelectRunRecords(string nodeId, IEnumerable<FlowRunRecord> runs,
        IEnumerable<FlowNodeRecord> records)
    {
        var runKeys = runs.Where(run => GetNodeBatchId(run).HasValue)
            .Select(run => RunPair(GetNodeBatchId(run)!.Value, run.SerialNumber)).ToHashSet();
        var legacySerials = runs.Where(run => !GetNodeBatchId(run).HasValue && !string.IsNullOrWhiteSpace(run.SerialNumber))
            .Select(run => run.SerialNumber!).ToHashSet(StringComparer.Ordinal);
        return records.Where(record => record.NodeId == nodeId
                && (runKeys.Contains(RunPair(record.BatchId, record.SerialNumber))
                    || legacySerials.Contains(record.SerialNumber ?? string.Empty)))
            .DistinctBy(record => (record.Id, record.BatchId, record.SerialNumber, record.StartTime))
            .OrderByDescending(record => record.StartTime).ThenByDescending(record => record.Id).ToArray();
    }

    internal static FlowNodeComparisonHistory FromSelectedRecords(string nodeId, IReadOnlyList<FlowNodeRecord> selectedRecords,
        IEnumerable<FlowNodeMessage> messages)
    {
        var selectedKeys = selectedRecords.Select(record => RunPair(record.BatchId, record.SerialNumber)).ToHashSet();
        var selectedMessages = messages.Where(message => message.NodeId == nodeId
                && selectedKeys.Contains(RunPair(message.BatchId, message.SerialNumber)))
            .DistinctBy(message => (message.Id, message.BatchId, message.SerialNumber, message.MsgId, message.SendTime))
            .ToArray();
        return new(selectedRecords, selectedMessages, true);
    }

    internal IReadOnlyList<FlowNodeComparisonRow> BuildRows()
    {
        var rows = new List<FlowNodeComparisonRow>();
        var messageLookup = new FlowExecutionAnalysisPresentation.NodeMessageLookup(Records, Messages);
        foreach (FlowNodeRecord record in Records)
        {
            IReadOnlyList<FlowNodeMessage> messages = messageLookup.GetMessages(record);
            if (messages.Count == 0)
                rows.Add(new(record, null));
            else
                rows.AddRange(messages.Select(message => new FlowNodeComparisonRow(record, message)));
        }
        return rows;
    }
}

internal sealed record FlowNodeComparisonRow(FlowNodeRecord Record, FlowNodeMessage? Message)
{
    public int BatchId => Record.BatchId;
    public string SerialNumber => Record.SerialNumber ?? string.Empty;
    public string TimeText => (Message?.SendTime ?? Record.StartTime).ToString("yyyy/MM/dd HH:mm:ss.fff");
    public string EventName => Message?.EventName ?? "—";
    public string MessageId => Message?.MsgId ?? "—";
    public string DurationText => Record.EndTime.HasValue
        && Message?.State != FlowMessageState.Timeout && Message?.StatusCode != -2
        ? FlowExecutionAnalysisPresentation.FormatDuration(Record.ElapsedMs) : "—";
    public string StateText => Message == null ? EngineLocalization.Get("无消息记录")
        : EngineLocalization.Get(Message.State switch
        {
            FlowMessageState.Success => "成功",
            FlowMessageState.Fail => "失败",
            FlowMessageState.Timeout => "超时",
            FlowMessageState.Canceled => "已取消",
            FlowMessageState.Sent => "已发送",
            _ => "等待"
        });
    public string StatusText => Message?.StatusMessage ?? string.Empty;
    public string Label => $"Batch {BatchId} · {TimeText} · {EventName} · SN {SerialNumber}";
}
