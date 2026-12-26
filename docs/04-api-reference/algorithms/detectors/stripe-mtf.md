---
knowledge_id: "algorithms.stripe-mtf"
knowledge_type: "topic"
status: "current"
summary: "ImageView 与 Flow 共用的本地条纹亮暗对比度：取样、四部定位、比例与百分数、输入限制及 MTF 2.0 结果兼容。"
aliases: ["条纹MTF", "StripeMtfAnalyzer", "ImageView MTF", "H/V条纹", "本地MTF", "LocalMtfNode", "MTF计算(V2)", "StripeMtf.TrimmedHistogram/1"]
code_paths: ["UI/ColorVision.ImageEditor/Algorithms/Mtf", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/Calculate/Mtf", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/MeasurementCurveWindow.xaml", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/MeasurementCurveWindow.xaml.cs", "Engine/ColorVision.Engine/PropertyEditor/LocalMtfConfigurationEditor.cs", "Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalMtfNode.cs", "Engine/ColorVision.Engine/Services/Devices/Algorithm/LocalMtf"]
related: ["algorithms.arvr", "engine.results", "flow.node-extension"]
---

# 本地条纹 MTF

<!-- algorithm-help:start -->
## 本地条纹 MTF 测量原理 {#algorithm-principles}

本地 **MTF计算(V2)** 测量框内条纹的明暗对比度。新建配置默认使用条纹周期剖面法 `StripeMtf.PeriodProfile/1`，也可选择原有的均值法或极值法 `StripeMtf.TrimmedHistogram/1`。三种方法均输出当前图案的对比度，不能由此推算角频率、斜边 SFR 曲线或 MTF50/MTF10。

### 输入和测量区域 {#inputs}

ImageView 和本地 Flow 优先读取校正亮度 CIE Y（cd/m²）。已有 Y 或 XYZ 平面时取 Y，带可回放校正参数的原图可按原参数计算 Y。切换显示图层、伪彩色和显示拉伸不参与测量。无校正时沿用 8/16 位单通道灰度或三通道转灰度。若校正平面尺寸错误、校正回放失败或测量区存在非有限 Y，先检查原图和校正数据。

Flow 自定义节点 **MTF计算(V2)** 对应 `LocalMtfNode`。图像连接 `IN_IMG`，运行时布点结果连接 `IN_POI`，两个输入须同批次且均到达。优先使用内存帧，缺少时读取历史图像。测量前须完成图像方向变换。直接编辑 **算法参数**，参数 JSON 随流程保存，**结果名称**仅用于结果主表命名。无运行时布点时，把 Start 接到 `IN_POI`，配置 **测量区域**，`0,0,0,0` 表示整图。POI 中心矩形和左上角矩形按原服务的单精度坐标及 `Convert.ToInt32` 规则转换。

单独 H、V 把每个输入矩形作为实际测量框；四部模式把每个输入矩形作为一整组图案的搜索框，再定位四个小框。至少提供一个输入区域，区域名称须非空且唯一，宽高为正且完整位于原图内，像素数须能用 Int32 表示。算法不修改或重采样测量区像素。

### 亮暗取样与对比度 {#contrast}

<figure class="algorithm-figure">
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 760 245" role="img" aria-labelledby="mtf-contrast-title mtf-contrast-desc">
  <title id="mtf-contrast-title">条纹亮暗信号与对比度</title>
  <desc id="mtf-contrast-desc">一组理想条纹的亮信号为五万，暗信号为一万；按明暗两端取样后，对比度为三分之二，即百分之六十六点六七。</desc>
  <line x1="78" y1="185" x2="695" y2="185" stroke="currentColor" />
  <line x1="78" y1="185" x2="78" y2="25" stroke="currentColor" />
  <line x1="78" y1="50" x2="695" y2="50" stroke="#8b96a4" stroke-dasharray="5 5" />
  <line x1="78" y1="155" x2="695" y2="155" stroke="#8b96a4" stroke-dasharray="5 5" />
  <polyline points="90,50 170,50 170,155 250,155 250,50 330,50 330,155 410,155 410,50 490,50 490,155 570,155 570,50 650,50" fill="none" stroke="#327bd0" stroke-width="3" />
  <text x="68" y="55" text-anchor="end" fill="currentColor" font-size="15">50000</text>
  <text x="68" y="160" text-anchor="end" fill="currentColor" font-size="15">10000</text>
  <text x="22" y="22" fill="currentColor" font-size="15">灰度信号</text>
  <text x="620" y="211" fill="currentColor" font-size="15">测量框内样本</text>
  <text x="345" y="36" fill="currentColor" font-size="15">亮信号 H</text>
  <text x="345" y="175" fill="currentColor" font-size="15">暗信号 L</text>
  <text x="380" y="238" text-anchor="middle" fill="currentColor" font-size="15">示例 C = (50000 − 10000) / (50000 + 10000) = 0.6667</text>
</svg>
<figcaption>图 1 理想亮暗条纹示意。实际亮暗代表值由配置的去噪及取样方式确定。</figcaption>
</figure>

**条纹周期剖面法**适合等间距的横条或竖条。每框分别计算逐行、逐列的平均亮度或灰度，选标准差较大的曲线。对灰度曲线取整，或将 Y 曲线最小值到最大值映射至 0..65535，用 Otsu 阈值找上升沿，相邻两次上升沿之间为一个完整周期。使用未取整的曲线计算每个完整周期的峰谷对比度，最后取算术平均。两端不完整的条纹不计入。H、V 及四部的分组仍由图案设置决定。

建议每框至少覆盖三对明暗条纹。少于两个完整周期或任一周期间距偏离中位数超过 20% 时，结果提示异常框。请检查框的范围、条纹倾斜和清晰度。20% 是本地算法的周期检查条件，不是产品合格线。

未校正时，剖面法按文件 BGR 或编辑器 Rgb24、Rgb48 的实际通道顺序转灰度。两个历史方法保留原有 BGR 灰度权重和取样方式，彩色图在不同入口的数值可能有差异。校正时，两种历史方法直接对浮点 Y 排序取样，保留暗部负残差。H + L 必须为正，L 为负时对比度可能超过 1。亮值 H 与暗值 L 的对比度公式为

$$
C=\frac{H-L}{H+L}
$$

| 计算方式 | H 与 L 如何取得 | 适用解释 |
| --- | --- | --- |
| 条纹周期剖面（推荐） `PeriodProfile` | 每个完整周期取曲线的峰值和谷值 | 逐周期计算对比度再平均，检查间距 |
| 明暗两端均值 `TailMean` | 按整框像素数舍弃暗端和亮端噪声，再分别对配置比例的两端求均值 | 默认每端取 10%，最亮和最暗各舍弃 1% |
| 去噪后最亮 / 最暗 `TrimmedExtrema` | 经过同样的两端舍弃后，各取一个端点灰度 | 对局部极端像素更敏感 |

均值法每端实际样本数为 $\max(1,\lfloor N d\rfloor)$，其中 $N$ 为测量框像素数、$d$ 为 `TailRatio`。极值法每端只取一个。两端去噪数分别向下取整，同一灰度只计所需像素数。均值法要求 $0<d\le0.5$ 且 $2d+w+b\le1$，两个去噪比例均须为有限的 $[0,0.5)$ 数。样本集合不能重叠。

### 四部定位和 H V 汇总 {#four-part}

`pattern=5` 为四部横竖条纹：定位平面进行 5×5 高斯平滑、CLAHE、阈值分割和 15×15 椭圆闭运算，仅在满足最小面积、不贴边且能容纳四个取样框的完整候选中选择最大轮廓，过滤邻近图案的边缘残片与孤立小目标。参考阈值未定位到完整目标时，自动回退到未增强定位平面的 Otsu 分割，适应信号变暗及背景增强导致的误判；8 位图使用超出 255 的参考值时直接自动估算，不要求换算默认阈值。两次定位都找不到完整目标时提示圈住整组图案并留出边距。正常定位继续使用原处理路径，不增加用户参数。按轮廓质心及偏移量，沿四个对角方向放置测量框，编号为左上、右上、右下、左下；`distanceToRect` 是小框中心到目标中心的距离。校正图仅在定位时按搜索框内的正峰值缩放为 16 位，实际测量使用未增强的浮点 Y 或原始灰度。`firstIsHor` 决定左上/右下归入 H 或 V。定位阈值 5000 为优先尝试的默认参考值；默认运行可自动重试，阈值仅在高级设置中供调整。`PercentageDisplay` 决定输出比例或百分数，下游判定限须使用同一单位。此测量不是斜边 SFR 曲线，也不输出 MTF50/MTF10。

四个框编号按 **0 左上、1 右上、2 右下、3 左下**。`FirstIsHorizontal=true` 时 H 为 0、2 两框的均值，V 为 1、3；为 false 时两组交换。它是配置的分组约定，不能凭输出名称证明软件已自动识别条纹方向。

$$
H_{\mathrm{avg}}=\frac{C_{h_1}+C_{h_2}}{2},\qquad
V_{\mathrm{avg}}=\frac{C_{v_1}+C_{v_2}}{2},\qquad
C_{\mathrm{all}}=\frac{C_0+C_1+C_2+C_3}{4}
$$

### 关键参数和输出 {#parameters}

| 参数 | 默认值 | 含义 |
| --- | --- | --- |
| `Pattern` | `FourPart` | 单独 H、单独 V 或四部图案 |
| `Method` | `PeriodProfile` | 本地 `CalcMethod` 的 2 为周期剖面，0 为两端均值，1 为去噪后端点。旧配置缺少该字段时仍使用均值法 |
| `TailRatio` | 0.1 | 均值法每端的取样比例 |
| `WhiteNoiseRatio` / `BlackNoiseRatio` | 0.01 / 0.01 | 仅均值法和极值法按此比例舍弃最亮、最暗像素 |
| `PercentageDisplay` | false | false 输出比例；true 乘 100 输出百分数 |
| `Threshold` / `MinimumArea` | 5000 / 100 | 四部定位的参考阈值和最小目标轮廓面积 |
| `DistanceToRect` | 70 px | 目标中心到每个小框中心的距离 |
| `RectWidth` / `RectHeight` | 60 / 60 px | 四部取样框的宽高 |
| `OffsetX` / `OffsetY` | 0 / 0 px | 定位质心后的中心偏移 |
| `FirstIsHorizontal` | false | 四部 H/V 对角分组约定 |

`result[].mtfValue` 是各框数值；四部结果另有 `horizontalAverage`、`verticalAverage`、`Average`。例如 H=50000、L=10000，比例结果为约 0.6667，百分数结果为约 66.67；下游判定限必须采用相同单位。`结果名称`只为结果主表命名，不查询算法模板。

### 使用与无效边界 {#limits}

在 ImageView 右侧工具栏进入 **算法分析台 → 高级 → 条纹 MTF（H / V / 四部）**，选择“图案”和“计算方式”。展开“高级设置”可调整输出单位、相应方法的取样参数及四部定位。切换方法会保留已填写的参数，剖面法不使用直方图取样参数。工作台、已绘矩形的右键菜单与本地节点共用 `StripeMtfAnalyzer`。

- **画布矩形** 测量画面上的全部绘制矩形，没有矩形时使用整图。要单独测量其中一个框，可右键该矩形执行同名命令。
- **矩形 ROI** 只测本次指定的区域，不叠加其他绘制矩形。点 **选区** 拖框，或选中一个轴对齐矩形后点 **用已选图形**。按 `Ctrl+Enter` 运行，尚未指定区域时先框选，按 `Esc` 可取消。选区只在同一图像和源图版本内复用。

坐标按 DPI 转换为原图像素，旋转矩形拒绝测量。工作台显示信号来源和读数，点 **查看详情** 核对计算方式和各框数值。四部模式另列 H、V 和整体均值。切图或新请求会清除临时叠图。此入口不需要设备、数据库或供应商 DLL。

双击测量行或选中后按 Enter 可打开曲线。四部模式可从汇总进入，切换同一组的四个小框。周期剖面显示 Otsu 阈值和计入的峰谷，移动鼠标可查看周期宽度与对比度。另两种方法显示像素分布和实际 H、L，浮点分箱只用于显示。曲线按测量时的参数和已定位矩形重读原图，换图或修改像素后须重新测量。曲线不写入结果 JSON。

四部搜索框须包含完整图案与边距。定位失败、小框越界、取样不足或无有效亮度时停止。恒定的非零亮度图在均值法和极值法下输出零，剖面法因缺少周期而失败。额外的 `sensorRatio` 校正及启用的 `mathMaskRect` 不受支持。

<!-- algorithm-help:end -->

## 流程结果与兼容

成功结果保持类型 `MTF`、版本 `2.0`、一条含 `ResultFileName` 的 `DetailCommon` 明细及既有 JSON 字段：`result` 保存各矩形，四部模式另有 `resultChild`、`childRects`、`Average`、`horizontalAverage`、`verticalAverage`。`ViewHandleMTF2` 和客户解析可沿用此结构。测量来源 `MeasurementDomain`、自研算法版本、实际参数、ROI 和内存/文件来源记录在主表参数中。**结构兼容不代表数值逐位相同**：切换到校正 Y 可改变定位和对比度，定位及端点处理也可能与旧 DLL 有差异；本地极值法也不能假定等同于未公开的供应商 `CalcMethod=1`。替换生产流程前，应使用相同原图和 ROI 对照数值并核对判定限。

结果目录默认位于当前用户 `LocalAppData/ColorVision/Results/MTF`。先写文件，再事务保存主表与明细；数据库失败回滚并清理本次文件，持久化完成后发布 `local-flow` 通知并向后续节点输出结果 ID。计算失败不产生成功记录；业务上下限仍由客户流程处理。没有与内存帧对应的已保存图片时，历史结果可能没有原图。原有远端模板算法入口见 [ARVR 模板与请求](../templates/arvr-template.md)。

Flow 在处理输入前固定已验证的 MySQL 连接。历史图像、布点、批次和结果使用同一连接，通知也携带该来源。切换连接后，运行中的流程仍使用原库。原库不可用时报告失败；ImageView 的交互测量可离线使用。

历史 MTF 2.0 的“保存数据列”优先导出非空 `resultChild`，分组为空时使用 `result`。明确的空数组可导出仅含表头的 CSV。原库或结果 JSON 暂时不可用时，恢复后可对同一记录重试。已知的原始 JSON 路径仍可在结果菜单查看。

历史叠图和创建 POI 均使用 `result` 中的平铺测点。叠图按左上角 `(x, y)` 绘制。创建矩形 POI 时，中心为 `(x + w/2, y + h/2)`，宽高保持 `(w, h)`。本地模板保留半像素中心。原有整数明细字段和本地 POI 重映射会截去坐标的小数，奇数边长的框即使按原尺寸复算，左上角也可能相差 1 像素。

原始框紧贴左边或上边时，整数中心截断可能让矩形起点变为 `-0.5`。[POI 编辑器](../templates/poi-template.md#编辑与重新保存)允许位置和尺寸未变的此类旧记录原样保存。原始小数部分无法从整数记录恢复。

原图可打开时，编辑器按图像像素设置画布，DPI 不改变保存范围。原图缺失时，优先从该历史记录绑定的数据库恢复尺寸，无法恢复则从 300×400 起建白底。备用画布至少覆盖所有测量框。画布不能用来推定原始相机分辨率。

平铺结果中任一框的左上角坐标为负、宽高不为正，或右边界、下边界超出 32 位有符号整数范围时，MTF 历史不提供专用的创建 POI 命令。历史明细和 CSV 仍保留这些原始记录。

四部结果导出的 POI 是实际测量小框。逐框复算条纹对比度时，超过 256 框需分批。重新进行四部定位时应使用覆盖整组图案的搜索框。创建 POI 时，仅给重复的非空名称附加子框编号，例如 `Center_0F_0`。若仍重名，再追加 `_1`、`_2` 等序号。原有独名、测点顺序、历史分组和 CSV 名称保持不变。

## 验证与现场复核

替换生产流程前，在获授权环境使用相同原图、ROI、参数和判定限，对照自研算法与目标 DLL。分别记录读图、数据库、UI 和整套流程耗时。
