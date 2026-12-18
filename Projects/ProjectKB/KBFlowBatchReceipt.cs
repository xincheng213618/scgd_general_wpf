using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using FlowEngineLib;
using ProjectKB.Modbus;
using SqlSugar;

namespace ProjectKB;

internal sealed class KBFlowBatchReceipt
{
    private readonly MeasureBatchModel _batch;
    private readonly Func<SqlSugarClient> _openDatabase;
    private int _completionClaimed;

    internal KBFlowBatchReceipt(MeasureBatchModel batch, Func<SqlSugarClient> openDatabase, ModbusStation? station = null)
    {
        if (batch.Id <= 0 || string.IsNullOrWhiteSpace(batch.Code))
            throw new InvalidOperationException("创建键盘检测流程批次未返回有效的批次 ID 和批次号。");

        _batch = batch;
        _openDatabase = openDatabase;
        BatchId = batch.Id;
        Code = batch.Code;
        Source = new(openDatabase, BatchId, Code);
        Station = station;
    }

    internal int BatchId { get; }
    internal string Code { get; }
    internal KBFlowResultSource Source { get; }
    internal ModbusStation? Station { get; }

    internal bool TryClaimCompletion(string? code) =>
        string.Equals(Code, code, StringComparison.Ordinal) && Interlocked.Exchange(ref _completionClaimed, 1) == 0;

    internal static KBFlowBatchReceipt Insert(MeasureBatchModel batch, ModbusStation station) =>
        new(batch, BatchResultMasterDao.Instance.InsertForFlow(batch), station);

    internal Task<FlowEngineRun> StartAsync(FlowEngineControl engine, CancellationToken cancellationToken) =>
        engine.StartMeasurementAsync(engine.GetStartNodeName(), Code, _batch, cancellationToken: cancellationToken);

    internal void WriteOutcome(FlowStatus status, long elapsedMilliseconds, string? outcome)
    {
        using var db = _openDatabase();
        int duration = (int)Math.Clamp(elapsedMilliseconds, 0, int.MaxValue);
        int updated = db.Updateable<MeasureBatchModel>()
            .SetColumns(batch => new MeasureBatchModel { FlowStatus = status, TotalTime = duration, Result = outcome })
            .Where(batch => batch.Id == BatchId && batch.Code == Code)
            .ExecuteCommand();
        if (updated != 1)
            throw new InvalidOperationException($"找不到可回写的键盘检测流程批次：{BatchId}。");
    }
}
