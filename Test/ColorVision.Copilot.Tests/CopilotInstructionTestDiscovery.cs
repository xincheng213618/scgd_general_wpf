namespace ColorVision.Copilot.Tests;

internal static class CopilotInstructionTestDiscovery
{
    internal static IReadOnlyList<CopilotProjectInstructionDocument> Discover(
        IEnumerable<string> roots,
        string? activeDocumentPath,
        IEnumerable<string>? additionalTargetFilePaths = null) =>
        CopilotAgentProjectInstructions.DiscoverWithGlobal(
            roots, activeDocumentPath, additionalTargetFilePaths, globalInstructionRootPath: null);
}
