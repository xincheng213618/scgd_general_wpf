using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.PostProcess;
using FlowEngineLib;

namespace ColorVision.UI.Tests;

public sealed class FlowRunFinalizerTests
{
    [Fact]
    public async Task RequiredPostProcessFailureProducesFailedFinalResult()
    {
        var batch = new MeasureBatchModel { TId = 17 };
        var persistence = new RecordingPersistence();
        var finalizer = new FlowRunFinalizer(
            new StubPostProcessExecutor(
                Result(
                    "archive",
                    PostProcessFailurePolicy.Required,
                    PostProcessExecutionStatus.ReturnedFalse)),
            persistence);

        FlowRunFinalizedData result = await finalizer.FinalizeAsync(
            Request(FlowStatus.Completed, batch),
            journalScope: null);

        Assert.Equal(FlowFinalOutcome.Failed, result.FinalOutcome);
        Assert.Same(batch, persistence.RequiredFailureBatch);
        Assert.Equal(FlowStatus.Failed, persistence.FallbackStatus);
        Assert.Equal(1, persistence.FallbackCalls);
    }

    private static FlowRunFinalizationRequest Request(
        FlowStatus status,
        MeasureBatchModel? batch, string serialNumber = "SN-1")
    {
        return new FlowRunFinalizationRequest(
            new FlowRunResult("start", serialNumber, status, 123, "engine-result"),
            batch,
            "flow-a",
            123);
    }

    private static PostProcessExecutionResult Result(
        string name,
        PostProcessFailurePolicy policy,
        PostProcessExecutionStatus status)
    {
        DateTime now = DateTime.UtcNow;
        return new PostProcessExecutionResult(
            name,
            $"Tests.{name}",
            policy,
            status,
            $"{name}-message",
            now,
            now);
    }

    private sealed class StubPostProcessExecutor :
        IFlowPostProcessExecutor
    {
        private readonly IReadOnlyList<PostProcessExecutionResult> results;

        public StubPostProcessExecutor(
            params PostProcessExecutionResult[] results)
        {
            this.results = results;
        }

        public Task<IReadOnlyList<PostProcessExecutionResult>>
            ExecuteAsync(
                MeasureBatchModel batch,
                string flowName,
                string? flowKey)
        {
            return Task.FromResult(results);
        }
    }

    private sealed class RecordingPersistence :
        IFlowRunFinalizationPersistence
    {
        public MeasureBatchModel? RequiredFailureBatch { get; private set; }

        public FlowStatus? FallbackStatus { get; private set; }

        public int FallbackCalls { get; private set; }

        public void ApplyRequiredPostProcessFailure(
            MeasureBatchModel batch,
            IReadOnlyList<PostProcessExecutionResult>
                postProcessResults)
        {
            RequiredFailureBatch = batch;
        }

        public void RecordFallbackRun(FlowRunFinalizationRequest request, FlowStatus status)
        {
            FallbackStatus = status;
            FallbackCalls++;
        }
    }
}
