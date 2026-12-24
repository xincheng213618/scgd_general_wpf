---
knowledge_id: "algorithms.white-frame-chromatic-aberration"
knowledge_type: "topic"
status: "current"
summary: "白框横向色差的曲边搜索、红蓝同侧线心分离、光心与角度标定、质量提示和流程结果。"
aliases: ["白框色差", "横向色差", "白框横向色差", "LocalWhiteFrameChromaticAberrationNode", "WhiteFrameChromaticAberrationParameters", "WhiteFrameChromaticAberrationResult", "LcaV1", "DeltaA"]
code_paths: ["UI/ColorVision.ImageEditor/Algorithms/DisplayMetrology/WhiteFrameChromaticAberration.cs", "Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalWhiteFrameChromaticAberrationNode.cs", "Engine/ColorVision.Engine/Templates/Jsons/WhiteFrameChromaticAberration", "Projects/ProjectARVRPro/Process/OpticCenter/WhiteFrameChromaticAberrationProcess.cs"]
related: ["algorithms.display-metrology", "algorithms.fov-local", "algorithms.rgb-cross", "engine.results", "flow.node-extension"]
---

# 白框横向色差

<!-- algorithm-help:start -->
## 白框横向色差测量原理 {#algorithm-principles}

在同一条水平测量线上，分别比较左侧和右侧的红、蓝框线中心。每侧的分离量取两个线心横坐标之差的绝对值，单位为像素。填写角度标定后，还可比较同侧线心对应的视角，单位为度。

<figure class="algorithm-figure">
  <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 724 258" role="img" aria-labelledby="lca-title lca-desc">
    <title id="lca-title">在水平测量线上分别读取左右两侧色差</title>
    <desc id="lca-desc">弯曲的红框和蓝框宽度相同，红框整体向右偏移。两侧红蓝线心的间距相同，视场角的总跨度也可能相同。</desc>
    <rect x="30" y="38" width="664" height="180" rx="6" fill="#111d2c"/>
    <rect x="30" y="119" width="664" height="18" fill="#ffffff" opacity=".14"/>
    <g fill="none" stroke-width="3.5">
      <path d="M148 69 Q350 49 552 69 Q608 128 552 187 Q350 207 148 187 Q92 128 148 69Z" stroke="#5bb4ff"/>
      <path d="M160 69 Q362 49 564 69 Q620 128 564 187 Q362 207 160 187 Q104 128 160 69Z" stroke="#64d9ae" opacity=".8"/>
      <path d="M172 69 Q374 49 576 69 Q632 128 576 187 Q374 207 172 187 Q116 128 172 69Z" stroke="#ff806f"/>
    </g>
    <g fill="none" stroke="#ecf3fb" stroke-dasharray="5 5">
      <path d="M41 128H683 M362 46V88 M362 115V145 M362 174V210"/>
    </g>
    <path d="M120 128V92 M144 128V92 M580 128V92 M604 128V92" stroke="#fff" stroke-width="1.5" fill="none"/>
    <path d="M120 99H144 M580 99H604" stroke="#fff" stroke-width="2"/>
    <g font-size="15" text-anchor="middle">
      <text x="132" y="25" fill="currentColor">左侧红蓝间距</text>
      <text x="592" y="25" fill="currentColor">右侧红蓝间距</text>
      <text x="362" y="244" fill="currentColor">光心横坐标</text>
      <text x="362" y="107" fill="#fff">水平测量线</text>
      <text x="306" y="165" fill="#5bb4ff">B 蓝</text>
      <text x="362" y="165" fill="#64d9ae">G 绿</text>
      <text x="418" y="165" fill="#ff806f">R 红</text>
    </g>
  </svg>
  <figcaption>图中放大了通道间距。若蓝框左右线心为 100 和 498 px，红框为 102 和 500 px，两侧分离均为 2 px。光心在 300 px 时，两通道总水平 FOV 相等，仍有同侧色差。</figcaption>
</figure>

### 原图与搜索区域 {#inputs}

- 使用黑底白框的 8 或 16 位彩色原图，左右框线外侧需保留黑色背景。支持直边、桶形和枕形曲边、圆瞳切角。整帧须有完整的像素缓冲区。
- 在 ImageView 选择 **算法分析台 → 高级 → 色彩与套色 → 白框横向色差**，按全图或矩形 ROI 搜索。流程中使用 **本地算法 → 白框横向色差**，连接相机取图、寻找发光区或加载图片节点。
- 流程可指定 **搜索区域关注点**，例如曲边发光区输出的 POI 模板。未选模板时使用固定矩形 `SearchRegion`，留空使用整图。
- 水平测量线的行坐标为 `HorizontalAxis × (原图高度 − 1)`，默认在原图中间。搜索框至少 32×32 像素，须包含测量线和左右线心。局部框不会移动测量线或光心，算法可读取框外的相邻背景。

### 线心与质量提示 {#measurement}

在 ImageView 结果窗双击测量行或通道行，或选中后按 Enter，查看左右边框的 RGB 采样带均值及三个线心的原图横坐标。竖线标出本次测量或估计的线心，可能与带均值的峰值位置不同。曲线使用本次串扰参数，换图或修改像素后须重新测量。

算法沿上下边框向测量线追踪。圆瞳切角使轮廓断开时，利用测量带外侧的纵向一致性恢复边框。显式框选局部水平带时，可直接定位带内两侧线条。

各通道分别滤除孤立亮点、估计局部漏光背景并在半高处求线心。两侧背景亮度明显不同时，按线条对称性拟合漏光过渡。`MinimumContrast` 默认是满量程的 2.5%。若已用相同设置的线性 RAW 标定串扰，可填写扣暗场后纯红图的 B/R 和纯蓝图的 R/B，默认均为零。

三通道共同有效行不足时，尝试用采样带平均剖面估计线位。估计值或削顶会写入 `QualityWarnings`。16 位信号达到 65280 即提示接近满量程，涵盖左移后的 12/14 位信号。测量线在框外、找不到白框或仍缺少可信线心时测量失败，请核对选框、遮挡和曝光。

### 角度标定与读数 {#calibration}

成对填写参考跨度 `FovDist`（px）和参考视场角 `CameraDegrees`（°），可使用焦距换算器。两项均为零时仅输出像素。只填一项会使参数无效。

令水平光心为 $c_x$，参考跨度为 $D$，参考夹角为 $A$（度）。焦距 $f$ 的单位为像素，线心 $x$ 对应的视角为

$$
f = \frac{D}{2\tan(A\pi/360)}, \qquad
\theta(x) = \frac{180}{\pi}\arctan\!\left(\frac{x-c_x}{f}\right).
$$

每侧角差为 $|\theta(x_R)-\theta(x_B)|$。单通道水平 FOV 为右侧视角减左侧视角。判断同侧色差时请读取左右两项角差。

流程默认 **优先使用相机标定光心**。先扣除采集帧的硬件 ROI 水平起点，再按帧翻转方向换算。相机光心不可用时，按 `OpticalCenterX × (原图宽度 − 1)` 计算。建议将 `CalibrationImageWidth` 设为标定时的原图宽度。宽度不匹配会保留像素结果并停用角度输出，填零时请自行确认镜头、裁切与标定时一致。

<!-- algorithm-help:end -->

## 历史与项目判定

流程按 `LcaV1` 保存结果，可在算法历史中回看 R/G/B 左右测量线。Project ARVR 选择 **白框横向色差** 解析类型，读取当前批次唯一结果，按配方选取左侧、右侧或两侧较大的角差。修正值为 `实测角差 × K + B`，K 必须为正，默认 1，B 默认 0°。修正值须严格小于上限（默认 0.18°）。默认导出键为 `LCA`，测试项为 `DeltaA`。

相关主题包括[显示图案计量](./display-metrology.md)、[本地 FOV](./fov-v2-local.md)和[十字 RGB 分离](./rgb-cross.md)。
