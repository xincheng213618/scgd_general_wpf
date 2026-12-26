namespace ColorVision.Copilot.Tests;

public sealed class CopilotCodexShellEnvironmentPolicyTests
{
    [Fact]
    public void DefaultPolicyScrubsAmbientCredentialShapedNames()
    {
        var environment = CopilotCodexShellEnvironmentPolicy.Default.CreateEnvironmentVariables(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PATH"] = "C:\\Tools",
                ["SERVICE_API_KEY"] = "secret",
                ["DATABASE_PASSWORD"] = "secret",
                ["CLIENT_SECRET"] = "secret",
                ["ACCESS_TOKEN"] = "secret",
                ["PUBLIC_VALUE"] = "visible",
            },
            conversationId: null);

        Assert.False(CopilotCodexShellEnvironmentPolicy.Default.IgnoreDefaultExcludes);
        Assert.Equal("C:\\Tools", environment["PATH"]);
        Assert.Equal("visible", environment["PUBLIC_VALUE"]);
        Assert.DoesNotContain("SERVICE_API_KEY", environment.Keys);
        Assert.DoesNotContain("DATABASE_PASSWORD", environment.Keys);
        Assert.DoesNotContain("CLIENT_SECRET", environment.Keys);
        Assert.DoesNotContain("ACCESS_TOKEN", environment.Keys);

        var explicitlyUnfiltered = new CopilotCodexShellEnvironmentPolicy
        {
            IgnoreDefaultExcludes = true,
        }.CreateEnvironmentVariables(
            new Dictionary<string, string> { ["DATABASE_PASSWORD"] = "configured" },
            conversationId: null);
        Assert.Equal("configured", explicitlyUnfiltered["DATABASE_PASSWORD"]);
    }
}
