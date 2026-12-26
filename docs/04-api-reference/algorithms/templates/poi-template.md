---
knowledge_id: "algorithms.poi-template"
knowledge_type: "reference"
status: "current"
summary: "说明 POI 模板在 SQLite 与 MySQL 的保存和坐标精度，以及伴生模板、复制导入、运行事件与结果类型映射。"
aliases: ["POI复制会覆盖旧点位吗","POI 模板保存","TemplatePoi","PoiTemplateStorage","PoiParam","FlowPackagePoiCodec","ViewHandleRealPOI","POI图标平铺","PoiTemplateManagerWindow","键盘亮度校正","POINode","IsCCTWave","色温/波长","9点校准","EnableNinePointCalibration"]
code_paths: ["Engine/ColorVision.Engine/Templates/POI","Engine/ColorVision.Engine/Templates/Browser","Engine/ColorVision.Engine/Media/PoiImageViewComponent.cs","Engine/ColorVision.Engine/Templates/Jsons/BuildPOIAA/TemplateBuildPOIAA.cs","Engine/ColorVision.Engine/Templates/Jsons/PoiAnalysis/TemplatePoiAnalysis.cs","Engine/ColorVision.Engine/FlowProcessing/Nodes/Compatibility/POI/POINode.cs","Engine/ColorVision.Engine/FlowProcessing/Nodes/Compatibility/POI/BuildPOINode.cs","Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalCalibrationRealPoiNode.cs","UI/ColorVision.Core/NinePointBlockCalibration.cs"]
related: ["algorithms.index","algorithms.poi-routes","flow.templates","engine.results"]
---

# POI 模板

POI 是“点集模板体系”，不是单个检测算法。维护时先分清：主 POI 点集、伴生模板、运行事件、BuildPOI 生成事件、结果 handler。

## 先查什么

| 问题 | 第一检查点 |
| --- | --- |
| 新建 POI 后点位丢失 | 核对模板所属存储及保存后的快照 |
| 复制/导入后覆盖旧点位 | 模板和点明细 `Id` 是否重置为 `-1` |
| POI 运行没带过滤/修正/输出 | 请求里是否出现 `FilterTemplate`、`ReviseTemplate`、`OutputTemplate` |
| 文件模式找不到点 | `POIStorageType` 和 `POIPointFileName` |
| BuildPOI 和 POI 参数混用 | `BuildPOI` 布点事件与 `POI` 取值事件是否分清 |
| Flow 节点模板下拉不对 | 常规字段检查 PropertyEditor 注册；BuildPOI 多模板选择再查 `POINodeConfigurators.cs` |
| UI 展示和导出不一致 | `ViewResultAlgType` 命中了哪个 result handler |

## 模板族

| 模板 | 字典/代码 | 用途 |
| --- | --- | --- |
| `TemplatePoi` | `TemplateDicId = -1`，`Code = POI` | 主点集模板，保存尺寸、四角、配置 JSON 和点明细 |
| `TemplateBuildPoi` | `TemplateDicId = 16`，`Code = BuildPOI` | 按规则或 CAD 映射生成 POI |
| `TemplatePoiFilterParam` | `TemplateDicId = 23`，`Code = POIFilter` | 运行 POI 时过滤点 |
| `TemplatePoiReviseParam` | `TemplateDicId = 24`，`Code = PoiRevise` | 运行 POI 时修正点 |
| `TemplatePoiGenCalParam` | `TemplateDicId = 25`，`Code = POIGenCali` | POI 修正标定 |
| `TemplatePoiOutputParam` | `TemplateDicId = 27`，`Code = PoiOutput` | POI 文件输出 |
| `TemplateBuildPOIAA` | `TemplateDicId = 41`，`Code = BuildPOI` | JSON V2 / AA 找点构建 POI |

主 POI 模板保存真实点位；其它模板描述如何生成、过滤、修正、标定或输出点位。不要把它们当成同一种持久化模型。

## 主模板存储

主菜单、图像工具栏、手动算法模板选择和流程节点属性面板通过 `PoiTemplateManagerWindow` 浏览主 POI 点集。窗口复用流程的 `TemplateBrowserWindow` 搜索、操作栏和浏览交互。“查看”提供小、中、大、超大四档点阵图标与列表。图标按列均分左右余量，用底色显示多选，勾选框仅在列表中显示。支持名称或日期排序、可折叠分组和空白处右键菜单。具体尺寸、键盘、拖框、分组与日期来源见[流程模板浏览交互](../../engine-components/template-flow-chain.md#模板发现与主存储)。长名称悬停查看。卡片图标不是点位预览，不为每张卡片读取点明细。每次打开窗口时默认显示右侧预览栏。卡片与列表均可通过“查看 → 预览”收起或展开，收起时取消加载并清空内容。选中点集后显示已保存点位布局、存储位置、画布尺寸、点数及圆形/矩形区域数，不含背景图像。动态点集会提示运行时点位可能不同。预览仅通过该模板所属存储异步读取当前项的点位，不回填共享主记录、不保存模板、不打开编辑器；切换、隐藏或关闭会丢弃旧结果。流程与 POI 分别记住显示模式、图标尺寸、排序和分组，随应用配置保存；预览开关不持久化。POI 预览展示尺寸与点数等点集信息，不将流程的执行统计当作点集独立执行次数。双击交给原 `EditPoiParam`；过滤、修正、输出等伴生模板维持各自的编辑宿主。

拖拽交换两个模板的数据库顺序。MySQL 交换 POI 主记录 ID 并同步全部点明细 Pid，名称、尺寸、配置与点位内容不变；本地点集交换 SQLite sort_order，保持 ID。提交后共享下拉框集合同步并保留选中对象，保存失败提示重新打开核对。管理窗口及重新打开时都按数据库顺序倒序展示，不反转或筛选共享下拉框集合，不读取旧 flow_template_browser_order 本机偏好。新建、复制、导入、导出仍使用 `TemplatePoi` 原操作。重命名经 `PoiTemplateStorage.SaveMetadata` 仅更新模板名称，保留点位、编辑器配置和创建日期，包括流程最近写入的坐标。删除处理实际勾选项，包括被筛选隐藏的条目。重新加载跳过位置不变的集合移动，以免清空绑定的 ComboBox 选择。

独立看图窗口左下角初始显示 Empty，首次展开下拉框、用键盘聚焦或主动刷新时才读取模板库。主窗口内嵌视图仍在初始化时加载。模板列表加载后，在同一应用的管理器中新建、复制或导入的 POI 模板会立即出现在列表中。各窗口保留自己的选择和画布，选中新模板后才绘制点位。若当前模板被删除，下拉框回到 Empty，画布上的绘图仍可另存。若模板由其他进程写入，可右击下拉框选择“刷新模板”重新读取。

右击下拉框可编辑当前项或管理模板。有图且画布可编辑并已有绘图时，右键菜单显示“保存到模板”。选中模板时保存到当前项，选中 Empty 时提示命名新模板。保存保留当前画布，支持矩形、圆形和已有点位。旋转矩形、椭圆等无法按模板格式完整还原的形状会提示调整。

图像下拉框绘制模板时跳过位于 `(0,0)` 的发光区辅助点 `PointInt1` 至 `PointInt4`。这些占位点保留在模板中供流程传递发光区坐标，从图像工具栏保存模板时也会保留。

`TemplatePoi` 双击打开 `EditPoiParam`。`PoiParam` 保存画布尺寸、四角、配置 JSON 和 `ObservableCollection<PoiPoint>`。`PoiTemplateStorage` 按模板所属来源读写。新建遵循当前工位配置，已有模板保留所属存储。ID 小于 `-1` 表示本地点集，MySQL ID 为正数，`-1` 表示新建或空项。

| 来源 | 完整保存 |
| --- | --- |
| [本地 SQLite](../../ui-components/ColorVision.Database.md) | 原子保存整个点集文档，点位的像素坐标和宽高保留小数 |
| MySQL | 在同一事务中写入主记录 `t_scgd_algorithm_poi_template_master`，按 `Pid` 删除并重写旧点明细 `t_scgd_algorithm_poi_template_detail`。`PoiDetailModel` 将点位坐标及宽高截断为整数 |

导入或复制以可移植快照开始，主模板和点明细的 `Id` 均重置为 `-1`，保存时按目标存储分配身份。

`EditPoiParam` 和键盘模板编辑器 `EditPoiParam1` 使用动态主题底色、分隔条和无外框点位列表；图像画布独立于窗口主题。界面验收检查浅色、深色及运行时主题切换。

`EditPoiParam1` 的键盘快速亮度校正与相机共用本地校正缓存和 V2 执行入口。它使用模板选定的单通道 Luminance 资源，文件长度或修改时间变化后重新加载。有效按键的归一化灰阶均值四舍五入并限制到 16 位范围，再按当前图像的 `Exp` / `exp` 曝光计算亮度。缺少曝光元数据时使用有效模板曝光，否则取 1。结果按原按键顺序返回，无效按键保留缺失值。资源缺失、校正失败或使用四色模板时回退到灰阶。

## 编辑与重新保存

普通 POI 模板使用四边形生成圆形或中心矩形点阵时，单次达到 10,000 点就使用一个栅格浮层。点位列表显示整组数量，可整组排序、删除、撤销和重做。调整位置、尺寸或名称时需按新参数重新布点。小点阵保留逐点编辑。文件布点模式沿用 CSV 流程。

保存仍逐点写入原格式。主编辑器和看图窗口重开模板时，将连续同形同尺寸、名称为 `P_数字` 且达到阈值的点合并显示，原始顺序、名称和坐标保留。浮层中有越界区域时会指出点名并中止保存，避免只保存部分点阵。带测量数据的图像可直接[右键计算 POI](../../engine-components/cvcie-results.md#imageview-区域与显示)。

普通模板按背景图像的像素尺寸检查范围。矩形布点用实际半宽、半高定位，奇数边长保留半像素。中心矩形和左上角矩形沿用各自的定位方式。删除图元并保存后，在同一窗口撤销删除，再次保存时仍按原定位方式写入。

主列表删除只影响选中的图元。折线顶点表不会触发主列表的删除命令。保存保留未画成图元的单点、四边形等明细及顺序。启用四角时，`PointInt1` 至 `PointInt4` 的整数输入框只覆盖实际改动的坐标轴，未改动的轴保留存储精度。主动关闭四角并保存会移除相应辅助点。

重新打开折线时按已保存的节点列表恢复，保留原有重合端点。节点的 `SplitNumber` 优先，包括显式的 0。旧节点缺少该字段时使用全局分段数，两者都缺失时用 1。手动修改全局分段数会统一更新各节点。

若整批点位绘制失败，编辑器禁止保存模板。对逐点编辑的图形，主 POI 编辑器保存时会排除超出画布的测量区域、宽或高不大于零的矩形及半径不大于零的圆。写入成功后，画布和列表同步移除这些区域并提示数量。写入失败时保留原图元。单点和定位角点允许零尺寸。旧整数中心矩形若仅因奇数边长在左侧或上侧伸出 0.5 像素，位置和尺寸均未改动时可原样保存。

## POI 布点 CSV

文件模式沿用双表头。一份文件共用形状、宽高和行列，适合相同形状和尺寸的点集。支持圆、中心矩形、左上角矩形和单点。圆按中心和直径记录，`Rect` 按中心定位，`LTRect` 按左上角定位。布点文件历史叠图沿用这些圆和矩形的坐标约定。点名和编号需通过模板保存。

导入使用浮点主列 `PixelX`、`PixelY`，兼容仅含这两列的位置表。保存保留单精度坐标，辅助整数列按 `Convert.ToInt32` 取最近整数，中点取偶数。接入只读取整数列的外部程序时，需复核半像素坐标。

行列取自当前布点区域。四边形文件模式生成网格后，手动保存沿用这批点生成时的行列。只修改参数不会重排已有点位。重新绘制并保存模板或导入新点集后，即使总点数不变，也按新行列写入表头。

文件没有记录区域模式，导入前先选择对应区域。导入校验完成后才替换点集，写入同目录临时文件成功后才替换目标文件。旧文件若只剩零宽高的圆，无法从坐标还原实际形状和尺寸，应从原模板重新生成。

文件模式生成的整批网格保留在当前预览中。保存模板与写出布点 CSV 分开操作。

## Flow 消费

高密度灯珠点集可由“本地算法 → 灯珠定位”直接传给本地 POI 或实时 POI，不创建 POI 模板，也不逐点写入结果数据库；点集和测量值跟随本次运行释放，可选导出本地 CSV。行列识别、不亮/偏暗判断、坐标与内存交接边界见[本地灯珠分析](../local-native-analysis.md#flow-内存点集与本地测量)。普通持久化模板仍使用下述表与命令。

本地布点、POI、实时 POI 和校正+实时 POI 在保存结果时，将算法主记录与该批 POI 明细放在同一数据库事务中。批次、上游数据库结果和写入使用本次运行绑定的 MySQL 连接目标，事务提交后发布结果。校正+实时 POI 的图像校正记录继续独立保存。流程关闭结果保存时，本地布点通过运行期句柄向实时 POI 传递布局，测量结果保留在本次运行。若输入引用历史布点，读取仍需连接其数据库。

本地 POI（`LocalPoiNode`）的“保存到数据库”（`SaveResultToDatabase`）默认开启，旧流程沿用原有保存行为。关闭后，测量值通过本次运行的结果句柄传给下游，本节点不创建数据库结果。填入“本地结果目录”可导出 CSV，留空则仅在本次流程中传递。

本地“校正+实时 POI”（`LocalCalibrationRealPoiNode`）的“9点校准”（`EnableNinePointCalibration`）默认关闭。开启且输入恰为九个点时，在本次图像完成校正后、POI 测量前，分别从初始点附近寻找亮块四边，以对角线交点细化几何中心；保留点身份、顺序、采样形状和大小，不回写共享 POI 模板。图像与输入点须处于同一坐标系，校准与取值使用同一帧，避免外框透视布点与当前亮块中心不完全重合。每个点只有找到可信对应亮块才修正；未找到、触及边界、低置信度、位移超限或重复命中时保留该点原 RE 坐标，其他点仍可校准。整幅黑图保留全部原点继续测量，输入不是九点时也跳过校准；非法配置或原生依赖等系统错误仍正常报错。

“关注点算法”（`POINode`）的“色温/波长”固定显示 `True` 只读文本，执行请求始终带 `IsCCTWave=true`。旧流程保存的 `false` 不会关闭计算，重新保存时写为 `True`；亚像素等其它选项仍按原配置执行。

Flow 中的常规 POI 模板字段由节点上的 PropertyEditor 类型和 `FlowPropertyEditorRegistry` 绑定；`POINodeConfigurators.cs` 只补充 `BuildPOINode.TemplateName` 的多模板选择：

| 分支 | 会选择什么 |
| --- | --- |
| POI 修正标定 | `TemplatePoiGenCalParam` |
| POI 过滤/修正/输出 | `TemplatePoiFilterParam`、`TemplatePoiReviseParam`、`TemplatePoiOutputParam` |
| POI 运行 | `TemplatePoi` + 过滤/修正/输出 |
| BuildPOI | `TemplateBuildPoi` 或 `TemplateBuildPOIAA`，以及 `RePOI`、`LayoutROI`、`SavePOI` |
| PoiAnalysis | `TemplatePoiAnalysis` |

“关注点修正标定”（`POIReviseNode`）的“参数模板”选择 `POIGenCali` 标定规则；“修正输出”（英文界面 `PatchOut`，保存字段 `Output`）选择用于保存倍率的 `PoiRevise` 修正模板，可通过字段右侧设置按钮新建并保存。服务端只更新已存在的修正模板，不会按填写的名称自动创建。“POI点名称”填写上游实际测量结果中的点名，不是点集模板名；“POI修正”只控制是否修正本次 POI 结果，不会修改相机校正模板或图像。“修正输出”允许留空，此时请求仍携带名称为空的 `OutputParam` 对象，兼容会直接读取 `OutputParam.Name` 的旧服务；不保存修正模板。需要在后续测量复用生成参数时，在对应 POI 节点的“修正模板”中选择该模板。

POI 也会被 `POIAnalysisNode`、SFR ROI、OLED AOI、项目包等继续消费。它是共享原语，不是某个模板私有能力。

本地“光谱参考校正”（`LocalSpectrumCalibrationNode`）将本次光谱测量应用到整幅图像。相机输出先接本地 POI，再将 POI 接 `IN_POI`，同一流程的光谱仪亮度结果接 `IN_SPE`。参考 POI 可使用已入库结果或本次运行的结果句柄，须与相机帧一致。单个 POI 可留空点名，多个点须指定与光谱仪视场对应的唯一参考区域。光谱输入支持本地或服务采集，须已入库、属于本批次且为亮度测量。批次、光谱记录、追加的图像主记录和结果通知使用流程绑定的数据库端点。没有运行绑定的旧流程使用当前已验证端点按批次编码查找。

单通道需要带基础亮度标定的可回放 RAW，支持本地取图和启用本地采集的兼容“L/BV相机”。选择“亮色度均修正”或“只修亮度”时，按 `光谱仪亮度 ÷ 参考 POI 亮度` 缩放整图亮度系数。“只修色度”会提示改选亮度模式。三通道使用本地“相机取图”的按需色度路径和颜色校正模板，按所选模式缩放 XYZ 输出，光谱输入须含有效的 `x`、`y` 和亮度。

校正节点输出可直接接第二个本地 POI，用选定的点集模板和修正后的 RAW 系数重新测量。若本批结果列表只需显示校正后的 POI，保持 Start 的流程结果保存开启，在参考 POI 关闭“保存到数据库”，在第二个 POI 保持“保存到数据库”开启。参考点结果只需在流程内传递时，将参考 POI 的“本地结果目录”留空。

需要在另一个流程测量时，用“加载图片”节点打开校正结果的 CVRAW，再接本地 POI。修正系数、基准系数和参考来源保存在 CVRAW 元数据中，重复校正从基准系数重算。已有 RAW 像素保留，需要补做镜像时单独保存修正输出。已入库的原 POI 明细和相机校正模板保留原值。Conoscope 可通过本批次最新图像记录读取修正结果。

实际精度需在同一光源、光学路径及参考视场下现场核对。单点倍率的精度结论仅适用于被验证的角度和光谱分布。

## 结果 handler

| 结果类型 | Handler |
| --- | --- |
| `POI`、`POI_Y` | `ViewHanlePOIY` |
| `POI_XYZ` | `ViewHanlePOIXZY` |
| `POI_XYZ_File`、`POI_Y_File`、`POI_CIE_File` | `ViewHanlePOIXZYFile` |
| `RealPOI`、`POI_XYZ_V2`、`POI_Y_V2`、`KB_Output_Lv`、`KB_Output_CIE` | `ViewHandleRealPOI` |
| `BuildPOI` | `ViewHandleBuildPoi` |
| `BuildPOI_File` | `ViewHandleBuildPoiFile` |

展示或 CSV 字段不一致时，先看实际 `ResultType`，再查对应 handler 和明细/文件表。

## 验收

| 场景 | 通过标准 |
| --- | --- |
| 新建/保存 POI | 重开后核对所属库、点数和坐标。MySQL 另核对主记录与点明细的 `Pid` |
| 复制/导入 POI | 新模板不覆盖旧模板，点明细重新生成 |
| DB 模式运行 | 请求不依赖外部点文件 |
| 文件模式运行 | 请求包含 `POIStorageType` 和 `POIPointFileName` |
| 过滤/修正/输出 | 选中伴生模板后请求带对应模板 |
| BuildPOI CADMapping | 请求带四点 ROI、CAD 文件和映射参数 |
| 结果展示 | `ViewResultAlgType` 命中正确 handler，导出字段和结果一致 |

## 源码入口

| 任务 | 先看 |
| --- | --- |
| 主点集和点明细 | `TemplatePoi.cs`、`PoiParam.cs`、`PoiPoint.cs` |
| 运行取值与生成点集 | `Engine/ColorVision.Engine/FlowProcessing/Nodes/Compatibility/POI/POINode.cs`、`Engine/ColorVision.Engine/FlowProcessing/Nodes/Compatibility/POI/BuildPOINode.cs` |
| 过滤/修正/输出/标定 | `POIFilters/`、`POIRevise/`、`POIOutput/`、`POIGenCali/` |
| Flow 节点选择 | `Engine/ColorVision.Engine/PropertyEditor/FlowTemplatePropertiesEditors.cs`、`Engine/ColorVision.Engine/FlowProcessing/Editor/NodeConfiguration/POINodeConfigurators.cs` |

## 验证入口与缺口

核对现场数据库保存、MQTT POI 服务和结果回放。更改 ID 或引用名时用旧模板联调。
