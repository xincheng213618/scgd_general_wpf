using ColorVision.Copilot.Mcp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace ColorVision.Copilot
{
    internal static class CopilotSharedAgentToolNames
    {
        public const string SearchDocs = "SearchDocs";
        public const string ReadAlgorithmHelp = "ReadAlgorithmHelp";
        public const string SearchFiles = "SearchFiles";
        public const string GrepText = "GrepText";
        public const string ReadLocalFile = "ReadLocalFile";
        public const string ListDirectory = "ListDirectory";
        public const string GetRecentLog = "GetRecentLog";
        public const string ExecuteMenu = "ExecuteMenu";
        public const string SetTheme = "SetTheme";
        public const string SetLanguage = "SetLanguage";
    }

    internal enum CopilotSharedCapabilitySafetyClass
    {
        ReadOnly,
        LowRiskWrite,
        ApprovalRequiredWrite,
    }

    internal enum CopilotSharedCapabilityExecutionRoute
    {
        Unspecified,
        SurfaceCapabilityAdapter,
        WorkspaceAuthorizationAdapter,
        ApplicationCapabilityRuntime,
    }

    internal sealed record CopilotSharedCapabilityPresentation(
        string TraceCategory,
        string RunningLabel,
        string CompletedLabel,
        string SuccessSummary,
        bool IsSearch = false)
    {
        public bool IsValid =>
            !string.IsNullOrWhiteSpace(TraceCategory)
            && !string.IsNullOrWhiteSpace(RunningLabel)
            && !string.IsNullOrWhiteSpace(CompletedLabel)
            && !string.IsNullOrWhiteSpace(SuccessSummary);
    }

    internal sealed record CopilotSharedCapabilityMcpMetadata(
        string Category,
        string UsageHint,
        bool DestructiveHint = false,
        bool OpenWorldHint = false)
    {
        public bool IsValid =>
            !string.IsNullOrWhiteSpace(Category)
            && !string.IsNullOrWhiteSpace(UsageHint);
    }

    internal sealed record CopilotSharedCapabilityApprovalMetadata(
        CopilotApprovalReversibility Reversibility,
        string ReversibilitySummary)
    {
        public static CopilotSharedCapabilityApprovalMetadata None { get; } =
            new(CopilotApprovalReversibility.Unknown, string.Empty);

        public bool IsValid =>
            Enum.IsDefined(Reversibility)
            && (Reversibility == CopilotApprovalReversibility.Unknown
                || !string.IsNullOrWhiteSpace(ReversibilitySummary));

        public bool HasPresentation =>
            Reversibility != CopilotApprovalReversibility.Unknown
            || !string.IsNullOrWhiteSpace(ReversibilitySummary);
    }

    internal sealed record CopilotSharedCapabilityDefinition(
        string Id,
        string AgentToolName,
        string McpToolName,
        CopilotToolInputSchema AgentInputSchema,
        CopilotToolInputSchema McpInputSchema,
        CopilotToolCapabilityDescriptor AgentCapability,
        string AgentDescription,
        string McpDescription,
        CopilotSharedCapabilityApprovalMetadata ApprovalMetadata,
        CopilotSharedCapabilityMcpMetadata McpMetadata,
        CopilotSharedCapabilityPresentation Presentation,
        CopilotSharedCapabilityExecutionRoute ExecutionRoute,
        Func<ICopilotApplicationCapabilityInvoker, ICopilotTool> AgentToolFactory,
        Func<CopilotMcpToolDispatcher, CopilotScopedMcpToolHandler> McpHandlerFactory,
        string InputContractDifference = "")
    {
        public bool SharesInputSchema => ReferenceEquals(AgentInputSchema, McpInputSchema);

        public ICopilotTool CreateAgentTool(
            ICopilotApplicationCapabilityInvoker applicationCapabilities)
        {
            ArgumentNullException.ThrowIfNull(applicationCapabilities);
            return AgentToolFactory(applicationCapabilities)
                ?? throw new InvalidOperationException(
                    $"Shared capability '{Id}' returned no Agent tool binding.");
        }

        public CopilotScopedMcpToolHandler CreateMcpHandler(
            CopilotMcpToolDispatcher dispatcher)
        {
            ArgumentNullException.ThrowIfNull(dispatcher);
            return McpHandlerFactory(dispatcher)
                ?? throw new InvalidOperationException(
                    $"Shared capability '{Id}' returned no MCP handler binding.");
        }

        public CopilotSharedCapabilitySafetyClass SafetyClass =>
            (AgentCapability.Access, AgentCapability.RiskLevel, AgentCapability.ApprovalMode) switch
            {
                (CopilotToolAccess.ReadOnly, CopilotToolRiskLevel.Low, CopilotToolApprovalMode.Never) =>
                    CopilotSharedCapabilitySafetyClass.ReadOnly,
                (CopilotToolAccess.Write, CopilotToolRiskLevel.Low, CopilotToolApprovalMode.Never) =>
                    CopilotSharedCapabilitySafetyClass.LowRiskWrite,
                (CopilotToolAccess.Write, CopilotToolRiskLevel.High, CopilotToolApprovalMode.Always) =>
                    CopilotSharedCapabilitySafetyClass.ApprovalRequiredWrite,
                _ => throw new InvalidOperationException(
                    $"Shared capability '{Id}' has an unsupported Agent safety policy."),
            };

        public string McpRiskLevel => SafetyClass switch
        {
            CopilotSharedCapabilitySafetyClass.ReadOnly => "read-only",
            CopilotSharedCapabilitySafetyClass.LowRiskWrite => "low-risk-action",
            CopilotSharedCapabilitySafetyClass.ApprovalRequiredWrite => "confirmation-required",
            _ => throw new InvalidOperationException($"Unknown shared capability safety class '{SafetyClass}'."),
        };

        public bool MatchesAgentPolicy(CopilotToolCapabilityDescriptor capability) =>
            capability == AgentCapability;
    }

    internal static class CopilotSharedCapabilityCatalog
    {
        private static CopilotToolInputSchema SearchDocsInputSchema { get; } =
            CopilotToolInputSchema.Query("Focused ColorVision documentation search terms.", required: true);
        private static CopilotToolInputSchema AlgorithmHelpInputSchema { get; } = CreateSchema(
            new Dictionary<string, object?>
            {
                ["topic_id"] = new { type = "string", minLength = 1, maxLength = 128, pattern = "^[a-z0-9]+(?:[.-][a-z0-9]+)*$", description = "Exact ID of an installed algorithm help topic. Do not guess an ID from a display name." },
                ["cursor"] = new { type = "string", minLength = 1, maxLength = 4096, description = "Opaque next_cursor from the preceding page; pass unchanged." },
                ["max_characters"] = new { type = "integer", minimum = 256, maximum = 12000, @default = 6000, description = "Maximum Markdown characters in one page." },
            }, "topic_id");
        private static CopilotToolInputSchema SearchFilesInputSchema { get; } = new(
        [
            new CopilotToolParameter { Name = "query", Description = "File name or workspace-relative path fragment to locate; * and ? are wildcards, as in *.csproj. Not a natural-language instruction.", Type = CopilotToolParameterType.Text, Required = true },
            new CopilotToolParameter { Name = "path", Description = "Optional workspace-relative or absolute directory to search within.", Type = CopilotToolParameterType.Text },
            new CopilotToolParameter { Name = "cursor", Description = "Opaque next_cursor from the preceding page; pass unchanged.", Type = CopilotToolParameterType.Text },
        ]);
        private static CopilotToolInputSchema GrepTextInputSchema { get; } = new(
        [
            new CopilotToolParameter { Name = "query", Description = "Single-line text to find, including spaces and punctuation; literal unless regex is true. Not a natural-language instruction.", Type = CopilotToolParameterType.Text, Required = true },
            new CopilotToolParameter { Name = "regex", Description = "Treat query as a case-insensitive .NET regular expression matched per line; lookarounds and backreferences are not supported.", Type = CopilotToolParameterType.Boolean },
            new CopilotToolParameter { Name = "glob", Description = "Optional file-name filter such as *.cs or *.{cs,xaml}; use path for directories.", Type = CopilotToolParameterType.Text },
            new CopilotToolParameter { Name = "path", Description = "Optional workspace-relative or absolute file or directory to search within.", Type = CopilotToolParameterType.Text },
            new CopilotToolParameter { Name = "cursor", Description = "Opaque next_cursor from the preceding page; pass unchanged.", Type = CopilotToolParameterType.Text },
        ]);
        private static CopilotToolInputSchema RecentLogInputSchema { get; } = CreateSchema(
            new Dictionary<string, object?>
            {
                ["query"] = new { type = "string", description = "Optional case-insensitive filter text." },
                ["source"] = new
                {
                    type = "string",
                    @enum = new[] { "app", "native" },
                    description = "app (default): the ColorVision application log. native: the newest native SDK log (camera, spectrometer and other device DLLs), where hardware errors are recorded.",
                },
                ["max_lines"] = new
                {
                    type = "integer",
                    minimum = 1,
                    maximum = CopilotRecentLogSupport.MaximumToolLogLines,
                    description = $"Maximum recent lines to inspect. Defaults to {CopilotRecentLogSupport.DefaultMaxLogLines}.",
                },
            });
        private static CopilotToolInputSchema ReadAllowedFileAgentInputSchema { get; } =
            CreateReadAllowedFileSchema(requirePath: false);
        private static CopilotToolInputSchema ReadAllowedFileMcpInputSchema { get; } =
            CreateReadAllowedFileSchema(requirePath: true);
        private static CopilotToolInputSchema ListAllowedDirectoryInputSchema { get; } = CreateSchema(
            new Dictionary<string, object?>
            {
                ["path"] = new { type = "string", description = "Absolute path, or a path relative to an allowed root. If omitted, allowed roots are listed." },
                ["cursor"] = new { type = "string", description = "Opaque next_cursor from the preceding page; pass unchanged." },
            });
        private static CopilotToolInputSchema ExecuteMenuAgentInputSchema { get; } =
            CopilotToolInputSchema.Query("Exact menu name or menu path requested by the user.", required: true);
        private static CopilotToolInputSchema ExecuteMenuMcpInputSchema { get; } = CreateSchema(
            new Dictionary<string, object?>
            {
                ["query"] = new { type = "string", description = "Menu name or path to execute." },
                ["dry_run"] = new { type = "boolean", description = "When true, resolve the menu and report risk without executing it." },
            },
            "query");
        private static CopilotToolInputSchema SetThemeInputSchema { get; } = CreateSchema(
            new Dictionary<string, object?>
            {
                ["theme"] = new { type = "string", description = "Target theme name." },
            },
            "theme");
        private static CopilotToolInputSchema SetLanguageInputSchema { get; } = CreateSchema(
            new Dictionary<string, object?>
            {
                ["language"] = new { type = "string", description = "Target language or culture name, for example en-US or zh-Hans." },
            },
            "language");
        private static CopilotSharedCapabilityPresentation DocumentationSearchPresentation { get; } =
            Presentation("file-search", "正在搜索文档", "搜索了文档", "已获得文档搜索结果。", isSearch: true);
        private static CopilotSharedCapabilityPresentation AlgorithmHelpPresentation { get; } =
            Presentation("file-read", "正在读取算法帮助", "读取了算法帮助", "已获得算法帮助正文。");
        private static CopilotSharedCapabilityPresentation FileSearchPresentation { get; } =
            Presentation("file-search", "正在搜索文件", "搜索了文件", "已完成文件搜索。", isSearch: true);
        private static CopilotSharedCapabilityPresentation DirectoryPresentation { get; } =
            Presentation("file-search", "正在浏览目录", "浏览了目录", "已读取目录内容。");
        private static CopilotSharedCapabilityPresentation FileReadPresentation { get; } =
            Presentation("file-read", "正在读取文件", "读取了文件", "已读取文件内容。");
        private static CopilotSharedCapabilityPresentation LogReadPresentation { get; } =
            Presentation("file-read", "正在读取日志", "读取了日志", "已读取最近日志。");
        private static CopilotSharedCapabilityPresentation MenuPresentation { get; } =
            Presentation("application", "正在执行应用操作", "执行了应用操作", "应用操作已执行。");
        private static CopilotSharedCapabilityPresentation SettingsPresentation { get; } =
            Presentation("application", "正在修改应用设置", "修改了应用设置", "应用设置已更新。");

        public static CopilotSharedCapabilityDefinition SearchDocs { get; } =
            Shared(
                "docs.search",
                CopilotSharedAgentToolNames.SearchDocs,
                "search_docs",
                SearchDocsInputSchema,
                _ => new CopilotSearchDocsTool(),
                dispatcher => (arguments, _, token) => dispatcher.SearchDocsAsync(arguments, token),
                executionRoute: CopilotSharedCapabilityExecutionRoute.SurfaceCapabilityAdapter,
                evidenceMode: CopilotToolEvidenceMode.RedactedExcerpt,
                agentDescription: "Search the ColorVision online documentation index and return the most relevant snippets by section, page, and heading. Useful for software usage, menus, devices, plugins, developer guides, and architecture questions.",
                mcpDescription: "Search the published ColorVision documentation index. Required argument: query.",
                mcpMetadata: McpMetadata(
                    "search",
                    "Call search_docs with { \"query\": \"plugin development\" }.",
                    openWorldHint: true),
                presentation: DocumentationSearchPresentation);
        public static CopilotSharedCapabilityDefinition AlgorithmHelp { get; } =
            Shared(
                "docs.algorithm-help",
                CopilotSharedAgentToolNames.ReadAlgorithmHelp,
                "read_algorithm_help",
                AlgorithmHelpInputSchema,
                applicationCapabilities => new CopilotReadAlgorithmHelpTool(applicationCapabilities),
                dispatcher => (arguments, _, token) => dispatcher.ReadAlgorithmHelpAsync(arguments, token),
                executionTimeout: TimeSpan.FromSeconds(15),
                auditArgumentMode: CopilotToolAuditArgumentMode.NamesOnly,
                agentDescription: "Read installed algorithm documentation by its exact help topic ID. This explains the algorithm and its parameters without inspecting runtime configuration or measurement results. When has_more is true, pass next_cursor as cursor for the same topic.",
                mcpDescription: "Read a page of installed algorithm help Markdown with topic_id. Use the same topic_id and the exact next_cursor to continue. max_characters accepts 256 to 12000 and defaults to 6000. Changes to the document invalidate the cursor.",
                mcpMetadata: McpMetadata("context", "Use an exact installed algorithm help topic ID. Follow has_more and next_cursor for additional pages."),
                presentation: AlgorithmHelpPresentation,
                executionRoute: CopilotSharedCapabilityExecutionRoute.ApplicationCapabilityRuntime);
        public static CopilotSharedCapabilityDefinition SearchFiles { get; } =
            Shared(
                "workspace.search-files",
                CopilotSharedAgentToolNames.SearchFiles,
                "search_files",
                SearchFilesInputSchema,
                _ => new CopilotSearchFilesTool(),
                dispatcher => (arguments, scope, token) => Task.FromResult(dispatcher.SearchFiles(arguments, scope, token)),
                executionRoute: CopilotSharedCapabilityExecutionRoute.WorkspaceAuthorizationAdapter,
                agentDescription: "Find one stable bounded page of candidate files by file name or path fragment, optionally limited to one workspace directory, with a continuation cursor when more matches remain. A completed empty search is successful evidence, not a tool failure; inspect scan_complete before concluding that a file is absent.",
                mcpDescription: "Search one stable bounded page of file names and relative paths under allowed ColorVision workspace roots. Required argument: query. Optional: path, cursor.",
                mcpMetadata: McpMetadata("search", "Call search_files with { \"query\": \"CopilotPanelService\", \"path\": \"ColorVision\" }; pass its next_cursor unchanged for another page."),
                presentation: FileSearchPresentation);
        public static CopilotSharedCapabilityDefinition GrepText { get; } =
            Shared(
                "workspace.grep-text",
                CopilotSharedAgentToolNames.GrepText,
                "grep_text",
                GrepTextInputSchema,
                _ => new CopilotGrepTextTool(),
                dispatcher => (arguments, scope, token) => Task.FromResult(dispatcher.GrepText(arguments, scope, token)),
                executionRoute: CopilotSharedCapabilityExecutionRoute.WorkspaceAuthorizationAdapter,
                agentDescription: "Search one stable bounded page of workspace text matches, optionally limited to one workspace file or directory, with an opaque continuation cursor when more matches remain. A completed empty search is successful evidence, not a tool failure; inspect scan_complete before concluding that text is absent.",
                mcpDescription: "Search one stable bounded page of text matches under allowed ColorVision workspace roots using a case-insensitive query that is literal unless regex is true. The optional path may identify one file or directory. Required argument: query. Optional: path, cursor, glob, regex.",
                mcpMetadata: McpMetadata("search", "Call grep_text with { \"query\": \"CopilotToolRegistry\", \"path\": \"ColorVision/Copilot\" }; pass its next_cursor unchanged for another page."),
                presentation: FileSearchPresentation);
        public static CopilotSharedCapabilityDefinition ReadAllowedFile { get; } =
            SurfaceSpecific(
                "workspace.read-file",
                CopilotSharedAgentToolNames.ReadLocalFile,
                "read_allowed_file",
                ReadAllowedFileAgentInputSchema,
                ReadAllowedFileMcpInputSchema,
                "Agent calls may omit path to batch-read preselected files; external MCP calls require one explicit file path.",
                _ => new CopilotReadLocalFileTool(),
                dispatcher => (arguments, scope, token) => dispatcher.ReadAllowedFileAsync(arguments, scope, token),
                executionRoute: CopilotSharedCapabilityExecutionRoute.WorkspaceAuthorizationAdapter,
                agentDescription: "Read bounded local text allowed for the current round (a PDF yields its extracted text layer), prefix every returned source line with its authoritative one-based L<number>: coordinate, and report a safe line-and-column continuation cursor when content is truncated. When multiple exact files are preselected, omit path and line range to batch-read one task-focused evidence window from every file in one call. Otherwise, for known files or symbols, use GrepText on each exact file first and request focused line ranges; an unbounded read intentionally returns only the first bounded segment.",
                mcpDescription: "Read a text file only if it is under an allowed ColorVision workspace root. Required argument: path. Optional: start_line, start_column, end_line.",
                mcpMetadata: McpMetadata("file", "Call read_allowed_file with { \"path\": \"README.md\", \"start_line\": 1, \"start_column\": 1, \"end_line\": 40 }."),
                presentation: FileReadPresentation);
        public static CopilotSharedCapabilityDefinition ListAllowedDirectory { get; } =
            Shared(
                "workspace.list-directory",
                CopilotSharedAgentToolNames.ListDirectory,
                "list_allowed_directory",
                ListAllowedDirectoryInputSchema,
                _ => new CopilotListDirectoryTool(),
                dispatcher => (arguments, scope, token) => Task.FromResult(dispatcher.ListAllowedDirectory(arguments, scope, token)),
                executionRoute: CopilotSharedCapabilityExecutionRoute.WorkspaceAuthorizationAdapter,
                agentDescription: "List one stable, bounded page of files and subdirectories from an allowed local directory, with an opaque continuation cursor when more entries remain.",
                mcpDescription: "List one stable bounded directory page only if it is under an allowed ColorVision workspace root. Optional arguments: path, cursor.",
                mcpMetadata: McpMetadata("file", "Call list_allowed_directory with { \"path\": \"Engine\" }; pass its next_cursor unchanged to request another page."),
                presentation: DirectoryPresentation);
        public static CopilotSharedCapabilityDefinition RecentLog { get; } =
            Shared(
                "diagnostics.recent-log",
                CopilotSharedAgentToolNames.GetRecentLog,
                "get_recent_log",
                RecentLogInputSchema,
                _ => new CopilotGetRecentLogTool(),
                dispatcher => (arguments, _, token) => dispatcher.GetRecentLogAsync(arguments, token),
                executionRoute: CopilotSharedCapabilityExecutionRoute.SurfaceCapabilityAdapter,
                agentDescription: "Read recent ColorVision application logs for failure or exception diagnosis; use source=native for camera, spectrometer and other device SDK errors. Do not use this tool for Windows version, port, process, service, or other machine-state inspection.",
                mcpDescription: "Read recent ColorVision application log lines. Optional arguments: query, source (app or native), max_lines.",
                mcpMetadata: McpMetadata("search", "Call get_recent_log with { \"query\": \"error\", \"max_lines\": 200 }."),
                presentation: LogReadPresentation);
        public static CopilotSharedCapabilityDefinition ExecuteMenu { get; } =
            SurfaceSpecific(
                "application.execute-menu",
                CopilotSharedAgentToolNames.ExecuteMenu,
                "execute_menu",
                ExecuteMenuAgentInputSchema,
                ExecuteMenuMcpInputSchema,
                "The Agent surface exposes only the approval-bound execution path; external MCP also exposes dry_run resolution.",
                applicationCapabilities => new CopilotExecuteMenuTool(applicationCapabilities),
                dispatcher => (arguments, scope, token) => dispatcher.ExecuteMenuAsync(arguments, scope, token),
                CopilotSharedCapabilitySafetyClass.ApprovalRequiredWrite,
                CopilotToolIdempotency.Unknown,
                agentDescription: "Execute a generic main-menu command by exact menu selector, name, or path after explicit approval. For an attached @ menu reference, copy its ExecuteMenu query value exactly into input.query. Prefer dedicated tools such as SetTheme, ConvertBatchImages, or OpenBatchImageProcessing when available; never use this generic fallback for batch image conversion or processing.",
                mcpDescription: "Execute a visible main-window menu command by menu name or path. Required argument: query.",
                approvalMetadata: Approval(
                    CopilotApprovalReversibility.Unknown,
                    "所选命令未声明自动撤销能力；请在批准前核对影响。"),
                mcpMetadata: McpMetadata(
                    "app-control",
                    "Call execute_menu with { \"query\": \"View > Copilot\", \"dry_run\": true } first.",
                    destructiveHint: true),
                presentation: MenuPresentation,
                executionRoute: CopilotSharedCapabilityExecutionRoute.ApplicationCapabilityRuntime);
        public static CopilotSharedCapabilityDefinition SetTheme { get; } =
            Shared(
                "application.set-theme",
                CopilotSharedAgentToolNames.SetTheme,
                "set_theme",
                SetThemeInputSchema,
                applicationCapabilities => new CopilotSetThemeTool(applicationCapabilities),
                dispatcher => (arguments, _, token) => dispatcher.SetThemeAsync(arguments, token),
                CopilotSharedCapabilitySafetyClass.LowRiskWrite,
                CopilotToolIdempotency.Idempotent,
                agentDescription: "Switch the application theme requested by the user. input.theme is a target such as system, dark, light, pink, or cyan.",
                mcpDescription: "Set the ColorVision UI theme. Required argument: theme. Allowed values include system, light, dark, pink, cyan.",
                mcpMetadata: McpMetadata(
                    "app-control",
                    "Call set_theme with { \"theme\": \"dark\" }.",
                    destructiveHint: true),
                presentation: SettingsPresentation,
                executionRoute: CopilotSharedCapabilityExecutionRoute.ApplicationCapabilityRuntime);
        public static CopilotSharedCapabilityDefinition SetLanguage { get; } =
            Shared(
                "application.set-language",
                CopilotSharedAgentToolNames.SetLanguage,
                "set_language",
                SetLanguageInputSchema,
                applicationCapabilities => new CopilotSetLanguageTool(applicationCapabilities),
                dispatcher => (arguments, scope, token) => dispatcher.SetLanguageAsync(arguments, scope, token),
                CopilotSharedCapabilitySafetyClass.ApprovalRequiredWrite,
                CopilotToolIdempotency.Idempotent,
                agentDescription: "Switch the UI language requested by the user. input.language accepts a language or culture name such as English, Chinese, en-US, or zh-Hans. The change may ask for confirmation and restart the application.",
                mcpDescription: "Set the ColorVision UI language. Required argument: language. This may trigger the app's existing restart confirmation flow.",
                approvalMetadata: ManualApproval(
                    "可在设置中再次切换语言，但本操作没有自动回滚步骤。"),
                mcpMetadata: McpMetadata(
                    "app-control",
                    "Call set_language with { \"language\": \"en-US\" } and expect user confirmation.",
                    destructiveHint: true),
                presentation: SettingsPresentation,
                executionRoute: CopilotSharedCapabilityExecutionRoute.ApplicationCapabilityRuntime);

        public static IReadOnlyList<CopilotSharedCapabilityDefinition> All { get; } =
            Array.AsReadOnly(new[]
            {
                SearchDocs,
                AlgorithmHelp,
                SearchFiles,
                GrepText,
                ReadAllowedFile,
                ListAllowedDirectory,
                RecentLog,
                ExecuteMenu,
                SetTheme,
                SetLanguage,
            });

        private static IReadOnlyDictionary<string, CopilotSharedCapabilityDefinition> ByAgentToolName { get; } =
            All.ToDictionary(
                definition => definition.AgentToolName,
                StringComparer.OrdinalIgnoreCase);

        private static IReadOnlyDictionary<string, CopilotSharedCapabilityDefinition> ByMcpToolName { get; } =
            All.ToDictionary(
                definition => definition.McpToolName,
                StringComparer.OrdinalIgnoreCase);

        public static bool TryResolveAgentTool(
            string? agentToolName,
            out CopilotSharedCapabilityDefinition definition)
        {
            if (!string.IsNullOrWhiteSpace(agentToolName)
                && ByAgentToolName.TryGetValue(agentToolName.Trim(), out var resolved))
            {
                definition = resolved;
                return true;
            }

            definition = null!;
            return false;
        }

        public static bool TryResolveMcpTool(
            string? mcpToolName,
            out CopilotSharedCapabilityDefinition definition)
        {
            if (!string.IsNullOrWhiteSpace(mcpToolName)
                && ByMcpToolName.TryGetValue(mcpToolName.Trim(), out var resolved))
            {
                definition = resolved;
                return true;
            }

            definition = null!;
            return false;
        }

        public static CopilotToolApprovalPresentation ApplyApprovalMetadata(
            string? agentToolName,
            CopilotToolApprovalPresentation presentation)
        {
            ArgumentNullException.ThrowIfNull(presentation);
            if (!TryResolveAgentTool(agentToolName, out var definition)
                || !definition.ApprovalMetadata.HasPresentation)
            {
                return presentation;
            }

            return presentation with
            {
                Reversibility = definition.ApprovalMetadata.Reversibility,
                ReversibilitySummary = definition.ApprovalMetadata.ReversibilitySummary,
            };
        }

        public static void ValidateAgentSurface(IEnumerable<ICopilotTool> tools)
        {
            var toolsByName = (tools ?? Array.Empty<ICopilotTool>())
                .GroupBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            ValidateSurface(
                "Agent",
                All.Where(definition => !toolsByName.ContainsKey(definition.AgentToolName))
                    .Select(definition => definition.AgentToolName));
            ValidateSchemaBindings(
                "Agent",
                All.Where(definition =>
                        toolsByName.TryGetValue(definition.AgentToolName, out var tool)
                        && !ReferenceEquals(tool.InputSchema, definition.AgentInputSchema))
                    .Select(definition => definition.AgentToolName));
            ValidateExecutionPolicyBindings(
                "Agent",
                All.Where(definition =>
                        toolsByName.TryGetValue(definition.AgentToolName, out var tool)
                        && !definition.MatchesAgentPolicy(tool.Capability))
                    .Select(definition => definition.AgentToolName));
            ValidateDescriptionBindings(
                "Agent",
                All.Where(definition =>
                        toolsByName.TryGetValue(definition.AgentToolName, out var tool)
                        && !string.Equals(
                            tool.Description,
                            definition.AgentDescription,
                            StringComparison.Ordinal))
                    .Select(definition => definition.AgentToolName));
        }

        public static void ValidateMcpSurface(IEnumerable<CopilotMcpToolDescriptor> tools)
        {
            var toolsByName = (tools ?? Array.Empty<CopilotMcpToolDescriptor>())
                .GroupBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            ValidateSurface(
                "MCP",
                All.Where(definition => !toolsByName.ContainsKey(definition.McpToolName))
                    .Select(definition => definition.McpToolName));
            ValidateSchemaBindings(
                "MCP",
                All.Where(definition =>
                    {
                        if (!toolsByName.TryGetValue(definition.McpToolName, out var tool)
                            || tool.InputSchema is not JsonElement schema)
                        {
                            return true;
                        }
                        return !JsonElement.DeepEquals(
                            schema,
                            definition.McpInputSchema.JsonSchema);
                    })
                    .Select(definition => definition.McpToolName));
            ValidateExecutionPolicyBindings(
                "MCP",
                All.Where(definition =>
                        toolsByName.TryGetValue(definition.McpToolName, out var tool)
                        && !string.Equals(
                            tool.RiskLevel,
                            definition.McpRiskLevel,
                            StringComparison.Ordinal))
                    .Select(definition => definition.McpToolName));
            ValidateDescriptionBindings(
                "MCP",
                All.Where(definition =>
                        toolsByName.TryGetValue(definition.McpToolName, out var tool)
                        && !string.Equals(
                            tool.Description,
                            definition.McpDescription,
                            StringComparison.Ordinal))
                    .Select(definition => definition.McpToolName));
            ValidateMcpMetadataBindings(
                All.Where(definition =>
                        toolsByName.TryGetValue(definition.McpToolName, out var tool)
                        && (!string.Equals(
                                tool.Category,
                                definition.McpMetadata.Category,
                                StringComparison.Ordinal)
                            || !string.Equals(
                                tool.UsageExample,
                                definition.McpMetadata.UsageHint,
                                StringComparison.Ordinal)
                            || !HasBooleanAnnotation(
                                tool,
                                "readOnlyHint",
                                definition.AgentCapability.Access == CopilotToolAccess.ReadOnly)
                            || !HasBooleanAnnotation(
                                tool,
                                "idempotentHint",
                                definition.AgentCapability.Idempotency
                                    == CopilotToolIdempotency.Idempotent)
                            || !HasBooleanAnnotation(
                                tool,
                                "destructiveHint",
                                definition.McpMetadata.DestructiveHint)
                            || !HasBooleanAnnotation(
                                tool,
                                "openWorldHint",
                                definition.McpMetadata.OpenWorldHint)
                            || tool.EffectiveExecutionTimeout
                                != definition.AgentCapability.EffectiveExecutionTimeout))
                    .Select(definition => definition.McpToolName));
        }

        private static void ValidateSurface(string surface, IEnumerable<string> missingNames)
        {
            var missing = missingNames.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
            if (missing.Length == 0)
                return;

            throw new InvalidOperationException(
                $"The {surface} tool surface is missing shared capabilities: {string.Join(", ", missing)}.");
        }

        private static void ValidateSchemaBindings(
            string surface,
            IEnumerable<string> mismatchedNames)
        {
            var mismatched = mismatchedNames
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (mismatched.Length == 0)
                return;

            throw new InvalidOperationException(
                $"The {surface} tool surface has shared input schema drift: {string.Join(", ", mismatched)}.");
        }

        private static void ValidateExecutionPolicyBindings(
            string surface,
            IEnumerable<string> mismatchedNames)
        {
            var mismatched = mismatchedNames
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (mismatched.Length == 0)
                return;

            throw new InvalidOperationException(
                $"The {surface} tool surface has shared execution policy drift: {string.Join(", ", mismatched)}.");
        }

        private static void ValidateDescriptionBindings(
            string surface,
            IEnumerable<string> mismatchedNames)
        {
            var mismatched = mismatchedNames
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (mismatched.Length == 0)
                return;

            throw new InvalidOperationException(
                $"The {surface} tool surface has shared description drift: {string.Join(", ", mismatched)}.");
        }

        private static void ValidateMcpMetadataBindings(IEnumerable<string> mismatchedNames)
        {
            var mismatched = mismatchedNames
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (mismatched.Length == 0)
                return;

            throw new InvalidOperationException(
                $"The MCP tool surface has shared descriptor metadata drift: {string.Join(", ", mismatched)}.");
        }

        private static bool HasBooleanAnnotation(
            CopilotMcpToolDescriptor descriptor,
            string name,
            bool expected) =>
            descriptor.Annotations != null
            && descriptor.Annotations.TryGetValue(name, out var value)
            && value is bool actual
            && actual == expected;

        private static CopilotToolInputSchema CreateSchema(
            IReadOnlyDictionary<string, object?> properties,
            params string[] required)
        {
            return CopilotToolInputSchema.FromJsonSchema(JsonSerializer.SerializeToElement(
                new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["properties"] = properties,
                    ["required"] = required,
                    ["additionalProperties"] = false,
                }));
        }

        private static CopilotToolInputSchema CreateReadAllowedFileSchema(bool requirePath)
        {
            return CreateSchema(
                new Dictionary<string, object?>
                {
                    ["path"] = new { type = "string", description = "Absolute path, or a path relative to an allowed root. Agent calls may omit it only when preselected files are available." },
                    ["start_line"] = new { type = "integer", minimum = 1, maximum = int.MaxValue, description = "1-based start line." },
                    ["start_column"] = new { type = "integer", minimum = 1, maximum = int.MaxValue, description = "1-based character column within start_line. Use the exact continuation cursor returned by a truncated read." },
                    ["end_line"] = new { type = "integer", minimum = 1, maximum = int.MaxValue, description = "1-based end line." },
                },
                requirePath ? ["path"] : Array.Empty<string>());
        }

        private static CopilotSharedCapabilityDefinition Shared(
            string id,
            string agentToolName,
            string mcpToolName,
            CopilotToolInputSchema inputSchema,
            Func<ICopilotApplicationCapabilityInvoker, ICopilotTool> agentToolFactory,
            Func<CopilotMcpToolDispatcher, CopilotScopedMcpToolHandler> mcpHandlerFactory,
            CopilotSharedCapabilitySafetyClass safetyClass = CopilotSharedCapabilitySafetyClass.ReadOnly,
            CopilotToolIdempotency idempotency = CopilotToolIdempotency.Idempotent,
            TimeSpan? executionTimeout = null,
            CopilotToolAuditArgumentMode auditArgumentMode = CopilotToolAuditArgumentMode.RedactedSummary,
            CopilotToolEvidenceMode evidenceMode = CopilotToolEvidenceMode.Summary,
            string agentDescription = "",
            string mcpDescription = "",
            CopilotSharedCapabilityApprovalMetadata? approvalMetadata = null,
            CopilotSharedCapabilityMcpMetadata? mcpMetadata = null,
            CopilotSharedCapabilityPresentation? presentation = null,
            CopilotSharedCapabilityExecutionRoute executionRoute =
                CopilotSharedCapabilityExecutionRoute.Unspecified)
        {
            approvalMetadata ??= CopilotSharedCapabilityApprovalMetadata.None;
            ValidateDefinitionMetadata(
                id,
                agentDescription,
                mcpDescription,
                approvalMetadata,
                mcpMetadata,
                presentation,
                executionRoute,
                agentToolFactory,
                mcpHandlerFactory);
            return new CopilotSharedCapabilityDefinition(
                id,
                agentToolName,
                mcpToolName,
                inputSchema,
                inputSchema,
                CreateAgentCapability(
                    safetyClass,
                    idempotency,
                    executionTimeout,
                    auditArgumentMode,
                    evidenceMode),
                agentDescription,
                mcpDescription,
                approvalMetadata,
                mcpMetadata!,
                presentation!,
                executionRoute,
                agentToolFactory,
                mcpHandlerFactory);
        }

        private static CopilotSharedCapabilityDefinition SurfaceSpecific(
            string id,
            string agentToolName,
            string mcpToolName,
            CopilotToolInputSchema agentInputSchema,
            CopilotToolInputSchema mcpInputSchema,
            string difference,
            Func<ICopilotApplicationCapabilityInvoker, ICopilotTool> agentToolFactory,
            Func<CopilotMcpToolDispatcher, CopilotScopedMcpToolHandler> mcpHandlerFactory,
            CopilotSharedCapabilitySafetyClass safetyClass = CopilotSharedCapabilitySafetyClass.ReadOnly,
            CopilotToolIdempotency idempotency = CopilotToolIdempotency.Idempotent,
            TimeSpan? executionTimeout = null,
            CopilotToolAuditArgumentMode auditArgumentMode = CopilotToolAuditArgumentMode.RedactedSummary,
            CopilotToolEvidenceMode evidenceMode = CopilotToolEvidenceMode.Summary,
            string agentDescription = "",
            string mcpDescription = "",
            CopilotSharedCapabilityApprovalMetadata? approvalMetadata = null,
            CopilotSharedCapabilityMcpMetadata? mcpMetadata = null,
            CopilotSharedCapabilityPresentation? presentation = null,
            CopilotSharedCapabilityExecutionRoute executionRoute =
                CopilotSharedCapabilityExecutionRoute.Unspecified)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(difference);
            approvalMetadata ??= CopilotSharedCapabilityApprovalMetadata.None;
            ValidateDefinitionMetadata(
                id,
                agentDescription,
                mcpDescription,
                approvalMetadata,
                mcpMetadata,
                presentation,
                executionRoute,
                agentToolFactory,
                mcpHandlerFactory);
            return new CopilotSharedCapabilityDefinition(
                id,
                agentToolName,
                mcpToolName,
                agentInputSchema,
                mcpInputSchema,
                CreateAgentCapability(
                    safetyClass,
                    idempotency,
                    executionTimeout,
                    auditArgumentMode,
                    evidenceMode),
                agentDescription,
                mcpDescription,
                approvalMetadata,
                mcpMetadata!,
                presentation!,
                executionRoute,
                agentToolFactory,
                mcpHandlerFactory,
                difference);
        }

        private static void ValidateDefinitionMetadata(
            string id,
            string agentDescription,
            string mcpDescription,
            CopilotSharedCapabilityApprovalMetadata approvalMetadata,
            CopilotSharedCapabilityMcpMetadata? mcpMetadata,
            CopilotSharedCapabilityPresentation? presentation,
            CopilotSharedCapabilityExecutionRoute executionRoute,
            Func<ICopilotApplicationCapabilityInvoker, ICopilotTool> agentToolFactory,
            Func<CopilotMcpToolDispatcher, CopilotScopedMcpToolHandler> mcpHandlerFactory)
        {
            if (string.IsNullOrWhiteSpace(agentDescription)
                || string.IsNullOrWhiteSpace(mcpDescription))
            {
                throw new ArgumentException(
                    $"Shared capability '{id}' must declare both Agent and MCP descriptions.");
            }
            if (!approvalMetadata.IsValid)
            {
                throw new ArgumentException(
                    $"Shared capability '{id}' must declare valid approval metadata.");
            }
            if (mcpMetadata?.IsValid != true)
            {
                throw new ArgumentException(
                    $"Shared capability '{id}' must declare valid MCP descriptor metadata.");
            }
            if (presentation?.IsValid != true)
            {
                throw new ArgumentException(
                    $"Shared capability '{id}' must declare valid Agent trace presentation metadata.");
            }
            if (!Enum.IsDefined(executionRoute)
                || executionRoute == CopilotSharedCapabilityExecutionRoute.Unspecified)
                throw new ArgumentOutOfRangeException(nameof(executionRoute));
            ArgumentNullException.ThrowIfNull(agentToolFactory);
            ArgumentNullException.ThrowIfNull(mcpHandlerFactory);
        }

        private static CopilotSharedCapabilityPresentation Presentation(
            string traceCategory,
            string runningLabel,
            string completedLabel,
            string successSummary,
            bool isSearch = false) =>
            new(traceCategory, runningLabel, completedLabel, successSummary, isSearch);

        private static CopilotSharedCapabilityMcpMetadata McpMetadata(
            string category,
            string usageHint,
            bool destructiveHint = false,
            bool openWorldHint = false) =>
            new(category, usageHint, destructiveHint, openWorldHint);

        private static CopilotSharedCapabilityApprovalMetadata ManualApproval(
            string reversibilitySummary) =>
            Approval(CopilotApprovalReversibility.ManualOnly, reversibilitySummary);

        private static CopilotSharedCapabilityApprovalMetadata Approval(
            CopilotApprovalReversibility reversibility,
            string reversibilitySummary) =>
            new(reversibility, reversibilitySummary);

        private static CopilotToolCapabilityDescriptor CreateAgentCapability(
            CopilotSharedCapabilitySafetyClass safetyClass,
            CopilotToolIdempotency idempotency,
            TimeSpan? executionTimeout,
            CopilotToolAuditArgumentMode auditArgumentMode,
            CopilotToolEvidenceMode evidenceMode)
        {
            var (access, riskLevel, approvalMode) = safetyClass switch
            {
                CopilotSharedCapabilitySafetyClass.ReadOnly =>
                    (CopilotToolAccess.ReadOnly, CopilotToolRiskLevel.Low, CopilotToolApprovalMode.Never),
                CopilotSharedCapabilitySafetyClass.LowRiskWrite =>
                    (CopilotToolAccess.Write, CopilotToolRiskLevel.Low, CopilotToolApprovalMode.Never),
                CopilotSharedCapabilitySafetyClass.ApprovalRequiredWrite =>
                    (CopilotToolAccess.Write, CopilotToolRiskLevel.High, CopilotToolApprovalMode.Always),
                _ => throw new ArgumentOutOfRangeException(nameof(safetyClass)),
            };
            return new CopilotToolCapabilityDescriptor
            {
                Access = access,
                RiskLevel = riskLevel,
                ApprovalMode = approvalMode,
                Idempotency = idempotency,
                ConcurrencyMode = access == CopilotToolAccess.ReadOnly
                    && idempotency == CopilotToolIdempotency.Idempotent
                        ? CopilotToolConcurrencyMode.SharedRead
                        : CopilotToolConcurrencyMode.Exclusive,
                ExecutionTimeout = executionTimeout
                    ?? CopilotToolCapabilityDescriptor.DefaultExecutionTimeout,
                AuditArgumentMode = auditArgumentMode,
                EvidenceMode = access == CopilotToolAccess.ReadOnly
                    ? evidenceMode
                    : CopilotToolEvidenceMode.None,
                AllowsTemporaryFullAccess = false,
            };
        }
    }
}
