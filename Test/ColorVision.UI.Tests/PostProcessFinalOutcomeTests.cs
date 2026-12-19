using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing.PostProcess;
using FlowEngineLib;

namespace ColorVision.UI.Tests;

public class PostProcessFinalOutcomeTests
{
    [Fact]
    public async Task WarningFailureProducesSucceededWithWarnings()
    {
        IReadOnlyList<PostProcessExecutionResult> results = await RunAsync(
            Meta("warning", PostProcessFailurePolicy.Warning, new StubPostProcessor(() => false)));

        FlowFinalOutcome outcome = FlowFinalOutcomeResolver.Resolve(
            new FlowRunResult("start", "SN-1", FlowStatus.Completed, 0, string.Empty),
            results);

        Assert.Equal(FlowFinalOutcome.SucceededWithWarnings, outcome);
        PostProcessExecutionResult result = Assert.Single(results);
        Assert.Equal(PostProcessExecutionStatus.ReturnedFalse, result.Status);
        Assert.False(result.Succeeded);
    }

    private static Task<IReadOnlyList<PostProcessExecutionResult>> RunAsync(params PostProcessMeta[] metas)
    {
        return PostProcessExecutionRunner.ExecuteAsync(
            metas,
            new PostProcessContext(new PostProcessConfig())
            {
                Batch = new MeasureBatchModel(),
                FlowName = "flow"
            });
    }

    private static PostProcessMeta Meta(
        string name,
        PostProcessFailurePolicy failurePolicy,
        IPostProcessor processor)
    {
        return new PostProcessMeta
        {
            Name = name,
            TemplateName = "flow",
            FailurePolicy = failurePolicy,
            PostProcessor = processor
        };
    }

    private sealed class StubPostProcessor : IPostProcessor
    {
        private readonly Func<bool> _process;

        public StubPostProcessor(Func<bool> process)
        {
            _process = process;
        }

        public bool Process(PostProcessContext ctx)
        {
            return _process();
        }
    }
}
