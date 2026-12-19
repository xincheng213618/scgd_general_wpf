namespace ColorVision.Copilot.Tests;

public sealed class CopilotWorkspaceReviewRequestTests
{
    [Fact]
    public void PlainFocusKeepsWorkingTreeReviewCompatibility()
    {
        Assert.True(CopilotWorkspaceReviewRequest.TryParse(
            "prioritize cancellation races",
            out var request,
            out var error), error);

        Assert.Equal(CopilotWorkspaceReviewTarget.WorkingTree, request.Target);
        Assert.Equal("prioritize cancellation races", request.Focus);
        Assert.Empty(request.Revision);
        string prompt = request.BuildPrompt();
        Assert.Contains("InspectGitDiff", prompt, StringComparison.Ordinal);
        Assert.Contains("working_tree", prompt, StringComparison.Ordinal);
        Assert.Contains("both", prompt, StringComparison.Ordinal);
        Assert.Contains(request.Focus, prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--base")]
    [InlineData("--base -dangerous")]
    [InlineData("--base main..feature")]
    [InlineData("--base topic.lock/child")]
    [InlineData("--commit not-a-sha")]
    [InlineData("--unknown anything")]
    public void InvalidStructuredTargetIsRejected(string arguments)
    {
        Assert.False(CopilotWorkspaceReviewRequest.TryParse(arguments, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}
