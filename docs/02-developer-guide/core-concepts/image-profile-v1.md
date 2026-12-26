---
knowledge_id: "algorithms.image-profile"
knowledge_type: "reference"
status: "current"
summary: "灰度/RGB、CVCIE 及带校正参数 CVRAW 的多通道叠加剖面、主题适配、统计和完整 JSON/CSV 导出；包含精度、单位、失效规则及采样数量设置。"
aliases: ["CIE Y", "CIE Yxy", "CIE x/y", "原始亮度剖面", "灰度与颜色剖面", "水平剖面", "垂直剖面", "任意折线剖面", "切面图", "截面图", "剖面采样参数", "剖面导出", "剖面采样数据", "剖面曲线", "ImageProfile", "LineProfile", "SectionalDrawing", "ImageProfileAlgorithmProvider", "ImageProfileParameters", "ImageProfileEditorTool", "ImageProfileResultWindow", "ProfileDataExtractor", "ProfileData", "ProfileChartWindow", "ImageProfileInterpolation", "ImageProfileBoundaryMode", "SampleSpacingPixels", "IncludeLuminance", "IncludeAlpha", "ImageProfileParameters.MaximumSamples", "ImageProfileParameters.ClosePath", "ImageProfileParameters.BoundaryMode", "ImageProfileParameters.Interpolation", "profile_path_required", "profile_path_degenerate", "profile_sample_limit_exceeded", "profile_sample_out_of_bounds", "profile_no_samples"]
code_paths: ["UI/ColorVision.ImageEditor/Algorithms/IImageProfileMeasurementSource.cs", "Engine/ColorVision.Engine/Media/CvcieProfileSource.cs", "Engine/ColorVision.Engine/Media/CvRawProfileSource.cs", "Engine/ColorVision.Engine/Media/CombinedProfileSource.cs", "Engine/ColorVision.Engine/Media/CVRawOpen.cs", "UI/ColorVision.ImageEditor/Algorithms/ImageProfileAlgorithmProvider.cs", "UI/ColorVision.ImageEditor/Algorithms/ImageProfileParameters.cs", "UI/ColorVision.ImageEditor/Algorithms/StandardAlgorithmCatalog.cs", "UI/ColorVision.ImageEditor/Algorithms/ImageAlgorithmPlatform.cs", "UI/ColorVision.ImageEditor/Algorithms/ImageAlgorithmInputFactory.cs", "UI/ColorVision.ImageEditor/Algorithms/AlgorithmImageInterop.cs", "UI/ColorVision.ImageEditor/Algorithms/AlgorithmResultExporter.cs", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/Calculate/ImageProfile", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/Workbench/AnalysisWorkbenchTool.cs", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/Workbench/AnalysisWorkbenchSession.cs", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/Workbench/WorkbenchRegion.cs", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/Workbench/AnalysisWorkbenchPanel.Regions.cs", "UI/ColorVision.ImageEditor/TransientRoiSelectionSession.cs", "UI/ColorVision.ImageEditor/EditorToolFactory.cs", "UI/ColorVision.ImageEditor/Draw/Line/ProfileDataExtractor.cs", "UI/ColorVision.ImageEditor/Draw/Line/ProfileData.cs", "UI/ColorVision.ImageEditor/Draw/Line/ProfileChartWindow.xaml", "UI/ColorVision.ImageEditor/Draw/Line/ProfileChartWindow.xaml.cs", "UI/ColorVision.ImageEditor/Draw/Line/DVLineDVContextMenu.cs", "UI/ColorVision.ImageEditor/Draw/Polygon/DVPolygonDVContextMenu.cs", "UI/ColorVision.ImageEditor/BatchProcessing/BatchAlgorithmAnalysisProcessor.cs", "Engine/ColorVision.Engine/FlowProcessing/Algorithms/LocalFlowImageAlgorithmAdapter.cs"]
related: ["algorithms.platform", "algorithms.index", "algorithms.roi-statistics", "algorithms.image-comparison"]
---

# 灰度与颜色剖面：采样、曲线与数据导出

灰度与颜色剖面沿一条路径读取图像通道值，显示亮度变化，并输出每个采样点的位置、距离和数值状态。它支持水平、垂直和分段折线路径；矩形只用于定位水平/垂直线，不计算矩形区域平均值。区域统计见 [ROI 统计](./roi-statistics-v1.md)，两图差异见[图像比较](./image-comparison-v1.md)。

稳定算法 ID 为 `colorvision.analysis.image-profile`，算法版本 `1.2.0`、参数 schema 为 1。Catalog 别名包括 `ImageProfile`、`LineProfile`、`ProfileDataExtractor`、`SectionalDrawing`。常规 Provider 接收一张图和 `PolylineAlgorithmRoi`；交互 CVCIE 入口通过测量数据源适配器复用相同采样核心。两者输出结构化结果，不生成图像 artifact。

## 在 ImageView 中取得剖面

1. 打开图像，进入右侧工具栏的 **算法分析台 → 高级 → 灰度与颜色剖面**。
2. 选择 **水平**、**垂直** 或 **折线**，在工作台设置间距、插值、越界规则和通道。点 **选区** 可先确定路径，也可按 `Ctrl+Enter` 选区并运行。
3. 根据入口完成选择：

   | 入口 | 选择方式与实际路径 |
   | --- | --- |
   | 水平剖面 | 拖出矩形后松开，以矩形中心的 Y 坐标采样整幅图的 `x=0..宽-1`，不受矩形左右边界限制 |
   | 垂直剖面 | 拖出矩形后松开，以矩形中心的 X 坐标采样整幅图的 `y=0..高-1`，不受矩形上下边界限制 |
   | 任意折线剖面 | 逐次单击添加点，按 Enter/Space 或右键尝试结束，Esc 取消；最终是否闭合由 `ClosePath` 决定 |

4. 在工作台查看采样点数、路径长度和临时标记。点 **查看详情** 打开曲线、统计摘要和样本表。关闭详情后工作台仍保留读数和标记。

水平/垂直中心坐标可落在亚像素位置，读数由插值参数决定。对当前显示图像，水平和垂直剖面最多复制两行或两列，局部折线使用其包围区域。默认 ImageView 对包围区域很大且采样点较少的折线，会在启动分析前只复制各采样点所需的插值邻域。采样位置和导出坐标仍以整幅图为准。矩形选择器要求显示坐标的宽和高都大于 1 DIP，过小选择会等待重新绘制。

**折线** 可用两个不同的点定义线段，也可连续选择多个点。坐标必须有限，相邻点不能重复。点 **用已选图形** 可直接读取已选线图元或折线。闭合区域仍要求至少三个点、面积非零且不自交。

右键单击已有直线或多边形，选择 **切面图**（资源键 `SectionalDrawing`）即可在同一工作台打开折线剖面。工作台复制点击时的点列和顺序。直线默认不闭合，多边形每次打开都按 `IsComple` 初始化 **闭合路径**。运行前可调整这项设置。之后移动原图元不会改写已选路径，需要测量新位置时请重新选择图元。

选择与执行通过图像 document/revision 绑定；切图、原图 revision 改变或新分析会按[平台 session 规则](./image-algorithm-platform-v1.md#m0-执行与所有权规则)失效旧请求，不能把旧路径直接用于新图。

## CVCIE 亮度与色度剖面

算法分析台和图元右键共用剖面采样能力。CVCIE 默认采样文件内全部 XYZ、x/y；存在尺寸匹配的关联 CVRAW 时，同时保留原始 B/G/R。带可重放色度校正参数的 CVRAW 提供 B/G/R、CIE X/Y/Z、CIE x/y，共八条曲线；单通道 RAW 只输出 Gray 和校正后的 CIE Y。普通图片及无可重放参数的 CVRAW 继续采样当前显示图像。测量通道不取显示转换或 MinMax 归一化后的数值。

具有 CIE Y 时默认只显示 B/G/R（有原图时）和 CIE Y，不额外输出 Rec.601 Luminance；CIE X、Z、x、y 默认不勾选。结果窗口使用勾选框叠加或隐藏曲线，提供“全部”“RGB”“XYZ”“x/y”快捷组合。切换显示组合不重算、不改变统计及导出内容；RGB、XYZ、x/y 按原始值使用独立纵轴，当前只有一组时使用左轴，叠加后增加右轴；不能把 RGB 的 DN 与 XYZ 当作相同物理单位。图表背景、坐标文字、网格、图例和通道颜色跟随明暗主题。

CVCIE 结果窗口的数据源提供：

| 数据源 | 曲线、统计与导出含义 |
| --- | --- |
| 全部通道（默认） | 全部可用测量通道，以及尺寸匹配的关联 CVRAW 原始通道；不凭 XYZ 生成伪 RGB |
| CIE Y | 原始 Y；XYZ 文件取索引 1，单通道文件取索引 0 |
| CIE x/y | 小写色度坐标 `x=X/(X+Y+Z)`、`y=Y/(X+Y+Z)`，无量纲 |
| CIE Yxy | 原始 Y 和色度 x/y；曲线左轴 Y、右轴 x/y，避免亮度量级压平色度 |
| CIE XYZ | 诊断用原始三刺激值 X/Y/Z，不与小写 x/y 混淆 |
| 当前显示图像 | 当前位图 Gray 或 B/G/R/Rec.601 Luminance，受当前显示转换影响 |

单通道 CIE 只具有 Y，不推算缺失的色度。关联 RAW 按文件头原图路径、同目录原图文件名及同名 `.cvraw` 查找，须通过文件布局、完整性和尺寸检查；没有匹配文件时保留 CIE 测量通道。切换数据源沿用本次路径与采样参数并重新计算结果；旧结果会关闭，失败或取消不展示伪造的新结果。修改源像素、替换为普通位图或清空文件上下文后，不继续沿用原文件的测量坐标；需重新打开文件恢复测量源。仅切换该文件的原生显示图层保留测量源，但会使正在执行的旧 revision 请求过期。

双线性采样先对原始 XYZ 分别插值，再计算 x/y；不是先生成色度图再插值。分母为零、XYZ 非有限或求和溢出时，色度值为 null、Status 为 NaN，有限 Y 仍可保留。每条曲线的均值/总体标准差对该曲线全部有限采样点计算；色度均值不是“先求 XYZ 均值再换算色度”。

文件头没有可靠的单位声明，因此 Y/XYZ 的单位留空，不写为 `cd/m²` 或 `DN`；不能单凭 CVCIE 扩展名声称其 Y 已经是经标定的物理亮度 Lv。x/y 单位为 `1`（无量纲）。窗口标题、图例、统计、采样表及完整 CSV/JSON 均用 `CIE Y`、`CIE x`、`CIE y` 等明确区分。32-bit float 提升到 double 参与计算，64-bit double 不降为 float；不归一化、不夹紧负数。

`CVRawOpen` 向 UI 注入 `ImageProfileSourceOption` 工厂。独立 CVRAW 的剖面与 POI 分块借用本次打开的原始像素和校正参数，包括仅缓存的图像。覆盖同一路径或清理文件缓存后，当前视图继续使用已加载的像素和参数，重开才采用可用的新快照。换图或清空会退役旧剖面。分块采样保留原生 float 色度值，再插值 XYZ 和计算 x/y，省去重读与复制整张 RAW。

CVCIE 和其关联原图的文件剖面按采样位置从只读映射读取。测量文件或关联原图的版本变化、尺寸不符或图像 revision 过期时拒绝结果。请求结束即释放映射和文件句柄。

测量入口使用同一 CPU scheduler、analysis session 和采样数量设置，调用 Provider 的 `ExecuteMeasurement` 核心；此扩展只用于交互剖面，不改变通用 `AlgorithmImageBuffer` 格式、Batch/Flow 的现有输入规则。大文件实际磁盘延迟、真实标定单位和客户仪器对标仍需现场验收。

## 读懂曲线与样本表

曲线 X 轴是 `Distance (px)`，表示沿原路径累计的像素距离；Y 轴为采样值。彩色图显示 B/G/R，可选 A 和 Luminance，灰度图显示 Gray。Luminance 使用 `0.114B + 0.587G + 0.299R`，不是经过色彩标定的物理亮度。

| 字段 | 含义 |
| --- | --- |
| `SampleIndex` | 实际返回行的连续序号，从 0 开始 |
| `RequestedIndex` | 原始请求采样序号；Skip 删除越界行后可以不连续 |
| `SegmentIndex` | 输入路径中的原始分段编号；忽略零长度段也不重新编号 |
| `DistancePixels` / `DistanceMillimetres` | 沿原路径的累计像素/mm 距离；毫米距离按各段 X/Y DPI 换算 |
| `XPixel` / `YPixel` | 实际取样坐标；Clamp 时是钳制后的坐标，距离字段仍沿原路径计算 |
| `Gray`、`B/G/R/A`、`Luminance` | 各曲线数值；浮点无效值写 null |
| 对应的 `*Status` | `Finite`、`NaN`、`+Infinity`、`-Infinity`，用于区分空数值的原因 |

窗口的表格和每条曲线最多预览 **2000 行/点**，超出时按行序均匀选取并保留首尾。摘要中的“采样点”是完整返回数，“界面预览”是显示数。预览不是峰值保留算法，可能漏掉窄尖峰或无效值所在行；被预览到的非有限值显示为曲线间断。检查完整数据时使用导出，不能把平滑预览当作所有采样点都正常的证据。

样本表和统计摘要的数字按 `G8` 紧凑显示，导出仍保留完整 double 精度；空数值单元格配合 Status 读取。表格采用紧凑行高，可拖动图表与表格之间的分隔条调整高度。“统计摘要”和 Measurement 中的各曲线有限/无效数量、最小值、最大值、均值及总体标准差来自完整返回结果，不从预览点重新计算。均值是有限采样点的算术平均；总体标准差按 `sqrt(sum((x-mean)^2)/N)` 计算。NaN 和正负 Infinity 只计入无效数量，不参与统计。

### 导出完整数据

点击“导出 JSON”或“导出 CSV”，选择新文件名。导出期间两个导出按钮禁用，并显示进度及“取消导出”；关闭结果窗口也会请求取消。

- **JSON** 保存算法 ID/版本、状态、诊断及全部五类结果 artifact，包括完整采样表、几何和参数来源。
- **CSV** 是四个文件。选择 `profile.csv` 时，主文件保存 Measurement，包括各通道均值和总体标准差；`profile_image-profile-samples.csv` 保存全部采样行，另有 `profile_image-profile-geometry.csv` 和 `profile_image-profile-provenance.csv`。最后一个文件的 `DataJson` 列保存来源信息。

统一导出使用 UTF-8 BOM，默认拒绝覆盖主文件或任何伴随目标。`AlgorithmResultExporter` 先写临时文件再提交；CSV 逐文件提交并在失败时尝试清理本次新建文件，不能保证异常清理始终成功。提交阶段不再检查取消，所以取消或关闭窗口不保证撤销已经提交的文件；以返回结果及实际文件内容核对是否完整。遇到“导出失败”时检查目标目录权限、已存在的同名/伴随文件，再选用新名称。

此结果窗口没有独立“保存曲线图片”按钮；旧 `ProfileChartWindow` 的图表保存不等于这里的完整数值导出。

## 参数与采样规则

`ImageProfileParameters` 使用以下默认值。间距必须有限，范围包含端点；路径点属于 `Invocation.Roi`，不存入参数对象。

| 参数 / 界面名称 | 默认值 | 范围与作用 |
| --- | --- | --- |
| `SampleSpacingPixels` / 采样间距 (px) | 1 | 0.01–1000000；沿路径累计像素距离采样 |
| `Interpolation` / 插值 | Bilinear | Nearest 或 Bilinear |
| `BoundaryMode` / 越界规则 | Reject | Reject、Clamp 或 Skip |
| `ClosePath` / 闭合路径 | false | 增加尾点到首点的线段，不在总长度处重复首点 |
| `IncludeLuminance` / 输出亮度曲线 | true | 彩色图增加 Rec.601 加权曲线；灰度图仍只有 Gray |
| `IncludeAlpha` / 输出 Alpha 曲线 | true | 四通道输入增加 A 曲线 |
| `MaximumSamples` / 最大采样点数 | 100000 | 2–1000000，按完整路径的请求数量检查 |

输入路径可用 Pixel 或 Physical（毫米）坐标，后者按输入图像 X/Y DPI 转换为像素。核心格式支持 Gray、BGR、BGRA 的 8/16-bit 和 Float32；WPF 格式、调色板和 Alpha 的规范化由[平台输入契约](./image-algorithm-platform-v1.md#执行平面与兼容层)维护。

- 零长度分段被忽略，全部为零时返回 `profile_path_degenerate`。路径长度是各段欧氏长度之和，不是首尾直线距离。
- 开放路径按固定间距取样，末行强制使用精确尾点；闭合路径在 `[0,totalLength)` 取样。开放路径尾点去重采用 `1e-10 × max(1,路径长度)` 容差，极短非零路径可能只保留尾点，不能在该尺度上保证首尾各一行。
- 跨分段继续使用累计距离；采样点恰在连接处时归到前一个有效分段。间距按像素定义，DPI 非等向时毫米间距可能随路径方向变化。
- Nearest 对边界处理后的坐标取 `floor(value+0.5)`。Bilinear 逐通道对四邻域线性插值；即使是 8/16-bit 输入，插值结果也可以有小数，且不量化回整数。
- Float32 不隐式归一化；非有限结果以 value=null 和 Status 分类保留。恰好落在像素中心/边界时，插值端点分支保留该端点分类；内部插值仍遵循浮点运算，可能产生 NaN。

例如两点路径 `(0,0)→(2,0)`、间距 0.5、Bilinear，在 Gray 像素 `[10,20,30]` 上得到距离 `[0,0.5,1,1.5,2]` 和数值 `[10,15,20,25,30]`。使用同一条路径而改变间距，会改变请求数；不会只改变曲线画法。

### 越界规则

越界按连续坐标是否位于 `0..宽-1`、`0..高-1` 判断，在插值之前执行：

| 模式 | 行和坐标的处理 |
| --- | --- |
| Reject | 首个越界点返回 `profile_sample_out_of_bounds`，不返回之前已采到的部分表 |
| Clamp | 坐标限制到边界，保留请求行；记录 `profile_samples_clamped`，可能重复读取同一边界像素 |
| Skip | 删除越界行，保留剩余行的 RequestedIndex 和原路径距离；记录 `profile_samples_skipped`。全部被跳过则 `profile_no_samples` |

Geometry 保留原始路径转换后的 Pixel 点，不随 Clamp/Skip 裁剪。成功返回行也可能全部为非有限值；此时仍有完整 Status 和 invalid count，没有各曲线的有限 min/max/mean。

## 采样数量与失败检查

按路径长度和间距计算请求点数，在 Skip 丢弃越界行前检查 `MaximumSamples`。请求点数超过该设置或整数计数溢出时，返回 `profile_sample_limit_exceeded`。可核对路径长度、采样间距和配置的上限。执行时每 1024 个请求点检查取消并报告进度。

`estimatedResultBytes` 和 `profile.estimated_result_bytes` 记录估算内存，按 `请求行数 × (256 + 列数 × 256)` 字节计算，列数为 `7 + 2×输出曲线数`。估算仅供参考，执行时保留全部符合采样规则的结果。读取旧版 JSON 时可忽略 `resultBudgetBytes`，新版省略此字段。

| 现象 | 检查顺序 |
| --- | --- |
| 框选松手或按完成键没有结果 | 检查矩形大小。开放折线至少需要两个点且相邻点不能重复，闭合区域至少需要三个点、面积非零且不自交。仅点“选区”完成后还需运行 |
| `profile_path_required` | 是否提供 PolylineAlgorithmRoi；Rectangle ROI 不能直接作为剖面路径 |
| 路径越界或没有样本 | 原路径坐标、输入尺寸/DPI及 BoundaryMode；不要把空数据当作全零图像 |
| 曲线只有 2000 点 | 查看摘要完整数量并导出采样 CSV；这是预览限制 |
| 图表距离和导出坐标看似不一致 | X 轴沿原路径累计距离，Clamp 坐标已改变；毫米距离还依赖输入 DPI |

## 调用、结构化结果与兼容接口

一次成功调用包含以下 artifact：

| artifact | 内容 |
| --- | --- |
| Measurement `image-profile` | 返回/请求/跳过/钳制数、像素/mm 路径长度、预计结果字节数，以及各曲线的有效/无效数量、最小值、最大值、均值和总体标准差 |
| Table `image-profile-samples` | 全部返回行，字段见样本表说明 |
| Geometry `image-profile-geometry` | Pixel Polyline；ClosePath=true 时为 Polygon |
| Overlay `image-profile-overlay` | transient 路径显示 |
| StructuredData `image-profile-provenance` | schema `colorvision.analysis.image-profile/v1`，输入格式/DPI、原 Invocation ROI、参数、请求/返回数和采样规则 |

ImageView、Batch 与本地 Flow adapter 复用同一 Provider，但参数、格式和 DPI 必须一致才能比较结果：

- `BatchAlgorithmAnalysisProcessor` 复用保存的 Polyline Invocation，逐文件导出结构化结果；ROI 不随图片尺寸缩放。其 Mat 输入转换使用默认 96 DPI，不能假定保留文件物理标定；默认 `_analysis` 后缀、JSON 输出、拒绝覆盖，失败项可继续下一项，取消也不撤销已导出项。
- `LocalFlowImageAlgorithmAdapter.ExecuteRawAsync` 复制进程内 RAW 帧，不取得外层 frame lease 所有权；当前该输入桥接支持 8/16-bit、1/3/4 通道，默认 96 DPI。它是直接 API，尚未注册为生产 Flow 画布节点；生产接入边界见[平台 Flow 说明](./image-algorithm-platform-v1.md#flow-与发布适配)。
- ImageProfile 未进入 Copilot 白名单。Batch/Flow 能力不能推导出 Copilot 已有经审批的折线路径输入。

### 旧 ProfileDataExtractor 与图表窗口

`ProfileDataExtractor.ExtractAlongPath` 保留默认 `totalSteps=500` 和同步返回 `ProfileData` 的接口。默认运行时只复制路径所需的区域，复用标准采样核心；传入自定义运行时则由其 Runner 接收完整图像。兼容参数使用 `路径长度/(totalSteps-1)` 作为间距，采用 Nearest、Skip，并输出亮度曲线。闭合或越界路径的实际样本数可能少于 totalSteps。

点数不足、退化路径、无法映射的位图格式或 Runner 失败会返回空的单通道数据，调用方无法从该返回值取得原始诊断。默认 500 步下，1 px 路径的间距约 0.002，小于合法下限 0.01，因此可能得到空结果。需要明确控制参数和错误时使用 Invocation/Runner。

Indexed8 按调色板返回 RGB 和 Rec.601 亮度曲线。

工厂为线和多边形菜单注入图像及绘图上下文。用户在工作台运行后，点 **查看详情** 打开 `ImageProfileResultWindow`。仅传入 `DrawCanvas` 的旧菜单仍调用 Extractor 和 `ProfileChartWindow`。旧窗口 X 轴为样本序号，提供 `Save Chart as Image...`、`Save Data as CSV...` 和通道显示开关。旧 CSV 只含序号与曲线值，按当前区域设置格式化，直接写目标并可覆盖文件，不包含统一结果的坐标、距离、Status 和诊断。

## 验证范围

剖面验证须包含实际位深与短路径。默认 500 步在极短路径上的表现需单独观察。

在非等向 DPI 下，用同一多边形分别检查开放与闭合路径。若每边为 30 px 的四边形按 1 px 间距采样，开放时三边共 90 px、91 个样本，闭合时四边共 120 px、120 个样本。另需核对完整鼠标流程、预览遗漏尖峰、导出关闭与提交竞态及极短路径容差。交付门禁见[统一平台](./image-algorithm-platform-v1.md#m0-验收门禁)。
