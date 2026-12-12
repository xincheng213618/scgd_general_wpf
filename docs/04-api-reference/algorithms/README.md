---
knowledge_id: "algorithms.index"
knowledge_type: "index"
status: "current"
summary: "区分统一 Runner、ImageEditor 直接 native 分析与 Engine 模板/MQTT 算法，并按任务定位专题。"
aliases: ["算法代码在哪里","ColorVision.Algorithms","TemplateControl","MQTTAlgorithm"]
code_paths: ["UI/ColorVision.Algorithms/AlgorithmCatalog.cs","Engine/ColorVision.Engine/Templates/TemplateControl.cs","Engine/ColorVision.Engine/Services/Devices/Algorithm/MQTTAlgorithm.cs"]
related: ["algorithms.platform","algorithms.local-native-analysis","algorithms.find-cross","algorithms.template-overview","engine.template-design","algorithms.roi-routes","algorithms.poi-routes","engine.results"]
---

# 算法与模板知识入口

算法相关问题先区分三条执行链：`UI/ColorVision.Algorithms/` 的中立契约与统一 Runner、ImageEditor 中仍直接调用 native 的本地分析工具，以及 `Engine/ColorVision.Engine/Templates/` 的模板及服务接入。部分 `Algorithm*` 类只组装外部服务请求；本地菜单也不一定经过统一 Runtime，不能仅凭类名或目录判断执行位置和门禁。

## 按问题检索

AR 波导、Micro OLED/Micro LED 与双目整机的 RGB 套色、鬼影候选、屏体缺陷、Eyebox 扫描和全视场 SFR，见[显示图案计量](./detectors/display-metrology.md)。该入口支持离线图案与合成样本评价；物理标定、硬件扫描和量产验收范围分别说明。

| 问题 | 主题 | 主要源码 |
| --- | --- | --- |
| 新算法如何定义输入、参数、结果、overlay 与执行入口 | [统一图像算法平台](../../02-developer-guide/core-concepts/image-algorithm-platform-v1.md) | `UI/ColorVision.Algorithms/` |
| 本地节点的公式、图示与离线原理如何维护和交付 | [节点帮助接入](../extensions/flow-node.md) | `FlowNodeDocumentationAttribute.TopicId`、`Assets/Help` |
| FindLightBeads、GhostLocalAnalysis、旋转模板和双目调试实际走哪里 | [ImageEditor 本地 native 分析](./local-native-analysis.md) | `UI/ColorVision.ImageEditor/EditorTools/Algorithms/Calculate/` |
| 本地十字定位如何设置参数、解释中心/倾角并诊断失败 | [本地 FindCross](./detectors/find-cross.md) | `FindCrossLocal.cs`、`LocalFindCrossNode.cs` |
| 如何测量曲边白框两侧的红蓝分离并标定角度 | [白框横向色差](./detectors/white-frame-chromatic-aberration.md) | `WhiteFrameChromaticAberration.cs`、`LocalWhiteFrameChromaticAberrationNode.cs` |
| ONNX 应接在哪里，是否已经实现 | [ONNX 接入方案](../../02-developer-guide/core-concepts/onnx-inference-future-design.md) | 以该页状态和实际源码为准 |
| 模板如何发现、持久化、编辑与搜索 | [注册与持久化](../../03-architecture/components/templates/design.md)、[编辑与创建宿主](./templates/template-management.md) | `Templates/TemplateControl.cs` |
| 模板体系和算法服务如何衔接 | [接入概览](./overview.md)、[通用构件](./primitives/common-modules.md) | `Engine/ColorVision.Engine/Templates/` |
| Flow 选择模板并执行 | [Flow 接入](./templates/flow-engine.md)、[Engine 模板链](../engine-components/template-flow-chain.md) | `FlowProcessing/`、`Engine/FlowEngineLib/` |
| 历史结果和统一 overlay 如何进入图像画布 | [结果链](../engine-components/result-handoff-chain.md) | `ResultHandleRegistry`、`AlgorithmOverlayManager` |
| 模板菜单、属性面板、JSON 编辑器从哪里进入 | [菜单入口](./templates/template-menu-entries.md)、[JSON 模板](./templates/json-templates.md)、[PropertyGrid](../ui-components/property-grid.md) | `DisplayAlgorithmConfiguration.cs`、`Templates/Jsons/` |

## 按模板或业务关键词检索

| 关键词 | 主题 |
| --- | --- |
| POI、关注点数据 | [POI 模板](./templates/poi-template.md)、[POI 构件](./primitives/poi.md) |
| ROI、发光区 | [ROI 路由](./primitives/roi.md)、[FindLightArea](./templates/find-light-area.md) |
| AR/VR、Ghost、LED、灯条 | [ARVR](./templates/arvr-template.md)、[LED](./templates/led-detection.md) |
| Matching、模板匹配 | [Matching](./templates/matching-template.md) |
| 系统字典 | [SysDictionary](./templates/sys-dictionary-template.md) |

## 检索与判断边界

模板族页面记录适配层与参数契约。外部算法服务和私有 DLL 的行为以配套实现及现场证据核对。标为 `planned` 的方案仍待实现。

## 验证入口与缺口

先确认执行链，再使用匹配的算法服务、DLL 和数据验收。
