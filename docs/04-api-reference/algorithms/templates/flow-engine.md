---
knowledge_id: "flow.measurement"
knowledge_type: "topic"
status: "current"
summary: "从工作区、计划任务或项目窗口启动测量，区分启动接受、图执行结果和业务最终化，核对批次归属、停止与超时。"
aliases: ["Flow 测量接入","流程批次绑定","流程就绪等待","FlowMeasurementExecution","StartMeasurementAsync","FlowEngineRun.Started","FlowEngineRun.Completion","FlowEngineManager.RunFlowAsync","RunFlowAndWaitForFinalizationAsync","FlowControlData","InsertForFlow"]
code_paths: ["Engine/ColorVision.Engine/FlowProcessing/Runtime/FlowEngineManager.cs","Engine/ColorVision.Engine/FlowProcessing/Runtime/FlowMeasurementExecution.cs","Engine/ColorVision.Engine/FlowProcessing/Runtime/FlowMeasurementBatch.cs","Engine/ColorVision.Engine/FlowProcessing/Runtime/FlowControlData.cs","Engine/ColorVision.Engine/FlowProcessing/Runtime/FlowExecutionSession.cs","Engine/ColorVision.Engine/FlowProcessing/Scheduling/FlowJob.cs","Engine/ColorVision.Engine/Dao/MeasureBatchModel.cs","Engine/FlowEngineLib/FlowEngineControl.cs","Engine/FlowEngineLib/FlowEngineControl.Execution.cs","Projects/ProjectARVRPro/ArvrFlowBatchReceipt.cs","Projects/ProjectKB/KBFlowBatchReceipt.cs"]
related: ["flow.architecture","flow.runtime","flow.templates","flow.session","ui.scheduler","projects.arvr-pro","projects.kb"]
---

# Flow 测量接入

工作区和项目窗口都通过 `StartMeasurementAsync` 启动节点图。先按调用方判断谁创建批次、谁负责最终结果。流程可能控制设备、写数据库或触发外部系统，运行前需确认模板、设备和数据目标并取得相应授权。

## 选择入口

| 调用方 | 输入与等待方式 | 需要核对的结果 |
| --- | --- | --- |
| 主工作区 | 在 UI 线程调用 `FlowEngineManager.GetInstance().RunFlowAsync()`，默认运行当前画布 | 等会话返回后只取得 `FlowControlData` 引擎结果 |
| 等待共享后处理 | 同一管理器的 `RunFlowAndWaitForFinalizationAsync()` | 读取 `FinalOutcome`、`PostProcessResults`。未进入最终化时可能返回 `null` |
| 定时执行 | [执行流程任务](../../ui-components/ColorVision.Scheduler.md)在主工作区按绑定的 `FlowKey` 选择已保存模板，再等待最终化 | 历史记录包含实际流程名、执行编号和最终状态。旧的未绑定任务使用当前画布 |
| 项目窗口 | [ARVRPro](../../projects/project-arvr-pro.md) 和 [KB](../../projects/project-kb.md) 自行准备批次并等待本次图执行结果 | 继续检查项目判定、保存和通信回写 |

前两种入口要求存在 WPF 应用。具体的模板选择、并发拒绝和共享后处理规则见[流程执行](../../../01-user-guide/workflow/execution.md)。

## 批次归属

项目自行创建 MySQL 批次时，先规范化流程编号并写入 `MeasureBatchModel.Code`，再通过 `BatchResultMasterDao.InsertForFlow(batch)` 在已验证的连接中插入批次。将同一个批次模型传给 `StartMeasurementAsync`，保留返回的数据库客户端工厂供原库回写。产品 SN 与流程编号分开保存。

`FlowMeasurementExecution` 在首个节点派发前绑定本次批次和运行跟踪状态。已入库批次须能核对编号、批次 ID、原连接及数据库维护状态。支持批次绑定的节点从本次运行资源取得原数据库，切换当前连接不会把结果写入新库的同号批次。未连接 MySQL 的共享会话见[流程执行中的本地取图说明](../../../01-user-guide/workflow/execution.md)。

## 等待与停止

- `FlowEngineControl.StartAsync` 返回的 `FlowEngineRun.Started` 表示启动是否被接受。未启动时检查起点、后续连线、服务就绪和占用状态。
- 已启动的图等待本次 `Completion`，得到 `FlowEngineEventArgs`。按 `Status`、`Message` 和错误节点判断终态。应用层通过 `FlowControlData` 映射结果。观察整图结束可订阅 `Finished`，不能依据同名起点或同一 SN 的通知完成新一轮等待。
- 停止、取消和超时只针对本次运行。若节点已提交整图结果，通知仍在等待，保留已提交的结果。设备停稳、服务回执和项目输出要分别核对。[引擎完成链](../../engine-components/FlowEngineLib.md#完成链路)

依赖原流程控制器或旧结果字段的插件需按当前宿主 API 重新编译。存量流程文件的节点标识和设备通信字段按各自的数据契约处理。
