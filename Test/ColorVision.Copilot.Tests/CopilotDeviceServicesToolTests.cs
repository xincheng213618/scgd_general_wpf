using ColorVision.Copilot.Mcp;
using ColorVision.Engine.Services;
using System.Text.Json;
using static ColorVision.Copilot.Tests.CopilotDeviceServicesServiceTests;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotDeviceServicesToolTests
{
    [Fact]
    public async Task UnsupportedMetadataIsExplicitPartialEvidenceOnBothSurfaces()
    {
        var dispatcher = Dispatcher(_ => Task.FromResult<CopilotDeviceServicesSnapshot?>(Snapshot([Row(1) with
        {
            StatusCode = null, StatusReadState = CopilotDeviceServiceStatusReadState.Unsupported,
        }])));
        var agent = await new CopilotInspectDeviceServicesTool(dispatcher).ExecuteAsync(Request(), CopilotAgentToolInput.Empty, CancellationToken.None);
        var mcp = await dispatcher.CallAsync("inspect_device_services", null, CancellationToken.None);
        Assert.True(agent.Success);
        Assert.True(mcp.Success);
        Assert.NotEmpty(agent.PartialResultMessage);
        Assert.Equal(agent.PartialResultMessage, mcp.PartialResultMessage);
        using var document = JsonDocument.Parse(agent.Content);
        var row = Assert.Single(document.RootElement.GetProperty("devices").EnumerateArray());
        Assert.Equal("unsupported", row.GetProperty("status_read_state").GetString());
        Assert.Equal("Unknown", row.GetProperty("status").GetString());
    }

    private static CopilotAgentRequest Request() => new()
    {
        Mode = CopilotAgentMode.Diagnose, UserText = "Inspect the loaded device registry.", ConversationId = "devices-test", TaskId = "devices-task",
    };
    private static CopilotMcpToolDispatcher Dispatcher(Func<CancellationToken, Task<CopilotDeviceServicesSnapshot?>> provider) => new(new CopilotMcpToolEnvironment
    {
        WorkspaceSnapshotProvider = () => new CopilotMcpWorkspaceSnapshot(), DeviceServicesSnapshotProvider = provider,
    });
}
