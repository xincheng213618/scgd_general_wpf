---
knowledge_id: "operations.focus-analysis"
knowledge_type: "topic"
status: "current"
summary: "核对电机配置行程和扫描上下限，用同一批扫焦帧比较四种评价方法，判断峰位和推荐依据并复核生产参数。"
aliases: ["对焦评价分析", "FocusAnalysisWindow", "FocusAnalysis", "M_FocusScoreV1", "Tenengrad", "CalResol", "峰位极差", "清晰度评价函数", "扫描上下限", "电机上下限", "电机超限", "分差 / 全幅"]
code_paths: ["Engine/ColorVision.Engine/Services/Devices/Camera/Diagnostics/FocusAnalysis.cs", "Engine/ColorVision.Engine/Services/Devices/Camera/Diagnostics/FocusAnalysisWindow.xaml", "Engine/ColorVision.Engine/Services/Devices/Camera/Diagnostics/FocusAnalysisWindow.xaml.cs", "Engine/ColorVision.Engine/Services/Devices/Camera/Local/LocalCameraMotorSession.FocusAnalysis.cs", "Engine/ColorVision.Engine/Services/Devices/Camera/Local/LocalCameraMotorSession.cs", "Engine/ColorVision.Engine/Services/Devices/Camera/Video/CameraFocusFrameProcessor.cs", "Native/opencv_helper/opencv_media_export.cpp", "Engine/ColorVision.Engine/Services/Devices/Camera/DeviceCamera.VidMotorSettings.cs", "Engine/ColorVision.Engine/Services/Devices/Camera/Local/LocalCameraSession.cs", "Engine/ColorVision.Engine/Services/Devices/Camera/CameraLocalWindow.xaml.cs"]
related: ["operations.camera", "engine.opencv-helper-api"]
---

# 对焦评价分析

在[本地相机管理](./camera.md#使用本地相机管理)以拍照模式连接带电机的相机，点击“海康取图测试”下方的 **对焦评价分析**。分析会实际移动电机和取图。开始前确认设备空闲、行程安全，固定样品、图案、光照、曝光和增益。

## 核对行程和扫描范围

- **电机行程** 来自当前绑定的物理相机，未绑定时来自逻辑相机。窗口标明来源和上下限。驱动器还有自己的限位，不能根据另一台电脑的配置推断本机可用行程。
- **自动聚焦** 显示本机对焦参数中的搜索范围。分析仅用它预填扫描区间和步长。两段范围相交时预填交集，无交集时保留原搜索范围并提示调整，未设置时先显示电机行程。分析不会临时扩大电机行程。普通本地自动聚焦的行程逻辑见[电机与自动对焦](./camera.md#电机与自动对焦)。
- **扫描下限、扫描上限** 只对本次分析有效。上下限均须在配置行程内。上限不一定是采样点。例如下限 0、上限 250000、步长 20000，最后一点是 240000，每轮 13 点。若本机上限为 240000，输入 250000 仍会被拦截。

有配置权限时可点 **电机上下限**，按实际行程填写整数，下限须小于上限。仅 VID 串口电机支持负下限。NED 串口电机的绝对目标和返回位置须符合 16 位有符号坐标范围。**保存电机行程** 只更新所示来源的上下限，不移动电机，不改曝光、增益和自动聚焦参数。保存后关闭窗口，断开并重连本地相机。调整本次扫描范围无需改电机配置。

## 扫描与排查

1. 核对窗口显示的首末目标、点数和总帧数。每轮从下限正向等距扫描，至少 5 点。默认 3 轮，可设 2～20 轮，总计最多 10000 帧。
2. ROI 留空测全图，或填写原图像素坐标 `X,Y,宽,高`，最小 3×3。这里的 ROI 只影响评分。对照生产时用相同图案、视场、颜色顺序和位深。
3. 点击 **开始扫描**。目标触及配置行程边界时，需确认本机零点、可用行程和回程路径。每个位置先回读，再取一帧计算全部四项。扫描前、逐点和回程均校验回读是否在配置行程内。全部采样并计算成功后才返回原位置，该位置可能在扫描区间以外。停止或异常时不追加移动，请确认电机实际位置。
4. 可保存叠加曲线 PNG，或导出 CSV，按采样顺序查看每帧的轮次、电机目标和回读、四项原始分、曝光、增益和 ROI。全图用四个 0 表示。

排查超限时，保留报错时间和机台的 `[FocusAnalysis]` 日志。先核对 `MotorRange`、`Range`、`LastTarget`，再按 `Stage` 区分初始回读、采样移动、取图或回程。移动失败时，`LastReadback` 代表上次成功读到的位置，不能据此认定本次已到位。结合驱动器日志核实具体原因。

驱动明确报告超出行程时会保留错误码 `-10073`。VID 返回 `0` 表示移动未获确认，单凭这个码无法判断是否超限。面板显示“位置待确认”时，检查驱动器状态、零点与实际位置，可点 **读取** 获取当前坐标。读数成功仅说明已取得位置，仍需核实驱动器是否允许继续运行。请勿直接放宽上下限重试。

## 选择评价方法

横轴是电机目标位置。每种评价按目标位置计算跨轮均分，再分别缩放到 0～1 叠图。表中保留峰值均分和该位置的平均回读。各方法量纲不同，不能直接比较原始分数大小。

- **峰位极差** 是各轮最高分对应目标位置的最大值减最小值，反映当前步长下的重复性。
- **分差 / 波动** 衡量能否分辨相邻点。分差取均值曲线峰顶减较高一侧邻点，波动取这三点各自跨轮的合并标准差。未观察到波动时不显示无穷大。
- **分差 / 全幅** 是该分差占本方法均值曲线最高分与最低分之差的百分比。两条曲线即使都在同一电机位达峰、都显示“未见波动”，这一列仍可能不同。
- 恒定、任一轮或均值峰在边界、相近多峰、极差超过一步、平顶或分差不足两倍波动时不推荐。峰附近三点的回读若未依次递增，也应检查步长和电机。全部不合适时不选。
- 在通过筛选的方法中，先选峰位极差最小的，再依次选择分差 / 波动、分差 / 全幅较大的。按未舍入的数值排序，三项表现相同时并列推荐。摘要另列这些可用方法的峰位是否一致。并列方法也可能指向不同电机位。

**纳入 SOP 前的复核**

1. 按机台和生产图案分别保留完整的曲线和 CSV，记录相机、位深、曝光、增益、ROI、扫描范围、步长和轮数。出现超限或异常回读时，先排查电机和行程，避免直接扩大范围重扫。
2. 在已确认安全的区间内，围绕候选峰用更小步长复测。仅凭粗扫同峰无法判断精扫仍会同峰。如果并列或峰位不一致，用已知参考样品核对实际焦点和重复性，保留通过验证的方案。
3. 对照生产实际使用的设备或流程节点参数验证自动聚焦，复核最低评价值和最终成像。分析中的 ROI 只裁剪本次评分区域，普通本地自动聚焦按收到的整帧评分。分析不改写自动聚焦参数。**峰位稳定不能证明绝对焦点准确**，一次推荐也不能直接推广到其他机台或图案。

## 生产评分与升级

本地视频预览、自动聚焦和分析共用 [`M_FocusScoreV1`](../../04-api-reference/engine-components/opencv-helper-api.md#m-calartculation)，保留原始像素尺度。SDK 旧分数不参与本地选点。

| 模板方法 | 计算 |
| --- | --- |
| Variance | 灰度总体方差 |
| Tenengrad | 横纵 3×3 Sobel 梯度平方和的均值 |
| Laplace | 3×3 拉普拉斯响应绝对值的均值，预览名为 Laplacian |
| CalResol | 最亮、最暗各 1% 像素的均值之差除以两者之和，全黑取 0 |

预览的 StandardDeviation 和 VarianceOfLaplacian 是独立选项。旧本地 Variance 实际计算 8 位标准差。升级需同步更新 `opencv_helper.dll`，按机台、图案和位深复核模板最低评价值、粗扫提前停止比例、寻峰结果和耗时。日志的 `ScoreModel=FocusV1` 标识本地新评分。
