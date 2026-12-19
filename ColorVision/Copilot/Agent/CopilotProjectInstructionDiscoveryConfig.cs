using LocalizedText = global::ColorVision.DisplayText;
using System;
using System.Collections.Generic;
using System.IO;

namespace ColorVision.Copilot
{
    [Flags]
    internal enum CopilotProjectInstructionConfigSources
    {
        None = 0,
        CodexHome = 1,
        TrustedProject = 2,
    }

    internal enum CopilotCodexWebSearchMode
    {
        Unspecified,
        Disabled,
        Cached,
        Indexed,
        Live,
    }

    internal enum CopilotCodexSandboxMode
    {
        Unspecified,
        ReadOnly,
        WorkspaceWrite,
        DangerFullAccess,
    }

    internal static class CopilotCodexSandboxModeSelection
    {
        public static bool TryParse(string? value, out CopilotCodexSandboxMode mode)
        {
            mode = (value ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "read-only" => CopilotCodexSandboxMode.ReadOnly,
                "workspace-write" => CopilotCodexSandboxMode.WorkspaceWrite,
                "danger-full-access" => CopilotCodexSandboxMode.DangerFullAccess,
                _ => CopilotCodexSandboxMode.Unspecified,
            };
            return mode != CopilotCodexSandboxMode.Unspecified;
        }

        public static string GetConfigToken(CopilotCodexSandboxMode mode) => mode switch
        {
            CopilotCodexSandboxMode.ReadOnly => "read-only",
            CopilotCodexSandboxMode.WorkspaceWrite => "workspace-write",
            CopilotCodexSandboxMode.DangerFullAccess => "danger-full-access",
            _ => "未配置",
        };

        public static bool IsReadOnly(CopilotCodexSandboxMode mode) =>
            mode == CopilotCodexSandboxMode.ReadOnly;

        public static string GetEffectiveLabel(CopilotCodexSandboxMode mode) => mode switch
        {
            CopilotCodexSandboxMode.ReadOnly => LocalizedText.Get("只读能力上限；写工具不暴露，旧计划或注入写调用也会拒绝"),
            CopilotCodexSandboxMode.WorkspaceWrite => LocalizedText.Get("不扩大 ColorVision 原生可写根、访问模式或审批权限"),
            CopilotCodexSandboxMode.DangerFullAccess => LocalizedText.Get("不映射为提权；仍受 ColorVision 原生访问与审批边界约束"),
            _ => LocalizedText.Get("未配置；保留 ColorVision 原生访问与审批边界"),
        };
    }

    internal static class CopilotCodexWebSearchModeSelection
    {
        public static bool TryParse(string? value, out CopilotCodexWebSearchMode mode)
        {
            mode = (value ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "disabled" => CopilotCodexWebSearchMode.Disabled,
                "cached" => CopilotCodexWebSearchMode.Cached,
                "indexed" => CopilotCodexWebSearchMode.Indexed,
                "live" => CopilotCodexWebSearchMode.Live,
                _ => CopilotCodexWebSearchMode.Unspecified,
            };
            return mode != CopilotCodexWebSearchMode.Unspecified;
        }

        public static string GetConfigToken(CopilotCodexWebSearchMode mode) => mode switch
        {
            CopilotCodexWebSearchMode.Disabled => "disabled",
            CopilotCodexWebSearchMode.Cached => "cached",
            CopilotCodexWebSearchMode.Indexed => "indexed",
            CopilotCodexWebSearchMode.Live => "live",
            _ => "未配置",
        };

        public static bool AllowsLiveSearch(CopilotCodexWebSearchMode mode) => mode is
            CopilotCodexWebSearchMode.Unspecified or CopilotCodexWebSearchMode.Live;

        public static string GetEffectiveLabel(CopilotCodexWebSearchMode mode) => mode switch
        {
            CopilotCodexWebSearchMode.Disabled => LocalizedText.Get("已禁用实时公网检索"),
            CopilotCodexWebSearchMode.Cached => LocalizedText.Get("不支持 cached 后端；已保守禁用实时公网检索"),
            CopilotCodexWebSearchMode.Indexed => LocalizedText.Get("不支持 indexed 后端；已保守禁用实时公网检索"),
            CopilotCodexWebSearchMode.Live => LocalizedText.Get("已允许按请求意图实时公网检索"),
            _ => LocalizedText.Get("未配置；保留 ColorVision 按请求意图实时检索"),
        };
    }

    internal enum CopilotModelAutoCompactTokenLimitScope
    {
        Unspecified,
        Total,
        BodyAfterPrefix,
    }

    internal static class CopilotModelAutoCompactTokenLimitScopeSelection
    {
        public static bool TryParse(
            string? value,
            out CopilotModelAutoCompactTokenLimitScope scope)
        {
            scope = (value ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "total" => CopilotModelAutoCompactTokenLimitScope.Total,
                "body_after_prefix" => CopilotModelAutoCompactTokenLimitScope.BodyAfterPrefix,
                _ => CopilotModelAutoCompactTokenLimitScope.Unspecified,
            };
            return scope != CopilotModelAutoCompactTokenLimitScope.Unspecified;
        }

        public static string GetConfigToken(CopilotModelAutoCompactTokenLimitScope scope) => scope switch
        {
            CopilotModelAutoCompactTokenLimitScope.BodyAfterPrefix => "body_after_prefix",
            _ => "total",
        };
    }

    internal sealed record CopilotProjectInstructionDiscoveryOptions(
        int MaximumBytes,
        IReadOnlyList<string> FallbackFileNames)
    {
        public IReadOnlyList<string> ProjectRootMarkers { get; init; } =
            CopilotProjectInstructionDiscoveryConfig.DefaultProjectRootMarkers;

        internal IReadOnlyList<CopilotCodexExecPolicyRule> ConfiguredExecPolicyRules { get; init; } =
            Array.Empty<CopilotCodexExecPolicyRule>();

        public string DeveloperInstructions { get; init; } = string.Empty;

        public bool ConfiguredPersonalityEnabled { get; init; } = true;

        public CopilotProjectInstructionConfigSources PersonalityEnabledSource { get; init; } =
            CopilotProjectInstructionConfigSources.None;

        public CopilotResponsePersonality ConfiguredPersonality { get; init; } =
            CopilotResponsePersonality.None;

        public bool HasPersonalityOverride { get; init; }

        public CopilotProjectInstructionConfigSources PersonalitySource { get; init; } =
            CopilotProjectInstructionConfigSources.None;

        public CopilotCodexWebSearchMode ConfiguredWebSearchMode { get; init; } =
            CopilotCodexWebSearchMode.Unspecified;

        public CopilotCodexSandboxMode ConfiguredSandboxMode { get; init; } =
            CopilotCodexSandboxMode.Unspecified;

        public CopilotCodexApprovalPolicy ConfiguredApprovalPolicy { get; init; } =
            CopilotCodexApprovalPolicy.Unspecified;

        internal CopilotCodexApprovalsReviewer ConfiguredApprovalsReviewer { get; init; } =
            CopilotCodexApprovalsReviewer.Unspecified;

        public bool ConfiguredGuardianApprovalEnabled { get; init; } = true;

        internal CopilotCodexApprovalsReviewer EffectiveApprovalsReviewer =>
            ConfiguredGuardianApprovalEnabled
                ? ConfiguredApprovalsReviewer
                : CopilotCodexApprovalsReviewer.User;

        public string ConfiguredAutoReviewPolicy { get; init; } = string.Empty;

        public bool ConfiguredPreventIdleSleep { get; init; }

        public bool HasPreventIdleSleepOverride { get; init; }

        public bool ConfiguredShellToolEnabled { get; init; } = true;

        public bool ConfiguredHooksEnabled { get; init; } = true;

        public bool ConfiguredPluginsEnabled { get; init; } = true;

        public bool ConfiguredErrorOnToolCollisions { get; init; }

        public bool ConfiguredMentionsV2Enabled { get; init; } = true;

        public bool ConfiguredSkillMcpDependencyInstallEnabled { get; init; } = true;

        internal CopilotCodexShellEnvironmentPolicy ConfiguredShellEnvironmentPolicy { get; init; } =
            CopilotCodexShellEnvironmentPolicy.Default;

        public bool ConfiguredGoalsEnabled { get; init; } = true;

        public bool ConfiguredDefaultModeRequestUserInputEnabled { get; init; }

        public bool ConfiguredExperimentalRequestUserInputEnabled { get; init; } = true;

        public bool ConfiguredUpdatePlanEnabled { get; init; } = true;

        public bool ConfiguredIncludePermissionsInstructions { get; init; } = true;

        public bool ConfiguredIncludeCollaborationModeInstructions { get; init; } = true;

        public bool ConfiguredIncludeEnvironmentContext { get; init; } = true;

        public bool ConfiguredIncludeSkillInstructions { get; init; } = true;

        public bool ConfiguredMultiAgentEnabled { get; init; } = true;

        public bool ConfiguredAgentsEnabled { get; init; } = true;

        public bool ConfiguredInterruptMessageEnabled { get; init; } = true;

        public int ConfiguredMaximumConcurrentSubagentRuns { get; init; } =
            CopilotSubagentCoordinator.DefaultMaximumConcurrentRuns;

        public string ConfiguredDefaultSubagentModel { get; init; } = string.Empty;

        public bool HasDefaultSubagentModelOverride { get; init; }

        public CopilotCodexReasoningEffort ConfiguredDefaultSubagentReasoningEffort { get; init; } =
            CopilotCodexReasoningEffort.Unspecified;

        public bool HasDefaultSubagentReasoningEffortOverride { get; init; }

        public int ConfiguredModelContextWindowTokens { get; init; }

        public bool HasModelContextWindowOverride { get; init; }

        public int ConfiguredToolOutputTokenLimit { get; init; }

        public bool HasToolOutputTokenLimitOverride { get; init; }

        public CopilotCodexReasoningEffort ConfiguredModelReasoningEffort { get; init; } =
            CopilotCodexReasoningEffort.Unspecified;

        public bool HasModelReasoningEffortOverride { get; init; }

        public CopilotCodexReasoningEffort ConfiguredPlanModeReasoningEffort { get; init; } =
            CopilotCodexReasoningEffort.Unspecified;

        public bool HasPlanModeReasoningEffortOverride { get; init; }

        public CopilotCodexReasoningSummary ConfiguredModelReasoningSummary { get; init; } =
            CopilotCodexReasoningSummary.Unspecified;

        public bool HasModelReasoningSummaryOverride { get; init; }

        public bool ConfiguredModelSupportsReasoningSummaries { get; init; }

        public bool HasModelSupportsReasoningSummariesOverride { get; init; }

        public bool ConfiguredHideAgentReasoning { get; init; }

        public bool ConfiguredFastModeEnabled { get; init; } = true;

        public string ConfiguredServiceTier { get; init; } = string.Empty;

        public bool HasServiceTierOverride { get; init; }

        public CopilotCodexModelVerbosity ConfiguredModelVerbosity { get; init; } =
            CopilotCodexModelVerbosity.Unspecified;

        public bool HasModelVerbosityOverride { get; init; }

        public int ResolveContextWindowTokens(int fallbackTokens)
        {
            return HasModelContextWindowOverride
                ? ConfiguredModelContextWindowTokens
                : Math.Clamp(
                    fallbackTokens,
                    CopilotAgentTokenBudget.MinimumContextWindowTokens,
                    CopilotAgentTokenBudget.MaximumContextWindowTokens);
        }

        public int ConfiguredModelAutoCompactTokenLimit { get; init; }

        public bool HasModelAutoCompactTokenLimitOverride { get; init; }

        public CopilotModelAutoCompactTokenLimitScope ConfiguredModelAutoCompactTokenLimitScope { get; init; } =
            CopilotModelAutoCompactTokenLimitScope.Unspecified;

        public bool HasModelAutoCompactTokenLimitScopeOverride { get; init; }

        public CopilotModelAutoCompactTokenLimitScope EffectiveModelAutoCompactTokenLimitScope =>
            HasModelAutoCompactTokenLimitScopeOverride
                ? ConfiguredModelAutoCompactTokenLimitScope
                : CopilotModelAutoCompactTokenLimitScope.Total;

        internal string ConfiguredModelInstructions { get; init; } = string.Empty;

        internal string ConfiguredModelInstructionsFileContent { get; init; } = string.Empty;

        internal bool HasModelInstructionsFileOverride { get; init; }

        public string ModelInstructions => HasModelInstructionsFileOverride
            ? ConfiguredModelInstructionsFileContent.Trim()
            : ConfiguredModelInstructions.Trim();

        internal string ConfiguredCompactPrompt { get; init; } = string.Empty;

        internal string ConfiguredCompactPromptFileContent { get; init; } = string.Empty;

        public string CompactPrompt
        {
            get
            {
                var inline = ConfiguredCompactPrompt.Trim();
                if (inline.Length > 0)
                    return inline;
                return ConfiguredCompactPromptFileContent.Trim();
            }
        }

        public string PersonalitySourceLabel => FormatSourceLabel(PersonalitySource, "personality");

        public string PersonalityEnabledSourceLabel => FormatSourceLabel(PersonalityEnabledSource, "features.personality");

        public bool EffectiveAgentsEnabled => ConfiguredMultiAgentEnabled
            && ConfiguredAgentsEnabled;

        private static string FormatSourceLabel(
            CopilotProjectInstructionConfigSources source,
            string configKey)
        {
            var prefix = source switch
            {
                CopilotProjectInstructionConfigSources.CodexHome => "Codex Home config.toml",
                CopilotProjectInstructionConfigSources.TrustedProject => LocalizedText.Get("受信项目 .codex/config.toml"),
                _ => string.Empty,
            };
            return prefix.Length == 0 || configKey.Length == 0
                ? prefix
                : $"{prefix} {configKey}";
        }
    }

    internal static class CopilotProjectInstructionDiscoveryConfig
    {
        internal const int DefaultMaximumBytes = 32 * 1024;
        internal const int MinimumMaximumBytes = 0;
        internal const int MaximumMaximumBytes = 64 * 1024;
        internal const int MaximumProjectRootMarkers = 16;
        private const int MaximumProjectRootMarkerCharacters = 128;
        internal const int MaximumDeveloperInstructionCharacters = 64 * 1024;
        internal const int MaximumAutoReviewPolicyCharacters = 64 * 1024;
        internal const int MaximumModelInstructionCharacters = 64 * 1024;
        internal const int MaximumCompactPromptCharacters = 32 * 1024;
        internal const int MaximumConfiguredExecPolicyRules = 256;
        internal static IReadOnlyList<string> DefaultProjectRootMarkers { get; } =
            Array.AsReadOnly([".git"]);

        public static CopilotProjectInstructionDiscoveryOptions CreateDefault() => new(DefaultMaximumBytes, Array.Empty<string>());

        internal static string NormalizeProjectRootMarker(string? value)
        {
            var normalized = (value ?? string.Empty).Trim();
            if (normalized.Length == 0
                || normalized.Length > MaximumProjectRootMarkerCharacters
                || normalized is "." or ".."
                || Path.IsPathRooted(normalized)
                || normalized.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || normalized.Contains(Path.DirectorySeparatorChar)
                || normalized.Contains(Path.AltDirectorySeparatorChar))
            {
                return string.Empty;
            }
            return normalized;
        }
    }
}
