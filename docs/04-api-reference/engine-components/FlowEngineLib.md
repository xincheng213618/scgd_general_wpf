---
knowledge_id: "flow.runtime"
knowledge_type: "reference"
status: "current"
summary: "节点图加载、服务绑定、弃用节点兼容，以及 FlowEngineControl 的启动、停止、超时与结果返回。"
aliases: ["上游DLL更新", "反编译比对", "只提供DLL", "节点类型映射","跨程序集节点名称匹配","流程节点结束为什么业务还没完成","FlowEngineLib","FlowEngineControl","FlowEngineControl.StartAsync","FlowEngineRun","FlowRunResult","FlowStatus","CVStartCFC","弃用节点兼容","流程中存在重复的结点标识","缺失节点","旧流程连线","STMissingNode","LegacyNodePortLayouts","STNodeLegacyConnections","合规验证旧流程","AlgComplianceMathNode","AlgComplianceContrastNode","AlgComplianceJudgmentNode","ComplianceMathType","Compliance_Math","Compliance_Contrast","Compliance.Judgment"]
code_paths: ["Engine/FlowEngineLib","Engine/ST.Library.UI/NodeEditor/STNodeTypeRegistry.cs","Engine/ST.Library.UI/NodeEditor/STNodeTreeView.cs","Engine/ST.Library.UI/NodeEditor/STNodeCanvasReader.cs","Engine/ST.Library.UI/NodeEditor/STNodeSavedState.cs","Engine/ST.Library.UI/NodeEditor/STNodeLegacyConnections.cs","Engine/ST.Library.UI/NodeEditor/STNodeConnectionRestorer.cs","Engine/ST.Library.UI/NodeEditor/STNodeHubPorts.cs","Engine/ST.Library.UI/NodeEditor/STNodeHubOption.cs","Engine/ST.Library.UI/NodeEditor/STMissingNode.cs","Engine/ColorVision.Engine/FlowProcessing/Compilation/StnV1NeutralCodec.cs"]
related: ["flow.architecture","flow.editor","flow.workspace","flow.templates","flow.session","flow.measurement","flow.node-extension"]
---

# FlowEngineLib

`Engine/FlowEngineLib/` 负责节点图执行。模板持久化、版本和搜索位于 `ColorVision.Engine/Templates/Flow/`，编辑器、测量接入、前后处理和诊断位于 `ColorVision.Engine/FlowProcessing/`，项目结果处理在 `Projects/*`。

## 先查什么

| 现象 | 第一检查点 |
| --- | --- |
| Base64 流程加载后没有节点 | Base64 是否为空、`NodeEditor.LoadCanvas(rawData)`、节点类型是否可用 |
| 重复打开同一流程没有变化 | `loadedCanvas` 的 MD5 缓存是否直接命中 |
| 开始按钮点了但没跑 | `GetStartNodeName()`、`startNodeNames`、`IsExecutionReady`、`CanAcceptStart` |
| 服务节点没有设备 | `FlowNodeManager.UpdateDevice`、`MQTTServiceInfo`、节点 `NodeType` |
| 节点执行但流程不结束 | 是否连接 `CVEndNode`，是否走到 `CVStartCFC.TryFinish()` |
| 最后一个节点结束后固定多等一段时间 | “设置 → 其他 → 流程后处理时间（毫秒）”及最后节点到整图完成的间隔 |
| 同一 SN 重跑后结果混淆 | 是否等待本次 `FlowEngineRun.Completion`，批次和 `ExecutionId` 是否对应 |
| 项目包收不到结果 | 本次 `Started` 是否为真、`Completion` 的终态、项目的批次匹配和结果处理 |
| UI 选择和节点参数不一致 | 属性元数据、`FlowPropertyEditorRegistry` 与选择器绑定；专用补充面板再查 `NodeConfiguration/` |

## 控制面

| 对象 | 负责 |
| --- | --- |
| `FlowEngineControl` | 加载画布，绑定开始节点与服务节点，统一管理启动、停止、就绪与运行状态 |
| `FlowEngineRun` | `Started` 表示本次启动是否被接受，`Completion` 提供本次运行的 `Task<FlowRunResult>` |
| `FlowNodeManager` / `FlowServiceManager` | 设备视图与各控制器独立的 MQTT 服务主题表 |

`FlowEngineControl.NodeAdded` 将起点登记到 `startNodeNames`，将服务节点同步到设备视图。手动起点和 MQTT 的 `DispatchCommand` 通过同一个控制器启动新图。未挂接的起点忽略新启动命令。暂停、恢复、停止和失败按起点和规范化执行编号匹配当前运行。

`FlowEngineControl.StartAsync` 与起点命令共用启动检查。控制器从准备阶段开始占用，`IsRunning` 为真，起点就绪最多等待 5 秒。工作区和工站通过 `CanStartFromCommand` 阻止直接命令在业务准备或收尾期间插入。该回调在控制器锁内执行，只能读取线程安全的宿主状态。并发、起点不可用或缺失节点等拒绝返回 `Started=false`，原因见 `Completion`。派发前取消返回 `Canceled`。无效参数、服务信息读取或节点派发异常仍可能抛出。

执行超时从节点派发返回后等待结果时起算。未设置或使用 `Timeout.InfiniteTimeSpan` 时不限时。超时先于节点终态时返回 `OverTime`，取消先到时返回 `Canceled`。已提交的结果保持不变。

`Stop()` 请求中断就绪等待或停止本次运行。`StopAsync()` 等待本次运行释放节点图，返回与 `Completion` 相同的实际结果。没有活动运行或启动异常未产生结果时返回 `null`。延迟触发的界面操作可用 `CaptureStop()` 绑定当时的运行，避免误停同编号的下一次执行。设备是否停稳需另行确认。

流程执行编号会被旧服务用于结果文件名，开始入口通过 `Tool.SanitizeFileName` 将 Windows 非法文件名字符（含 `?`、路径分隔符和控制字符）替换为 `_`，去除尾部点/空格，空名与保留设备名使用安全占位/前缀。合法编号保持不变。回调使用规范化编号，等待和停止按本次运行对象区分重复编号。拥有业务批次的调用方须在创建批次和诊断记录前生成此编号，不能只在某个算法请求发送时替换，否则会割裂批次、消息和整图完成的关联。客户产品 SN 是独立业务字段，保留原值用于显示、追溯和协议回传；用它生成文件名时单独格式化，不改写文件内容或历史批次。

加载画布时传入的服务列表用于设备绑定。起点可到达远端节点时，两种启动路径都会通过 `ServiceTokensProvider` 读取最新服务列表。每个控制器一次替换整张主题表，按服务类型和服务码查找收发主题，未匹配时使用节点默认主题。节点的设备凭据仍由原设备绑定提供。

业务入口通过 [`StartMeasurementAsync`](../algorithms/templates/flow-engine.md) 绑定批次。`FlowEngineControl` 在首个节点派发前调用宿主提供的运行资源初始化方法，数据库连接与结果回写由宿主管理。

`BaseStartNode.RequiresConnectionReady` 默认是 `false`，因此不能统一要求所有本地开始节点的 `Ready` 为真；要求连接的开始节点才通过 `Ready` 门禁。`CanAcceptStart` 还要求开始输出已连线。服务节点的 `getActionEvent` / `getBaseEvent` 构造请求，再由 `DoTransferToServer` 转交发送链。扩展方式见[节点扩展契约](../extensions/flow-node.md)。

`BaseStartNode` 实现 `IDisposable`；脱离 `FlowEngineControl` 构造开始节点的读取器也必须在读取后释放节点。

## 核心节点

| 节点/基类 | 重点 |
| --- | --- |
| `CVCommonNode` | 节点名、类型、设备码、端口事件、颜色注册 |
| `BaseStartNode` | 创建开始输出，维护 Ready/Running，分发 `CVStartCFC` |
| `CVBaseServerNode` | 模板、图片、Token、超时、请求参数和服务端响应 |
| `CVEndNode` | 与异常、超时和单次停止共用 `CVStartCFC.TryFinish()`，首次提交确定本次结果 |
| `AlgorithmNode` / `AlgorithmARVRNode` | 把模板、图像、颜色、POI、SMU 数据打包成算法请求 |

`FlowEndDelayMilliseconds` 是运行级配置。执行已满 500 ms、仍在运行且未收到停止请求时，`CVEndNode` 在提交终态前另等配置的 1–1000 ms。配置为 0 时直接进入完成检查。分析流程节拍时可分别比较最后节点结束到整图完成、整图完成到下一轮启动的间隔。修改现场配置后，用实际流程核对结果完整性和外部联动时序。

大部分节点构建并转发执行参数，由服务完成算法。`LightingSensorNode` 复用现有 `LightingControl` 服务，支持 A/B 通道开关和查询，不另建连接或本地后端。

`AlgorithmEQENode` 请求中的 `SMUData` 携带电气分支的结果 ID 和类型，同时保留旧 `SMU_MasterId` 字段兼容既有算法服务。`SpectrumEQENode` 的服务路径按紧邻前步结果构造关联；本地路径保留实际 SMU 量测关联、V/mA 单位和缺失输入校验，不能套用服务的零值占位。源码见 `Engine/FlowEngineLib/CalcEQEParam.cs`、`AlgorithmEQENode.cs` 和 `Node/Spectrum/SpectrumEQENode.cs`。

## 节点类型加载

画布保存节点的类型 GUID、模型标识（`程序集文件名|类型名称`）和每个实例自己的 ID。编辑器、运行容器和中立流程编译器共用 `STNodeTypeRegistry`。加载先匹配类型 GUID 和原模型，再尝试同程序集的短类型名，最后按完整名称、短名称跨程序集查找。名称回退必须唯一。正常保存使用当前类型 GUID 和 `STNodeSerializationModelAttribute` 声明的兼容模型，未声明时使用当前程序集和完整类型名。

早期 STND v1 用全局端口编号接线，部分复制出的节点沿用了原实例 ID。仅当整张画布都没有端口布局、旧占位标记和旧连线记录时，加载器会保留首个实例的 ID，并按原 ID 与保存顺序为后续副本生成稳定的新 ID。编辑器和中立解码器对同一份数据给出相同结果，不改写源文件。重复的空 GUID 或带有上述任一扩展的画布中出现重复实例 ID，仍会报“流程中存在重复的结点标识”。

确实找不到类型时，编辑器和运行容器创建 `STMissingNode`，显示“缺失”标题及原始参数的只读内容。它不注册为可新建的业务结点，不执行原结点的构造、属性处理或算法，不接收或转发运行数据。只对类型缺失降级；已知类型的构造或参数恢复异常、损坏文件仍报错，并保留当前画布。交互式运行、引擎启动入口和开始结点本身均拒绝启动含占位的流程，提示恢复组件或删除、替换；中立执行编译继续以 `UnknownNodeType` 拒绝缺失类型。版本和搜索投影允许读取占位，保持原类型标识而不将其改写为占位类。

STND v1 的 `__STNode.PortLayout` 保存标题、输入输出端口顺序、名称、类型名、单连接及空端口标记。旧读取器忽略该扩展。保存占位时保留原模型、类型 GUID、实例 ID 和原始业务属性字节。移动或复制会更新相应位置或实例 ID。

缺失节点的连线按以下规则恢复，编辑器、版本索引与封面预览使用相同的端口顺序。

- 优先使用画布保存的端口布局。早期画布没有布局时，`LegacyNodePortLayouts` 按已登记的模型标识提供合规算法、旧合规对比度等已移除节点的固定端口。占位可以显示接线，再次保存时写入端口布局，算法仍不可执行。
- 若某节点端口数量未知，其后的全局编号就可能错位。只恢复两个端点都位于首个未知端口区间之前的旧连线。未解析的连线按原编号和原节点顺序保存在 `__STNode.LegacyConnections`。再次打开时重新解析封存记录，已恢复的连线可正常编辑。
- 只要还有封存连线，计时器和动态端口节点就保留原槽位，断线时也不挪动后续端口。中转节点优先从相邻端口推断类型。缺失组件导致类型暂时未知时，加载器保留能确定端点的连线。完整流程仍执行类型校验。
- 恢复组件后重新打开模板并核对接线。带 `__STNode.LegacyPlaceholder` 的旧占位恢复为实际类型后，须在编辑器重新保存才可中立编译。手动删除或替换占位后需自行核对并补接。第三方插件或设备按实际交付组合验收。

普通 BV/LV 节点在 `ColorVision.Engine` 中实现，保留 `FlowEngineLib.LVCameraNode` 完整类型名，并声明稳定保存标识 `FlowEngineLib.dll|FlowEngineLib.LVCameraNode`。新宿主直接调用 Engine 的本地取图实现，未选中本地路径时沿用原服务请求。旧端继续加载自己的旧版 FlowEngineLib：GUID 不同时仍可按这个完整模型标识找到旧类，按原参数构造服务请求。只保留 namespace 而保存 Engine DLL 名不足以兼容这种旧加载器，也不应固定某一版本自动生成的 GUID。

曾保存为 Engine 模型标识的画布可在新宿主中按名称回退加载，显式保存后写回旧端可识别的模型。旧端没有跨 DLL 名称回退，应保留成套的旧 DLL。流程数据兼容不提供 CLR 类型转发，随新宿主升级且直接引用迁出节点的项目包需引用 Engine 并重新编译。需要 Engine 属性编辑器的相机、校准、POI、SMU、传感器和算法节点位于 `FlowProcessing/Nodes/Compatibility/`，保留原 namespace。普通参数节点和公共执行基类仍在 FlowEngineLib。属性编辑器元数据直接引用 Engine 实现，不属于旧流程保存契约。

跨版本验收应将新节点实际保存的画布交给目标旧 DLL 的 `FlowEngineControl.LoadFromBase64`，核对旧类身份、参数、连线和请求字段。此步骤只加载和构造数据，真实流程或采集另行验收。

## 上游 DLL 更新核对

上游通常只交付 `FlowEngineLib.dll` 等编译产物，不同步提供源码或完整变更说明。因此升级前需要反编译新旧 DLL，才能确认对方实际修改了什么。Engine 中 `FlowProcessing/Nodes/Compatibility/` 下的节点是本地维护的实现，替换上游 DLL 不会自动同步这些代码；不能仅凭同名类型、版本号或参数数量判断兼容。

1. 分别保留上次接收与本次接收的原 DLL，在隔离目录中记录文件版本、程序集身份和 SHA-256；关联的 `ST.Library.UI.dll` 或协议依赖有变化时一并核对。不要直接覆盖正在使用的 DLL。
2. 用 ILSpy 等工具反编译，比较对应节点、基类、请求数据类型及加载/保存入口。重点检查完整类型名、保存标识和 GUID 匹配规则、持久化属性名/类型/默认值、端口及连接顺序，以及服务主题、操作码、请求字段和响应处理。
3. 将确认需要的上游改动同步到 Engine 中的对应节点，保留本地取图路由、结果交接与稳定保存标识；区分上游服务行为变更和本地扩展，不把反编译文件整体覆盖进现有实现。记录已核对的 DLL 版本/哈希及同步范围，未能确认的差异列为验证缺口。
4. 用合成流程检查新旧两端加载、保存往返、参数、连线及构造的服务请求，再运行相关迁移、相机路由和属性编辑器测试。反编译和离线验证不启动流程、不连接设备或数据库；真实服务/相机验收另按任务授权进行。

## 弃用节点兼容

节点类型注册表保留仍在代码中声明的 `Obsolete` 类型，供旧画布反序列化。已移除的类型按缺失节点加载。可新建的兼容节点及已移除节点见[节点目录与右键菜单](../extensions/flow-node.md#节点目录与右键菜单)。

关注点分析和 EQE 计算可从右键菜单的“其他”添加。内置的亮度均匀性、色度均匀性与棋盘格对比度流程预设仍包含关注点分析。“传感器”菜单可添加“通用传感器”和“通用传感器-模板”，执行方式见[传感器流程节点](./generic-sensor.md#流程节点与旧流程兼容)。

旧合规算法（`Compliance_Math`）、对比度（`Compliance_Contrast`）和合规判定（`Compliance.Judgment`）节点已移除。旧流程需核对两路输入、运算方式、阈值和中断条件，再按项目实际判定规则替换缺失节点。历史结果的类型编号保持不变。

算法历史通过 `Compliance_Math` 主记录的计算结果图显示输出。结果图缺失或格式无法打开时，清空上一条记录的画面并显示当前结果编号。

## 完成链路

```mermaid
flowchart TD
  Start["FlowEngineControl.StartAsync"] --> CFC["CVStartCFC"]
  CFC --> Server["CVBaseServerNode / 具体节点"]
  Server --> End["CVEndNode"]
  End --> Commit["CVStartCFC.TryFinish()"]
  Stop["停止、超时或失败"] --> Commit
  Commit --> Finish["固定 FlowRunResult 并清理资源"]
  Finish --> Tracked["本次 FlowEngineRun.Completion"]
```

各分支副本共享一个终态和完成任务。一个分支提交后，其他分支通过 `ShouldStop` 拒绝迟到的本地结果。`CVStartCFC.TryFinish()` 在清理节点前固定状态、耗时、消息和错误节点，后续停止、取消或超时保留已提交的结果。正常完成时，服务节点可推迟通知以先发出末节点诊断。停止或超时可直接取已提交的结果，避免被下游人工确认无限期阻塞，末节点诊断可能随后到达。复用同一 SN 时，每次运行仍有独立的 `ExecutionId`，旧分支无法结束新运行。

`FlowStatus` 在批次表 `result_code` 中沿用原编号，依次为 `Ready=0`、`Runing=1`、`Paused=2`、`Failed=3`、`Canceled=4`、`OverTime=5`、`Completed=6`。条件分支模板和 MQTT 状态消息沿用名称。“流程终止”节点主动完成或取消时，非空的 `TerminationReason` 随 `FlowRunResult.Message` 返回。暂停消息传到 End 或“流程终止”节点时，流程保持暂停，等待恢复、停止或失败命令。`IsExecutionTimeout` 仅标记整图时限到期，节点自身超时会保留错误节点。

流程结束时，`BaseStartNode.DoFinishing` 沿开始端口传递终态，供沿途节点释放运行记录；宿主后处理属于后续阶段。单次停止取消 `StopToken` 并释放运行资源，已停止的分支无法再次完成流程。资源释放失败时继续尝试其余资源，将异常写入日志，并发布已确定的终态。`CVBaseServerNode` 收到 `Completed` 时只清理并转发状态。`IgnoreErrors` 用于上游出错后的收尾，保留本节点自身的失败状态。

清空或分离图、移除开始节点时，`BaseStartNode.StopForTeardown()` 会停止受影响的运行。清理时先释放资源，再以 `Status=Canceled` 完成本次等待。已提交终态的运行保留原结果。

AND（逻辑与）、“组合”及多输入服务和本地节点只汇合同一次运行的分支。重复框内还要求轮次一致。同 SN 重新测量时，旧分支的结果和停止信号不会参与或清空新运行的待汇合输入。

`AnyPathMergeNode`（OR）保留 `IN_A`、`IN_B` 和 `OUT`。同一次运行中，普通路径立即转发首个正常信号，重复投递和同一轮后到的结果会被忽略。旧循环和源表扫描按最新 `LoopDataInfo.VisitId` 区分各步。重复框内每轮保留首个结果的快照，按框内输入到齐规则放行一次。Start 在成功结束时广播的清理通知每次运行只转发一次。暂停、停止和错误信号仍按原路径传递。同 SN 重试使用独立的运行资源。

AND 的输入在画布上共用一个接线点。自动布局保留端口顺序，执行时按此顺序选择首个非负 `MasterId`，零也参与选择。只有负值时使用末个提供 `MasterId` 的端口。输出使用所选分支的完整结果数据，流程状态、运行资源和轮次沿用触发合流的动作。“组合”按端口顺序构造 ID 或值列表。正常合流会生成独立的输出动作，使同一上游分发到其他节点的输入数据保持原值。

共享会话的 `RunFinalized` 和后处理失败策略见[执行会话](../../01-user-guide/workflow/execution.md)。项目窗口接收整图结果后继续执行自己的判定和回写。

## 宿主边界

FlowEngineLib 不管理模板数据库、WPF 文档选择或业务批次。节点及服务绑定应随所属画布管理。

模板下拉和属性配置归[工作区](../../01-user-guide/workflow/design.md)，流程保存和 `.cvflow` 归[模板持久化](./template-flow-chain.md)，完整跨模块所有权见[Flow 架构](../../03-architecture/components/engine/flow-engine.md)。不要在内核补项目判定、导出或宿主 UI 行为。

## 检查

| 验收项 | 通过标准 |
| --- | --- |
| 构建和依赖 | `FlowEngineLib.csproj`、ST.Library.UI、MQTT/JSON 依赖能加载 |
| 画布加载 | 相同内容可命中缓存，切换画布后重新核对节点连接和服务绑定 |
| 节点发现 | 开始节点进入 `startNodeNames`，服务节点进入服务集合 |
| 服务绑定 | 外部 `MQTTServiceInfo` 能绑定到服务节点 |
| 启动链 | 输入 SN 后能从正确开始节点启动，运行状态正确 |
| 参数链 | 模板、图像、颜色、POI、SMU 能进入请求数据 |
| 完成链 | 核对每次运行的 SN、状态、耗时、消息和错误节点。重复 SN、延迟通知和取消重叠时仍收到本次提交的终态 |
| 清理 | 停止或重新加载后不叠加旧事件 |
| 宿主桥接 | `ViewFlow`/`FlowExecutionSession` 能接到模板、服务、运行按钮和最终化结果 |

## 不要这样理解

- FlowEngineLib 不是完整 DSL 平台；它是节点执行内核。
- 不要把项目判定写进节点内核。
- 不要把服务绑定问题误判成节点执行问题，先看服务快照与 [PropertyGrid 契约](../ui-components/property-grid.md)；也不要忽略会影响重复加载的 `loadedCanvas` 缓存。

## 验证入口与缺口

交付兼容需使用对应存量流程和目标服务验证。工作区核对 `RunFinalized`，项目窗口按各自的处理流程核对判定及业务输出。
