using ColorVision.UI.Desktop.Operations;
using System.Text.Json;

namespace ColorVision.UI.Tests
{
    public sealed class OperationsFlowRuntimeStatusTests
    {
        [Fact]
        public void PublicStatusContainsNoFlowIdentityOrInspectionData()
        {
            OperationsFlowRuntimeStatus status = OperationsFlowRuntimeStatusFactory.Create(new OperationsFlowRuntimeSourceSnapshot
            {
                Available = true,
                HasConfiguredFlow = true,
                BatchStatus = "Completed",
                BatchDurationMilliseconds = 800,
            });

            string json = JsonSerializer.Serialize(status, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            });
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            Assert.False(root.TryGetProperty("flowName", out _));
            Assert.False(root.TryGetProperty("templateId", out _));
            Assert.False(root.TryGetProperty("batchSerialNumber", out _));
            Assert.False(root.TryGetProperty("nodeName", out _));
            Assert.False(root.TryGetProperty("parameters", out _));
            Assert.False(root.TryGetProperty("resultText", out _));
            Assert.DoesNotContain(Environment.MachineName, json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Environment.UserName, json, StringComparison.OrdinalIgnoreCase);
        }
    }
}
