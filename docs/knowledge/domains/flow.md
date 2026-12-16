---
generated_knowledge_index: true
search: false
editLink: false
prev: false
next: false
---

# 流程编排与执行

> 自动生成的领域目录。修改主题 Markdown 元数据后运行 `node docs/.vitepress/scripts/knowledge.mjs generate`；不要手工编辑。

流程编辑、节点运行、参数传递与完成语义。 返回[知识总入口](../index.md)。

只读与当前问题相关的主题，再核对源码和测试。`规划`、`历史`不代表当前能力。

- [Flow 节点检索入口](../../04-api-reference/flow_nodes_summary.md) — `flow.index`
  按节点用途与执行归属定位 FlowEngineLib、Engine 本地节点和属性编辑器。

- [Flow 架构与责任边界](../../03-architecture/components/engine/flow-engine.md) — `flow.architecture`
  Flow 的画布、节点图执行、模板存储和工作区职责，以及共享会话与项目窗口如何启动测量、判断业务完成。

- [Flow 运行诊断、中断恢复与 Incident 处置](../../04-api-reference/engine-components/flow-diagnostics.md) — `flow.diagnostics`
  Flow本地诊断SQLite快照、节点尝试与Incident事件列表的读写边界；快照不保证包含未保存画布，终态持久化与业务结果分开，中断恢复不续跑节点，心跳不是判死条件。

- [Flow 测量接入](../../04-api-reference/algorithms/templates/flow-engine.md) — `flow.measurement`
  从工作区、计划任务或项目窗口启动测量，区分启动接受、图执行结果和业务最终化，核对批次归属、停止与超时。

- [流程执行：启动、停止与最终化](../../01-user-guide/workflow/execution.md) — `flow.session`
  从工作流程面板或流程编辑器开始执行；流程停止请求与结果返回按启动准备、引擎和前后处理收尾分阶段判断，区分当前画布、诊断快照、执行耗时和结果落库；停止请求不保证设备停稳。

- [Flow 模板、持久化与流程包](../../04-api-reference/engine-components/template-flow-chain.md) — `flow.templates`
  Flow 本地 SQLite 与 MySQL 配置存储、保存基线、导出/删除勾选范围、cvflow v3 包兼容，以及版本/搜索侧车的失败边界。

- [流程编辑器：画布与工作区文档命令](../../01-user-guide/workflow/design.md) — `flow.workspace`
  流程编辑器的打开与保存步骤、导出/删除范围、切换提示和工作区隔离；区分当前画布与已保存模板。

- [FlowEngineLib 节点扩展](../../04-api-reference/extensions/flow-node.md) — `flow.node-extension`
  说明服务与本地节点基类、请求与响应扩展点、分支输入隔离、属性编辑和流程完成的边界。

- [Flow 转换与校准节点](../../04-api-reference/engine-components/flow-conversion-calibration-nodes.md) — `flow.conversion-calibration`
  定位 Flow 数据转换、图像转换、校准及属性选择器。

- [ST.Library.UI](../../04-api-reference/engine-components/ST.Library.UI.md) — `flow.editor`
  说明 ST WPF 节点画布、端口、类型目录及 STN 兼容边界。

- [FlowEngineLib](../../04-api-reference/engine-components/FlowEngineLib.md) — `flow.runtime`
  节点图加载、服务绑定、弃用节点兼容，以及 FlowEngineControl 的启动、停止、超时与结果返回。
