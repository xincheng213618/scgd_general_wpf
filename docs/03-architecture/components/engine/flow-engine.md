---
knowledge_id: "flow.architecture"
knowledge_type: "topic"
status: "current"
summary: "Flow 的画布、节点图执行、模板存储和工作区职责，以及共享会话与项目窗口如何启动测量、判断业务完成。"
aliases: ["Flow架构","工作流程","自动化流程","节点结束是不是流程结束","FlowEngineRun","FlowRunResult","RunFinalized"]
code_paths: ["Engine/FlowEngineLib/FlowEngineControl.cs","Engine/FlowEngineLib/Runtime","Engine/ColorVision.Engine/Templates/Flow/TemplateFlow.cs","Engine/ColorVision.Engine/FlowProcessing/Editor/FlowEditorCanvas.xaml.cs","Engine/ColorVision.Engine/FlowProcessing/Runtime/FlowExecutionSession.cs","Engine/ColorVision.Engine/FlowProcessing/Runtime/FlowMeasurementExecution.cs"]
related: ["flow.index","flow.editor","flow.runtime","flow.templates","flow.workspace","flow.session","flow.measurement"]
---

# Flow 架构与责任边界

Flow 将设备动作、模板处理和结果输出组织成可重复的节点图，但“编辑画布、保存模板、运行节点、完成业务”由不同对象负责。本页只定义跨模块所有权与调用关系，各层具体行为在所属主题维护。

## 按职责定位

| 边界 | 主要所有者 | 权威主题 |
| --- | --- | --- |
| 底层画布与序列化 | `STNodeEditor`、`STNodeOption`、`CVNodeContainer`：WPF 输入、节点/端口、STN 兼容 | [ST.Library.UI](../../../04-api-reference/engine-components/ST.Library.UI.md) |
| 节点执行内核 | `FlowEngineControl` 管理画布、服务绑定和运行状态，`FlowEngineRun` 提供本次启动和完成结果 | [FlowEngineLib](../../../04-api-reference/engine-components/FlowEngineLib.md) |
| 模板存储 | `TemplateFlow` / `FlowPackageHelper`：MySQL、Base64 STN、流程包、版本/搜索侧车 | [Flow 模板与包](../../../04-api-reference/engine-components/template-flow-chain.md) |
| 编辑工作区 | `ViewFlow`、`FlowEditorCanvas`、`FlowTemplateWorkspaceController`：命令、active/requested 模板、文档基线和刷新代际 | [工作区契约](../../../01-user-guide/workflow/design.md) |
| 共享业务会话 | `FlowExecutionSession`、`FlowRunLifecycleGate` 和 `FlowRunFinalizer` 负责运行预约、批次、前后处理、最终状态与诊断 | [执行会话](../../../01-user-guide/workflow/execution.md) |
| 测量接入 | `StartMeasurementAsync` 在派发节点前绑定批次和运行跟踪，供共享会话和项目窗口调用 | [Flow 测量接入](../../../04-api-reference/algorithms/templates/flow-engine.md) |

`IFlowGraphHost` 为执行内核提供节点、连线和画布加载接口。选中、缩放与文档命令由编辑器管理。

`FlowProcessing/Editor/` 持有画布组合、布局、菜单、属性面板和校验；`FlowProcessing/Runtime/` 持有工作区与运行编排。`Templates/Flow/` 不应重新吸收这些 UI/运行职责。`PreProcess`、`PostProcess`、`Diagnostics`、`Scheduling`、`Compilation` 分别提供阶段扩展、诊断、调度和语义投影。

## 从启动到业务完成

```text
工作区 / FlowJob → ViewFlow → FlowExecutionSession → 批次与前处理
ARVRPro / KB → 项目窗口 → 项目准备与批次

业务入口 → StartMeasurementAsync → FlowEngineControl.StartAsync
起点命令 → DispatchCommand → 同一控制器的启动检查
         → FlowEngineRun.Started → FlowEngineRun.Completion → FlowRunResult
```

手动起点和 MQTT 命令与业务入口共用引擎的运行状态和停止逻辑。直接命令只执行节点图。工作区由 `FlowRunFinalizer` 汇总后处理，`RunFlowAsync` 和 `RunFinalized` 交付同一份 `FlowRunFinalizedData`。调度、POI 和 Conoscope 按这份结果的 `Succeeded` 判断成功。ARVRPro 和 KB 按 `FlowRunResult.Succeeded` 决定是否进入项目判定，项目负责保存及协议回写。

单个节点、整图和业务处理分别完成。引擎状态见[完成链路](../../../04-api-reference/engine-components/FlowEngineLib.md#完成链路)，工作区最终结果见[执行会话](../../../01-user-guide/workflow/execution.md)。

## 扩展与不可跨越的边界

- 公共节点执行语义归 `FlowEngineLib`；Engine 本地节点归 `FlowProcessing/Nodes/`。客户判定、协议字段和导出映射仍在 `Projects/*`。
- 普通节点字段接入统一属性元数据；多模板族等专用补充面板归 `Editor/NodeConfiguration/`，具体规则见[工作区](../../../01-user-guide/workflow/design.md)，不要在模板存储类里创建属性 UI。
- `FlowEngineToolWindow` 只承载 standalone `ViewFlow`；主窗口与独立窗口共用视图，但文档目标和工作区状态不相同。
- 诊断与版本/搜索投影是辅助链，分别由执行主题和模板主题定义失败边界；它们不能替代生产流程结果或源 STN。
- 运行、停止、模板保存/导入、Incident 处置和设备动作有不同副作用。架构入口不授予这些动作的执行权限。

## 症状到责任

| 症状 | 对应边界 |
| --- | --- |
| 画布加载后节点或连线缺失 | ST 类型目录、序列化兼容与节点程序集 |
| 快速切模板显示错对象，保存到了错误模板 | 工作区 active/requested 身份、generation 与文档目标 |
| 保存成功但版本或搜索缺项 | 模板层 catalog 侧车，不先重写源 STN |
| 启动被拒绝、卡住或引擎结束后仍未完成 | 先核对起点和服务就绪，再看本次启动结果、整图终态和所属入口的后处理 |
| Quartz 行为与手动运行不同 | 核对 `FlowJob` 绑定的已保存版本、主工作区当前画布和超时设置 |
| 本地完成但客户输出不正确 | 项目收尾、结果映射和外部回写 |

## 验证边界

沿变更涉及的执行层验证，分别记录真实数据库、MQTT、设备和项目输出的验证范围。
