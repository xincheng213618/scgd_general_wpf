namespace ColorVision.UI.Tests;

public sealed class CopilotContextTextPrivacyTests
{
    [Fact]
    public void FlowAndDeviceLogContextsHideCompleteCredentialFieldsAndPreserveFollowingEvidenceWithoutChangingSources()
    {
        string source = string.Join("\r\n", new[]
        {
            "Authorization: Digest username=\"fixture-user\", realm=\"fixture-realm\", nonce=\"fixture-nonce\"",
            "Proxy-Authorization: Basic fixture-proxy-value",
            "password=\"fixture first; fixture second, \\\"fixture escaped\\\" tail\"; mode=Production",
            "{\"密钥\":\"fixture localized, tail\",\"status\":\"ready\"}",
            "license='fixture license; tail'; count=17",
            "SN=\"fixture serial, tail\"; complete=true",
            "trace complete",
        });
        var flow = new CopilotFlowContextSnapshot { FlowName = "Offline flow", RecentRunMessage = source };
        var device = new CopilotDeviceContextSnapshot { ServiceName = "Offline service", RecentLogSummary = source, RecentLogContent = source };

        var flowContext = CopilotBusinessContextBuilder.BuildFlowContextItem(flow);
        var deviceContext = CopilotBusinessContextBuilder.BuildDeviceContextItem(device);

        foreach (string text in new[] { flowContext.Content, deviceContext.Content })
        {
            foreach (string secret in new[] { "fixture-user", "fixture-realm", "fixture-nonce", "fixture-proxy-value",
                "fixture first", "fixture second", "fixture escaped", "fixture localized", "fixture license", "fixture serial" })
                Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
            Assert.Contains("Authorization: <redacted>", text, StringComparison.Ordinal);
            Assert.Contains("Proxy-Authorization: <redacted>", text, StringComparison.Ordinal);
            Assert.Contains("mode=Production", text, StringComparison.Ordinal);
            Assert.Contains("\"status\":\"ready\"", text, StringComparison.Ordinal);
            Assert.Contains("count=17", text, StringComparison.Ordinal);
            Assert.Contains("complete=true", text, StringComparison.Ordinal);
            Assert.Contains("trace complete", text, StringComparison.Ordinal);
        }
        Assert.Equal(source, flow.RecentRunMessage);
        Assert.Equal(source, device.RecentLogSummary);
        Assert.Equal(source, device.RecentLogContent);
    }
}
