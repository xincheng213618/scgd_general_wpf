---
knowledge_id: "engine.results"
knowledge_type: "topic"
status: "current"
summary: "算法结果交接、批次详情查询与叠加显示，覆盖本地几何结果、Engine 历史显示和客户业务导出。"
aliases: ["结果交接","算法结果管理","算法视图配置","历史结果查询","保存数据列","自动保存数据列","结果白色底图","原图缺失","结果尺寸恢复","persistent overlay","overlay 注册句柄","结果CSV","结果列表清空","ResultMessageBus","AlgorithmResultDataSaver","ViewAlgorithmConfig","AutoRefreshView","AutoSaveSideData","AlgorithmResultImageDimensions","算法有结果为什么没有叠加层","ViewResultAlg","ResultHandleRegistry","IViewResult","IResultHandleBase","CanHandle1","AlgorithmOverlayManager","本地算法结果叠加","AlgorithmOverlayRenderer","AlgorithmGeometryArtifact","AlgorithmOverlayArtifact","批次详情"]
code_paths: ["Engine/ColorVision.Engine/Services/Core/ViewResultAlg.cs","Engine/ColorVision.Engine/Services/ResultHandleRegistry.cs","Engine/ColorVision.Engine/Abstractions/IResultHandlers.cs","Engine/ColorVision.Engine/Services/Devices/Algorithm/Views/AlgorithmView.xaml.cs","Engine/ColorVision.Engine/Services/Devices/Algorithm/Views/AlgorithmView.xaml","Engine/ColorVision.Engine/Services/Devices/Algorithm/Views/ViewAlgorithmConfig.cs","Engine/ColorVision.Engine/Abstractions/ViewConfigBase.cs","Engine/ColorVision.Engine/Services/Results/ResultMessageBus.cs","Engine/ColorVision.Engine/Services/Results/AlgorithmResultPresenter.cs","Engine/ColorVision.Engine/Services/Results/AlgorithmResultDataSaver.cs","Engine/ColorVision.Engine/Services/Results/ResultRowContextMenu.cs","Engine/ColorVision.Engine/Services/Results/AlgorithmSideDataFiles.cs","Engine/ColorVision.Engine/Templates/POI/AlgorithmImp/PoiHistoryDetails.cs","Engine/ColorVision.Engine/Services/Devices/Algorithm/AlgorithmResultImageDimensions.cs","Engine/ColorVision.Engine/Services/Core/ResultImagePresentation.cs","Engine/ColorVision.Engine/Services/Devices/Algorithm/DisplayAlgorithmManager.cs","Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalFindCrossNode.cs","Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalFindLuminousAreaNode.cs","UI/ColorVision.Algorithms/AlgorithmResults.cs","UI/ColorVision.ImageEditor/Algorithms/AlgorithmOverlayRenderer.cs","UI/ColorVision.ImageEditor/Algorithms/AlgorithmOverlayManager.cs","UI/ColorVision.ImageEditor/Contexts/ImageProcessingContext.cs","UI/ColorVision.ImageEditor/ImageView.xaml.cs","UI/ColorVision.ImageEditor/Operations/ImageOperationCoordinator.cs","Engine/ColorVision.Engine/Dao/MeasureBatchPage.xaml","Engine/ColorVision.Engine/Dao/MeasureBatchPage.xaml.cs","Engine/ColorVision.Engine/Services/Core/ViewResultImage.cs"]
related: ["engine.index","engine.mqtt","engine.devices","ui.image-editor","algorithms.platform","algorithms.find-cross","algorithms.find-light-area","algorithms.arvr"]
---

# 算法结果交接、展示与导出

先区分三种结果：Engine 的数据库历史结果、统一图像算法的中立 Result/overlay、客户项目业务结果。它们可以显示在同一个 ImageEditor 中，但注册、存储和生命周期不是同一套契约。

## 按问题定位

| 问题 | 入口 |
| --- | --- |
| 历史结果有记录但没图 | `ViewResultAlg.FilePath`、`AlgorithmResultImageDimensions`、文件服务 |
| 历史结果有图但没叠图 | `ResultHandleRegistry`、`CanHandle1`、DAO 和 `Load/Handle` |
| 新增本地算法并在图上显示结果 | [算法注册与执行](../../02-developer-guide/core-concepts/image-algorithm-platform-v1.md#新增本地算法与结果展示) → Geometry/Overlay → `AlgorithmOverlayRenderer` → `AlgorithmOverlayManager` |
| 新统一算法叠图清不掉或误删新叠图 | `AlgorithmOverlayManager`、注册 token、文档 ID 与 source revision |
| 明细表为空 | `ViewResults`、handler 的 `Load` 与列绑定 |
| CSV/MES/Socket 客户字段不对 | 项目 `Process`、Recipe/Fix、exporter，不在通用 overlay 管理器修 |
| 调试按钮打开错算法窗口 | `DisplayAlgorithmManager` 和 `IDisplayAlgorithm`，不是结果注册表 |

## 接收结果与查询历史

`AlgorithmView` 关联 `DeviceAlgorithm` 时订阅 `ResultMessageBus`。手动回执、旧 Flow 和后台推送都按窗口的“自动保存数据列”设置处理新增结果。无设备参数的视图用于历史查询。

| 入口 | 接受与加载条件 |
| --- | --- |
| 手动计算回包 | 匹配本次请求的最终回包带正整数 `Data.MasterId` 时，按提交时的结果库回查。失败命令仍为 `Fail`，列表显示已入库的失败记录和原因 |
| 其他远端通知 | 本设备的成功或失败回包带正整数 `Data.MasterId` 时，按接收时的结果库回查。忽略 `Code=102` 进度通知 |
| 本地结果消息 | ResultKind 为 `algorithm`。Route 为 `local-flow` 时跨算法页显示，Route 为 `algorithm` 时要求设备 Code 精确匹配。视图按通知携带的数据库与 MasterId 查询主表 |
| 工具栏 **查询** | 按主表 ID 降序取最近 50 条，覆盖当前数据库的所有设备和批次 |
| **高级查询** | 打开主结果表的通用查询窗口；按用户条件和查询数量完整加载，与实时消息筛选分开，不受实时结果保留上限限制 |

实时回查找不到主记录时记日志。后台读表后通过 Dispatcher 插入列表，同一设备的同一主记录只插入一次。通知到达、数据库可读、列表插入和选中展示各有完成时点。本地消息的 `Code=0` 是固定信封值，算法成败看主记录 `ResultCode`。

普通查询和高级查询都按主记录读取明细、批次编号和底图尺寸，自动保存的数据列也使用这份明细。

纯本地算法和文件节点不绑定设备：结果主表的设备代码为空，通知使用 `ResultRoutes.LocalFlow`（`local-flow`），保留 `SerialNumber`、`NodeId`、`ZIndex` 和主结果引用。`LocalPoiNode` 等纯本地算法完成并发布持久化结果后，已订阅的算法详情（包括默认算法）自动新增记录，沿用自动选中、去重和实时保留规则。详情尚未显示也能接收。本地算法通知不按设备 Code 过滤，也不修改主表设备归属；文件节点的图像通知不进入算法列表。从流程批次结果或普通历史查询加载时仍使用同一套 DAO 和 handler。相机、校正及服务节点继续采用各自的设备路由。

通过齿轮打开 **算法视图配置**。

| 配置 | 默认值与作用 |
| --- | --- |
| `AutoRefreshView` | 默认开启，自动选中新加入的实时结果。实时结果始终插到开头 |
| `AutoSaveSideData` | false；开启后，实时新增结果在刷新步骤后调用数据列保存。保存失败记录结果 ID 和目标目录，后续结果继续处理 |
| `SaveSideDataDirPath` | 桌面；只给自动数据列保存提供目标目录，不代表每个 handler 都会写出有效数据 |

图像下方的结果列表显示主记录，右侧数据列显示当前选中记录的明细。工具栏按钮分别控制两者的展开与收起，分隔条调整列表高度和数据列宽度。算法视图和批次详情的算法列表都不显示批次号，历史查询和工具栏 CSV 仍保留批次信息。

设备控制管理中的隐藏同时关闭对应详情页，隐藏期间不维护该页的结果列表或绘图；重新显示创建新页面，后续结果正常进入，已有历史记录可手动查询。`AutoSaveSideData` 属于页面自动导出，依赖 handler 的 `Load(ViewResultContext, result)`；关闭或隐藏页面后随界面订阅暂停，不作为独立后台导出任务。此操作不停止设备的 MQTT 通信、结果持久化和流程自身的输出。

手动查询直接填充列表，不走实时新增的自动选中/自动保存流程。清空按钮和删除键只修改内存列表，不删除数据库记录或原文件，之后查询仍可能看到这些结果。

相机和算法的实时列表固定保留最近 500 条。高级查询可以加载更多记录，下一条实时结果加入时按最小主记录 ID 淘汰，直到列表不超过 500 条。淘汰选中行会解除选择并清理侧栏和图像，自动刷新开启时再选择新结果。释放视图时清空驻留结果与去重索引。相机、校正、算法和批次详情的结果列表在打开行菜单时按当前行取用菜单。滚动列表不会逐行创建菜单，部分算法在选中结果时会添加调试或结果文件命令。

## Engine 历史结果契约

| 对象 | 责任 |
| --- | --- |
| `ViewResultAlg` | 主结果 ID、批次、文件路径、模板名、`ViewResultAlgType`、明细集合 |
| `IViewResult` | POI、MTF、SFR、FOV、Ghost 等具体算法明细 |
| `ResultHandleRegistry` | 收集可实例化的 `IResultHandleBase` 派生类型 |
| `IResultHandleBase` | 类型匹配、按需加载明细、表格/叠图展示、可选侧边导出 |
| 项目结果模型 | 客户判定、字段映射和 CSV/MES/Socket 输出 |

设备算法视图和批次详情的算法页共用 `AlgorithmResultPresenter`。它从 `ResultHandles` 取第一个满足 `CanHandle1(result)` 的 handler，依次调用 `Load(context, result)`、准备图像坐标空间和 `Handle(context, result)`。默认 `CanHandle1` 判断 `CanHandle.Contains(result.ResultType)`，V2 等 handler 可以覆写它并检查结果版本。

主结果经 `AlgResultMasterModel → ViewResultAlg → ResultHandleRegistry/CanHandle1 → Load/DAO → IViewResult → Handle/表格/图元` 交给显示视图。集合顺序决定匹配到的第一个 handler，找不到匹配项时清空图像。设备算法视图切换选择时先清空明细和侧边文本，仍可复用兼容位图。批次详情切换时先清空该页的算法图像和明细，初次加载由选择事件显示首行，取消选择或离开页面时清除该结果的展示。匹配、加载、图像准备、处理或当前图像打开失败时，清除底图、图元和明细，并显示失败记录 ID。日志记录该 ID、批次、结果类型和失败阶段。同一路径的多条设备结果可以接续同一次图像打开。较早选择的失败回调只处理仍归它所有的结果和图像。

批次详情使用该批次绑定的数据库读取图像和算法主记录，并把连接传给算法明细、底图尺寸恢复和数据列导出。旧入口传入未绑定批次时，首次可用的已验证连接成为该批次的读取来源。数据库不可用时显示可读取的记录并记日志。

本地 Flow 节点失败仍可能产生诊断主记录：`LocalFindLuminousAreaNode` / `LocalFindCrossNode` 在检测拒绝或结果校验失败时尝试保存非零 `ResultCode` 的主记录并发布，随后节点失败；不会把这条记录写成下游有效 `MasterValue`。前置错误、数据库或发布失败可能更早中断，不能保证每次失败都出现在结果页。成功/失败明细、文件和事务规则分别见[发光区定位](../algorithms/templates/find-light-area.md)与[十字定位](../algorithms/detectors/find-cross.md)。

本地十字定位、RGB 十字和圆环鬼影都从已捕获的批次连接读取持久化输入并写入结果。成功通知和 FindCross 的失败诊断通知携带该连接。设备视图只采纳当前连接所属的通知，原库的结果仍可从原批次详情读取。

本地校正、校正+实时 POI、POI、实时 POI、发光区定位、十字定位、RGB 十字、点阵畸变、圆环鬼影、MTF 和灯珠定位在图像输入口收到相机或校正图像结果时，正数 `MasterId` 必须与内存帧的 `MasterId` 一致才会复用该帧。收到不同 ID 时按输入引用读取原批次库的图像文件。双输入节点从图像口确定图像身份，布点口提供测量点位。没有持久图像引用时仍可借用沿流程传递的内存帧。模板匹配和像素处理只使用本地内存帧，若正数图像 ID 与内存帧不匹配则明确报错。

## 注册与手动算法发现的区别

`Services/ResultHandleRegistry.cs` 在惰性单例首次创建时遍历 `AssemblyHandler.GetAssemblies()`，实例化非抽象的 `IResultHandleBase`。因此需要确认程序集已经进入发现集合、类型可无参构造、匹配条件正确；不能假设之后加载程序集会自动重建这个注册表。`GetTypes` 和构造器调用没有逐类型捕获，一个类型加载或构造失败就可能中断整次初始化；集合没有显式优先级排序，handler 实例由注册表共享，而非每个视图独立创建。

`Services/Devices/Algorithm/DisplayAlgorithmManager.cs` 扫描的是 `IDisplayAlgorithm` 与 `DisplayAlgorithmAttribute`，负责手动算法菜单、创建算法实例和 `DisplayAlgorithmControl`。它**不负责扫描结果 handler**。`Abstractions/IDisplayAlgorithm.cs` 也不是结果注册入口。

## 图像缺失与历史回放

`Load` 返回后，`PrepareResultImageSurface` 清理画布旧图元。`File.Exists(FilePath)` 为真时交给 handler 打开文件；它不在此处验证文件能否解码。文件缺失时，`AlgorithmResultImageDimensions` 用主结果的正数 BatchId 查询测量图像记录，依次尝试：

1. `FilePath` 按分号拆分后的路径与测量记录 `FileUrl` / `RawFile` 匹配；双方都是完整路径时不只按同名文件匹配。
2. 相同 ZIndex 的记录。
3. 整个批次的记录。

第 1 步按路径先后分别尝试，不汇总所有路径；每个候选集合只有一个不同的有效尺寸时才采用，否则继续后续路径或下一层；尺寸来自 `ImgFrameInfo` 的正整数 width/height，字段名不区分大小写。批次内尺寸仍有歧义时清空旧图并记录警告，不任选一个尺寸。

尺寸可恢复时，`ResultImagePlaceholderCache` 提供白色矢量底图并保留坐标空间。它不是恢复出的原始像素，也不提供可重新计算算法的图像帧。文件缺失且尺寸恢复失败后仍会继续调用 `Handle`，所以不能从图像准备方法返回推断最终已经有图。

历史结果完成切图后，工作台与图元右键调用本地算法取得的帧必须对应当前 `ViewBitmapSource`。ImageView 在取帧时会核对缓存所属的源图对象；源图已替换而缓存仍指向上一条结果时，先使旧 revision 失效并从当前位图重建帧。

`PoiHistoryDetails` 仅在数据库查询和整批明细转换成功后缓存 POI、实时 POI 和 KB 明细。明细不可用时仍显示该结果可读取的图像，同时提示检查数据库连接或运行日志。重新选择结果或保存数据列会重试。读取失败时不发布数据列，查询成功但没有明细时可按原格式导出表头。

客户项目可以有自己的历史图片策略，例如保存原图/标注图的回退。不要把某个项目的策略当成 Engine 全局契约；项目页面和项目测试是该策略的权威入口。

## 保存数据列与导出图像

| 入口 | 实际输出与限制 |
| --- | --- |
| **保存数据列** / 结果行右键同名项 | `AlgorithmResultDataSaver` 对选中且匹配到导出 handler 的记录再次 `Load`，再调用 `SideSave`。文件名、字段与覆盖或追加规则归具体 handler |
| 工具栏保存图标 | 要求有选中项，但 CSV 导出的是当前 `ViewResults` 全部主记录；追加写入并再次写表头，同时尝试将当前 `ImageShow.Source` 保存为同名 PNG，不包含独立画布叠图 |
| 结果行右键 **导出** | `ViewResultAlg.Export` 只接受 CIE 文件并打开 `ExportCVCIE`；不是主表 CSV、客户 MES 或所有结果明细的通用导出 |

保存数据列只处理匹配到 `SideSave` 覆写的记录。AOI 模板匹配和 AA 寻点等仅展示的记录会被手动和自动导出跳过，其右键保存命令为禁用。手动保存逐条处理，失败时继续导出其余记录，完成后汇总失败 ID 并记录详细日志。工具栏 CSV 保留默认主表列名和顺序，显示列调整不影响导出。逗号、引号和换行保留在对应字段内。CSV 与 PNG 分别保存。

`POI_Y`、`POI_XYZ`、实时 POI 和 KB 数据列在名称可用时沿用原文件名。已有文件受保护，后续导出使用 `原名_result-类型-ID`，同一结果再次导出按 `-2`、`-3` 递增保留各份文件。KB 的 CSV 和标注图使用同一后缀，暂存标注图通过与预览相同的解码后发布原始图像字节，最后发布 CSV。标注图缺失、无法解码或配对文件写入失败时，保存入口会报告失败。修复同一路径的标注图后可重试。实时 POI 和 KB 原始数据导出的 `PoiName`、`Value` 各占一列，读取 CSV 时可完整取得原字段文本，包括 JSON、逗号、引号和换行。

Ghost2.0 和 MTF2.0 也按结果保留独立文件。Ghost2.0 每份 JSON 保留唯一明细指向的原始 JSON 对象。明细缺失、重复或文件不可用时，修复后可对同一历史记录重试，结果文件菜单会更新为修正后的路径。

`KB_Output_CIE` 保留 15 列，明确记录的零值照常写入，未提供的标量字段留空。任一行没有实测值，或提供的测量字段无效时，本次导出报错并保留已有文件，修复原库明细后可对同一记录重试。

POI 分析按批次追加 CSV，新文件只写一次表头，`Content` 和 `Value` 各占一列。明细须唯一，`result.Value` 须有有限实测值，明确记录的零值可导出。失败时已有 CSV 保持原样，修复原库明细或结果文件后可对同一历史记录重试。已知路径仍可从结果文件菜单排查。

FindCross 1.0 和 POI 分析按批次、FOV 2.0 按日追加 CSV。这些处理器先整理完整数据行，再通过同一个文件句柄校验既有表头并追加。表头或编码不匹配时保留原文件，保存入口报告失败。

## 统一算法 overlay 是另一条链

`UI/ColorVision.Algorithms/AlgorithmResults.cs` 中的结果与 `AlgorithmOverlayArtifact` 是宿主中立数据，不依赖 Engine DAO 或 `IViewResult`。ImageEditor 使用 `AlgorithmOverlayRenderer` 生成图元，`ImageOperationCoordinator` 持有本视图的 `AlgorithmOverlayManager`，并通过 `ImageProcessingContext` 提供兼容访问与注册入口。Renderer 在界面线程处理结果，按几何 ID 查找引用；重复 ID 取最后一项，引用缺失的 overlay item 跳过。几何点数/种类不支持时可能没有可见图形，有 artifact 不等于画出了内容；最终注册还要求文档 ID、source revision 仍有效且视图未释放。源、显示和算法协调的所有权见[编辑器上下文](../ui-components/image-editor-context.md)。

| 生命周期条件 | 当前语义 |
| --- | --- |
| 相同名称注册新 overlay | 先移除旧项，再登记新 token 与 store entry ID；后续失败不保证恢复旧图元，不能当作完整替换事务 |
| 旧会话释放 | 只有 token 仍匹配时才能移除，不能删除同名的新替代项 |
| source revision 提交 | 清除旧 revision 的 transient 项；persistent 项继续跟随当前文档 |
| 文档替换或清理 | 清除较旧 revision 的图元/artifact，保留已在新 revision 注册的项；宿主释放清全部 |
| 注册释放 | transient 随会话 Dispose 移除；persistent 保留，需显式移除或文档清理，持久性不代表已经保存到磁盘 |
| 跨线程变更 | Manager 方法通过画布 Dispatcher 执行；兼容 `AlgorithmOverlays` store 在后台清理时，图元删除使用 BeginInvoke 排队，存储和视觉变化可暂时不同步；entry ID 防止旧回调删掉同名新项 |

注册句柄的 `Dispose` 与 `Remove` 共用一次性标志；persistent 句柄 Dispose 后再调用该句柄 Remove 不会删除保留项，需通过兼容 store 的删除/清理入口或文档变更清理。Renderer 的异常清理会 Remove 本次已注册项，但不恢复被同名替换掉的旧项；store 自身的异常回滚测试不等于画布与多项结果的事务保证。

这条链的调用仲裁见 [统一图像算法平台](../../02-developer-guide/core-concepts/image-algorithm-platform-v1.md) 和 [ImageEditor](../ui-components/ColorVision.ImageEditor.md)。不要为了显示普通本地算法结果就增加 Engine 历史 DAO，也不要让旧历史 handler 绕过自己的加载契约直接套用中立 Result。

## 新增 Engine 历史结果展示

下面步骤仅适用于接入 Engine 数据库历史结果，不是中立算法 overlay 或客户项目结果的通用实现清单。

1. 明确主结果类型、版本和历史数据兼容规则。
2. 定义实现 `IViewResult` 的明细模型，使用所属模板的 DAO。
3. 派生 `IResultHandleBase`（抽象基类），在 `CanHandle` / `CanHandle1` 中准确匹配。
4. `Load` 负责明细加载；`Handle` 使用 `ViewResultContext` 更新列表和图像。
5. 复用 `UI/ColorVision.ImageEditor/Draw/` 图元与现有坐标转换，例如 `imageView.AddVisual(...)`；不另起独立 Canvas。
6. 客户判定和导出字段保留在项目包；旧数据、缺图与坐标空间都要验证。

## 验证入口与缺口

结果验收沿实际 handler、批次查询和导出链核对结果归属、图像、叠加生命周期和失败恢复。真实数据库、设备及项目输出需分别核对。
