namespace ColorVision.Copilot.Tests;

internal static class CopilotToolResultTestFormatter
{
    internal static string Format(CopilotToolExecutionOutcome outcome, int? toolOutputTokenLimit = null) =>
        CopilotFrameworkToolResultFormatter.FormatDetailed(outcome, toolOutputTokenLimit).Content;
}
