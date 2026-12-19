namespace ColorVision.Copilot.Tests;

public sealed class CopilotContextProvenanceTests
{
    [Fact]
    public void ToolObservationMetadataIsDerivedWithoutLoggingObservationContent()
    {
        const string sensitive = "PRIVATE_TOOL_RESULT_2718";
        var prepared = new CopilotAgentContextBuilder().BuildAnswerMessages(
            new CopilotAgentRequest { UserText = "Use the observation." },
            [
                new CopilotAgentStepRecord
                {
                    Round = 1,
                    ToolCall = new CopilotToolCall { ToolName = "ReadLocalFile" },
                    Observation = new CopilotToolObservation
                    {
                        Success = true,
                        Summary = sensitive,
                        Content = sensitive,
                    },
                },
            ]);

        var observation = Assert.Single(
            prepared.ContextProvenance.Entries,
            entry => entry.Source == CopilotContextSourceKind.ToolObservations);
        Assert.Equal(CopilotContextSourceForm.Snapshot, observation.Form);
        Assert.Equal(CopilotContextTrustClass.UntrustedData, observation.Trust);
        Assert.Equal(1, observation.ItemCount);
        Assert.DoesNotContain(
            sensitive,
            prepared.ContextProvenance.FormatDiagnostic(),
            StringComparison.Ordinal);
    }
}
