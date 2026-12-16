using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using FlowEngineLib;
using SqlSugar;

namespace ProjectARVRPro;

internal sealed class ArvrFlowBatchReceipt
{
    private Task<FlowEngineRun>? _start;
    private bool _userStopRequested;

    internal ArvrFlowBatchReceipt(MeasureBatchModel batch, Func<SqlSugarClient> openDatabase)
    {
        if (batch.Id <= 0 || string.IsNullOrWhiteSpace(batch.Code))
            throw new InvalidOperationException("创建 ARVR 流程批次未返回有效的批次 ID 和批次号。");

        Batch = batch;
        BatchId = batch.Id;
        Code = batch.Code;
        OpenDatabase = openDatabase;
    }

    internal MeasureBatchModel Batch { get; }
    internal int BatchId { get; }
    internal string Code { get; }
    internal Func<SqlSugarClient> OpenDatabase { get; }

    internal static ArvrFlowBatchReceipt Insert(MeasureBatchModel batch) =>
        new(batch, BatchResultMasterDao.Instance.InsertForFlow(batch));

    internal Task<FlowEngineRun> StartAsync(FlowEngineControl engine, TimeSpan? executionTimeout = null, CancellationToken cancellationToken = default)
    {
        if (_start != null)
            throw new InvalidOperationException("该 ARVR 流程批次已经启动。");
        return _start = engine.StartMeasurementAsync(engine.GetStartNodeName(), Code, Batch, executionTimeout, cancellationToken);
    }

    internal async Task<FlowControlData> AwaitCompletionAsync(FlowEngineRun run)
    {
        // Even an immediately completed flow must let the dispatcher leave the start guard first.
        var terminal = await run.Completion.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.ForceYielding);
        if (!string.Equals(terminal.SerialNumber, Code, StringComparison.Ordinal))
            throw new InvalidOperationException("流程终态与当前 ARVR 批次号不匹配。");
        return ToFlowResult(terminal);
    }

    internal void RequestUserStop(FlowEngineControl engine)
    {
        _userStopRequested = true;
        engine.Stop();
    }

    private FlowControlData ToFlowResult(FlowEngineEventArgs terminal)
    {
        FlowControlData result = FlowControlData.FromEngine(terminal);
        return result.FlowStatus == FlowStatus.Canceled
            ? result with { Message = _userStopRequested ? "用户停止测试" : "测试已取消" }
            : result;
    }

    internal async Task<FlowControlData?> StopAsync(FlowEngineControl engine)
    {
        if (_start == null)
            return null;

        FlowEngineRun? accepted = _start.IsCompletedSuccessfully ? await _start.ConfigureAwait(false) : null;
        FlowEngineEventArgs? result = accepted?.Completion.IsCompletedSuccessfully == true
            ? await accepted.Completion.ConfigureAwait(false)
            : engine.Stop();
        if (result == null && !_start.IsFaulted && !_start.IsCanceled)
        {
            // The engine can release a finished run before the outer completion task is published.
            FlowEngineRun run = await _start.ConfigureAwait(false);
            result = await run.Completion.ConfigureAwait(false);
        }
        return result != null && string.Equals(result.SerialNumber, Code, StringComparison.Ordinal)
            ? ToFlowResult(result)
            : null;
    }

    internal void SetOutcome(FlowControlData outcome, long elapsedMilliseconds)
    {
        Batch.TotalTime = (int)Math.Clamp(elapsedMilliseconds, 0L, int.MaxValue);
        Batch.FlowStatus = outcome.FlowStatus;
        Batch.Result = outcome.Message ?? outcome.FlowStatus.ToString();
    }

    internal void WriteOutcome()
    {
        using var db = OpenDatabase();
        var status = Batch.FlowStatus;
        int duration = Batch.TotalTime;
        string? outcome = Batch.Result;
        int updated = DatabaseCommandTiming.Execute(db, "ARVR.FinalizeBatch",
            () => db.Updateable<MeasureBatchModel>()
                .SetColumns(batch => new MeasureBatchModel { FlowStatus = status, TotalTime = duration, Result = outcome })
                .Where(batch => batch.Id == BatchId && batch.Code == Code).ExecuteCommand(), Code);
        if (updated != 1)
            throw new InvalidOperationException($"找不到可回写的 ARVR 流程批次：{BatchId}。");
    }
}
