---
knowledge_id: "copilot.extensions"
knowledge_type: "topic"
status: "current"
summary: "业务模块动态上下文、外部 MCP client 和 Hook 如何进入统一宿主权限与生命周期。"
aliases: ["业务模块如何接入 Copilot","外部 MCP 如何授权","Hook 能否绕过审批","图像上下文包含像素吗","CopilotAgentExtensionRegistry","ICopilotModuleTool","AskCopilotAboutImage","ICopilotModuleToolExecutionHook","ICopilotModuleToolPermissionRequestHook","异步Hook","Copilot 业务工具退役与恢复"]
code_paths: ["UI/ColorVision.Common/Interfaces/Copilot/CopilotAgentExtensionRegistry.cs","UI/ColorVision.Common/Interfaces/Copilot/CopilotModuleToolExecutionHook.cs","ColorVision/Copilot/Agent/CopilotMcpToolProvider.cs","ColorVision/Copilot/Agent/CopilotToolExecution.Hooks.cs","UI/ColorVision.ImageEditor/EditorTools/AppCommand/ZoomEditorToolContextMenu.cs","UI/ColorVision.Common/Interfaces/Copilot/CopilotBusinessContextBuilder.cs","ColorVision/Copilot/Agent/CopilotMcpToolAdapter.cs","UI/ColorVision.Scheduler/CopilotSchedulerContextProvider.cs","UI/ColorVision.Common/Interfaces/Copilot/CopilotBusinessContextCoordinator.cs"]
related: ["copilot.runtime","copilot.mcp-server","platform.extensibility","copilot.session-tools","copilot.tool-contracts"]
---

# Copilot 扩展、MCP 与 Hook

Copilot 通过进程内模块注册读取业务上下文、接收窄范围工具与执行 Hook，通过外部 MCP client 使用独立服务。三种入口沿用宿主的参数、权限、审批和结果协议；本主题说明各自的接入方式与生命周期。

## 业务模块 Agent 扩展

扩展模块不能反向引用主程序中的 `ICopilotTool`。需要把模块状态或窄业务动作交给 Agent 时，在 UI 公共契约层使用 `CopilotAgentExtensionRegistry.Shared.Register`，并持有返回的 `IDisposable`。注册项包含稳定 `SourceId`、显示名、版本，以及 `ContextProviders`、`Tools`、`ToolExecutionHooks` 三类集合；至少提供一项上下文、工具或 Hook。页面、编辑器或插件卸载时释放句柄，相关注册和 Capability Catalog 来源随之撤销。注册表拒绝空扩展、重复来源、跨模块重复工具名、非法 Schema 和无界超时，桥接层还会报告与内置工具名冲突的能力并拒绝激活。

`ICopilotModuleTool` 是面向业务程序集的窄契约，不暴露模型 Profile、审批对象、会话 checkpoint 或完整 Agent 内部状态。模块只接收当前模式、用户目标、结构化参数、已采集上下文、搜索根和活动文档。只读模块工具映射成 `ReadOnly + Idempotent + SharedRead`；任何声明为 `Write` 的模块工具都由宿主强制映射成 `High risk + Always approval + NonIdempotent + Exclusive`，未收到 Agent Framework 对本次精确函数调用的原生批准时适配器直接拒绝，模块不能自行降低风险等级。

模块工具必须提供稳定名称、短说明和对象类型 JSON Schema。`SourceVersion`、工具类型、说明、安全元数据和 Schema 共同进入 Capability Catalog 指纹；模块升级、注销或语义改变会让旧 checkpoint 重新规划。动态上下文在 Agent 任务真正开始时从当前注册快照采集，适合窗口和编辑对象生命周期，不需要重建 Copilot 面板。

当前保留通用 Copilot、图像编辑器和调度器上下文。Engine、插件和客户项目没有接入流程、设备、模板或批次结果上下文。Agent 和内置 MCP 已退役相应的专用查询、编辑和诊断工具。[〔1〕](#业务集成退役与恢复)

调度器通过 `CopilotDynamicContextCoordinator<TSnapshot>` 管理实例。管理器保留聚合会话，活动窗口补充当前任务或历史选择。窗口切换时丢弃旧会话尚未返回的快照。

图像右键“问 AI 分析当前图像”由 `ZoomEditorToolContextMenu` 采集 `ImageViewConfig` 属性、ROI/选区和标注摘要，再由 `CopilotBusinessContextBuilder.BuildImageContextItem` 构造结构化文本。该入口不附加图像像素，不能据此声称已观察像素或完成图像算法检测；这也不限制[运行时的显式图片附件](./copilot-agent-runtime.md)。

`/context` 本地诊断会列出当前模块扩展来源、版本、上下文提供者数量、工具已激活/声明数量以及最多八个冲突或发布问题；输出有数量和单行长度上限，不调用模型，也不写入会话历史。模块工具名与内置工具冲突时，诊断会保留来源和原因，实际工具不会进入 Agent 工具面。

模块 DLL 在 ColorVision 进程内运行，与普通插件代码使用相同的信任边界；注册表不隔离其 Windows 身份、文件或网络访问。外部 MCP 使用独立连接与审批链，不能继承进程内注册带来的权限。通用 Shell 的 Job Object 和审批也不构成系统沙箱，其执行约束见[工作区与 Shell 工具](./copilot-agent-session-and-tools.md)。

## 外部 MCP 工具发现

Copilot 使用官方 `ModelContextProtocol.Core` SDK 连接显式配置的 Streamable HTTP 服务。每次请求开始时发现工具，适配为 `ICopilotTool` 后再进入 Harness；外部工具不会绕过输入 Schema、调用次数、超时、并发闸门、生命周期事件、脱敏审计或审批机制。

- 当前只支持显式 Streamable HTTP 地址，不启动 stdio 命令或任意本地进程。
- 最多配置 8 个服务；单服务最多暴露 32 个工具，单请求最多合并 64 个外部工具。与内置工具重名时保留内置工具并记录诊断。
- 远程地址必须是 HTTPS；只有 loopback 允许 HTTP。URL 中不能嵌入用户名或密码。
- bearer token 只通过环境变量解析，配置文件不保存 token 值。
- 默认 `approval` 将整个服务视为高风险、可写、非幂等能力，每次精确调用都经过 `ApprovalRequiredAIFunction` 的原生审批边界；人工或自动复核的决定规则见[原生审批契约](./copilot-agent-tool-contracts.md#原生审批与参数快照)，配置服务不构成调用批准。
- 配置第五段可按远端工具精确名称建立白名单，并用 `tool=approval/read-only` 覆盖服务默认策略；只要存在白名单，未列出的工具就不会进入 Harness。留空或 `*` 为兼容模式，会暴露服务发现的全部工具。
- `read-only` 是操作者对对应工具做出的显式信任声明；此时工具按只读、幂等能力进入共享读取闸门。远端返回的 tool annotations 只作为提示，不用于放宽本地权限。
- 成功发现的协议 `Tool` 定义进入最多 32 个服务项、每个服务最多 512 个定义、默认 TTL 5 分钟的进程内缓存；缓存键包含服务、地址和 bearer token 的不可逆指纹，不保存 token 明文。缓存命中时使用官方 `McpClientTool(McpClient, Tool, ...)` 构造路径绑定到本轮新连接，不复用或常驻旧会话。
- 若服务通过 `ServerCapabilities.Tools.ListChanged` 声明支持工具列表变更，client lease 会注册 `notifications/tools/list_changed` 处理器；收到通知后立即使对应缓存失效，下一轮强制实时发现。处理器先于 client 释放，只在当前请求连接存续期间监听；TTL 和设置页 `Refresh Discovery` 仍是无活跃连接时的兜底。ColorVision 自带 MCP server 尚不能主动发送该通知，因此不会虚假声明此能力。
- SDK 的 `McpClient` 只拥有会话 transport，不拥有外层 `HttpClientTransport`；provider 必须保留外层 HTTP 所有者，并在运行时 lease 或诊断／失败清理中按通知处理器、client、外层 transport 的顺序有界释放，最后关闭其 `HttpClient` 包装器。
- 设置页 `Refresh Discovery` 通过 `CopilotMcpToolProvider.RefreshDiscoveryAsync` 强制绕过缓存，顺序核查最多 8 个启用服务，保留单服务连接超时、分页和定义大小限制。诊断不会因运行时已合并 64 个工具而漏查后续服务；它只更新缓存／健康并及时释放各连接，不发布可调用工具或裁剪运行时 capability catalog。Agent 的 `DiscoverAsync` 仍限制单服务 32、单请求 64 个外部工具。实时发现会比较有界能力签名、保留或递增服务能力 revision 并发出进程内变更事件；健康快照标明本轮使用 live 还是 cached discovery，并在通知已使缓存失效时显示需要实时刷新。
- 进入运行时的 MCP JSON Schema 会传给模型；本地通过共享 `CopilotToolInputContractValidator` 递归验证支持的嵌套对象、数组及字段约束，并限制参数总长度。声明不支持约束的工具不会暴露；本地输入校验失败时不发送 `tools/call`。远端仍负责自己的权限与业务校验，本地 Schema 通过不证明远端操作可执行。共享规则见[输入校验与无效调用](./copilot-agent-tool-contracts.md#输入校验与无效调用)。
- 工具发现会记录进程内健康快照，包括连接状态、发现数量和实际暴露数量；设置页只显示紧凑摘要，不把连接错误铺到主聊天区。
- 单个服务不可用只产生运行时诊断，不会终止 Agent 请求；普通聊天界面隐藏这类基础设施噪声。

写入或非幂等 MCP 调用进入 SDK 后，如果因传输错误、取消、响应损坏或结果解析失败而未取得可用的协议回复，适配器返回 `OutcomeUnknown` / `tool_outcome_unknown`，不能把本地请求结束理解为远端没有执行。结果只包含固定说明，不回显异常正文；模型输出与工具事件保留同一失败码，后续 checkpoint 禁止直接恢复工具任务，需重新规划并核对外部状态；无工具的 Finalize 仍可整理已有结果，详见[显式有界重试](./copilot-agent-session-and-tools.md#显式有界重试)。调用前已取消、未批准或本地参数无效时不会发送 `tools/call`；正常返回的 `CallToolResult`（含 `isError`）和有效 JSON-RPC 错误回复仍保留原有处理，不因失败本身被改判为未知。只读幂等工具也保留既有重试规则。

设置中的每行由名称、Streamable HTTP 地址、token 环境变量名、默认策略和工具白名单五段组成。下面只是配置格式示例，保存/发现/实际工具调用仍是分别授权的动作；不要把凭据值填进第三段：

```text
lab | https://mcp.example.com/mcp | LAB_MCP_TOKEN | approval | get_status=read-only,apply_patch=approval
```

官方 SDK 和传输说明见 [Model Context Protocol C# SDK](https://github.com/modelcontextprotocol/csharp-sdk)。入站 ColorVision MCP server 是另一条会话与确认链，见[Local MCP](./colorvision-mcp.md)，不要将外部 client 配置和本机 server token 混用。

## Hook 扩展点

主程序内部通过 `ICopilotToolExecutionHook` 接入执行器；业务模块通过公共 `ICopilotModuleToolExecutionHook` 及注册项的 `ToolExecutionHooks` 接入，无需引用主程序 Agent 类型。模块 Hook 声明稳定名称、`ToolNamePattern`、顺序和 `ExecutionMode`，可观察匹配工具的调用上下文与执行结果。

| 模式与阶段 | 当前作用 |
| --- | --- |
| `Sync` + `BeforeExecuteAsync` | 工具执行前的控制点。拒绝、异常、自行取消或超时会阻止本次工具执行，并保留对应失败状态 |
| `Sync` + `AfterExecuteAsync` | 接收已产生的执行结果，用于记录和诊断。异常、取消或超时记入 Hook 状态，不把已经执行的业务结果改成未执行，也不提供回滚 |
| `Async` + 前置/后置回调 | 有界后台通知；前置返回的拒绝决定和输出不会控制发起它的工具，后置输出也不改工具结果。回调可能重叠，实现必须处理并发 |

方法名中的 `Async` 表示返回异步任务，能否阻止工具取决于 `ExecutionMode`。不能把所有 `BeforeExecuteAsync` 都描述为审批或拒绝门禁。

需要在受保护调用的审批边界补充理由或拒绝时，实现 `ICopilotModuleToolPermissionRequestHook`。它只能保留原生确认流程或拒绝，不能替用户批准；执行上下文中的 `FrameworkApprovalGranted` 是宿主状态，不是模块可发放的授权。精确输入冻结和审批绑定见[工具契约](./copilot-agent-tool-contracts.md#原生审批与参数快照)。

Hook 应保留真实工具结果，避免将回调完成当作业务成功；不要保存未脱敏参数。后置 Hook 的事件发布失败也不能据此重放已经完成的写入。相关失败记录应同时核对工具终态和 Hook 终态。

## 实现与验证入口

- `CopilotAgentExtensionRegistry` 管理注册、同名冲突、来源版本和释放。调度上下文见 [任务与内置工具](./copilot-agent-session-and-tools.md)。
- `CopilotToolExecution.Hooks.cs`：同步控制、后台通知与结果发布。

验收扩展时核对实际注册来源、作用域、工具返回及外部服务行为。

## 业务集成退役与恢复

〔1〕退役前的实现保存在本仓库提交 `9d35779301f03917293b7d4f056595eac48fbb04`。第一条命令定位移除业务集成的提交，后两条查看退役前的工具、审批和 MCP 接口约定。

```powershell
git log --diff-filter=D --oneline -- Engine/ColorVision.Engine/FlowProcessing/Integration/FlowCopilotService.cs
git show 9d35779301:docs/02-developer-guide/core-concepts/copilot-agent-tool-contracts.md
git show 9d35779301:docs/02-developer-guide/core-concepts/colorvision-mcp.md
```

恢复单项能力时，先按当前设备、编辑器和页面的生命周期核对旧实现，避免整目录回退覆盖后续业务改动。

- 业务入口和快照位于旧版 `Engine/ColorVision.Engine` 的 `FlowProcessing/Integration`、`Services/FlowDiagnostics`、`Services`、`Templates/Jsons`、`Dao` 和 `UI/ColorVision.Common/Interfaces/Copilot`。项目结果曾有公共快照类型，恢复前要核实具体项目是否有提供者。
- 宿主注册和执行见旧版 `ColorVision/Copilot` 下的 `Agent/CopilotSharedCapabilityCatalog.cs`、`Capabilities` 和 `Mcp`。如需恢复内置技能，同时核对 `Skills` 目录、`Scripts/shared_files.json` 和 `SDK/ColorVision.PluginKit/scripts/shared_files.json`。
- 从同一提交选取相关测试，核对 Agent 和 MCP 的能力清单、脱敏、过期引用、审批与实际界面。
