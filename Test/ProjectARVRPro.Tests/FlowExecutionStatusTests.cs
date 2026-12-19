using FlowEngineLib;
using ColorVision.UI.Controls;
using System.Windows.Documents;

namespace ProjectARVRPro.Tests;

[CollectionDefinition(nameof(FlowExecutionStatusTestGroup), DisableParallelization = true)]
public sealed class FlowExecutionStatusTestGroup { }

[Collection(nameof(FlowExecutionStatusTestGroup))]
public sealed class FlowExecutionStatusTests
{
    [Fact]
    public void LongFailureKeepsFullDiagnosticTextWhenSummaryIsFlattened()
    {
        const string reason = "十字图像文件不存在。\r\n请检查目录：C:\\images\\cross\\sample.tif";
        var status = FlowExecutionStatusInfo.Finished("flow2", "Failed", reason, null);
        Assert.DoesNotContain('\n', status.Message);
        Assert.Contains(reason, status.Details);
        Assert.Contains("flow2", status.Details);
        Assert.Empty(status.ElapsedText); // Preparation failures must not show the previous run's time.
    }

    [Fact]
    public void CompletedFlowDoesNotPresentItsPayloadAsAnErrorOrClaimInspectionPass()
    {
        var status = FlowExecutionStatusInfo.Finished("flow2", "Completed", "{\"result\":false}", 1234);
        Assert.Equal("流程执行完成", status.Message);
        Assert.Equal("1234 ms", status.ElapsedText);
        Assert.Contains("{\"result\":false}", status.Details);
        Assert.Equal(FlowExecutionStatusKind.Completed, status.Kind);
    }

    [Theory]
    [InlineData("点阵畸变失败：grid_not_found；Candidates do not form a complete grid.\r\nROI: 1920×1080")]
    public void HistoricalGridFailureShowsTheRecognitionHintAndOriginalReason(string reason)
    {
        ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            var result = new ProjectARVRReuslt
            {
                Id = 42,
                Model = "Distortion_Test",
                SN = "SAMPLE",
                CreateTime = new DateTime(2026, 11, 26, 9, 45, 15),
                FlowStatus = FlowStatus.Failed,
                Msg = reason
            };

            Assert.Null(result.ViewResultJson);
            var failure = Assert.IsType<Paragraph>(ARVRWindow.CreateFailedResultParagraph(result));
            string text = new TextRange(failure.ContentStart, failure.ContentEnd).Text;
            Assert.StartsWith("点阵画面识别失败，未找到符合要求的完整点阵。", text);
            Assert.Contains("Distortion_Test · SN SAMPLE · 2026/11/26 09:45:15", text);
            Assert.Contains(reason, text);
        });
    }

    [Theory]
    [InlineData(FlowStatus.OverTime, null, "超时", "该记录未保存具体原因。")]
    [InlineData(FlowStatus.Failed, "PictureSwitchFailed", "失败", "切图失败")]
    [InlineData(FlowStatus.Canceled, "用户停止测试", "已取消", "用户停止测试")]
    public void FailedResultExplainsOtherTerminalOutcomes(FlowStatus status, string? reason, string heading, string detail)
    {
        ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            var result = new ProjectARVRReuslt { FlowStatus = status, Msg = reason! };
            var failure = Assert.IsType<Paragraph>(ARVRWindow.CreateFailedResultParagraph(result));
            string text = new TextRange(failure.ContentStart, failure.ContentEnd).Text;
            Assert.StartsWith(heading, text);
            Assert.Contains(detail, text);
            Assert.Null(ARVRWindow.CreateFailedResultParagraph(new ProjectARVRReuslt
            {
                FlowStatus = FlowStatus.Completed,
                Result = false
            }));
        });
    }

    [Fact]
    public void AuxiliaryMessagesKeepTheirRawContentWithoutChangingTheFlowOutcome()
    {
        const string reply = "N: returned\r\nraw MES response";
        var completed = FlowExecutionStatusInfo.Finished("KB", "Completed", null, 1200);
        var withReply = completed.WithAdditionalMessage("MES 返回", reply);
        Assert.Equal(completed.Kind, withReply.Kind);
        Assert.Equal(completed.ElapsedText, withReply.ElapsedText);
        Assert.Contains(reply, withReply.Details);
        Assert.DoesNotContain('\n', withReply.Message);
        var notice = FlowExecutionStatusInfo.Notice("服务重启失败\n请重试", isError: true);
        Assert.Empty(notice.ElapsedText);
        Assert.Equal("服务重启失败\n请重试", notice.Details);
    }
}
