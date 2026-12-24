---
knowledge_id: "algorithms.ring-ghost"
knowledge_type: "topic"
status: "current"
summary: "完整圆环与偏心弱环的区域平均信号比、GMR 阶次及 Flow 正常未检出零值约定；不自动证明光路阶次或现场精度。"
aliases: ["圆环鬼影", "LocalRingGhostNode", "GMR1", "GMR2", "RingGhostMeasurementParameters", "ring-ghost/1.0", "平均信号比"]
code_paths: ["UI/ColorVision.ImageEditor/Algorithms/DisplayMetrology/DisplayRingGhost.cs", "UI/ColorVision.ImageEditor/Algorithms/DisplayMetrology/DisplayRingGhostRefinement.cs", "UI/ColorVision.ImageEditor/Algorithms/DisplayMetrology/DisplayRingGhostOcclusion.cs", "UI/ColorVision.ImageEditor/Algorithms/DisplayMetrology/DisplayRingGhostSaturation.cs", "UI/ColorVision.ImageEditor/Algorithms/DisplayMetrology/RingGhostMeasurementParameters.cs", "UI/ColorVision.ImageEditor/Algorithms/RingGhostOverlayRenderer.cs", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/RingGhostResultView.cs", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/RingGhostProfileChart.cs", "Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalRingGhostNode.cs", "Engine/ColorVision.Engine/Templates/Jsons/RingGhost"]
related: ["algorithms.display-metrology", "projects.arvr-pro-processes", "engine.results", "flow.node-extension"]
---

# 圆环鬼影

<!-- algorithm-help:start -->
## 圆环鬼影测量原理 {#algorithm-principles}

**圆环鬼影**按测量环带的平均亮度计算 GMR。主环和各级鬼影的亮度取自同一张校准 CIE Y 图，单位为 cd/m²。只有设备灰度的图像仍可用于定位和计算相对信号比。

### 输入与节点参数 {#inputs}

在**算法分析台 → 高级 → 缺陷与鬼影**中，可选全图或矩形 ROI。多图案画面建议只框住一个完整主亮环，四周保留可辨认的暗背景。选区须完全位于原图内，至少 32×32 像素。定位、径向采样与饱和检查只读框内像素。主环被截断或缺少外侧背景时，请扩大选区，算法不会改用全图补测。主环中心、候选中心和叠加轮廓均按原图像素坐标输出，半径及环带宽度保持原尺度。

节点优先借用已完成方向变换的上游帧。CVCIE 直接取单平面 Y 或 XYZ 的第二平面。加速取图、延迟色度校正或独立打开 CVRAW 时，若帧携带可回放校正参数，使用该帧的矩阵、曝光及通道布局恢复 Y。输入已做的 DSNU、均匀场与几何校正不会再次执行。没有校准亮度来源时，线性 RAW 或灰度图保留相对信号比；彩色 RAW 默认取 G。图像至少 32×32，像素布局必须完整。内存分配失败属于执行错误。

| 节点参数 | 默认值 | 含义 |
| --- | --- | --- |
| 一阶二阶对应 `OrderMapping` | 外圈一阶、内圈二阶（`OuterIsFirst`） | 按光波导直透光路固定外圈为一阶、内圈为二阶；配方也可改为内圈一阶（`InnerIsFirst`）或按环带均值明暗排序（`BrighterIsFirst`）。 |
| 结果目录 `ResultDirectory` | 留空 | 自动保存到当前用户 LocalAppData 下 `ColorVision/Results/RingGhost` |

校准 Y 直接以 cd/m² 取环带区域均值，保留暗场校正后的有符号像素，不再应用解码指数。结果页显示主像和各鬼环平均亮度，GMR 为鬼环平均亮度除以主像平均亮度再乘 100%。未标定的设备信号在结果中单独标识。

### 主环与鬼环如何定位 {#detection}

实现先在最长边不超过 1600 像素的定位图上做自动阈值分割，以存在内孔、形状和中心一致的嵌套轮廓拟合主像椭圆，再在原始解码信号上按 720 个角度采样径向曲线。紧凑视场中，主环测量带和带外采样点须在每个方向完整入图。画面边距较窄时，从图内可见的大段圆周或分布在四个象限的背景样本确定半高边界。主环被裁断或外侧无法辨认回落时提示复拍。内侧搜索范围约为主像半径的 0.15～0.90 倍，并排除主像边缘邻域。弱环须在两种平滑尺度上保留径向峰，突出度超过径向噪声估计的六倍且至少为主像均值的 0.01%，并有至少三分之二圆周扇区支持。

偏心弱环按 72 个圆周扇区跟踪局部峰，使用有界一致性拟合及异常点剔除建立独立椭圆，确认位移超过轨迹误差后重新采样和计算测量环。圆周均值只提供可能被中位数展宽抹掉的候选，必须通过独立拟合才可加入结果；至少三分之二扇区须支持同一椭圆及局部对比，残弧不能仅凭均值曲线补成完整环。偏心环按各方向的局部谷值估计背景，避免主像光晕抬高某一侧背景而误拒绝；GMR 仍使用未扣背景的区域均值。

常规检测得到 0 或 1 个候选时，算法在主环内侧尚未覆盖的区间迭代补找偏心弱环：首轮检出较强环后会自动按其边界剖分内外剩余区间再检第二环。补检综合窄、中、宽三种尺度的局部凹弦对比及宽平台内沿梯度提出偏心轨迹，按强环分位幅度自适应截断上限避免宽平顶响应退化回同心，并由奇偶扇区分别拟合并交叉验证。常规轨迹未找到候选时，按实际可用空间补查大偏心环，直接计算各方向射线与偏心圆的交点。72 个扇区中至少要有 48 个支持同一轨迹，四个象限各至少 7 个。相对两侧射线同时可见时，再用对径平均曲线核对环峰，避免将倾斜背景上的暗瞳台阶判成鬼影。沿轨迹对齐采样时剔除越入已检相邻环或主环的射线样本，在无遮挡圆周上由真实双侧径向峰确定半高宽环带，并在积分与绘制外边界时按射线裁剪越界区段以避免串入邻环能量。多个候选通过时，按峰高与圆周支持率的乘积择优，保留互不重叠的环带。结果标注补检环为估计，GMR 用原始校准 Y 的环带均值计算。

只有一个完整测量环带时，偏心内沿须跨象限连续。绕拟合内环中心重新采样，至少三分之一圆周跨越两个象限出现强于当地背景斜坡的外侧回落，才记为二阶已检出。校准亮度图中，至少 24 个扇区、横跨两个象限有可分辨的双侧峰时，「二阶初测」取这些扇区半突出度环带的原始 Y 面积加权均值，除以主环平均亮度。可测扇区不足时保留已检出的内沿，初测和正式二阶 GMR 留空供复核。

### 区域均值和 GMR {#metrics}

<figure class="algorithm-figure">
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 760 300" role="img" aria-labelledby="ring-ghost-title ring-ghost-desc">
  <title id="ring-ghost-title">主亮环与两个内侧弱环的区域平均信号比</title>
  <desc id="ring-ghost-desc">左侧三个带状环区域由外向内为主像、候选 A、候选 B。右侧示例主环均值零点八，A环零点零二四，B环零点零零八，对应平均信号比百分之三和百分之一。候选编号不自行确定物理阶次。</desc>
  <ellipse cx="220" cy="150" rx="180" ry="108" fill="none" stroke="#327bd0" stroke-width="13" />
  <ellipse cx="220" cy="150" rx="127" ry="76" fill="none" stroke="#b97a20" stroke-width="11" />
  <ellipse cx="220" cy="150" rx="79" ry="47" fill="none" stroke="#9762c0" stroke-width="10" />
  <text x="220" y="25" text-anchor="middle" fill="currentColor" font-size="15">测量完整环带  不是只取峰顶</text>
  <text x="220" y="285" text-anchor="middle" fill="currentColor" font-size="14">同心示意  实际可分别精修偏心椭圆</text>
  <text x="470" y="75" fill="currentColor" font-size="17">主环区域均值  0.8</text>
  <text x="470" y="125" fill="currentColor" font-size="17">候选 A 均值  0.024</text>
  <text x="470" y="158" fill="currentColor" font-size="16">A / 主环 × 100 = 3%</text>
  <text x="470" y="205" fill="currentColor" font-size="17">候选 B 均值  0.008</text>
  <text x="470" y="238" fill="currentColor" font-size="16">B / 主环 × 100 = 1%</text>
  <line x1="365" y1="86" x2="450" y2="70" stroke="#327bd0" />
  <line x1="341" y1="126" x2="450" y2="120" stroke="#b97a20" />
  <line x1="296" y1="171" x2="450" y2="200" stroke="#9762c0" />
</svg>
<figcaption>图 1 使用完整测量环带的均值。外内位置与一阶二阶的对应关系需要另外确认。</figcaption>
</figure>

测量环宽由径向峰的局部半突出度确定；鬼环平台取平台中心，并沿完整峰形搜索两侧最低点，遇到更高峰时停止，避免固定窗口落在宽环内部。仅合并半突出度环带相交的候选，不按固定半径距离吞并两个已分离的环。报告的是该环带内原始解码信号的面积加权极坐标均值，`平均信号比_% = 100 × 鬼环均值 / 主环均值`。另列以环带两侧作线性局部背景估计的扣背景对比，供观察弱环和光晕混合；这项值不替代 GMR。定位图的 8-bit 量化、平滑和圆周中位数仅用于找区域，不用于最终亮度均值。结果包含候选表、径向曲线、环带边界 overlay 与 `ring-ghost-measurement` 结构化数据，便于对照区域与重复计算。

设 $L$ 为校准 Y 平面的像素亮度。均匀角度和径向采样的面积权重包含半径 $r$。

$$
\bar L=\frac{\sum_{\theta,r} L(r,\theta)\,r}{\sum_{\theta,r}r},\qquad
\mathrm{GMR}_i=\frac{\bar L_{\mathrm{ghost},i}}{\bar L_{\mathrm{main}}}\times100\%
$$

| 指标 | 含义 |
| --- | --- |
| GMR（%） | 第 i 级鬼影环带平均亮度 ÷ 主环环带平均亮度 × 100%。无校准亮度时，同一位置的灰度比单列为相对信号。 |
| 扣局部背景对比 `%` | $(\bar S_g-B_g)/\max(10^{-12},\bar S_p-B_p)\times100$，用于观察弱环与光晕混合，不替代 GMR |
| 内外边界、半径、中心、椭圆轴、旋转 | 原图像素域的测量几何；精修的鬼环有自己的中心与边界 |
| 圆周支持率 | 满足同一环形结构及局部对比条件的扇区比例，是检测质量证据 |
| 径向曲线 | 采样半径对应的圆周中位与平均信号，用于查看峰、谷和候选来源 |

图中主环均值 0.8、鬼环均值 0.024，GMR 为 3%。即使鬼环面积比主环小，也不能把积分能量比直接当作这里的平均信号比。

### 一阶二阶与正常未检出 {#order-and-zero}

图像编辑器中的候选按半径从外到内排列。校准亮度图恰好分离出两环时，按配置的明暗排序或内外圈关系给出 `gmr1Percent/gmr2Percent`。灰度图的候选表保留相对信号比。按亮度排序只记录报告顺序。选择 `Unconfirmed` 或候选数不为二时，编辑器保留候选，阶次留空。

Flow 节点按当前客户光波导方案“一阶（直透）必有、正常未检出输出 0”的约定处理校准亮度图。仅有相对信号时，流程输出 `ReferenceRatio1Percent` 和 `ReferenceRatio2Percent` 供复核，正式 GMR 项留空。

| 正常完成后的候选数 | Flow 输出 | 状态 |
| --- | --- | --- |
| 2 | 按配置的亮度或内外圈顺序输出 `GMR1`、`GMR2` | `MEASURED` |
| 1，未找到内环轮廓 | 唯一候选归一阶，`GMR2=0` | `SECOND_NOT_DETECTED` |
| 1，已检出内环轮廓 | 保留一阶测量和内环内沿，有效初测值写入 `InitialGMR2Percent` | `SECOND_DETECTED`，主记录 `ResultCode=1`，初测值供复核 |
| 0 | 主像及算法都有效时输出 `GMR1=0`、`GMR2=0` | `NOT_DETECTED` |
| 超过 2、映射未设置、主像无效或算法失败 | 报错，不生成有效零 | 无成功测量 |

这项零值约定不适用于只存在二阶或光路未知的样本。节点会先清除本轮旧 GMR 数据，成功持久化后才写入新值；不能把异常和未执行解释为零。阶次及正常未检出约定仍需客户用标注样本验证。

### 饱和及适用边界 {#limits}

整数位深图像在解码指数变换前检查主像测量环内的原始像素（忽略低于测量环面积 0.05% 且少于 8 个像素的孤立传感器热噪点；32 位浮点亮度图无固定存储满码上限）。达到存储满量程时提示饱和，16 位输入为 65280～65534 时提示疑似饱和。图像编辑器继续显示候选、径向曲线和参考比例，并在结果顶部显示告警。Flow 节点继续执行并保存参考比例，流程分析和历史结果显示告警。历史结果文件以 `PrimarySaturationWarning` 保存说明，主记录的 `ResultCode=1` 表示参考值不能用于 ARVRPro 客户判定（ARVRPro 直接提示对应的饱和说明）。

常规搜索从主像内侧约 0.15～0.90 倍半径的峰开始。主亮环外侧、相互交叠、只有残弧、圆周证据不足或混在主像光晕中的弱环可能漏检。主像完整且算法正常时“未可靠分离”仍不等于物理上完全没有鬼影。原图未确认线性、黑电平和亮度校正时，结果只能称为相对设备信号比。

<!-- algorithm-help:end -->

## 入口与结果持久化

**圆环鬼影亮度比**适用于 AR/VR 光波导圆环测试图。算法 `1.5.0` 支持矩形选区，Flow 节点继续按完整输入帧测量。输入、执行和结果持久化不设置固定像素数量或输入字节上限，图像仍须尺寸合法、像素布局完整并可由当前数组表示。内存分配失败作为执行错误处理，不补 0。使用默认参数即可检测，也可设置输入解码指数、测量通道和 `RingGhostMeasurementParameters.OrderMapping` 阶次对应。既有 `ghost-measurement`、本地 native `M_DetectGhosts` 与远端 Ghost2.0 保持独立。

节点输入优先上游内存帧（支持 CVCIE 校正亮度帧的 `Y` 平面及 8/16 位 RAW），没有内存帧时从 IN 的图像/校正记录读取文件；本地图片通过“加载图片”节点输入。成功后按 `Ghost` 类型、`ring-ghost/1.0` 版本保存主记录及唯一公共文件明细，结果文件含原图尺寸、测量区域与内部诊断；未配置目录时使用本机 LocalAppData 下的 `ColorVision/Results/RingGhost`。数据库事务提交后才更新流程输出和发布结果，保存失败清理本次未引用文件，不发布成功消息。历史处理器 `ViewHandleRingGhost` 只处理此版本，避免被远端 Ghost2.0 的处理器解析。项目配方、对外数据及判定见 [ARVRPro 流程与解析配置](../../projects/project-arvr-pro-processes.md)。

图像编辑器的结果页显示当前图像各鬼影环的区域平均信号比、相对半径和像素环带范围，并标注估计环。全径向和内环放大的横轴为相对主环半径，纵轴按输入类型显示 8/16 位码值或 CIE 浮点亮度。图中标出主环与鬼影测量带、鬼影环半径位置以及偏心对齐后的局部径向信号，可与原图叠图对照。CSV 和 JSON 均可导出曲线和测量明细，JSON 还包含运行诊断。

持久化图像读取、主从记录写入和结果通知沿用原批次的连接。

历史列表的“保存数据列”和自动数据列保存均为每条结果导出一个 JSON。校准 Y 记录使用字段 `GMR1`、`GMR2`。二阶初测写入 `InitialGMR2Percent`，正式二阶留空。仅有相对信号或未记录来源的历史数据使用 `ReferenceRatio1Percent`、`ReferenceRatio2Percent`。文件名优先沿用 `<批次号>_Ghost.json`，同名时追加 `_result-Ghost-<结果ID>`，必要时继续追加序号。

## 独立验证与现场一致性

瑞淀公开 Ghosting 示例报告 ghost/parent 亮度比与位移，但使用点阵，未公开本圆环图的物理阶次与 ROI 统计细节，因此不能将上述自动环带均值宣称为瑞淀等效实现。参考 [Radiant 官方资料第 63 页](https://www.radiantvisionsystems.com/sites/default/files/library-documents/Radiant_WBR_P2P-Automotive-Displays_%28GlobalSpec%29_FINAL.pdf#page=63)。 现场需要客户标注的光路阶次和同图瑞淀输出。搜索从主像内侧约 0.15～0.90 倍半径的峰开始。外侧、交叠、圆周证据不足或与主像光晕难以分离的鬼影可能漏检。
