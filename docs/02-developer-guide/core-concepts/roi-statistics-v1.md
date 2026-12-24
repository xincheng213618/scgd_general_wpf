---
knowledge_id: "algorithms.roi-statistics"
knowledge_type: "reference"
status: "current"
summary: "ROI统计的区域选择、Float32大图精确百分位和直方图、坏点候选以及CSV导出。"
aliases: ["ROI 统计", "区域统计", "ROI直方图", "ROI百分位", "ROI坏点候选", "ROI 统计导出", "直方图分箱数", "最多返回坏点候选", "RoiStatistics", "ROIStatistics", "RoiStatisticsRectangle", "RoiStatisticsCircle", "RoiStatisticsPolygon", "RoiStatisticsParameters", "RoiStatisticsAlgorithmProvider", "RoiStatisticsEditorTool", "RoiStatisticsResultWindow", "HistogramBins", "Percentiles", "DetectBadPixelCandidates", "BadPixelNeighborhoodRadius", "BadPixelSigmaThreshold", "BadPixelMinimumDeviationFraction", "MaximumBadPixelCandidates", "StdDevPopulation", "roi.bad_pixel_candidate_count", "roi.bad_pixel_channel_candidate_count", "roi_required", "roi_empty_after_clip", "roi_exact_float_statistics_budget_exceeded", "bad_pixel_candidates_truncated"]
code_paths: ["UI/ColorVision.ImageEditor/Algorithms/RoiStatisticsAlgorithmProvider.cs", "UI/ColorVision.ImageEditor/Algorithms/RoiStatisticsAlgorithmProvider.FloatRanks.cs", "UI/ColorVision.ImageEditor/Algorithms/RoiStatisticsParameters.cs", "UI/ColorVision.ImageEditor/Algorithms/StandardAlgorithmCatalog.cs", "UI/ColorVision.ImageEditor/Algorithms/ImageAlgorithmPlatform.cs", "UI/ColorVision.ImageEditor/Algorithms/AlgorithmPixelRoi.cs", "UI/ColorVision.ImageEditor/Algorithms/ImageAlgorithmInputFactory.cs", "UI/ColorVision.ImageEditor/Algorithms/AlgorithmResultExporter.cs", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/Calculate/RoiStatistics", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/Workbench/AnalysisWorkbenchTool.cs", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/Workbench/AnalysisWorkbenchSession.cs", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/Workbench/WorkbenchRegion.cs", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/Workbench/AnalysisWorkbenchPanel.Regions.cs", "UI/ColorVision.ImageEditor/TransientRoiSelectionSession.cs", "UI/ColorVision.Algorithms/AlgorithmInvocation.cs", "UI/ColorVision.Algorithms/AlgorithmResults.cs", "UI/ColorVision.Algorithms/AlgorithmExecution.cs", "UI/ColorVision.ImageEditor/BatchProcessing/BatchAlgorithmAnalysisProcessor.cs", "Engine/ColorVision.Engine/FlowProcessing/Algorithms/LocalFlowImageAlgorithmAdapter.cs", "UI/ColorVision.ImageEditor/EditorTools/Histogram/HistogramEditorTool.cs", "UI/ColorVision.Common/Utilities/ImageUtils.cs"]
related: ["algorithms.platform", "algorithms.index", "algorithms.image-profile", "algorithms.image-comparison"]
---

# ROI 统计：区域、直方图与坏点候选

ROI 统计计算所选矩形、圆形或多边形内的通道统计、百分位、直方图、饱和/无效值及局部异常点候选，适合检查区域亮度分布和定位异常读数。坏点候选是局部数值规则的结果，不直接给出设备缺陷或产品合格判定。沿线读取变化使用[灰度与颜色剖面](./image-profile-v1.md)，两幅图的差异使用[图像比较](./image-comparison-v1.md)。

当前稳定算法 ID 为 `colorvision.analysis.roi-statistics`，算法版本 `1.0.0`、参数 schema 为 1。它接收一张图和 Rectangle/Circle/Polygon ROI，输出七个结构化 artifact，不生成新图像。核心格式支持 Gray、BGR、BGRA 的 8/16-bit 和 Float32；灰度输出 Gray，彩色按 B/G/R/A 分通道统计，包括 Alpha，不自动增加亮度通道。

## 在 ImageView 中选择区域

1. 打开图像，从右侧工具栏进入 **算法分析台 → 高级 → ROI 统计**，选择矩形、圆形或多边形。
2. 调整直方图、百分位和坏点参数。点 **选区** 可先选择范围，也可按 `Ctrl+Enter` 选区并运行。
3. 按入口完成选择：

   | 入口 | 操作 |
   | --- | --- |
   | 矩形 | 从一个角拖到对角，松开完成；显示坐标的宽和高都须大于 1 DIP |
   | 圆形 | 按下位置是圆心，拖到半径端点后松开；直径须大于 1 DIP |
   | 多边形 | 逐点单击，按 Enter/Space 或右键结束；至少三点、非零面积、相邻点不重复且不自交 |

4. 工作台显示统计摘要，图像上标出 ROI 和候选点。点 **查看详情** 查看完整统计。

无效选择会继续等待，`Esc` 可取消。选中轴对齐矩形、圆或未旋转的闭合多边形后，可点 **用已选图形**。也可以右键单击这些图元，选择 **ROI 统计…**，直接在工作台核对范围和参数后运行。选区保留打开菜单时的几何快照，移动图元后请重新选择。

分析保留原图。关闭详情后工作台保留读数和标记。选区和执行绑定当前文档及源图版本，切图或修改源像素后不能再用旧菜单带入选区。请求替换规则见[统一 session 规则](./image-algorithm-platform-v1.md#m0-执行与所有权规则)。

### 精确 ROI 和兼容入口

直接调用 `RoiStatisticsEditorTool.Execute(AlgorithmRoi)` 仍使用独立参数与结果窗口，保留传入的像素或物理坐标，避免经画布反算产生误差。关闭该结果窗口会释放本次结果和临时标记。

工作台不能等价呈现的图元仍沿用原菜单取值。旋转矩形使用原 `Rect`，椭圆取圆心和单一 `Radius`，旋转或未闭合多边形直接使用原 `Points` 作为区域。它们的统计范围可能与屏幕轮廓不同。需要按实际轮廓统计时，请在图像上重新绘制多边形。

交互式统计复制选区裁剪后的像素包围框，按实际选区筛选样本。打开 Gray32Float TIFF 时，即使界面用归一化 Gray16 显示，ROI 也会读取当前图像保留的原始 Float32 像素。编辑或替换源像素后，统计读取当前编辑源。坏点、叠加层和导出沿用图像坐标和尺寸。

工具栏 `Histogram` 是另一入口：它读取显示位图的整幅图，固定 256 桶，Gray16/Rgb48 按高 8 位分桶。需要区域、原位深数值和以下统计字段时，使用本页 ROI 统计入口。

## 读懂结果

### 统计摘要

每行对应一个通道；窗口顶部“ROI 像素”是选区内像素数，“坏点候选”是去重后的候选像素位置数。整数值单位为 DN，Float32 单位为原始值域的 value；Float32 不隐式归一化。

| 字段 | 口径 |
| --- | --- |
| `IncludedCount` | ROI 内像素数，包含该通道的非有限值 |
| `ValidCount` / `InvalidCount` | 有限 / 非有限值数量；两者之和等于 IncludedCount |
| `NaNCount`、`PositiveInfinityCount`、`NegativeInfinityCount` | InvalidCount 的分类 |
| `Minimum`、`Maximum`、`Mean` | 只计算有限值 |
| `StdDevPopulation` | 总体标准差，分母为有限样本数 N，不是 N−1 |
| `P1`、`P5`、`P50` 等 | 按参数顺序输出的百分位，使用排序后 `(N−1)×p/100` 位置的线性插值 |
| `LowSaturatedCount` / `HighSaturatedCount` | 有限值中 `<=0` / `>=标称最大值` 的数量；8-bit、16-bit、Float32 的最大值分别为 255、65535、1 |
| `SaturatedCount` | 低端与高端饱和数量之和，不等于坏点数 |
| `BadPixelCandidateCount` | 当前通道的全部候选数，不受返回表上限截断 |

例如有限值 `[1,3,5,9]` 的 P25、P50、P75 分别为 2.5、4、6；分箱数不改变这些百分位。全为非有限值的通道仍有计数行，但 min/max/mean/stddev/百分位为空；只要 ROI 包含像素，整个调用仍可成功，不能把空统计读成零。

窗口数值按 `G10` 显示。BGRA 的 A 通道也执行饱和和坏点规则；全部不透明的 Alpha 通道可能全部被计为高端饱和，这是通道数值口径，不表示颜色数据损坏。

### 直方图

横轴 `Pixel value` 使用桶中心，纵轴 `Count` 是桶内有限值数量。图中折线连接桶计数，不表示逐像素顺序，也不是归一化概率密度。下方表格给出 `LowerInclusive`、`Upper`、`UpperInclusive` 和 `Count`，以表格边界解释读数。

| 输入 | 分桶规则 |
| --- | --- |
| 8/16-bit | 覆盖完整位深范围；桶边界由 `2^位深 / HistogramBins` 计算，最末 Upper 为 256/65536，并标记闭区间。实际整数样本最大仍为 255/65535 |
| 非常量 Float32 | 覆盖当前 ROI 有限值的 min..max，最后一桶包含 max；不量化回 8 位 |
| 常量 Float32 | 只返回一个闭合桶 `[value,value]`，Count 为有限值总数，不强行返回 HistogramBins 个重复桶 |
| 没有有限值的 Float32 | 直方图无行，查统计摘要中的无效值分类 |

同一通道所有桶 Count 之和等于 ValidCount。常量 Float32 的单桶应结合表格读取；不同 ROI 的浮点桶范围可能不同，比较分布时不能只比较 BinIndex。

### 坏点候选与返回上限

检测对每个 ROI 像素、每个通道分别执行。邻域是半径 r 的 `(2r+1)×(2r+1)` 方形，排除中心像素、ROI 外和图像外位置，以及非有限邻居；有限邻居不足三个则跳过该通道。

设局部中位数为 m，`MAD = median(|邻居值−m|)`：

- `Threshold = max(最小坏点偏差比例×标称最大值, Sigma阈值×1.4826×MAD)`。
- `Deviation = |中心值−m|` 必须严格大于 Threshold 且大于 0；非有限中心值不成为候选。
- `Confidence = clamp(1−Threshold/Deviation,0,1)`，Threshold<=0 时为 1。这是强度评分，不是缺陷概率。

候选表每行是一组“X/Y 坐标 × 通道”，`Reason` 为 `local_median_outlier`。同一像素多个通道异常可占多行；顶部数量按坐标去重，Measurement `roi.bad_pixel_channel_candidate_count` 则累计全部通道候选。

`MaximumBadPixelCandidates` 是所有通道合计的返回上限。正数时仍扫描全部区域并统计总数，但 Table/Geometry/Overlay 只保留最强 K 项，依次比较 Confidence、Deviation/Threshold、Deviation，并按 Y、X、通道稳定打破并列。截断时诊断含 `bad_pixel_candidates_truncated`。

设置 `DetectBadPixelCandidates=false` 或上限为 0 会跳过检测，计数为零、候选表为空；这不证明图像没有异常。导出只能保存本次保留的候选坐标，不能恢复被上限截去的项；需要更多坐标时调大上限并重新运行。

## 参数参考

`RoiStatisticsParameters` 不保存 ROI 点；区域属于 `Invocation.Roi`。范围包含端点，浮点参数必须有限，关闭坏点检测后仍校验相关参数。

| 参数 / 界面名称 | 默认值 | 范围与作用 |
| --- | --- | --- |
| `HistogramBins` / 直方图分箱数 | 256 | 2–4096；改变直方图分桶，不改变均值和百分位 |
| `Percentiles` / 百分位 (%) | 1、5、50、95、99 | 1–32 个互异有限值，各在 0–100；见下方列名限制 |
| `DetectBadPixelCandidates` / 检测坏点候选 | true | 是否执行局部异常点检测 |
| `BadPixelNeighborhoodRadius` / 坏点邻域半径 | 1 | 1–5；扩大邻域会增加扫描工作量 |
| `BadPixelSigmaThreshold` / 坏点 Sigma 阈值 | 6 | 0.1–100 |
| `BadPixelMinimumDeviationFraction` / 最小坏点偏差比例 | 0.02 | 0–1；乘以该通道标称最大值，不是 ROI 自身的动态范围 |
| `MaximumBadPixelCandidates` / 最多返回坏点候选 | 1000 | 0–100000；0 跳过检测，正数限制保留行数 |

**百分位列名存在精度限制。** 参数校验允许高精度小数，但摘要列名及 Measurement 的 percentile qualifier 使用 `0.###` 格式。`50.0001` 和 `50.0002` 都变为 `P50`：摘要行的后值覆盖前值，Columns 仍重名，WPF DataTable 创建可能抛出重复列名异常。调用方应让格式化后的列名也唯一，通常使用不超过三位小数且互异的百分位；这项约束尚未由参数校验强制执行。JSON provenance 保留原始参数，不能据四舍五入后的 qualifier 还原完整请求精度。

## ROI 坐标与资源限制

整数 Pixel 坐标表示像素中心，原点在左上角。统计直接读取被包含的像素，不对边缘做插值或按覆盖面积加权：

- Rectangle 使用 `[x,x+width) × [y,y+height)` 半开区间；Circle/Polygon 包含边界像素中心。Polygon 的包含判断使用边界检测和奇偶规则。
- ROI 可以越界，扫描范围裁剪到图像；有裁剪时记录 `roi_clipped`，没有像素中心落入区域时返回 `roi_empty_after_clip`。结果 Geometry 保留转换后的原始 ROI，并不是裁剪后的轮廓。
- Physical 坐标单位为毫米，分别按 X/Y DPI 转为 Pixel。ImageView 的 WPF DIP 同样按 X/Y DPI 换算；核心格式和 Alpha 规范化见[平台输入边界](./image-algorithm-platform-v1.md#flow-与发布适配)。
- 非等向 DPI 下，ImageView 的圆转换为 64 点像素多边形，实际包含判断也使用该多边形。直接传入 Physical Circle 时，核心按椭圆方程判断，只将显示 Geometry 近似为 64 点；两条输入路径的边缘计数不承诺完全相同。
- 临时多边形选择器会拒绝共线或自交点集；公共 Polygon ROI 校验只检查至少三点且坐标有限，已有图元/API 调用不应把校验通过等同于简单多边形有效性。

### Float32 精确统计预算

超过 20,000 像素的 Float32 ROI 通常分两遍读取。首遍计算统计量和浮点高位频数，第二遍细分所需的精确秩，并计算跨直方图分箱边界的样本数。更小的 ROI 用小数组保存样本。显式请求 `-0%` 时，在原 16 MiB 样本预算内沿用原排序的带符号零规则，超出小数组容量的暂存使用原生内存并随调用释放。百分位沿用秩插值，直方图沿用原始有限值的最小值和最大值分箱。

整数图用原值频数计算均值和总体标准差，方差在转换为浮点前以整数完成减法，避免近常量图的消减误差。整数频数表和 Float32 大图的计数缓冲都拆成小数组。Float32 计数缓冲随通道数和所求百分位数增长。14000×10000 的单通道 Float32 像素缓冲本身约 534 MiB，界面还持有已打开的图像和显示位图。

坏点候选存储受 K 限制，正数 K 仍扫描邻域。大区域可关闭检测以省去该阶段。像素扫描和百分位选择支持取消。小图走框架排序时，单次排序结束后响应取消。大量候选或高分箱数也会增加结果显示开销。

## 导出与调用

### 从结果窗口导出

点击“导出 JSON”或“导出 CSV”，选择新文件名。当前 ROI 结果窗口同步等待导出完成，没有导出进度或取消控件；分析进度窗口的取消不适用于此步骤。

JSON 保存算法 ID/版本、状态、诊断及全部七个 artifact，包括参数来源。CSV 是六个文件；以选择 `stats.csv` 为例：

| 文件 | 内容 |
| --- | --- |
| `stats.csv` | Measurement 数值和 qualifier |
| `stats_roi-statistics-summary.csv` | 每通道统计摘要 |
| `stats_roi-histogram.csv` | 每通道每桶的边界与计数 |
| `stats_bad-pixel-candidates.csv` | 本次实际保留的候选行 |
| `stats_roi-statistics-geometry.csv` | 原始 ROI 和保留候选点的 Pixel 几何 |
| `stats_roi-statistics-provenance.csv` | schema `colorvision.analysis.roi-statistics/v1`、输入格式/DPI、原始 ROI、参数与规则；来源内容位于 DataJson 列 |

导出使用 UTF-8 BOM，默认拒绝覆盖主文件或任一伴随文件。`AlgorithmResultExporter` 先写临时文件，再逐个提交；失败时尝试删除本次新建目标，清理失败仍可能留下部分文件，不能把整组 CSV 视作文件系统事务。收到“导出失败”时检查同名伴随文件和目录权限，改用新文件名并核对完整文件组。

### API、Batch 与本地 Flow

Catalog 别名 `RoiStatistics`、`ROIStatistics`、`RoiStatisticsRectangle`、`RoiStatisticsCircle`、`RoiStatisticsPolygon` 解析到同一算法。调用方通过 `AlgorithmInvocation.Create` 传入参数和 ROI，用 Runner 执行并释放整个 `AlgorithmResult`；结构化结果中的三个表、Measurement、Geometry、Overlay 和来源数据与上述界面/导出对应。

`BatchAlgorithmAnalysisProcessor` 使用保存的 Invocation 逐文件导出分析结果，ROI 保持原像素坐标，Mat 转换默认 96 DPI。默认输出 `_analysis` 后缀的 JSON，并拒绝覆盖已有文件。同批报告及其 CSV 伴随文件与已选输入或已完成的报告重名时，整组报告追加编号。单项失败后可继续处理，取消时保留已完成的报告。批量图像处理列表只接收主图像 artifact。

`LocalFlowImageAlgorithmAdapter.ExecuteRawAsync` 复制 RAW 帧且不取得外层 lease 所有权，当前桥接为 8/16-bit、1/3/4 通道、默认 96 DPI。它是可调用 API，尚无对应生产画布节点；注册边界见[平台 Flow 说明](./image-algorithm-platform-v1.md#执行平面与兼容层)。ROI 统计未进入 Copilot 白名单；Catalog 可发现不代表现有 Copilot 工具可以提交 ROI。

## 排障与验证范围

| 现象 / 代码 | 检查 |
| --- | --- |
| 选择无法结束 | 矩形/圆是否过小；多边形是否至少三点、非零面积且不自交；Esc 可取消后重选 |
| `roi_required` / `roi_kind_unsupported` | 是否缺少 ROI 或传入 Polyline；本算法只接受区域形状 |
| `roi_empty_after_clip` | 坐标单位、DPI、图像尺寸，以及区域是否实际包含像素中心 |
| 旧版 `roi_exact_float_statistics_budget_exceeded` | 核对运行版本。当前算法在超过小图样本预算时自动切换到分段计数 |
| 顶部候选数与表格行数不同 | 顶部按位置去重、表格按通道展开且受 K 截断；查看 truncation 诊断 |
| 坏点数为零 | 先确认检测开关及 K，再检查有限邻居数和阈值；不能仅凭零计数判断图像正常 |
| 平均值空白或直方图只有一行 | 检查 ValidCount；没有有限值与常量浮点分布是不同情况 |
| 百分位设置后结果窗口失败 | 检查格式化至三位小数后的 P 列名是否重复 |

用目标图像尺寸、位深、ROI 和 K 值评估耗时和候选存储。

现有用例未覆盖百分位列名精度冲突，也不能证明完整鼠标操作、所有通道/ROI 组合和导出失败清理都经过运行验证。公共执行门禁见[统一平台](./image-algorithm-platform-v1.md#m0-验收门禁)。
