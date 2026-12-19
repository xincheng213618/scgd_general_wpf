using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing.PostProcess;
using ColorVision.Engine.FlowProcessing.Scheduling;
using FlowEngineLib;
using SqlSugar;

namespace ColorVision.UI.Tests;

public class FlowFinalizedExecutionApiTests
{
    [Fact]
    public void BatchResultCodesRoundTripWithoutRenumberingHistory()
    {
        using var db = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = "Data Source=:memory:", DbType = DbType.Sqlite,
            IsAutoCloseConnection = false, InitKeyType = InitKeyType.Attribute
        });
        db.Ado.ExecuteCommand("CREATE TABLE t_scgd_measure_batch (id INTEGER PRIMARY KEY, result_code INTEGER)");
        FlowStatus[] stored = [FlowStatus.Ready, FlowStatus.Runing, FlowStatus.Paused, FlowStatus.Failed,
            FlowStatus.Canceled, FlowStatus.OverTime, FlowStatus.Completed];
        for (int code = 0; code < stored.Length; code++)
        {
            db.Ado.ExecuteCommand($"INSERT INTO t_scgd_measure_batch (id, result_code) VALUES ({code}, {code})");
            var batch = db.Queryable<MeasureBatchModel>().Where(item => item.Id == code)
                .Select(item => new MeasureBatchModel { FlowStatus = item.FlowStatus }).Single();
            Assert.Equal(stored[code], batch.FlowStatus);
            Assert.Equal(code, (int)batch.FlowStatus);
            int next = (code + 1) % stored.Length;
            batch.FlowStatus = stored[next];
            db.Updateable(batch).UpdateColumns(item => item.FlowStatus).Where(item => item.Id == code).ExecuteCommand();
            Assert.Equal(next, db.Ado.GetInt($"SELECT result_code FROM t_scgd_measure_batch WHERE id = {code}"));
        }
    }

    [Theory]
    [InlineData(FlowFinalOutcome.Succeeded, true)]
    [InlineData(FlowFinalOutcome.SucceededWithWarnings, true)]
    [InlineData(FlowFinalOutcome.Failed, false)]
    public void FlowJobUsesFinalOutcomeForSuccess(
        FlowFinalOutcome outcome,
        bool expectedSuccess)
    {
        FlowRunFinalizedData finalized = CreateFinalizedData(outcome);
        FlowJobResult result = FlowJob.CreateJobResult(finalized);

        Assert.Equal(expectedSuccess, finalized.Succeeded);
        Assert.Equal(expectedSuccess, result.Success);
        Assert.Equal(outcome.ToString(), result.Status);
    }

    [Fact]
    public void RequiredPostProcessFailureIsVisibleInFlowJobResult()
    {
        DateTime now = DateTime.UtcNow;
        var requiredFailure = new PostProcessExecutionResult(
            "archive",
            "Test.ArchiveProcessor",
            PostProcessFailurePolicy.Required,
            PostProcessExecutionStatus.ReturnedFalse,
            "处理器返回 false。",
            now,
            now);
        var finalizedData = new FlowRunFinalizedData(
            CreateEngineResult(),
            FlowFinalOutcome.Failed,
            [requiredFailure],
            now);

        FlowJobResult result = FlowJob.CreateJobResult(finalizedData);

        Assert.False(result.Success);
        Assert.Contains("archive", result.Message, StringComparison.Ordinal);
        Assert.Contains("处理器返回 false。", result.Message, StringComparison.Ordinal);
    }

    private static FlowRunFinalizedData CreateFinalizedData(FlowFinalOutcome outcome)
    {
        return new FlowRunFinalizedData(
            CreateEngineResult(),
            outcome,
            Array.Empty<PostProcessExecutionResult>(),
            DateTime.UtcNow);
    }

    private static FlowRunResult CreateEngineResult() =>
        new("start", "SN-1", FlowStatus.Completed, 123, "engine result");
}
