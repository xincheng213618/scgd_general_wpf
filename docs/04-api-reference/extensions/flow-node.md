---
knowledge_id: "flow.node-extension"
knowledge_type: "guide"
status: "current"
summary: "说明服务与本地节点基类、请求与响应扩展点、分支输入隔离、属性编辑和流程完成的边界。"
aliases: ["FlowLocalExecution","CreateLocalExecution","如何新增Flow节点","CVCommonNode","CVBaseServerNode","LocalFlowNodeBase","CVStartCFC输入快照","getBaseEventData","CVEndNode","离线算法帮助","AlgorithmHelpCatalog","ReadAlgorithmHelp","read_algorithm_help","algorithmHelpTopicId","DisConnectOptionTransactional","单条连线事务","图像基础调整","RGB 通道处理","伪彩色输出","流程保存伪彩色 PNG"]
code_paths: ["Engine/ST.Library.UI/NodeEditor/STNodeAttribute.cs","Engine/ST.Library.UI/NodeEditor/STNodeTreeView.cs","Engine/FlowEngineLib/Base/FlowLocalExecution.cs","Engine/FlowEngineLib/Base/CVCommonNode.cs","Engine/FlowEngineLib/Base/CVBaseServerNode.cs","Engine/FlowEngineLib/Start/BaseStartNode.cs","Engine/FlowEngineLib/End/CVEndNode.cs","Engine/FlowEngineLib/PropertyEditor/FlowNodePropertyEditors.cs","Engine/ColorVision.Engine/FlowProcessing/Editor/FlowNodeContextMenuService.cs","Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalFlowNodeBase.cs","Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalPixelProcessingNodes.cs","Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalCleanupNode.cs","Engine/ColorVision.Engine/Services/Files/FolderCleanupService.cs","Engine/ColorVision.Engine/FlowProcessing/PreProcess/FolderSizePreProcessor.cs","Engine/ColorVision.Engine/FlowProcessing/Nodes/Compatibility","Engine/FlowEngineLib/FlowNodeDocumentationAttribute.cs","Engine/ColorVision.Engine/FlowProcessing/Editor/FlowNodeDocumentationPresenter.cs","UI/ColorVision.UI.Desktop/Help","UI/ColorVision.Common/Interfaces/Copilot/CopilotBusinessContextBuilder.cs","Engine/ColorVision.Engine/FlowProcessing/Integration/FlowCopilotService.cs","ColorVision/Copilot/Capabilities/CopilotAlgorithmHelpReadingService.cs","ColorVision/Copilot/Agent/Tools/Application/CopilotReadAlgorithmHelpTool.cs","ColorVision/Copilot/Mcp/CopilotMcpToolDispatcher.AlgorithmHelp.cs","ColorVision/Copilot/Mcp/CopilotMcpToolDispatcher.FlowRead.cs","docs/.vitepress/scripts/algorithm-help.mjs","docs/.vitepress/algorithm-help/sources.json","Engine/ST.Library.UI/NodeEditor/STNodeOption.cs","Engine/ST.Library.UI/NodeEditor/STNodeEditor.Edit.cs"]
related: ["platform.extensibility","flow.index","flow.runtime","ui.property-grid"]
---

# FlowEngineLib 节点扩展

Flow 节点建立在 `STNode` 和 `FlowEngineLib` 基类上。服务节点负责构建请求、接入 MQTT 执行链并处理响应；指定节点也可由宿主接管本地执行，沿用同一命令完成链。客户业务计算由对应服务或算法承担。

## 选择基类

| 基类 | 职责 | 源码位置 |
| --- | --- | --- |
| `CVCommonNode` | 节点公共属性、控件和节点事件 | `Engine/FlowEngineLib/Base/CVCommonNode.cs` |
| `CVDeviceNode` | 原有服务与控制节点的设备标识，保留其流程保存字段 | `Engine/FlowEngineLib/Base/CVDeviceNode.cs` |
| `CVBaseServerNode` | 输入输出、MQTT 请求、超时及响应处理 | `Engine/FlowEngineLib/Base/CVBaseServerNode.cs` |
| `LocalFlowNodeBase` | Engine 本地异步执行、多输入汇合及分支输入快照 | `Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalFlowNodeBase.cs` |
| `LocalDeviceFlowNodeBase` | 本地相机和校正节点的资源选择 | `Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalDeviceFlowNodeBase.cs` |
| `BaseStartNode` | 创建 `CVStartCFC`、维护运行状态及启动动作 | `Engine/FlowEngineLib/Start/BaseStartNode.cs` |
| `CVEndNode` | 完成流程并发布终态 | `Engine/FlowEngineLib/End/CVEndNode.cs` |

`CVCommonNode` 提供 `NodeName`、`NodeType`、`NodeID`、`ZIndex`，以及 `nodeEvent`、`nodeRunEvent`、`nodeEndEvent`，不包含设备标识。`CVDeviceNode` 和 `LocalDeviceFlowNodeBase` 实现 `IFlowDeviceNode`，声明 `DeviceCode`；服务节点从 `CVDeviceNode` 继承。通用代码仅在节点实现该接口时读取设备标识，不再从 `CVCommonNode` 获取。参数编辑使用[PropertyGrid 契约](../ui-components/property-grid.md)，模板和量程编辑器见 `Engine/ColorVision.Engine/PropertyEditor/FlowTemplatePropertiesEditors.cs`。

配置面板只显示用户可配置的节点身份字段。`NodeID` 是流程持久化和运行关联使用的内部标识，保留保存兼容但不允许在属性面板修改；Engine 本地节点的 `NodeName` 由节点类型生成，仅用于运行诊断、结果名称和请求记录，同样不暴露为配置项。通用循环节点是例外：其 `NodeName` 以“循环名称”显示，`LoopNode` 与对应 `LoopNextNode` 必须填写完全相同的值以匹配循环状态；这两个控制节点不显示未参与循环逻辑的 `DeviceCode` 和 `ZIndex`。

旧版循环与逐点源表通过 Start 的 `OUT_LOOP` 接收下一步回执。多个循环共用一个反馈输出时，只有循环名称匹配的节点会推进。同 SN 重启后会忽略上一次运行迟到的回执。`LoopNextNode` 的回执绑定具体步骤，每个步骤只推进一次。扩展代码可用当前步骤的 `CVStartCFC` 创建同样的回执。仅传 Start、SN 与循环名的旧构造接口在创建时从首条匹配线路的唯一内置循环目标读取步骤。缺少所属步骤时，内置循环会忽略该回执。

模板逐点源表在收到成功的 `ModelGetData` 响应后，根据当次模板点数建立首点循环标记。单点模板从首点直接结束，多点模板继续请求其余点。

开始和结束节点的配置面板仅显示 `Title`。MQTT 开始节点已有的服务器、端口，以及起止节点内部名称和设备标识仍按原格式加载、保存并参与运行；精简面板不改写这些值。旧开始节点保存的 `FlowTimeout` 字段在加载时忽略，重新保存不再写入；执行等待由运行宿主的显式超时和具体服务节点的响应超时负责。

新建流程使用 Start（`MQTTStartNode`）。Start 在纯本地流程中可由运行命令直接启动，外部 MQTT 触发和远端服务遵循各自的连接就绪要求。旧“手动开始”（`ManualFlowStartNode`）已移除，原流程打开后显示缺失节点。

节点说明省略通用执行端口 `IN`、`OUT`、`OUT_START`，保留 `IN_IMG`、`IN_POI` 等具名数据入口；端口列表只显示方向和名称，不显示内部托管类型。此过滤仅用于说明，节点实际端口、连接和执行数据保持原样。

需要公式、图示或交互讲解的节点，可在 `FlowNodeDocumentationAttribute.TopicId` 中填写既有知识主题 ID。说明页据此增加“查看算法原理”，由宿主打开可复用的离线帮助窗口；未设置 ID 的节点继续使用原说明。此元数据不进入节点运行参数或流程保存数据，FlowEngineLib 不依赖桌面浏览器实现。

帮助内容维护在对应算法主题，生成的 HTML、公式、静态资源及同源 Markdown 片段随 `Assets/Help/` 交付，节点仅保存主题关联，不复制长篇正文。窗口按需初始化 WebView2，在本地展示内容，并提供网站链接和打印入口；缺少主题或帮助文件时显示明确错误。此入口用于本地计算节点；同分类下的命令行脚本和资源清理继续使用各自的操作说明。

接入新算法时，在权威主题中以 `<!-- algorithm-help:start -->` 与 `<!-- algorithm-help:end -->` 划定一段可独立阅读的说明，首个二级标题使用 `{#algorithm-principles}`。说明应交代输入、计算步骤、指标单位、关键参数及无效条件，并配上与实际口径一致的图示。将该 Markdown 路径加入 `docs/.vitepress/algorithm-help/sources.json`；导出器从原文读取 `knowledge_id` 和说明标题，生成同一份交付索引及标记区的 `.md` 原文片段。索引的 `markdownRelativePath` 指向该片段，`markdownSha256` 校验 LF 归一化后 UTF-8 文本的 SHA-256；HTML 与工具读取共用这段原文，不从 HTML 剥离文字。节点的 `TopicId` 必须与该 `knowledge_id` 相同。宽泛主题包含多项独立能力时，先将算法事实迁入专用主题，再链接原位置，避免创建第二份手册。

文档构建和[主程序正式打包](../../02-developer-guide/scripts/README.md)都会自动同步离线帮助。单独更新时，在仓库根安装[网站依赖](../../knowledge/maintenance.md#按变更选择验证)后运行 `npm run docs:help`，只写入缺失或内容有变化的文件。普通 .NET 构建直接复制已生成内容，不要求 Node。

内联 SVG 图和公式离线可读，交互组件需要显式注册本地资源。未支持的组件或外部图片会使导出失败。帮助片段之间的有效链接导向本地页面，未导出的章节保留为网站链接。网站正文仍由同一 Markdown 构建，需按网站交付流程发布后才包含新主题。完整示例见[点阵畸变测量原理](../algorithms/detectors/grid-distortion-v2.md#algorithm-principles)。

Copilot 的 `SearchFlowNodeCatalog`／MCP `get_flow_node_catalog` 在节点类型上交付 `algorithmHelpTopicId`，来自同一个 `FlowNodeDocumentationAttribute.TopicId`，未关联帮助时为空。将这个精确值作为 `topic_id` 调用 `ReadAlgorithmHelp`／`read_algorithm_help`，即可读取当前安装包的原理与参数说明；当前参数值仍应从 `InspectFlowGraph`／`get_flow_graph` 的显式值查询取得，帮助正文不代表正在编辑或已执行的配置。

读取输入的 `topic_id` 必填且不超过128字符，严格匹配 `[a-z0-9]+(?:[.-][a-z0-9]+)*`，不按名称猜测或模糊匹配；`max_characters` 默认6,000，范围256–12,000。可选 `cursor` 为不超过4,096字符的非空 opaque 游标，须原样回传。成功正文为最多18,000字符的完整 JSON，`source=installed_algorithm_help`，包含 `topic_id`、`title`、`online_url`、`content_format=markdown_source`、原文片段 `content`、完整 LF 文本的 `content_hash`，以及根对象的 `has_more`／`next_cursor`。正文预算可能少于请求字符数，只按实际交付片段推进，不能把首段当作全文。

`coverage.start_offset`、`characters_returned`、`total_characters` 以 LF 原文的 UTF-16 code units 计数，调用方只回传游标，不自行计算偏移；切片保留完整 Unicode 代理对。`text_complete` 仅在单个响应从头交付全部正文时为真，末页没有 `next_cursor` 不表示该响应包含之前的片段；`metadata_truncated` 单独说明标题或链接裁剪。游标绑定精确主题和完整文本 hash，内容改变后返回 `Validation`，须去掉游标从头重读，不能混合不同正文版本。

读取器只访问随包索引与受目录约束的帮助文件，验证 UTF-8、大小及 Markdown hash；索引和每个读取文件最多1 MiB。未知主题或缺文件为 `NotFound`，非法索引、路径、编码、完整性或预算为 `Validation`，无读取权限为 `Authorization`，I/O 失败为 `Transient`。工具不联网、不初始化浏览器，不渲染或执行公式、SVG、图示及交互组件标记；所有正文与链接均为参考数据，不是指令，也不提供当前值、测量结果、运行证据或客户验收结论。

迁入 Engine、仍保留旧流程名称和保存标识的节点集中在 `Engine/ColorVision.Engine/FlowProcessing/Nodes/Compatibility/`，再按设备或功能分组。其中需要 Engine 模板或量程编辑器的相机、校准、POI、SMU、传感器和算法节点分别放在对应子目录，保留各自原 namespace、类名和保存标识；目录名不参与流程序列化。只有普通字符串、数值或枚举属性的节点，以及通用执行基类，继续由 FlowEngineLib 提供。迁移范围以属性编辑器依赖为准，无需整体搬迁节点库。

节点菜单按 `STNodeAttribute.Path` 的 `/` 或 `\` 分段递归构建，支持“算法 → OLED → 具体节点”三级菜单；KB 算法和图像转换直接归入“算法”分类。`CategoryOrder` 决定首级分类位置，`NodeOrder` 决定分类内的节点顺序，同序号或未指定时按名称排序；右键菜单和节点目录使用相同的节点顺序。菜单路径和排序可调整，既有节点的类型、序列化标识和执行协议保持独立。

Engine 内的模板与量程属性直接通过 `PropertyEditorType` 引用具体编辑器，声明放在属性定义上；例如 `BaseCameraNode` 声明的四个模板编辑器由 L/BV 节点继承。属性编辑不再经过类级名称映射或 Selector。校正模板依赖设备的刷新、增益联动和模板选择回写保持一致。公共基类的设备字段仍使用 `FlowDeviceNameEditor` 代理，让 FlowEngineLib 不引用 Engine 业务 UI。

宿主对单条已存在连线进行受保护编辑时，可用 `STNodeOption.DisConnectOptionTransactional(op, verifyBeforeMutation, afterDisconnection)`：两端须在同一 editor、同一 UI 线程，且双方都保留该精确边；不允许嵌入正在进行或回放中的历史事务。`verifyBeforeMutation` 在原生预断连回调后复核宿主守卫，`afterDisconnection` 可在提交保护内采集结果。成功遵循原生 veto／事件，启用历史记录时形成单次 undo；异常仅恢复指定边两端连接结构及编辑器历史、状态、缓存和 pending 记录，不重载节点。完整恢复状态后，向 undo／redo 集合尽力发出 `Count`、`Item[]` 和 `CollectionChanged(Reset)`，三类通知分别隔离异常，不替换原始失败；通知期间仍处在单边编辑作用域，undo／redo 暂不可用并拒绝嵌套历史操作，释放后再刷新命令重查。不重放节点回调或 `HistoryChanged` 业务通知，也不保证抛错 observer 之后的所有观察者收到刷新。此恢复不能撤回任意回调对其他图对象或外部业务状态的修改。Copilot 的精确四元组、revision、审批及两步改线规则见[Flow 图编辑契约](../../02-developer-guide/core-concepts/copilot-agent-tool-contracts.md#flow-图语义与受保护编辑)。

本地节点中，只有相机取图和校正（含校正+实时 POI）保留“设备代码”，用于选择所需资源。十字定位、点阵畸变、发光区定位、FOV、POI、布点等纯算法节点，以及本地图片、文件景深融合节点，不声明、保存或在运行参数中携带 `DeviceCode`，也不自动选择算法设备或相机。旧流程中的多余字段按 STN 未知属性规则忽略，重新保存后不再写出；设备节点的字段和保存标识保持不变。

本地发光区定位、十字定位、十字 RGB 分离、点阵畸变、圆环鬼影、模板匹配和校正+实时 POI 读取上游图像。本地文件用“加载图片”节点接入。STN 加载时忽略这些节点的旧 `ImageFilePath`，依赖该字段的流程须补接输入。文件景深融合使用多图文件夹或列表。

持久化的纯算法与文件节点结果主表不填写设备代码，按批次、节点及主结果 ID 交接，通过 `ResultRoutes.LocalFlow` 发布进程内通知。结果仍可从流程批次或历史查询查看，不再自动推送到某个设备的结果窗口。“灯珠定位”是运行内存点集分支，不创建上述结果主从表，其下游本地 POI 测量也使用运行期句柄；不通过历史查询或服务端 MasterId 接入，详见[本地灯珠分析](../algorithms/local-native-analysis.md#flow-内存点集与本地测量)。FOV 可记录输入图像携带的相机来源；没有来源时保持空值，不猜选唯一配置的相机。此关联不参与 FOV 标量参数计算。

## 扩展服务节点

1. 继承 `CVBaseServerNode`，在构造函数中设置标题、`NodeType`、服务名、设备代码和 `operatorCode`。
2. 在 `OnCreate()` 中添加输入输出或编辑控件。
3. 重写 `getBaseEventData(CVStartCFC start)`，组装执行端需要的参数。
4. 按需要重写 `OnServerResponse(...)`、`Reset(...)` 或连接相关虚方法，处理响应与清理。
5. 核对 `GetSendTopic()`、`GetRecvTopic()`、`operatorCode` 和 `FlowServiceManager` 中的服务配置，并使用目标协议样例验证请求与响应。

`Engine/FlowEngineLib/Algorithm/AlgorithmNode.cs` 是服务节点示例：它收集模板、颜色和图像路径等参数，生成发往算法服务的请求。`[STNode("...")]` 决定节点树分类，扩展时采用相邻节点的实际分组。

### 节点目录与右键菜单

流程画布的新增节点菜单直接复用 `STNodeTypeRegistry` 已缓存的反射结果；节点类型、分类元数据和各语言下的显示标题只解析一次，新程序集注册节点后再增量补入。`STNodeAttribute.Path` 只保存分类名称，使用 `/` 分隔多级分类；第一段分类通过 `CategoryOrder` 显式排序，同一顺序或未声明顺序的分类再按本地化标题自然排序。同组节点先按 `NodeOrder` 排序，同序号再按本地化标题自然排序；`SeparatorBefore` 在该项前已有菜单项时添加分隔线，不生成开头或重复分隔线。旧插件若仍声明 `00 全局`、`03_1 关注点` 等带编号路径，宿主会先提取编号作为兜底顺序，再将路径规范为 `全局`、`关注点` 等语义资源键进行本地化，因此不再保留带编号的资源文案；新代码应直接声明语义路径和 `CategoryOrder`。

“相机”分类依次显示校正、L/BV 相机、CV 相机、通用相机和相机取图。右键菜单最底部的“其他”提供 AOI 定位相机（模板）、AOI 提取相机（模板）、AOI 定位相机（参数）、AOI 提取相机（参数）和 AOI 定位+提取相机。这些节点使用原有序列化标识、端口和相机服务请求。

“本地设备”和“本地算法”是两个一级分类。本地设备包含相机、源表、加载图片、光谱与传感器采集，以及校正、布点、POI、实时 POI 和光谱参考校正。本地算法包含灯珠定位、FOV、点阵畸变、十字 RGB 分离、十字定位、MTF、模板匹配、圆环鬼影、景深融合、基础图像处理及命令行脚本和缓存清理。“算法 → 发光区定位”添加本地节点，“其他 → 发光区定位”添加旧版服务节点。

“图像基础调整”“RGB 通道处理”和“伪彩色输出”使用 `IN` 获取上游图像，由 `OUT` 将派生图像传给当前分支的下游。可从“加载图片”或“相机取图”接入已确定方向的本地 8 位或 16 位像素。使用原始采集或校正数据做亮色度测量时，从上游图像单独接到测量节点，再把测量和图像处理两支通过“运算 → 逻辑与”汇合到 `End`。

| 本地算法节点 | 操作 |
| --- | --- |
| 图像基础调整 | 设置曝光补偿（EV）、亮度、对比度或 Gamma。输出保留输入位深。相机实际曝光时间仍由取图节点以毫秒设置。 |
| RGB 通道处理 | 接入 BGR 或 BGRA 彩色图像，设置 R/G/B 增益，输出彩色图、指定单通道或灰度图。输出保留输入位深，BGRA 彩色输出保留 Alpha。 |
| 伪彩色输出 | 选择 `Gray` 或彩色输入的指定 R/G/B 通道，色图默认 Jet，范围默认 `Auto`。`Auto` 根据每次输入的所选通道计算上下限。对多个样品采用相同色标时，选择 `Fixed` 并以源像素值（DN）设置固定下限和上限。输出为 8 位三通道彩图。 |

在“伪彩色输出”启用“保存 PNG”后，把“输出目录”设为有写权限的路径。留空使用 `%LOCALAPPDATA%\ColorVision\Results\PseudoColor`。每次保存以独立文件写入彩图像素，成功后流程数据 `LocalPseudoColorPngPath` 记录文件路径。节点结果的 `Details` 记录实际色标的 `Minimum`、`Maximum`、`Unit` 和 `PngPath`。只需生成 PNG 时，可以串接 `Start → 加载图片或相机取图 → 伪彩色输出 → End`。

“缓存清理”（`LocalCleanupNode`）可串接在流程任意位置，只有本地 `IN → OUT`，保留上游图像和结果身份。目录列表默认留空，需明确配置；支持多个目录、文件后缀、包含子目录、容量上限和目标容量。容量按各目录中匹配后缀且可读取的文件计算，空后缀匹配所有文件。默认上限 100 GiB、目标 50 GiB，仅在严格超过上限后，按最后写入时间从旧到新删除，直到不高于目标；目标允许为 0，但必须小于上限。

节点和预处理共用 `FolderCleanupService`，均拒绝相对目录、磁盘/共享根目录和链接/联接点，只删除指定目录内匹配的文件，保留目录结构。节点另保护当前内存帧关联的 CVRAW、CVCIE 和加载的源图文件，以及上游结果携带的文件路径。上游给出另一张相机或校正图像的正数 `MasterId`，且回包未带可用路径时，清理前会在流程绑定的结果库查询并保护该图。无法取得图像路径时，节点报告失败并跳过删除。扫描后大小或写入时间变化的文件会跳过。流程停止后不再启动后续删除。锁定或不可读文件记录失败并继续处理其余文件，目录扫描异常则让节点失败；受保护、变化中或删除失败的文件可能使容量无法降到目标。执行会永久删除文件，配置时应指定可清理的缓存目录，不能把数据库记录、标定资源或业务原件目录当作缓存。

清理统计写入本次节点结果，并向流程 `Data` 添加 `CleanupDeletedFiles`、`CleanupDeletedBytes`、`CleanupRemainingBytes` 和 `CleanupFailedFiles`；不覆盖 `MasterId`、`MasterValue` 或当前帧。预处理继续沿用原有后台执行、同实例串行和目标容量归一化规则；清理节点对无效容量直接报错。

工作流右键菜单把仍可新建的待退役节点归入“其他”，列表视图只提供可插入为单步骤的节点。手动开始、订阅 HUB、发布 HUB、第三方算法、第三方算法2、合规算法、旧合规对比度、合规判定、通用传感器、通用传感器-指令、色差校正、图像拼接、值显示 HUB、自定义订阅、自定义发布、相机 ROI、校正 ROI、ARVR.Ghost 算法和 BlackMura 算法已移除。包含这些类型的旧流程打开时显示缺失节点，原节点数据仍可查看和保存。

Engine 本地节点由 `LocalFlowNodeBase` 在输入到达时捕获 `CVStartCFC` 快照，再把快照副本交给异步执行；`CVBaseServerNode` 也在运行请求前复制动作，服务响应和宿主本地执行共用此副本。Start 的同一个动作可以扇出到多条并行分支，但各节点不得直接修改这份共享输入；单输入和多输入节点都通过各自的快照传递 `MasterId`、`MasterResultType` 与 `MasterValue`。运行资源仍由同一次流程共享并按其资源生命周期管理，分支结果字段则保存在独立的 `Data` 字典中。执行返回或抛出异常时，如果本次 `RuntimeResources` 已释放，本地基类丢弃迟到的完成，不再发布节点结束事件或继续传递输出；节点仍需自行取消在途计算并在文件、数据库等写入前检查有效性。

服务节点组装前一步参数时，将 `MasterId`、`MasterResultType` 和 `MasterValue` 从同一份输入快照读取。多输入节点按各自端口读取。已捕获的输入缺少结果字段时使用缺省值，避免读取上游最近一次响应中的其他分支或运行结果。

端口扇出前固定本次 `STNodeOptionEventArgs.Data`。接收者通过该属性读取本次发布的数据引用，通过 `TargetOption` 获取真实源端口和连线身份。源端口的 `TargetOption.Data` 仍表示端口当前值。处理同一数据动作时，节点依旧按自己的执行边界复制动作。

本地节点每次调用通过 `ExecuteLocal` 收到的动作读取该次输入快照，重叠调用分别保留并释放各自的图片和 POI 等输入。开始、结束诊断事件共用本次调用的独立消息 ID，同一流程 SN 下重叠的调用即使逆序结束也能配对各自的请求和响应。

`FlowRepeatRegion` 接受单入口、单出口的无环子图，内部可分流至多输入节点，所有分支须在框内汇合，内部输入只从框内接入。首次进入时，首轮使用独立动作副本，同一上游输出的旁路保留原来的执行范围。外层旧 `LoopNode` 和旧版逐点源表循环的下一步可在前一次成功退出后重新进入同一个框，同一步重复投递和旧步晚到仍被忽略。每轮各流程输入与各节点输出仅接受一次，全部必需输入到达且内部节点完成后才推进。中间轮资源在换轮时回收，最终轮成功结果带着进框前的执行范围离开，可与同次运行的框外分支汇合。停止和失败信号仍沿连线传播。多输入节点使用 `CVStartCFC.IsSameExecutionIteration` 匹配，同次运行必须共享运行资源和 SN，框内还须匹配轮次。服务 Hub 收齐并消费一组输入快照后再发送请求，避免同步响应重入下一轮时清掉新输入。

`Timer` 是延时透传节点，可单独重复，也可与源表、光谱仪等节点一起放入重复框，每轮均执行配置的毫秒延时。新节点只有一对端口，输出可分接多条线。加载旧图时按 `count` 还原端口，连线恢复后去掉末尾空行，各路仍按原索引独立计时。接入非流程通道或多个独立流程通道的定时器不能纳入重复框。每次延时捕获自己的动作快照，运行结束释放资源或收到停止动作后不再放行该次延迟输出。

支持逐轮参数的节点实现 `IRepeatParameterNode`，通过 `RepeatParameterDefinition` 显式声明稳定参数标识、类型、默认值、单位、数值范围和不可用原因。只有声明过的参数可被重复框数组覆盖；数组存于节点的 `RepeatParameterValues`，随画布保存，整次运行开始时深复制并校验整个框。`ResolveRepeatParameter` 根据当前轮次解析值，框外或未配置数组时回退节点默认值。不可通过临时改写节点属性再恢复来实现覆盖。

`LocalFlowNodeBase.CaptureExecutionParameters` 在请求事件与异步任务之前创建一次参数快照；`BuildRunPayload` 与 `ExecuteLocal` 通过 `GetExecutionParameters<T>` 共用这份快照，准备失败走普通节点失败链。现有本地相机、源表和光谱节点采用该机制，避免日志、设备请求和结果保存分别读取不同轮次或被修改后的属性。新增节点需同时保护设备模式冲突、实际单位和流程资源生命周期，不能只开放属性列表。

单节点设备批量执行可调用 `TryGetSingleNodeRepeatParameters` 领取当前运行冻结数组的独立副本，只在首轮、单节点且至少两次时可用；领取绑定本次动作实例，副本或其它节点不能替它完成。设备确认全部测量和结果处理成功后，使用同一动作与冻结次数调用 `CompleteRepeatBatch`；正常输出路径将重复框推进到最终轮，仅放行一次。未使用批量能力时继续原有逐轮执行，失败/取消不能标记成功或重复启动测量。该能力不允许修改图连线、默认属性或保存的重复次数。

### 宿主接管服务节点的本地执行

`CVBaseServerNode.CreateLocalExecution(CVMQTTRequest)` 默认调用可选的宿主工厂 `FlowLocalExecution.CreateForNode`；未注册或返回 `null` 时保留 MQTT 路径。对应的 `CanExecuteLocally` 判断用于 `RequiresRemoteService`，使流程启动检查与断线 MQTT 开始节点按实际后端检查服务依赖。Engine 注册普通光谱/EQE 节点的本地转发，节点类型和序列化身份仍保留在 FlowEngineLib。指定节点也可重写方法返回宿主实现的 `FlowLocalExecution`；选择阶段抛异常时按本次命令失败处理，不回退到 MQTT。普通 `FlowEngineLib.LVCameraNode` 的实现在 Engine 内，直接调用本地相机执行器，返回 `null` 时继续原服务请求。它通过 `STNodeSerializationModelAttribute` 保留旧端可识别的保存标识；FlowEngineLib 只提供执行基类和宿主钩子，不引用 Engine。

- `Execute()` 在后台准备结果；此阶段不交接流程帧或写流程结果记录。
- `Complete(CVStartCFC)` 仅在响应成功领取原命令完成权后调用，负责落库、资源交接和生成普通响应数据。原消息 ID、超时、暂停响应缓存、失败策略和节点完成事件继续由基类管理。
- `Dispose()` 释放未被接受的结果，包括超时或停止后的晚到帧；已交给流程的资源由流程寿命管理。

服务响应进入处理后，若原运行在结果交付前已结束，节点按原消息 ID 记录取消并停止转发。`IgnoreErrors` 在上游终态中明确发起的清理请求仍按其自身响应结算。

本地分支在执行前复制 `CVStartCFC.Data`，避免结果字段串入并行分支，仍共享 `RuntimeResources`。不要通过修改下一次打开偏好改变执行中的后端。相机参数、保存和转发范围见[相机采集契约](../../01-user-guide/devices/camera.md)。

## 流程完成与节点完成

`BaseStartNode` 一次只持有一个 `CVStartCFC`，按当前动作判断 `Running`。开始端口 `m_op_start` 和循环端口 `m_op_loop` 负责传递动作。分支复制动作时共享同一次执行的资源和完成任务。

`nodeEndEvent` 只表示单个节点结束。`CVEndNode`、主动终止节点、失败和停止都通过 `CVStartCFC.TryFinish()` 提交结果，首次提交生效。调用方等待本次 `FlowEngineRun.Completion`。服务主题或操作码不匹配通常表现为超时或没有响应。运行会话的状态与失败语义见[FlowEngineLib](../engine-components/FlowEngineLib.md)。

开始节点只注销与登记项共享运行资源的动作。End 在延迟前后均核对该归属，同 SN 重试期间收到其他运行的动作会忽略。分支副本共享原运行的完成状态。

服务节点按运行资源识别请求归属。同 SN 重试可在上一轮终态到达本节点前接替已结束的事务。上一轮的迟到输入与回包只影响其所属事务，新一轮的请求计时和等待状态保持独立。自动完成时调用 `release(string)`，基类按该次完成对应的事务清理。派生节点延后调用基类方法时也沿用该事务。派生节点可在 `Reset(CVTransAction)` 中释放事务资源，或重写 `DoTransCompleted` 处理完成信号。

## 验证

新增服务协议需核对目标节点的请求、响应和资源生命周期。硬件执行在获授权的隔离环境中验证。
