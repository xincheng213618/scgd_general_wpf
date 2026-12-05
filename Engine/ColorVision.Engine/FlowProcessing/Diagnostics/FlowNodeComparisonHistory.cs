using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.Engine.FlowProcessing.Diagnostics;

internal sealed record FlowNodeComparisonHistory(
    IReadOnlyList<FlowNodeRecord> Records,
    IReadOnlyList<FlowNodeMessage> Messages,
    bool HasFlowIdentity)
{
    internal static (int BatchId, string SerialNumber) RunPair(int batchId, string? serialNumber)
        => (batchId, string.IsNullOrWhiteSpace(serialNumber) ? string.Empty : serialNumber);

    internal static FlowNodeRecord[] SelectRunRecords(string nodeId, IEnumerable<FlowRunRecord> runs,
        IEnumerable<FlowNodeRecord> records)
    {
        var runKeys = runs.Where(run => run.NodeBatchId.HasValue)
            .Select(run => RunPair(run.NodeBatchId!.Value, run.SerialNumber)).ToHashSet();
        var legacySerials = runs.Where(run => !run.NodeBatchId.HasValue && !string.IsNullOrWhiteSpace(run.SerialNumber))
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
        var selectedExecutions = selectedRecords.Where(record => record.Id > 0)
            .Select(record => (record.BatchId, record.Id)).ToHashSet();
        var selectedMessages = messages.Where(message => message.NodeId == nodeId
                && (string.IsNullOrWhiteSpace(message.SerialNumber) && message.NodeRecordId is int recordId
                    ? selectedExecutions.Contains((message.BatchId, recordId))
                    : selectedKeys.Contains(RunPair(message.BatchId, message.SerialNumber))))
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
    private DateTime Time => Message?.SendTime ?? Record.StartTime;

    public int BatchId => Record.BatchId;
    public string SerialNumber => Record.SerialNumber ?? string.Empty;
    public string TimeText => Time.ToString("yyyy/MM/dd HH:mm:ss.fff");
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

    internal bool MatchesSearch(string search)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (MessageId.Contains(search, comparison) || StatusText.Contains(search, comparison))
            return true;

        // Search the complete label so queries can span the separators between fields.
        Span<char> label = stackalloc char[256];
        return label.TryWrite($"Batch {BatchId} · {Time:yyyy/MM/dd HH:mm:ss.fff} · {EventName} · SN {SerialNumber}", out int length)
            ? label[..length].Contains(search, comparison)
            : Label.Contains(search, comparison);
    }
}
