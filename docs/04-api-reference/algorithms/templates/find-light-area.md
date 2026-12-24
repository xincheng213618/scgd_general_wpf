---
knowledge_id: "algorithms.find-light-area"
knowledge_type: "topic"
status: "current"
summary: "AA 模板与本地发光区定位(V2)的入口、图像来源、POI保存模板和结果边界。"
aliases: ["寻找AA区","AA发光区定位","TemplateAAFindPoints","AaFindPointsTemplatePropertiesEditor","本地发光区定位(V2)","本地发光区定位V2为什么拒绝","原生亮区四角点置信度","发光区检测失败原因","POI保存模板","SavePOITempName","最小置信度","搜索区域","cvnative::luminous","FindLuminousAreaV2Result","hasCorners","LocalFindLuminousAreaNode","M_FindLuminousAreaV2","RobustV2"]
code_paths: ["Engine/ColorVision.Engine/Templates/Jsons/AAFindPoints","Engine/ColorVision.Engine/FlowProcessing/Nodes/Compatibility/Algorithm/AlgorithmFindLightAreaNode.cs","Engine/ColorVision.Engine/PropertyEditor/FlowTemplatePropertiesEditors.cs","Engine/FlowEngineLib/Algorithm/AlgorithmType.cs","Engine/ColorVision.Engine/Abstractions/ViewResultAlgType.cs","Engine/cvColorVision/CVCommCore/CVResultType.cs","Engine/FlowEngineLib/Node/Algorithm/CVResultType.cs","Engine/cvColorVision/MQTTMessageLib/Algorithm/MQTTAlgorithmEventEnum.cs","Engine/ColorVision.Engine/Services/Results/LightArea","Engine/ColorVision.Engine/Services/Results/LocalFindLuminousArea","Engine/ColorVision.Engine/Templates/ITemplate.cs","Engine/ColorVision.Engine/Templates/POI/LocalLuminousAreaPoiTemplateUpdater.cs","Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalFindLuminousAreaNode.cs","Engine/ColorVision.Engine/Services/Devices/Camera/Local/LocalFlowResultPersistence.cs","Engine/ColorVision.Engine/Services/Devices/Camera/Local/LocalFrameFileService.cs","UI/ColorVision.Core/LuminousAreaDetection.cs","UI/ColorVision.ImageEditor/EditorTools/Algorithms/Calculate/FindLuminousArea","UI/ColorVision.ImageEditor/EditorTools/GraphicEditing/GraphicEditingWindow.xaml.cs","Native/opencv_helper/algorithm/luminous_area/luminous_area_v2.h","Native/opencv_helper/algorithm/luminous_area/luminous_area_v2.cpp","Native/include/opencv_media_export.h","Native/opencv_helper/opencv_media_export.cpp"]
related: ["algorithms.index","algorithms.roi-routes","algorithms.template-management","engine.native-integration","engine.results"]
---

# 发光区定位：AA 模板与本地 V2

已有流程中的 AA 服务节点继续用原参数和连线执行。可在该节点的 **参数模板** 字段选择、编辑 AA JSON 模板。`TemplateAAFindPoints` 的字典号为 `42`，编码为 `FindLightArea`。

客户端已移除旧 JND 定位模板（字典 `31`）和 FocusPoints 模板（字典 `15`）的加载及手动入口。数据库保留原有记录。使用这些模板的 AA 流程须手动选择字典 `42` 下的模板。通用算法编号 `7/8/9` 保留空位，旧流程使用这些编号时拒绝执行。

原始退役记录和恢复说明见仓库归档 `docs/_history/find-light-area-retirement-2026-10-11.md`。

**本地发光区定位(V2)** 默认使用本机 `RobustV2` 算法，并提供曲边轮廓模式。本地 Flow 节点的结果保存依赖 MySQL 和已有流程批次。AA 与本地四角模式共用角点模型、DAO 和点位明细表，分别由各自的结果处理器加载和展示。

<!-- algorithm-help:start -->

## 发光区定位原理 {#algorithm-principles}

本地发光区定位默认用 `RobustV2` 从当前图像寻找有四边证据支持的发光区域，输出原图中的 **LT、RT、RB、LB** 四个几何角点。曲边区域可选择轮廓模式。两种模式都直接使用图像像素，无需检测参数模板。

<figure class="algorithm-figure" style="overflow-x:auto">
  <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 900 320" role="img" aria-labelledby="luminous-principle-title luminous-principle-desc" style="display:block;min-width:720px;width:100%;height:auto;color:#1f2937">
    <title id="luminous-principle-title">发光区从候选到四角的工作过程</title>
    <desc id="luminous-principle-desc">输入原图中限定搜索区域，多尺度阈值产生候选四边形，沿四边用卡尺采样并鲁棒拟合，最后检查逐边证据和总置信度，输出原图坐标 LT、RT、RB、LB。</desc>
    <defs><marker id="luminous-flow-arrow" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse"><path d="M0 0 L10 5 L0 10 Z" fill="#64748b" /></marker></defs>
    <g fill="currentColor" font-family="Segoe UI,Microsoft YaHei,sans-serif" font-size="16">
      <text x="25" y="29">输入图像与搜索区域</text>
      <text x="355" y="29">由粗到精定位</text>
      <text x="655" y="29">原图中的四角</text>
    </g>
    <rect x="20" y="46" width="270" height="210" fill="#f8fafc" stroke="#94a3b8" />
    <rect x="53" y="69" width="205" height="160" fill="none" stroke="#64748b" stroke-dasharray="6 5" />
    <polygon points="80,85 234,99 223,197 89,211" fill="#e8f2ff" stroke="#2175d9" stroke-width="2" />
    <g stroke="#d38b25" stroke-width="2"><path d="M108 76 L105 102 M145 79 L142 105 M182 84 L179 110 M225 126 L247 128 M221 158 L242 160 M116 193 L119 219 M159 189 L162 215 M80 122 L102 120 M82 162 L104 160" /></g>
    <g fill="currentColor" font-family="Segoe UI,Microsoft YaHei,sans-serif" font-size="14"><text x="30" y="282">灰虚框限定 ROI，输出仍为原图坐标</text></g>
    <rect x="335" y="75" width="215" height="60" rx="6" fill="#f1f5f9" stroke="#94a3b8" />
    <rect x="335" y="179" width="215" height="60" rx="6" fill="#f1f5f9" stroke="#94a3b8" />
    <g fill="currentColor" font-family="Segoe UI,Microsoft YaHei,sans-serif" font-size="16" text-anchor="middle"><text x="442" y="101">多尺度与多阈值</text><text x="442" y="123">寻找候选四边形</text><text x="442" y="205">沿四边卡尺取样</text><text x="442" y="227">鲁棒拟合边线与求交</text></g>
    <g fill="none" stroke="#64748b" stroke-width="2" marker-end="url(#luminous-flow-arrow)"><path d="M291 112 L328 105" /><path d="M442 139 L442 172" /><path d="M556 207 L609 166" /></g>
    <polygon points="650,95 842,80 854,221 624,212" fill="#e8f2ff" stroke="#2175d9" stroke-width="2" />
    <g fill="#2175d9"><circle cx="650" cy="95" r="5" /><circle cx="842" cy="80" r="5" /><circle cx="854" cy="221" r="5" /><circle cx="624" cy="212" r="5" /></g>
    <g fill="currentColor" font-family="Segoe UI,Microsoft YaHei,sans-serif" font-size="16"><text x="630" y="80">LT</text><text x="838" y="64">RT</text><text x="849" y="245">RB</text><text x="602" y="236">LB</text><text x="625" y="282">逐边证据与总置信度均须通过</text></g>
  </svg>
  <figcaption>卡尺提供沿边的明暗边缘证据，四条拟合边线的交点形成最终四角。</figcaption>
</figure>

### 工作步骤与坐标 {#luminous-steps}

1. 借用上游图像，确认方向变换已经完成，再解析整图或指定搜索区域。
2. 归一化工作图像，在多个尺度和阈值下寻找候选四边形。极小目标可用高亮分位重试。定位失败或边缘证据不足时，若搜索区域四周符合一致的亮度坡度，可扣除该坡度重试内部目标。重试不修改源图。
3. 根据候选宽高确定卡尺搜索范围，沿四边采样并拟合直线。遇到中段遮挡时，若两端都支持同一条外边，可保留外边并提示局部支持不足。
4. 在灰度截断前的图像上复核边缘附近的亮度变化，减少将平滑光斑或噪声识别为面板的情况。角点几何、逐边证据和总置信度通过检查后，将角点还原为原图坐标。
5. 按需回写已有 POI 模板，随后提交本次算法结果，供后续节点引用。

ROI 只限定搜索范围。若 ROI 内的局部角点为 $P_{ROI}$，ROI 左上角为 $(x_0,y_0)$，输出为：

$$
P_{image}=P_{ROI}+(x_0,y_0)
$$

例如 ROI 左上角为 `(100,50)`，局部 LT 为 `(20.5,10.25)`，最终 LT 为原图的 `(120.5,60.25)`，单位为 **px**。下游使用同一幅已完成方向变换的图像，不能再把这些点当作 ROI 局部坐标或变换前坐标。

### 轮廓模式

在 **算法分析台 → 高级 → 定位与几何 → 曲边发光区域定位** 选择全图或矩形 ROI 运行。已绘矩形可右键选择同名命令。也可在 **发光区域定位** 的算法下拉框，或本地流程节点的定位模式中选择 **轮廓（曲边/非四边形）**。该模式复用 [本地 FOV 轮廓定位](../detectors/fov-v2-local.md#参数归属)，适用于单块连续填充、从中心向外每个方向有一次外边界交点的发光区域。搜索框须包含完整目标。

结果包含原图像素坐标下的实测闭合轮廓、中心和外接四边形 `EnclosingQuadrilateral`。外接四边形由覆盖全部实测轮廓点的支撑线求交，顶点顺序为 **LT、RT、RB、LB**。实测轮廓用青色实线显示，外接四边形用橙色虚线显示。接入 FOV 轮廓模式时，中心水平和垂直截线直接复用。FOV 在实测轮廓上确认四个清晰折角时连接相对折角，其余情况沿用中心斜线。需要布点范围时可选用外接四边形写入 POI 模板。

## 配置本地发光区定位(V2)

右键单击流程画布空白处，选择 **算法 → 发光区定位** 即可加入本地 V2 节点。连接相机取图或校正节点，本地文件通过 **加载图片 → 发光区定位** 输入。图像方向变换须已完成。节点借用上游图像计算，保留源像素。缺少图像时会提示连接取图、校正或加载图片节点。

| 界面选项 | 属性 / 默认值 | 使用方式 |
| --- | --- | --- |
| 定位模式 | `LocalizationMode` / `FourCorners` | 矩形默认选 **四角**，曲边区域选 **轮廓** |
| 搜索区域 | `SearchRegion` / 整图 | `0,0,0,0` 表示整图；指定 ROI 时宽高必须大于零且完全位于图像内，输出还原为整图坐标 |
| 最小置信度 | `MinimumConfidence` / `0.25` | 用于四角模式，低于门限拒绝结果；轮廓模式显示最弱弧边缘对比度作为诊断 |
| POI保存模板 | `SavePOITempName` / 空 | 可选的数据库回写目标，见下文；不是检测输入参数模板 |

运行节点后在历史结果中核对本次定位结果和诊断。四角模式的实测角点和轮廓模式的外接四边形均按 **LT、RT、RB、LB** 排列。

`Confidence` 是 0～1 的定位质量评分，不是检测正确率概率。最低门限包含等于，例如门限 `0.25` 时，`0.23` 被拒绝；通过总分门限仍必须满足角点及逐边检查。`SideQuality` 保留逐边覆盖、内点、对比度、残差和缺口等诊断，供区分遮挡、弱边缘和拟合不稳定。

### 图像来源与格式

节点按以下优先级使用上游图像：

1. 当前上游本地内存帧。如果 `IN` 给出相机或校正结果的正数 `MasterId`，只复用同 ID 的内存帧。
2. 没有可复用的帧时，按 `IN` 引用的图像结果读取 `FileUrl`、`RawFile` 中存在的文件。未捕获 `IN` 快照时，从流程数据取 `MasterId` 和 `MasterResultType`。

已选来源存在但无效时会报错，不会一路忽略错误尝试后续来源。例如上游图像结果指向的文件不存在时直接报错；声明 CIE 主缓冲却缺少 CIE 数据时，也不会改用 RAW。成功从文件加载的帧会交给后续节点，使角点与图像保持同源。

本地 RAW 输入支持 8/16 位、1/3 通道交错缓冲；CIE 支持 32 位浮点单平面 Y 或三平面 XYZ，三平面只借用第二个 Y 平面。文件加载器先识别 ColorVision 文件头，否则交给 WPF 位图解码器；支持的位图像素格式包括 Gray8、Gray16、Rgb48、24/32 位彩色，并非只接受 `.cvraw` / `.cvcie` 扩展名。

### 回写 POI 保存模板

填写 **POI保存模板** 会在定位成功后更新已有 POI 模板的点位，留空则跳过。本地工位在 SQLite 按名称查找唯一模板，保留编辑器的形状和点序。MySQL 工位按名称、租户 `0` 和未删除条件查询，同名时取最小 ID。`IsEnable` 不参与筛选。

轮廓模式以外接四边形作为回写输入。后续布点节点通过 **布点 ROI** 选择同一个模板。

- 一个 `Rect` 或 `LTRect` 明细：写入四角的外接矩形；前者记录中心，后者记录左上角。宽高采用 `floor(max) - floor(min) + 1`。
- 四个角点明细：按明细 ID 顺序写入 LT、RT、RB、LB，坐标转为整数，宽高归零。服务库按 `POIPointTypes` 判断类型，首行允许 `PolygonFour` 或兼容的 `LTRect` 数值表示，写回时统一为 `PolygonFour`。
- 其它形状、明细数量或不存在的模板会报错，不会自动创建新模板。

下游本地十字定位和本地点阵畸变 V2 的“搜索区域关注点”可选择同一模板，按最新保存明细生成搜索矩形，优先于节点固定区域。四角点取外接矩形，不做透视裁正。本地数据库按编辑器形状解释点位，服务库沿用既有服务类型数值。节点不缓存坐标，但模板不携带帧身份，也不能证明本轮前序检测成功；流程必须保证前序成功后再执行，并行流程使用不同模板以避免互相覆盖。

持久化图像和算法结果使用所属批次的数据库连接。POI 模板通过 `PoiTemplateStorage` 读写，MySQL 不可用时使用本地 SQLite。POI 回写先提交，算法结果单独提交。

### 结果提交与失败状态

检测和几何校验成功后执行可选 POI 回写，提交算法结果，设置流程主结果引用并发布结果消息。四角模式在同一事务提交主结果和四条角点明细。轮廓模式使用 `FindLightArea` / `CurvedBoundary` 版本，将 `Boundary`、`EnclosingQuadrilateral` 和源图标识保存至主记录参数。历史结果按版本显示对应图形。

下游 FOV 复用曲边结果时会检查中心、轮廓、截线端点和外接四边形。每个点须包含 X 和 Y，零坐标有效。缺坐标或截线端点方向错误时拒绝复用，请从原图重新定位。

| 失败位置 | 可观察结果 |
| --- | --- |
| 检测返回拒绝或四角校验失败 | 尝试保存 `ResultCode = -1` 的失败主结果及诊断参数，不保存角点明细；发布该失败记录后仍按失败结束，不设置本次可用主结果引用 |
| 图像输入、ROI、方向变换或前置配置检查失败 | 尚未进入上述失败记录保存分支，不能保证历史结果中已有失败主记录 |
| POI 回写或结果保存失败 | 不继续发布成功结果；已先提交的 POI 回写不随结果保存失败回滚 |
| 成功结果提交后消息发布失败 | 已提交的结果和流程主结果引用保留，节点仍抛出异常；应核对结果 ID，避免重复执行造成重复数据 |

保存成功与保存失败主结果都需要按流程流水号找到批次。找不到批次、数据库不可用或消息发布异常时，不能假定失败记录已经出现在“算法结果管理”。

## RobustV2 的结果判据

默认允许尝试边界目标并附加警告。遮挡、裁边、多候选或无有效信号均可能导致拒绝。即使定位成功，也应核对警告和逐边证据。例如，`PartialTopSupport` 表示上边覆盖不足或有较大缺口，`WeakTopSide` 可能表示实测边与粗定位边偏离，`InferredTopSide` 表示使用了补推。遇到光晕或内部亮块时，检查四角是否落在目标外框。

| 调用层 | 成功与结果边界 |
| --- | --- |
| C++ `cvnative::luminous::FindLuminousAreaV2` | 返回 `FindLuminousAreaV2Result`，检查 `success` 与 `hasCorners`；`corners` 是固定四元素数组，默认零坐标也占四项。拒绝仍可能保留诊断角点、置信度、原因和警告 |
| ABI `M_FindLuminousAreaV2` | 正返回值表示产生 JSON，不表示 `Success=true`；仅在 `hasCorners` 为真时填写 `Corners`。结果指针按 `FreeResult` 契约释放；参数或调用错误与算法拒绝分别处理 |
| 托管 `LuminousAreaNative.DetectV2` | 解析 JSON、校验成功结果几何、还原 ROI 坐标并执行置信度门限。`HasValidCorners` 要求 `Success` 且角点几何有效，不因诊断角点存在而把失败改为成功 |

ImageEditor、POI 的配置对象默认使用 `RobustV2`，旧配置缺少 `Algorithm` 字段时也保持此默认值；显式选择经典兼容模式才显示 `Threshold`、`UseRotatedRect`。本地 V2 Flow 节点固定使用 RobustV2。

ImageEditor、POI 还可显式选择 `FovLuminanceBoundary`（界面名 **实验：中心亮度比例边界（非几何 FOV）**）。它先调用 `RobustV2`，再以中心亮度乘 `LuminanceBoundaryRatio`（默认 `0.5`）寻找亮度交点并拟合四边。内部暗角和渐变可能使角点明显内缩，该实验方法不代表标准有效视场。普通发光区和独立 FOV 均默认使用 `RobustV2` 几何边缘；FOV 有上游四角时直接复用，不调用此实验算法。

<!-- algorithm-help:end -->

内存所有权和 ABI 约定见 [OpenCV 和 native 集成](../../../02-developer-guide/engine-development/opencv-integration.md)。

## 历史结果与 CSV

`AlgResultLightAreaModel` 和 `AlgResultLightAreaDao` 位于 `Engine/ColorVision.Engine/Services/Results/LightArea/` 公共结果目录，命名空间为与目录一致的 `ColorVision.Engine.Services.Results.LightArea`。模型的 `Id`、`Pid`、浮点 `PosX` / `PosY`、表名 `t_scgd_algorithm_result_detail_light_area` 及数据库列映射不变。ARVRPro 更新类型引用后继续通过 DAO 读取，并按项目原有方式绘制；其保存的 JSON 属性名也保持不变。

此命名空间调整改变了公开类型的完整名称。引用旧类型的项目插件需要同步更新引用、重新编译，并与包含新类型的主程序配套使用；数据库无需迁移，已有角点明细与项目 JSON 仍按原字段读取。

- AA 流程结果：`FindLightArea` 且版本 `AA`，由 AA 所属的 `ViewHandleAAFindPoints` 从公共角点 DAO 加载。
- 本地 V2 流程结果：`FindLightArea` 且版本 `RobustV2`，由 `ViewHandleLocalFindLuminousArea` 加载。已有本地记录未保存版本，使用空版本且模板名 `RobustV2` 的组合兼容；新成功与失败主记录均保存明确版本，避免按处理器发现顺序分派。
- 已有独立 AA JSON 结果：`ARVR_AAFindPoints` 且版本 `AA`，由 `ViewHandleAAFindPoints` 读取原库唯一通用明细指向的文件。`corner` 须包含四个角点，每个角点都要有 `x` 和 `y`，坐标可以为零。明细数量有误、文件不可用或角点不完整时清空预览。原路径的文件补齐后，重新选择同一记录即可重试。明细改为其他路径时，原文件菜单随之更新。角点映射为公共角点模型，原始 JSON 和 `Points` 布点数据保留。

两个处理器的匹配条件互斥。流程角点明细仅在 `ViewResults == null` 时加载，已有集合会复用；失败结果没有明细时不生成角点图元。

结果编号 `8` 已退役并保留空位；当前发光区流程编号为 `FindLightArea=36`，独立 AA JSON 结果编号为 `ARVR_AAFindPoints=61`。旧数据库记录不删除、不重编号；编号 `8` 加载为未定义枚举值，本地 FOV 和 POI 布点拒绝接收该类型。旧 JND、初版定位及无法判定归属的记录也不由当前两个处理器展示。恢复旧记录使用需要同时恢复其结果定义、版本专属处理器和下游接收分支，不能归给 AA 或本地 V2。

两条流程的列表展示保存的浮点点位；叠图先将坐标转为整数，再经 `GrahamScan.ComputeConvexHull()` 求凸包，绘制透明填充、蓝色轮廓的 `DVPolygon`。浮点明细、原始点序与屏幕上的整数凸包是不同表示，不能仅凭凸包还原原始结果。

**保存数据列** 尚未提供角点 CSV 导出：本地处理器沿用基类空实现，AA 处理器也未写入数据。按钮可用或调用返回不表示生成了角点 CSV。

## 按现象排查

| 现象 | 检查顺序 |
| --- | --- |
| AA 模板下拉为空或提示未选择 | 检查 MySQL 连接、字典 `42` 下的 JSON 模板及选择项 |
| 远端服务收不到图像 | 核对事件 `FindLightArea`、`ImgFileName`、`FileType` 与服务端文件可见性 |
| 结果页无点位或凸包异常 | 核对结果类型、主结果 ID、明细 `pid` 和浮点点位；区分检测失败、数据库未加载及整数凸包显示 |
| V2 逐边证据不足 | 查看 `SideQuality` 的覆盖率、内点比例、边缘对比度、残差、最大缺口；检查暗角、漏光、遮挡后再调整门限 |
| V2 多个相近候选 | 相近候选可产生 `AmbiguousCandidates` / `MultipleComparableCandidates` 警告并降低置信度；降分后低于门限仍返回 `LowConfidence`。需要唯一目标时缩小搜索 ROI 或消除第二个相似发光面 |
| V2 节点失败但没有失败记录 | 先判断是否进入检测结果校验分支，再检查批次、数据库保存和消息发布；输入或 POI 回写失败不保证创建失败主记录 |
| V2 找不到图像或来源不符 | 按上文来源顺序检查内存帧、配置文件、`IN` 结果与方向状态；不要只检查文件扩展名 |

## 验证入口与边界

真实数据库与原生算法需在对应运行环境核对。

原生 ABI 验收需实际调用目标 DLL 的导出函数。

现场验收应保留有预期结果的图像集，覆盖透视、旋转、16 位输入、暗角、漏光、饱和、噪声、遮挡、裁边和多候选；分别检查成功角点误差、拒绝原因与事务落库。对照角点、拒绝原因和落库结果判断是否通过。
