using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing.PostProcess;
using FlowEngineLib;
using Newtonsoft.Json;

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

    [Fact]
    public async Task RequiredFailureProducesFailed()
    {
        IReadOnlyList<PostProcessExecutionResult> results = await RunAsync(
            Meta("required", PostProcessFailurePolicy.Required, new StubPostProcessor(() => false)));

        FlowFinalOutcome outcome = FlowFinalOutcomeResolver.Resolve(
            new FlowRunResult("start", "SN-1", FlowStatus.Completed, 0, string.Empty),
            results);

        Assert.Equal(FlowFinalOutcome.Failed, outcome);
    }

    [Theory]
    [InlineData(FlowStatus.Failed, FlowFinalOutcome.Failed)]
    [InlineData(FlowStatus.Canceled, FlowFinalOutcome.Canceled)]
    [InlineData(FlowStatus.OverTime, FlowFinalOutcome.TimedOut)]
    public async Task RequiredPostProcessFailureDoesNotHideEngineTerminalOutcome(
        FlowStatus engineStatus,
        FlowFinalOutcome expectedOutcome)
    {
        IReadOnlyList<PostProcessExecutionResult> results = await RunAsync(
            Meta(
                "required",
                PostProcessFailurePolicy.Required,
                new StubPostProcessor(() => false)));

        FlowFinalOutcome outcome = FlowFinalOutcomeResolver.Resolve(
            new FlowRunResult("start", "SN-1", engineStatus, 0, string.Empty),
            results);

        Assert.Equal(expectedOutcome, outcome);
    }

    [Fact]
    public async Task RunnerRecordsFalseAndExceptionAndContinuesInOrder()
    {
        int finalStepRuns = 0;
        IReadOnlyList<PostProcessExecutionResult> results = await RunAsync(
            Meta("first", PostProcessFailurePolicy.Warning, new StubPostProcessor(() => false)),
            Meta(
                "second",
                PostProcessFailurePolicy.Required,
                new StubPostProcessor(() => throw new InvalidOperationException("boom"))),
            Meta(
                "third",
                PostProcessFailurePolicy.Warning,
                new StubPostProcessor(() =>
                {
                    finalStepRuns++;
                    return true;
                })));

        Assert.Collection(
            results,
            result =>
            {
                Assert.Equal("first", result.Name);
                Assert.Equal(PostProcessExecutionStatus.ReturnedFalse, result.Status);
            },
            result =>
            {
                Assert.Equal("second", result.Name);
                Assert.Equal(PostProcessExecutionStatus.ThrewException, result.Status);
                Assert.Equal("boom", result.Message);
            },
            result =>
            {
                Assert.Equal("third", result.Name);
                Assert.Equal(PostProcessExecutionStatus.Succeeded, result.Status);
            });
        Assert.Equal(1, finalStepRuns);
    }

    [Fact]
    public void LegacyPersistenceWithoutFailurePolicyDefaultsToWarning()
    {
        const string json =
            """
            {
              "Name": "legacy",
              "TemplateName": "flow",
              "ProcessTypeFullName": "Legacy.Processor",
              "ConfigJson": "{}",
              "Tag": ""
            }
            """;

        PostProcessPersist? persisted = JsonConvert.DeserializeObject<PostProcessPersist>(json);

        Assert.NotNull(persisted);
        Assert.Equal(PostProcessFailurePolicy.Warning, persisted.FailurePolicy);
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
