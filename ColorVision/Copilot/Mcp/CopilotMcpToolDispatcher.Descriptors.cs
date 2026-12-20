using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace ColorVision.Copilot.Mcp
{
    internal sealed partial class CopilotMcpToolDispatcher
    {
        public IReadOnlyList<CopilotMcpToolDescriptor> ListTools()
        {
            return _toolDefinitions.Select(definition => definition.Descriptor).ToArray();
        }

        private CopilotMcpToolDefinition[] CreateToolDefinitions()
        {
            var localDefinitions = new[]
            {
                Definition(Tool("get_server_status", "Return ColorVision MCP server status for this authenticated request.", EmptySchema(), "status", "read-only", "Call get_server_status with no arguments."), (_, scope, _) => Task.FromResult(GetServerStatus(scope))),
                Definition(Tool("get_enabled_tools", "Return the MCP tools currently exposed by ColorVision.", EmptySchema(), "status", "read-only", "Call get_enabled_tools with no arguments."), (_, _, _) => Task.FromResult(GetEnabledTools())),
                Definition(Tool("get_audit_log", "Return recent ColorVision MCP tool-call audit entries. Optional arguments: max_entries, tool, failed_only.", Schema(new Dictionary<string, object>
                {
                    ["max_entries"] = IntegerProperty("Maximum audit entries to return.", 1, 200),
                    ["tool"] = StringProperty("Optional tool name filter."),
                    ["failed_only"] = BooleanProperty("When true, return only failed entries."),
                }), "audit", "read-only", "Call get_audit_log with { \"max_entries\": 20, \"failed_only\": true }."), (arguments, scope, _) => Task.FromResult(GetAuditLog(arguments, scope))),
                Definition(Tool("get_audit_summary", "Return a compact MCP audit summary with recent counts, last failure, callers, and pending approvals. Optional argument: max_entries.", Schema(new Dictionary<string, object>
                {
                    ["max_entries"] = IntegerProperty("Maximum recent audit entries to summarize. Defaults to 50.", 1, 200),
                }), "audit", "read-only", "Call get_audit_summary with { \"max_entries\": 50 }."), (arguments, scope, _) => Task.FromResult(GetAuditSummary(arguments, scope))),
                Definition(Tool("get_last_tool_error", "Return the most recent failed MCP tool call, if one is recorded.", EmptySchema(), "audit", "read-only", "Call get_last_tool_error with no arguments."), (_, scope, _) => Task.FromResult(GetLastToolError(scope))),
                Definition(Tool("get_agent_task_events", "Query the latest saved Agent task event journal. Use only when the user asks to inspect Agent execution, tools, approvals, steering, replanning, or stop reasons.", Schema(new Dictionary<string, object>
                {
                    ["event_types"] = new Dictionary<string, object>
                    {
                        ["type"] = "array",
                        ["description"] = "Optional event type filters, for example toolCompleted, approvalDenied, or runStopped.",
                        ["items"] = new Dictionary<string, object>
                        {
                            ["type"] = "string",
                            ["enum"] = Enum.GetNames<CopilotAgentTaskEventType>().Select(JsonNamingPolicy.CamelCase.ConvertName).ToArray(),
                        },
                        ["maxItems"] = Enum.GetValues<CopilotAgentTaskEventType>().Length,
                    },
                    ["run_id"] = StringProperty("Optional exact run: identifier."),
                    ["tool"] = StringProperty("Optional exact tool name filter."),
                    ["related_id"] = StringProperty("Optional exact subject or related identifier."),
                    ["before_sequence"] = new Dictionary<string, object>
                    {
                        ["type"] = "integer",
                        ["description"] = "Return events with a sequence lower than this cursor.",
                        ["minimum"] = 1L,
                    },
                    ["max_events"] = IntegerProperty("Maximum events to return. Defaults to 50.", 1, CopilotAgentTaskEventJournal.MaxQueryLimit),
                }), "audit", "read-only", "Call get_agent_task_events with { \"event_types\": [\"toolCompleted\", \"runStopped\"], \"max_events\": 50 }."), (arguments, scope, _) => Task.FromResult(GetAgentTaskEvents(arguments, scope))),
                Definition(Tool("get_runtime_environment_summary", "Return a safe summary of the MCP runtime environment, workspace roots, live context, and logs.", EmptySchema(), "status", "read-only", "Call get_runtime_environment_summary before diagnostics."), (_, _, token) => GetRuntimeEnvironmentSummaryAsync(token)),
                Definition(Tool("get_diagnostic_bundle", "Return a size-limited redacted diagnostic bundle with server status, runtime, last error, recent app and native SDK logs, and live context.", Schema(new Dictionary<string, object>
                {
                    ["max_chars"] = IntegerProperty("Maximum characters to return. Defaults to 12000.", 1000, MaxDiagnosticBundleChars),
                }), "status", "read-only", "Call get_diagnostic_bundle with { \"max_chars\": 12000 } before reporting diagnostics."), (arguments, scope, token) => GetDiagnosticBundleAsync(arguments, scope, token)),
                Definition(Tool("get_live_context", "Return the current ColorVision live Copilot context snapshot, if one is published.", EmptySchema(), "context", "read-only", "Call get_live_context with no arguments."), (_, _, _) => Task.FromResult(GetLiveContext())),
                Definition(Tool("get_workspace_context", "Return the current ColorVision solution directory, active document, and allowed search roots.", EmptySchema(), "context", "read-only", "Call get_workspace_context to understand allowed roots."), (_, _, _) => Task.FromResult(GetWorkspaceContext())),
                Definition(Tool("open_panel", "Open a low-risk ColorVision panel. Optional argument: panel. Defaults to copilot.", Schema(new Dictionary<string, object>
                {
                    ["panel"] = StringProperty("Panel id or alias. Supported aliases: copilot, log, config, solution."),
                }), "app-control", "low-risk-action", "Call open_panel with { \"panel\": \"copilot\" }."), (arguments, _, token) => OpenPanelAsync(arguments, token)),
                Definition(Tool("confirm_action", "Execute a previously approved confirmation-required action. Required arguments: action_id, tool_name, arguments_digest.", Schema(new Dictionary<string, object>
                {
                    ["action_id"] = StringProperty("Confirmable action id returned by a previous tool call."),
                    ["tool_name"] = StringProperty("Original tool name for the confirmable action."),
                    ["arguments_digest"] = StringProperty("Opaque SHA-256 arguments_digest returned with the action. Copy it exactly; it binds approval to the complete original arguments."),
                    ["arguments_summary"] = StringProperty("Optional redacted display summary. It is not used to authorize execution."),
                }, "action_id", "tool_name", "arguments_digest"), "app-control", "confirmation-required", "Call confirm_action only after the user approves the action in ColorVision, using the exact returned arguments_digest."), ConfirmActionAsync),
            };

            return localDefinitions
                .Concat(CopilotSharedCapabilityCatalog.All.Select(SharedDefinition))
                .ToArray();
        }

        private static CopilotMcpToolDefinition Definition(
            CopilotMcpToolDescriptor descriptor,
            CopilotScopedMcpToolHandler handler) => new(descriptor, handler);

        private CopilotMcpToolDefinition SharedDefinition(
            CopilotSharedCapabilityDefinition capability) =>
            Definition(
                Tool(
                    capability.McpToolName,
                    capability.McpDescription,
                    capability.McpInputSchema.JsonSchema,
                    capability.McpMetadata.Category,
                    capability.McpRiskLevel,
                    capability.McpMetadata.UsageHint,
                    capability.AgentCapability.Idempotency,
                    capability.McpMetadata.DestructiveHint,
                    capability.McpMetadata.OpenWorldHint,
                    capability.AgentCapability.EffectiveExecutionTimeout),
                capability.CreateMcpHandler(this));
    }
}
