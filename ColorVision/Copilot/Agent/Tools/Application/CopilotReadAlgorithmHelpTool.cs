using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.Copilot;

public sealed class CopilotReadAlgorithmHelpTool : ICopilotAgentDrivenTool, ICopilotApplicationCapabilityClient
{
    private static CopilotSharedCapabilityDefinition Definition => CopilotSharedCapabilityCatalog.AlgorithmHelp;

    public CopilotReadAlgorithmHelpTool() : this(CopilotApplicationCapabilityInvokerFactory.CreateDefault()) { }

    public CopilotReadAlgorithmHelpTool(ICopilotApplicationCapabilityInvoker capabilityInvoker)
    {
        ApplicationCapabilityInvoker = capabilityInvoker ?? throw new ArgumentNullException(nameof(capabilityInvoker));
    }

    public ICopilotApplicationCapabilityInvoker ApplicationCapabilityInvoker { get; }
    public string Name => Definition.AgentToolName;
    public string Description => Definition.AgentDescription;
    public CopilotToolInputSchema InputSchema => Definition.AgentInputSchema;
    public CopilotToolCapabilityDescriptor Capability => Definition.AgentCapability;

    public bool CanHandle(CopilotAgentRequest request) => IsAvailable(request);
    public bool IsAvailable(CopilotAgentRequest request) => request != null && request.Mode != CopilotAgentMode.Chat;

    public async Task<CopilotToolResult> ExecuteAsync(CopilotAgentRequest request, CopilotAgentToolInput toolInput, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var arguments = (toolInput?.Arguments ?? new Dictionary<string, object?>())
            .ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value), StringComparer.OrdinalIgnoreCase);
        var result = await CopilotApplicationCapabilityInvocation.InvokeAsync(
            ApplicationCapabilityInvoker, Definition.McpToolName, arguments, request, frameworkApprovalGranted: false, cancellationToken);
        return CopilotApplicationCapabilityInvocation.ToToolResult(result, Name, $"{Name} completed.", $"{Name} failed.");
    }
}
