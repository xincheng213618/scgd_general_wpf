---
knowledge_id: "flow.editor"
knowledge_type: "reference"
status: "current"
summary: "说明 ST WPF 节点画布、端口、类型目录及 STN 兼容边界。"
aliases: ["Flow画布加载后节点丢失","ST.Library.UI","STNodeEditor","STNodeTypeRegistry","CVNodeContainer","SerializationModel"]
code_paths: ["Engine/ST.Library.UI/README.md","Engine/ST.Library.UI/ST.Library.UI.csproj","Engine/ST.Library.UI/NodeEditor/STNode.cs","Engine/ST.Library.UI/NodeEditor/STNodeAttribute.cs","Engine/ST.Library.UI/NodeEditor/STNodeSerializationModelAttribute.cs","Engine/ST.Library.UI/NodeEditor/STNodeTypeRegistry.cs","Engine/ST.Library.UI/NodeEditor/STNodeEditor.cs","Engine/ST.Library.UI/NodeEditor/STNodeCanvasSnapshot.cs","Engine/ST.Library.UI/NodeEditor/STNodeTreeView.cs","Engine/ST.Library.UI/NodeContainer/CVNodeContainer.cs","Engine/ST.Library.UI/NodeEditor/STNodeEndCap.cs","Engine/ST.Library.UI/NodeEditor/STNode.Preview.cs","Engine/ST.Library.UI/NodeEditor/STNodeHubPorts.cs"]
related: ["flow.architecture","flow.runtime","flow.workspace","operations.main-window"]
---

# ST.Library.UI

`Engine/ST.Library.UI/` 是 Flow 功能使用的 WPF 节点编辑器库，为流程画布、
节点、端口、节点目录和属性描述提供基础能力。它不是 ColorVision 业务层，
业务节点仍由 `FlowEngineLib` 和项目/插件程序集实现。

## 先查什么

| 现象 | 第一检查点 |
| --- | --- |
| 画布打开后节点丢失 | `STNodeTypeRegistry` 是否加载对应程序集，`CVNodeContainer` 是否报告缺失类型 |
| 连线没有恢复 | 保存数据中的端口 key、`LoadCanvas(...)` 连线恢复顺序 |
| 自定义节点外观不正确 | 节点的 `OnDrawNode(...)` 和编辑器的 GDI 到 WPF 位图呈现 |
| WPF 窗口内鼠标/键盘异常 | `STNodeEditor` 的 WPF 输入、焦点捕获和快捷键处理 |
| 拖动/缩放卡顿 | `STNodeEditor` 重绘位图、视口裁剪、节点和连线数量 |

## 当前能力

| 能力 | 当前入口 | 说明 |
| --- | --- | --- |
| WPF 画布控件 | `STNodeEditor` | 直接继承 WPF `Control`，不需要 `WindowsFormsHost` |
| 节点模型 | `STNode` | 标题、尺寸、位置、输入输出端口、选中态和自定义绘制 |
| 端口模型 | `STNodeOption` | 端口文本值、数据类型、连接限制、连接集合和数据传递事件；画布仅显示多输入节点的输入名称，单输入名称和所有输出名称不绘制 |
| WPF 属性面板 | `STNodePropertyGrid`、`STNodePropertyDescriptor` | 内联编辑节点属性，保留自定义描述符入口和错误状态 |
| WPF 节点目录 | `STNodeTreeView` | 节点类型发现、程序集加载、搜索、拖放、预览和过时类型过滤 |
| WPF 组合面板 | `STNodeEditorPannel` | 用 `GridSplitter` 组合目录、画布和属性面板，保留历史类型名 |
| 画布加载 | `CVNodeContainer.LoadCanvas(...)` | 从文件、`byte[]`、`Stream` 恢复节点、属性、位置和连线 |
| 配置快照 | `STNodeEditor.ReadCanvasSnapshot(...)` | 构造节点并加载持久化属性，但不连接端口、不挂入编辑器、不调用 `OnEditorLoadCompleted()`；用后需释放快照 |

画布加载、复制粘贴和模块导入恢复连线时，动态 Hub 的端口类型由相邻已确定类型的连线推断；尚未确定类型的 Hub 间连线等待其依赖恢复后再连接，不依赖节点的保存、绘制或激活顺序。恢复过程仍遵循普通端口类型兼容规则，不能推断出有效类型或存在不兼容连接时失败，不放宽为任意类型可连。画布加载先解析并验证连线再替换现有图，导入失败则回滚新增内容，保留原画布。

`STNode.Mark` 修改后立即重新计算注释区域并进入属性历史；首次添加注释也能正确显示和命中，撤销可恢复为没有注释。节点分组通过可选的 `ISTNodeGroupMember` 提供显示标题与状态，分组标题命中让位于节点、端口和注释。分组边界包含成员注释，适应画布时计入完整外框；业务层通过 `NodeGroupDoubleClick` 打开自己的设置窗口，ST 库不承担重复执行策略。

`STNode.SetPropertyValueFromString` 只修改一个公开且可写的 `STNodeProperty`，使用其 `DescriptorType` 的字符串转换；隐藏、只读和索引属性被拒绝。它不调用完整节点的 `OnLoadNode`，因此不会因缺少其他保存字段而清空备注、分组或业务配置。`OnLoadNode` 继续用于完整持久化数据恢复，二进制属性编解码不被当作文本输入协议。调用方负责编辑资格、授权与失败回滚；Copilot 在离图副本上预览，并在正式应用失败时恢复目标属性。

`STNodeOption.GetConnectedOption()` 在 `STNodeEditor` 和 `CVNodeContainer` 中都返回连接的对端：输入返回上游输出，输出返回下游输入。成功断开的 `DisConnected` 事件携带 `ConnectionStatus.DisConnected`；被取消的断开不改连线与数据。连线检查按有向图遍历，已有环路也会结束查询，新连接仍拒绝形成回路。拖动连线期间切换为只读后，释放鼠标不会提交连接。

锁定任一端口所属节点后，不能新增或手动断开连接。删除节点、移除端口和清空画布属于结构移除，仍会清理两端连线，不受端口锁或普通断开取消事件阻止；删除节点可连同锁定状态与连线一起撤销、重做。`NodeRemoved` 通知发生时，节点已经离开宿主集合且关联连线已清理，`STNodeEditor` 与 `CVNodeContainer` 遵循相同规则。

## WPF 呈现与兼容

`STNodeEditor` 的输入、焦点、拖放、调度和宿主生命周期都是 WPF 实现。
已有节点仍使用 `System.Drawing` 的 `OnDrawNode(...)` 协议绘制，编辑器把结果
呈现到 WPF 位图，因此不需要重写现有业务节点，也不会改变 `.stn`、`.cvflow`
的序列化格式。

节点跨程序集移动而仍需由旧端加载时，可以在该节点的 `STNodeSerializationModelAttribute` 显式声明原 `程序集文件名|完整类型名`。注册和画布保存共用 `STNodeTypeRegistry.GetModelByType`；未声明或空白时仍使用实际运行时模型。声明只作用于该类型，派生节点不继承保存标识，避免注册冲突。该特性独立于菜单分类的 `STNodeAttribute`，没有菜单入口的旧节点也可保留保存标识，不会因此出现在新建目录。它只稳定流程数据中的模型名称，不改变 CLR 程序集身份或提供二进制类型转发；属性和端口仍须满足旧端契约。

画布和模板封面按 `STNode.CompactWidth` 显示紧凑节点。普通流程节点和缺失节点占位宽 160，普通节点最小高度为 80，端口行多时按需增高。标题、端口名和参数超出可用宽度时显示 `...`，原文仍可用于保存和执行。改名或切换语言不会撑宽节点。缺失节点保存时保留原始尺寸数据。

默认只在有两个或更多可见输入时绘制输入名称，输出名称始终隐藏。端口圆点、连接命中区、`STNodeOption.Text` 和端口顺序保持不变。

`STNode.OptionRowsTop` 控制端口行相对节点顶部的偏移。Start、AND、OR 和 End 固定为 96 × 80。Start 左侧为半圆，AND、OR 和 End 右侧为半圆。四者的主流程端口与普通节点第一行对齐。AND 和 OR 都只显示一个输入接线点。AND 动态增加输入，OR 的两个固定输入通过 `DisplayAnchor` 共用位置，拖线时优先选空闲端口。起止节点的循环端口保留旧流程的槽位索引和连线。手动确认保留动态备用端口。定时器的 `ISTNodeHub.KeepSparePair` 为 false。新建时只显示一对端口，旧图和封面仅收起末尾未接线的行。

打开流程保留已保存的坐标。自动布局按可见端口的纵向位置计算交叉，同点端口权重相同。布局不改写端口集合，也不根据标题推断端口能否交换。新建预设和自动布局时，单条向右的主流程连线会尽量保持水平。Start 在列内靠右，AND 直接连接 End 时按汇合节点实际宽度调整末端间距。

`FlowEditorCanvas` 将明暗主题映射到 `STNodeEditor.VisualTheme`。普通节点保留实色标题和进度条。Start、AND、OR、End、手动确认、手动分支、条件分支、定时器和流程终止共用 `STNodeEndCap` 的淡色填充、同色描边与 Segoe UI 常规字重。其中只有定时器启用 `STNodeEndCap.ShowProgress`，等待时从左向右填充圆角背景，标题和毫秒数保持可见。点选、选中框和流程封面沿用同一轮廓。主题切换不回写节点类别颜色、进度或端口数据类型，也不改变节点尺寸、排列及执行面板。

当前由 `FlowProcessing/Editor/FlowEditorCanvas.xaml` 声明 `<st:STNodeEditor />`，
`ViewFlow` 组合 Canvas，`FlowEngineToolWindow` 再承载 standalone `ViewFlow`。
主/独立窗口命令与文档目标由[工作区契约](../../01-user-guide/workflow/design.md)维护，
不是 ST 库职责。

## 与 ColorVision 的关系

| 上层 | 如何使用它 |
| --- | --- |
| `FlowEngineLib` | 继承 `STNode` 实现业务节点，使用 `STNodeOption` 做端口和数据传递 |
| `ColorVision.Engine/FlowProcessing/Editor` | `FlowEditorCanvas` 承载 `STNodeEditor`，组合属性面板、右键菜单与编辑命令 |
| `ColorVision.Engine/Templates/Flow` | 保存/读取画布序列化内容及流程包，不拥有 WPF 编辑窗口 |
| 项目/插件节点 | 在上层节点程序集实现并注册，不应直接写进 `ST.Library.UI` |

## 检查

| 验收项 | 通过标准 |
| --- | --- |
| WPF 类型 | `STNodeEditor` 可直接加入 WPF 视觉树，程序集不引用 `System.Windows.Forms` |
| 节点类型加载 | 当前程序集和外部节点程序集能注册，过时类型不会出现在新建目录 |
| 画布加载 | 文件、`byte[]`、`Stream` 三类入口能恢复节点、位置、属性和连线 |
| 节点编辑 | 新增、移动、选中、删除、活动态切换和重绘正常 |
| 端口连接 | 连接限制、断开、事件顺序和数据传递正常 |
| 画布交互 | 空白左键拖动可按宿主模式平移或框选；Ctrl + 左键拖动和中键拖动可平移，指针中心缩放、无限画布和视口裁剪正常 |
| 自定义绘制 | 现有节点的 `OnDrawNode(...)` 外观保持不变 |

## 变更边界

| 变更类型 | 位置判断 |
| --- | --- |
| 节点画布、端口连接、节点目录、WPF 输入和呈现 | 应该在这里 |
| 业务节点执行逻辑 | 通常在 `FlowEngineLib` 或具体节点程序集 |
| WPF 外层页面布局、菜单和命令 | 通常在 Engine Flow 宿主窗口 |
| 节点配置保存格式 | 影响 `LoadCanvas(...)` 时改这里；仅业务字段时改上层节点 |
| 新增客户业务节点 | 在上层节点程序集实现并注册 |

## 关键文件

| 任务 | 先看 |
| --- | --- |
| WPF 画布 | `NodeEditor/STNodeEditor.cs` |
| WPF 输入适配 | `NodeEditor/STNodeInputEventArgs.cs` |
| 节点 | `NodeEditor/STNode.cs` |
| 端口 | `NodeEditor/STNodeOption.cs` |
| 属性描述 | `NodeEditor/STNodePropertyGrid.cs` |
| 节点目录 | `NodeEditor/STNodeTreeView.cs` |
| 画布加载 | `NodeContainer/CVNodeContainer.cs` |
| 脱离编辑器读取配置 | `NodeEditor/STNodeCanvasSnapshot.cs` |

## 验证入口与缺口


业务节点执行、真实外部程序集和旧流程语料需按变更补验。
