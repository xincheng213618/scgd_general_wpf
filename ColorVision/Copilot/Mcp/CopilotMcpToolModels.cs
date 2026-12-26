using ColorVision.Solution;
using ColorVision.Solution.Workspace;
using ColorVision.UI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace ColorVision.Copilot.Mcp
{
    public sealed class CopilotMcpToolDescriptor
    {
        [JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;

        [JsonPropertyName("description")]
        public string Description { get; init; } = string.Empty;

        [JsonPropertyName("category")]
        public string Category { get; init; } = string.Empty;

        [JsonPropertyName("riskLevel")]
        public string RiskLevel { get; init; } = string.Empty;

        [JsonPropertyName("usageExample")]
        public string UsageExample { get; init; } = string.Empty;

        [JsonPropertyName("annotations")]
        public IReadOnlyDictionary<string, object> Annotations { get; init; } = new Dictionary<string, object>();

        [JsonPropertyName("inputSchema")]
        public object InputSchema { get; init; } = new { type = "object" };

        [JsonIgnore]
        internal TimeSpan ExecutionTimeout { get; init; } = CopilotToolCapabilityDescriptor.DefaultExecutionTimeout;

        [JsonIgnore]
        internal TimeSpan EffectiveExecutionTimeout => ExecutionTimeout <= TimeSpan.Zero
            ? CopilotToolCapabilityDescriptor.DefaultExecutionTimeout
            : ExecutionTimeout > CopilotToolCapabilityDescriptor.MaximumExecutionTimeout
                ? CopilotToolCapabilityDescriptor.MaximumExecutionTimeout
                : ExecutionTimeout;
    }

    internal delegate Task<CopilotMcpToolCallResult> CopilotScopedMcpToolHandler(
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CopilotExecutionScope executionScope,
        CancellationToken cancellationToken);

    internal sealed record CopilotMcpToolDefinition(
        CopilotMcpToolDescriptor Descriptor,
        CopilotScopedMcpToolHandler Handler);

    public sealed class CopilotMcpResourceDescriptor
    {
        [JsonPropertyName("uri")]
        public string Uri { get; init; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;

        [JsonPropertyName("description")]
        public string Description { get; init; } = string.Empty;

        [JsonPropertyName("mimeType")]
        public string MimeType { get; init; } = "text/plain";
    }

    public sealed class CopilotMcpToolCallResult
    {
        public bool Success { get; init; }

        public string Text { get; init; } = string.Empty;

        public string PartialResultMessage { get; init; } = string.Empty;

        public string ErrorCode { get; init; } = string.Empty;

        public CopilotToolFailureKind FailureKind { get; init; }

        public bool RequiresApproval { get; init; }

        public string ApprovalActionId { get; init; } = string.Empty;

        public string ApprovalTitle { get; init; } = string.Empty;

        public string ApprovalRiskLevel { get; init; } = string.Empty;

        public DateTimeOffset ApprovalExpiresAtUtc { get; init; }

        public bool ExecuteOnApproval { get; init; }

        public bool ResumesAgentOnApproval { get; init; }

        public static CopilotMcpToolCallResult Ok(string text, string partialResultMessage = "") => new()
        {
            Success = true,
            Text = text ?? string.Empty,
            PartialResultMessage = partialResultMessage,
        };

        public static CopilotMcpToolCallResult Fail(
            string errorCode,
            string message,
            CopilotToolFailureKind failureKind = CopilotToolFailureKind.None) => new()
        {
            Success = false,
            ErrorCode = errorCode ?? string.Empty,
            Text = message ?? string.Empty,
            FailureKind = failureKind == CopilotToolFailureKind.None
                ? CopilotMcpToolFailureClassifier.Classify(errorCode)
                : failureKind,
        };

        public static CopilotMcpToolCallResult ApprovalRequired(string message, ConfirmableAction action) => new()
        {
            Success = false,
            ErrorCode = "confirmation_required",
            Text = message ?? string.Empty,
            RequiresApproval = true,
            ApprovalActionId = action?.ActionId ?? string.Empty,
            ApprovalTitle = action?.Title ?? string.Empty,
            ApprovalRiskLevel = action?.RiskLevel ?? string.Empty,
            ApprovalExpiresAtUtc = action?.ExpiresAt ?? default,
            ExecuteOnApproval = action?.ExecuteOnApproval ?? false,
            ResumesAgentOnApproval = action?.ResumesAgentOnApproval ?? false,
        };
    }

    public sealed class CopilotMcpWorkspaceSnapshot
    {
        public string SolutionDirectoryPath { get; init; } = string.Empty;

        public string ActiveDocumentPath { get; init; } = string.Empty;

        public IReadOnlyList<string> SearchRootPaths { get; init; } = Array.Empty<string>();
    }

    internal sealed class CopilotMcpRuntimeSettings
    {
        public bool Enabled { get; init; }

        public string Host { get; init; } = "127.0.0.1";

        public int Port { get; init; } = CopilotConfig.DefaultMcpPort;

        public string BearerToken { get; init; } = string.Empty;

        public string Endpoint => $"http://{Host}:{Port}/mcp";
    }

    internal sealed class CopilotMcpHttpRequest
    {
        public string Method { get; init; } = string.Empty;

        public string Path { get; init; } = string.Empty;

        public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public string Body { get; init; } = string.Empty;

        public string CallerSource { get; init; } = string.Empty;
    }

    internal sealed class CopilotMcpHttpResponse
    {
        public int StatusCode { get; init; }

        public string ContentType { get; init; } = "application/json; charset=utf-8";

        public string Body { get; init; } = string.Empty;

        public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class CopilotMcpToolEnvironment
    {
        public Func<CopilotMcpWorkspaceSnapshot> WorkspaceSnapshotProvider { get; init; } = CreateDefaultWorkspaceSnapshot;

        public Func<CopilotLiveContext?> LiveContextProvider { get; init; } = () => CopilotLiveContextRegistry.Current;

        public Func<CopilotAgentTaskEventJournalContext?> TaskEventJournalProvider { get; init; } = () => CopilotAgentTaskEventJournalRegistry.Current;

        public Func<long> CapabilityRevisionProvider { get; init; } = () => CopilotCapabilityCatalog.Shared.GetSnapshot().Revision;

        public Func<string, string?, int, CancellationToken, Task<CopilotCapabilityResult>> AlgorithmHelpReader { get; init; } =
            (topic, cursor, maximum, token) => new CopilotAlgorithmHelpReadingService().ReadAsync(topic, cursor, maximum, token);

        public Func<string?, CopilotRecentLogMode, int, int, CancellationToken, Task<CopilotCapabilityResult>> RecentLogProvider { get; } = CopilotRecentLogCapability.CaptureAsync;

        internal static long? GetCurrentProcessResidentMemoryBytes()
        {
            using var process = Process.GetCurrentProcess();
            return process.WorkingSet64;
        }

        internal static IReadOnlyList<string> GetProcessTemporaryDirectoryPaths()
        {
            var paths = new List<string>();
            foreach (var variableName in new[] { "TEMP", "TMP" })
            {
                var value = Environment.GetEnvironmentVariable(variableName);
                if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value))
                    continue;

                try
                {
                    var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
                    if (!paths.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
                        paths.Add(fullPath);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
                {
                }
            }

            return paths;
        }

        internal static CopilotMcpRuntimeSettings CreateDefaultRuntimeSettings()
        {
            try
            {
                var config = CopilotConfig.Instance;
                return new CopilotMcpRuntimeSettings
                {
                    Enabled = config.McpEnabled,
                    Host = "127.0.0.1",
                    Port = config.McpPort,
                    BearerToken = config.McpBearerToken,
                };
            }
            catch
            {
                return new CopilotMcpRuntimeSettings();
            }
        }

        private static CopilotMcpWorkspaceSnapshot CreateDefaultWorkspaceSnapshot()
        {
            try
            {
                return CopilotMcpWorkspaceSnapshotCapture.Capture(
                    Application.Current?.Dispatcher,
                    CreateDefaultWorkspaceSnapshotOnCurrentThread);
            }
            catch
            {
                return new CopilotMcpWorkspaceSnapshot();
            }
        }

        private static CopilotMcpWorkspaceSnapshot CreateDefaultWorkspaceSnapshotOnCurrentThread()
        {
            var solutionDirectory = SolutionManager.GetInstance().CurrentSolutionExplorer?.DirectoryInfo?.FullName ?? string.Empty;
            var activeDocument = TryGetActiveDocumentPath();
            var roots = new List<string>();

            AddSearchRoot(roots, solutionDirectory);
            AddSearchRoot(roots, activeDocument);

            return new CopilotMcpWorkspaceSnapshot
            {
                SolutionDirectoryPath = solutionDirectory,
                ActiveDocumentPath = activeDocument,
                SearchRootPaths = CopilotWorkspaceSearchSupport.NormalizeSearchRoots(roots),
            };
        }

        private static string TryGetActiveDocumentPath()
        {
            try
            {
                if (WorkspaceManager.LayoutDocumentPane == null)
                    return string.Empty;

                return WorkspaceManager.FindDocumentActive(WorkspaceManager.LayoutDocumentPane)?.ContentId ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void AddSearchRoot(List<string> roots, string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            try
            {
                var fullPath = Path.GetFullPath(path);
                if (Directory.Exists(fullPath))
                {
                    roots.Add(fullPath);
                    return;
                }

                if (File.Exists(fullPath))
                {
                    var directory = Path.GetDirectoryName(fullPath);
                    if (!string.IsNullOrWhiteSpace(directory))
                        roots.Add(directory);
                }
            }
            catch
            {
            }
        }
    }
}
