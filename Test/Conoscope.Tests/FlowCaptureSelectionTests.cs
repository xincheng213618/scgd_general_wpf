using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.FileIO;
using Conoscope.ApplicationServices.Capture;
using FlowEngineLib;
using FlowEngineLib.Base;
using System.IO;

namespace Conoscope.Tests;

public sealed class FlowCaptureSelectionTests
{
    [Theory]
    [InlineData(StatusTypeEnum.Completed, true)]
    [InlineData(StatusTypeEnum.Failed, false)]
    [InlineData(StatusTypeEnum.OverTime, false)]
    [InlineData(StatusTypeEnum.Canceled, false)]
    public void OnlyCompletedEngineRunCanResolveCaptureFile(StatusTypeEnum status, bool expected)
    {
        var result = FlowControlData.FromEngine(new FlowEngineEventArgs("start", "capture-1", status, 17, "result"));
        var capture = new ConoscopeFlowCaptureResult(result, null);
        Assert.True(capture.Started);
        Assert.Equal(expected, capture.Completed);
        Assert.False(capture.HasFile);
    }

    [Fact]
    public void MissingFlowResultDoesNotStartCapture()
    {
        var capture = new ConoscopeFlowCaptureResult(null, null);
        Assert.False(capture.Started);
        Assert.False(capture.Completed);
        Assert.False(capture.HasFile);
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
