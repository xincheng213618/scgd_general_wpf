---
knowledge_id: "flow.index"
knowledge_type: "index"
status: "current"
summary: "按节点用途与执行归属定位 FlowEngineLib、Engine 本地节点和属性编辑器。"
aliases: ["Flow有哪些节点在哪里定义","NodeType","STNode","PropertyEditorTypeAttribute"]
code_paths: ["Engine/FlowEngineLib/Node","Engine/FlowEngineLib/Base","Engine/ColorVision.Engine/FlowProcessing/Nodes","Engine/ColorVision.Engine/PropertyEditor/FlowNodePropertyEditorRegistration.cs"]
related: ["flow.runtime","flow.editor","flow.node-extension","flow.templates","flow.workspace","flow.measurement","flow.conversion-calibration","algorithms.find-cross","algorithms.grid-distortion"]
---

# Flow 节点检索入口

按节点类型、执行位置和参数编辑方式定位源码。本页是检索路由，不复制易漂移的完整类清单。

## 按问题检索

| 问题 | 源码入口 | 相关主题 |
| --- | --- | --- |
| 公共流程节点与执行参数 | `Engine/FlowEngineLib/` | [FlowEngineLib](./engine-components/FlowEngineLib.md) |
| 本地执行、内存帧和宿主扩展节点 | `Engine/ColorVision.Engine/FlowProcessing/Nodes/` | [节点扩展](./extensions/flow-node.md) |
| 本地十字定位、搜索区域、结果文件与下游中心 | `FlowProcessing/Nodes/LocalFindCrossNode.cs` | [本地 FindCross](./algorithms/detectors/find-cross.md) |
| 本地点阵畸变、多口径指标及 ARVR 结果 | `FlowProcessing/Nodes/LocalGridDistortionNode.cs` | [本地点阵畸变 V2](./algorithms/detectors/grid-distortion-v2.md) |
| 通用节点参数如何选择属性编辑器 | `Engine/FlowEngineLib/PropertyEditor/`、`Engine/ColorVision.Engine/PropertyEditor/` | [PropertyGrid 契约](./ui-components/property-grid.md) |
| 复杂多模板或流程专用配置面板 | `Engine/ColorVision.Engine/FlowProcessing/Editor/NodeConfiguration/` | [模板与 Flow 链](./engine-components/template-flow-chain.md) |
| 模板存储、关联模板与导入导出 | `Templates/Flow/` | [模板与 Flow 链](./engine-components/template-flow-chain.md) |
| 当前画布、保存命令与工作区隔离 | `FlowProcessing/Editor/`、`FlowProcessing/Runtime/` | [Flow 编辑工作区](../01-user-guide/workflow/design.md) |
| 测量批次、调度与项目结果 | `FlowProcessing/Runtime/`、`FlowProcessing/Scheduling/` | [Flow 测量接入](./algorithms/templates/flow-engine.md) |

## 常见检索词

按节点标题、类型或设备字段搜源码，再沿 `Execute` 追踪实际输入、输出及本地或服务分发。

```powershell
rg -n "class .*Node|NodeType|FlowNodePropertyEditor|PropertyEditorType|NodeConfigurator" Engine/FlowEngineLib Engine/ColorVision.Engine/FlowProcessing/Nodes Engine/ColorVision.Engine/FlowProcessing/Editor/NodeConfiguration Engine/ColorVision.Engine/PropertyEditor
```

标注 `Obsolete` 的类型可能仍被旧流程序列化名称引用。新增节点时优先查当前替代类型和兼容要求，不因它不再出现在 UI 菜单中就删除旧类型。

类型无法解析时，画布以只读缺失结点占位并阻止执行。恢复组件后重开；手动替换后重新核对连线。 [节点类型加载](./engine-components/FlowEngineLib.md#节点类型加载)

通用 AI 节点的 `AlgorithmType` 历史编号 10、双输入 AI 节点的 `Algorithm2Type` 历史编号 2 对应已退役裁剪算子，加载时保持数值，执行时拒绝，需手动改选受支持的算子与模板。编号保留空位，后续算法不会重新编号；数据库中的旧模板与结果不会自动删除或转换。

## 修改时保持的边界

公共节点不直接依赖 Engine 高层 UI；依赖模板/量程属性编辑器、设备或内存图像宿主的节点留在 Engine，兼容节点集中在 `FlowProcessing/Nodes/Compatibility/`。普通参数用元数据驱动属性编辑器，复杂专用面板才进入 `NodeConfiguration/`。节点可发现、参数可编辑和执行正确是不同验证点。

## 验证入口与缺口

新建能力从类型注册及 `Obsolete` 过滤确认。已保存流程的兼容性要用对应版本的实际画布核对。
