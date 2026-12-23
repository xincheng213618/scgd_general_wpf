---
knowledge_id: "algorithms.arvr"
knowledge_type: "reference"
status: "current"
summary: "ARVR 服务模板与结果版本、AI算法2 的 MTF 和十字计算本地调用条件、SFR 曲线与 CSV 范围。"
aliases: ["AI算法2", "Algorithm2InNode", "CV_Ali_findCross", "CV_Ali_calcMtf", "ARVR算法", "MTF SFR FOV模板对应哪个结果", "SFR2.0", "MTF2.0", "FOV2.0", "Ghost2.0", "Ghost1.0", "畸变2.0", "StereoFusion", "ARVR屏幕缺陷检测", "SFR曲线", "SFR导出CSV", "MTF@Freq", "Freq@MTF", "AlgorithmARVRNode", "TemplateMTF2", "ViewHandleSFR2", "Sfr2PlotWindow"]
code_paths: ["Engine/FlowEngineLib/Node/OLED/Algorithm2InNode.cs", "Engine/ColorVision.Engine/Services/Devices/Algorithm/Local", "Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalAlgorithmJsonFile.cs", "Engine/ColorVision.Engine/Templates/Jsons/SFR2", "Engine/ColorVision.Engine/Templates/Jsons/Ghost2", "Engine/ColorVision.Engine/Templates/Jsons/MTF2", "Engine/ColorVision.Engine/Templates/Jsons/FOV2", "Engine/ColorVision.Engine/Templates/Jsons/Distortion2", "Engine/ColorVision.Engine/Templates/Jsons/BinocularFusion", "Engine/ColorVision.Engine/Templates/Jsons/FindCross", "Engine/ColorVision.Engine/Templates/Jsons/DetectScreenDefects", "Engine/ColorVision.Engine/Services/Devices/Algorithm/JsonDisplayAlgorithmBase.cs", "Engine/ColorVision.Engine/FlowProcessing/Nodes/Compatibility/Algorithm/AlgorithmARVRNode.cs", "Engine/FlowEngineLib/Base/CVBaseServerNode.cs", "Engine/ColorVision.Engine/PropertyEditor/AlgorithmTemplatePropertiesEditor.cs", "Engine/ColorVision.Engine/Services/ResultHandleRegistry.cs", "Engine/ColorVision.Engine/Services/Devices/Algorithm/Views/AlgorithmView.xaml.cs", "Engine/ColorVision.Engine/Services/Results/AlgorithmResultDataSaver.cs", "Engine/cvColorVision/MQTTMessageLib/Algorithm/MQTTAlgorithmEventEnum.cs"]
related: ["algorithms.index", "algorithms.json-templates", "algorithms.template-menus", "algorithms.find-cross", "algorithms.grid-distortion", "engine.results", "algorithms.stripe-mtf"]
---

# ARVR 算法与模板

ARVR 远端入口通过算法服务计算，宿主负责选择模板、发送请求和展示结果。ImageView 与 Flow 另有共用自研算法的本地条纹 MTF 入口，直接编辑参数，不选择数据库算法模板。本页用于选择手动入口或流程算子、核对模板与结果版本，以及查看 SFR 曲线。各算法使用自己的参数模型；传统模板、JSON 模板和 POI 模板不能互换。

## 手动运行与模板对应关系

1. 在 **算法分析台 → 服务** 中选择 ARVR 算法。也可从图像右键菜单 **服务算法 → ARVR** 打开独立窗口。FOV2.0、MTF2.0、Ghost2.0 和十字定位（`FindCross`）也可从对应历史结果的调试入口运行。
2. 选择对应参数模板；需要编辑时使用模板旁的编辑命令。保存与创建步骤见[模板编辑入口](./template-menu-entries.md)和 [JSON 模板](./json-templates.md)。
3. 按算法配置关注点或 ROI。分析台直接使用当前原图，独立窗口可以更换图像。请确保算法服务能读取该文件。
4. 在分析台点 **运行** 或按 `Ctrl+Enter`，完成后在参数下方查看本次结果。独立窗口中点 **计算**，在算法历史中查看结果。创建 `MsgRecord` 只表示已建立请求记录并发起发送，完成状态以服务返回和历史结果为准。

下表中的编码和字典号属于模板身份，事件名属于请求协议；参数模板使用 JSON 模型。

| 手动入口 | 参数模板；编码 / 字典号 | 请求事件 | 结果处理器及额外版本条件 |
| --- | --- | --- | --- |
| ARVR → SFR2.0 | `TemplateSFR2`；`SFR` / `49` | `SFR` | `ViewHandleSFR2`；`Version == "2.0"` |
| ARVR → Ghost2.0 | `TemplateGhostQK`；`ghost` / `38` | `Ghost` | `ViewHandleGhostQK`；`Version == "2.0"` |
| ARVR → MTF2.0 | `TemplateMTF2`；`MTF` / `48` | `MTF` | `ViewHandleMTF2`；`Version == "2.0"` |
| ARVR → FOV2.0 | `TemplateDFOV`；`FOV` / `39` | `FOV` | `ViewHandleDFOV`；`Version == "2.0"` |
| ARVR → StereoFusion | `TemplateBinocularFusion`；`ARVR.BinocularFusion` / `35` | `ARVR.BinocularFusion` | `ViewHandleBinocularFusion` |
| ARVR → FindCross | `TemplateFindCross`；`FindCross` / `45` | `FindCross` | `ViewHandleFindCross`；`Version == "1.0"` |
| ARVR → 屏幕缺陷检测 | `TemplateDetectScreenDefects`；`ARVR.DetectScreenDefects` / `58` | `ARVR.DetectScreenDefects` | `ViewHandleDetectScreenDefects` |

表中 FindCross 是远端算法入口；图像编辑器的原生定位及诊断模式见[本地十字定位](../detectors/find-cross.md)。SFR2.0 手动请求使用事件 `SFR`。

### POI 与版本字段

- **SFR2.0、MTF2.0、FindCross**：配置界面有关注点模板，但 `JsonDisplayAlgorithmBase.Execute()` 只统一校验主模板与图像输入；各自仅在辅助模板选择有效时加入 `POITemplateParam`。不能把“有选择器”当作“发送前必填检查”，服务端要求需按对应协议确认。
- **屏幕缺陷检测**：辅助选择器标为 **ROI**，使用 POI 模板；未有效选择时仍发送 `POITemplateParam = { ID: -1, Name: null }`。请求还含 `OutputFileName`、`BufferLen`、`IsInversion = false`、`Color = 1`、`Channel = 1`；新配置输出文件名为 `result.json`，缓存大小为 `1024`。
- **SFR2.0、MTF2.0、FOV2.0、Ghost2.0**：手动请求明确带 `Params.Version = "2.0"`。Ghost2.0 还发送 `CIEFileName`。模板编码相同不代表请求参数可以互换。

这些请求通过 `TemplateParam` 引用模板身份，不在该字段中展开完整参数内容。修改模板后应确认保存成功，再核对服务实际读取的模板。

## Flow 接入

在 **ARVR算法**、**AI算法** 和 **AI算法2** 的配置列表里，先选 **算子**，再从 **参数模板** 行选择或管理对应模板。

| Flow 算子 | `operatorCode` | 参数模板 |
| --- | --- | --- |
| MTF | `MTF` | `TemplateMTF2` |
| SFR | `SFR` | `TemplateSFR2` |
| FOV | `FOV` | `TemplateDFOV` |
| 畸变 | `Distortion` | `TemplateDistortion2`（`distortion` / 字典 `40`）绑定 `TempName` |
| 双目融合 | `ARVR.BinocularFusion` | `TemplateBinocularFusion` |
| 十字计算 | `FindCross` | `TemplateFindCross` |
| 屏幕缺陷检测 | `ARVR.DetectScreenDefects` | `TemplateDetectScreenDefects` |

**AI算法** 和 **ARVR算法** 将 **POI模板** 作为独立属性行，供使用 POI 输入的算子引用。

**AI算法**、**AI算法2** 和 **ARVR算法** 的服务请求使用 `1024` 缓存大小。**AI算法** 和 **ARVR算法** 发送默认绿色。旧流程中这些节点原有的自定义 `Color` 和 `BufferLen` 在加载时忽略，重新保存时省略。

旧 **AI算法** 流程里的灯带检测和像素级灯珠检测、旧 **AI算法2** 流程里的灯带检测和 JND 仍能读取原配置。运行到这些算子时会提示重新选择。新建 **AI算法2** 节点默认选用 MTF。

旧版 SFR 寻边已移除。按算子名称保存的旧流程需在旧版中替换对应算子后再升级。数据库原有记录继续保留，当前版本已移除对应模板入口、历史结果详情及专用导出。

ARVR算法、通用算法和 AI算法2 的 SFR 参数选择器均使用 SFR2.0 JSON 模板。已有流程保存的旧 SFR 模板名称不会自动迁移，应重新选择 SFR2.0 模板并保存流程；字典号 `9` 的 Gamma 模板不能直接作为字典号 `49` 的 JSON 模板使用。

**ARVR.Ghost算法** 流程节点已移除。通用算法的鬼影参数选择器使用字典号 `38` 的 Ghost2.0 JSON 模板。字典号 `7` 的 Ghost1.0 模板不会自动转换。历史列表不按 Ghost 版本筛选，明细和导出按 `Version == "2.0"` 匹配 Ghost2.0 处理器。

### AI算法2 直接调用本机服务算法库

**MTF** 和 **十字计算** 沿用原节点、连线与参数模板，无需切换开关。图像接 `IN_IMG`，关注点布点接 `IN_ROI`。两个输入按端口和本次运行轮次配对，允许任意到达顺序。

- 图像分支提供方向已确定的 8 或 16 位单通道、三通道 RAW 帧时，节点从内存读取像素。布点可来自本地 Re 的内存句柄或上游布点结果。旧重映射配置的本地执行条件见[布点和校正节点](../../engine-components/flow-conversion-calibration-nodes.md)。
- 本机按 Windows 服务 `CVMainService_x64` 的安装位置解析 `plugin\Algorithm\CV_algorithm.dll`。MTF 2.0 与 FindCross 1.0 分别调用 `CV_Ali_calcMtf`、`CV_Ali_findCross`，使用原 JSON 模板和按原服务规则取整的 `RoiRects`。持久化流程使用本批次数据库中的模板。SFR、缺少适配的 RAW 帧、模板或算法库时走原服务。SDK 已执行并返回失败时沿用“允许失败继续”，不会补发一次服务请求。
- 节点记录中的 `Backend=Local`、`LibraryVersion` 和 `ImageRead=false` 可用于核对执行路径。相机的“保存文件”独立生效。关闭前须确认其他分支不依赖磁盘图像，缓存淘汰后无法从该路径重新打开原图。
- 开启结果保存时仍写入算法历史。成功记录的明细通过 `ResultFileName` 指向 SDK 输出的 JSON，失败记录保留错误信息。十字 RGB 分离及下方的自研条纹 MTF 保持各自原有算法。

### 本地条纹 MTF

本地 **MTF计算(V2)** 与 ImageView 共用条纹对比度算法，优先使用校正亮度 Y，无校正时沿用原灰度取样，不读取数据库算法模板。输入、取样公式、四部定位、输出单位和结果兼容集中在[本地条纹 MTF](../detectors/stripe-mtf.md)。

### 公共请求字段

**ARVR算法** 默认算子为 `MTF`，输出文件为 `result.json`。流程请求使用 `AlgorithmParam_ROI`，由节点及 `CVBaseServerNode` 填充。

| 字段 | 来源与限制 |
| --- | --- |
| `TemplateParam` | `BuildTemp()` 使用节点模板 ID、名称；未解析 ID 初值为 `-1` |
| `POITemplateParam` | 对所有算子创建 `{ ID: -1, Name: POITempName }`，不是手动界面解析后的 POI ID |
| `ImgFileName`、`FileType` | 非空节点图像路径才填充；空路径不自动补成上一步图像路径 |
| `Color`、`Channel` | 两者均使用 `GREEN` |
| `MasterId`、`MasterValue`、`MasterResultType` | 优先读取连接的上一步服务节点响应，否则尝试开始节点同名数据；有引用字段不证明对应结果有效 |
| `SMUData` | 仅从开始节点的 `SMUResult` 读取并转换，没有值则为 `null` |
| `OutputFileName`、`BufferLen`、`IsInversion` | 输出文件取节点配置，缓存为 `1024`，反转为 `false`。文件名存在不代表文件已生成 |

这条 Flow 请求模型没有手动 2.0 入口的 `Params.Version`、`CIEFileName` 字段。手动成功而流程失败时，应比对完整请求及服务协议，不能仅比较事件名或模板名称。图像路径、上一步结果引用、SMU 数据也应分别核对。

## 结果版本与处理器选择

结果处理器先匹配 `ViewResultAlg.ResultType`，再执行各自的 `CanHandle1` 条件。上表标注的版本是**返回结果的 `Version`**；JSON 模板、请求版本和返回版本是不同层次，选择 JSON 模板不保证结果一定进入 V2 处理器。双目融合和屏幕缺陷检测分别使用结果类型 `ARVR_BinocularFusion` 和 `ARVR_DetectScreenDefects`。

双目融合历史结果从记录所属数据库读取中心和转角明细。没有测量、明细读取失败或包含非有限数值时，保存报告失败并保留原 CSV，原数据恢复后可重试。有效的一条或多条测量按原六列追加到 `ARVR_BinocularFusion.csv`，实测零值照常导出。

屏幕缺陷明细支持内联 JSON 和 `ResultFileName`。提供路径时读取指定文件，文件缺失、损坏或未声明有效的非负整数 `DefectCount` 时，数据列保存报告失败并保留已有 CSV。明确的零缺陷和没有矩形明细的正数摘要均可导出。数据恢复后可再次保存。

`ViewHandleDistortion2` 仅接受 2.0 结果。旧模板、调试和结果读取入口均已淘汰；已有远端流程引用不会自动改写，应重新选择畸变2.0模板或改用本地节点。数据库旧记录不会删除，但不再提供专用明细显示、叠加和 CSV 导出。V2 无明细失败记录显示失败原因和参数；成功记录使用一条 JSON 文件明细。[本地点阵畸变 V2](../detectors/grid-distortion-v2.md) 也通过此结构交给 ProjectARVRPro，定位后可选择 TV、九点口径；有效的相对光学估计自动写入既有光学字段，并标明未经独立标定。公共装载、显示和保存链路见 [Engine 结果展示](../../engine-components/result-handoff-chain.md)。

畸变 2.0 数据列按日追加到 `Distortion_yyyyMMdd.csv`。执行失败、明细缺失或重复、文件无效、TV 比值不成对，或没有可写入既有列的实测比值时，导出报告失败并保留已有 CSV。可从结果文件菜单检查已知文件，修复后重试。实测零值保留，缺省的可选值留空，只有四角几何的结果可在历史视图检查。

## SFR 曲线与 CSV

`ViewHandleSFR2` 只接收版本 `2.0` 的 SFR 结果，明细通过一条 `DetailCommon` 的 `ResultFileName` 指向 JSON 结果文件。文件包含关注点 `name`、各曲线 `id`、`frequency` 和 `domainSamplingData`；文件必须在宿主可读。

历史结果右键菜单可打开结果集和 SFR 预览窗口 `Sfr2PlotWindow`。窗口支持关注点、四边及水平/垂直平均曲线选择，以及按曲线名称查询 **MTF@Freq**、**Freq@MTF**。曲线打不开时检查返回版本、明细数量和结果文件路径，再检查 JSON 数据。原库修正无效的文件路径后，重新选择同一条历史记录可更新结果集和预览菜单。

预览和 **保存数据列** 都按每条曲线的两个数组较短长度配对，需要至少一组采样，所有配对值须为有限数字。导出包含所有关注点的曲线采样，列为 `name,id,frequency,value`，保留全部有效配对。文件名为 `{Batch}{ResultType}.csv`，每次导出追加表头和数据。明细数量不为一、文件不可读或采样校验失败时，保存报告失败且既有 CSV 保持原样。数据恢复后可再次保存。

旧版专用结果读取、曲线窗口和 CSV 导出已淘汰；数据库旧记录保留，但不能通过 2.0 处理器读取旧明细。SFR2.0 和自研本地 SFR 的参数、结果链路保持独立。

## 源码与验证边界

手动适配器和结果处理器与模板位于同一算法目录。SFR 曲线及查询位于 `Templates/Jsons/SFR2/Sfr2PlotWindow.xaml.cs` 和 `Sfr2PlotControl.xaml.cs`。`AlgorithmARVRNode` 组装流程请求，`AlgorithmTemplatePropertiesEditor` 负责参数模板选择。

使用对应结果样例核对算法请求、返回版本、SFR 曲线和导出。远端 ARVR 服务和现场绘制需联调。
