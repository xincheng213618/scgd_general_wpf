using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing.PostProcess;
using ColorVision.FileIO;
using Conoscope.ApplicationServices.Capture;
using FlowEngineLib;
using System.IO;
using System.Reflection;

namespace Conoscope.Tests;

public sealed class FlowCaptureSelectionTests
{
    [Theory]
    [InlineData(FlowStatus.Completed, FlowFinalOutcome.Succeeded, true)]
    [InlineData(FlowStatus.Failed, FlowFinalOutcome.Failed, false)]
    [InlineData(FlowStatus.OverTime, FlowFinalOutcome.TimedOut, false)]
    [InlineData(FlowStatus.Canceled, FlowFinalOutcome.Canceled, false)]
    public async Task OnlySuccessfulSessionsLookUpTheirOwnCapture(FlowStatus status, FlowFinalOutcome outcome, bool expected)
    {
        var engine = new FlowRunResult("start", "capture-1", status, 17, "result");
        var session = new FlowRunFinalizedData(engine, outcome, [], DateTime.UtcNow);
        var path = await ConoscopeCaptureWorkflow.ResolveFlowFileAsync(session, result =>
        {
            Assert.True(expected);
            Assert.Same(engine, result);
            return Task.FromResult<string?>("capture.cvcie");
        });

        Assert.Equal(expected ? "capture.cvcie" : null, path);
    }

    [Theory]
    [InlineData(PostProcessFailurePolicy.Required, FlowFinalOutcome.Failed, false)]
    [InlineData(PostProcessFailurePolicy.Warning, FlowFinalOutcome.SucceededWithWarnings, true)]
    public async Task RequiredPostProcessFailureBlocksCaptureEvenWhenEngineCompleted(
        PostProcessFailurePolicy policy, FlowFinalOutcome outcome, bool allowImage)
    {
        var now = DateTime.UtcNow;
        var engine = new FlowRunResult("start", "capture-2", FlowStatus.Completed, 12, "engine complete");
        // Engine creates post-process details internally. Keep this fixture independent of real processors.
        var failure = (PostProcessExecutionResult)Activator.CreateInstance(typeof(PostProcessExecutionResult),
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            ["Archive", "TestProcessor", policy, PostProcessExecutionStatus.ReturnedFalse, "archive unavailable", now, now, null], null)!;
        var session = new FlowRunFinalizedData(engine, outcome, [failure], now);
        bool readImage = false;
        var path = await ConoscopeCaptureWorkflow.ResolveFlowFileAsync(session, result =>
        {
            readImage = true;
            Assert.Same(engine, result);
            return Task.FromResult<string?>("capture.cvcie");
        });

        Assert.True(engine.Succeeded);
        Assert.Equal(allowImage, readImage);
        Assert.Equal(allowImage ? "capture.cvcie" : null, path);
        Assert.Contains("Archive", session.Message, StringComparison.Ordinal);
        Assert.Contains("archive unavailable", session.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingFlowResultDoesNotStartCapture()
    {
        Assert.Null(await ConoscopeCaptureWorkflow.ResolveFlowFileAsync(null,
            _ => throw new InvalidOperationException("A missing run must not query images.")));
    }

    [Fact]
    public void LatestSuccessfulReadableImageWinsRegardlessOfDatabaseEnumerationOrder()
    {
        string older = WriteCie(), newer = WriteCie();
        try
        {
            MeasureResultImgModel[] rows = [
                new() { Id = 8, FileUrl = older, ResultCode = 0 },
                new() { Id = 13, FileUrl = older, ResultCode = -1 },
                new() { Id = 11, FileUrl = newer, ResultCode = 0 },
                new() { Id = 12, FileUrl = newer + ".missing", ResultCode = 0 }
            ];
            Assert.Equal(newer, ConoscopeCaptureWorkflow.FindCvcieFile(rows));
            Assert.Equal(newer, ConoscopeCaptureWorkflow.FindCvcieFile(rows.Reverse()));
            Assert.Null(ConoscopeCaptureWorkflow.FindCvcieFile([rows[1], rows[3]]));
        }
        finally { File.Delete(older); File.Delete(newer); }
    }

    private static string WriteCie()
    {
        string path = Path.Combine(Path.GetTempPath(), $"conoscope-selection-{Guid.NewGuid():N}.cvcie");
        using CVCIEFile file = new() { Version = 2, Rows = 1, Cols = 1, Bpp = 32, Channels = 3,
            Exp = [1,1,1], Data = new float[] { 10,20,30 }.SelectMany(BitConverter.GetBytes).ToArray() };
        Assert.True(CVFileUtil.WriteCIEFile(path, file));
        return path;
    }
}
