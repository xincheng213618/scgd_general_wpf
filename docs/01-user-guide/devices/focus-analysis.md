---
knowledge_id: "operations.focus-analysis"
knowledge_type: "topic"
status: "current"
summary: "用同一批电机扫焦帧比较四种清晰度评价方法，解释峰位、推荐条件与旧模板阈值的兼容性。"
aliases: ["对焦评价分析", "FocusAnalysisWindow", "FocusAnalysis", "M_FocusScoreV1", "Tenengrad", "CalResol", "峰位极差", "清晰度评价函数"]
code_paths: ["Engine/ColorVision.Engine/Services/Devices/Camera/Diagnostics/FocusAnalysis.cs", "Engine/ColorVision.Engine/Services/Devices/Camera/Diagnostics/FocusAnalysisWindow.xaml", "Engine/ColorVision.Engine/Services/Devices/Camera/Diagnostics/FocusAnalysisWindow.xaml.cs", "Engine/ColorVision.Engine/Services/Devices/Camera/Local/LocalCameraMotorSession.FocusAnalysis.cs", "Engine/ColorVision.Engine/Services/Devices/Camera/Local/LocalCameraMotorSession.cs", "Engine/ColorVision.Engine/Services/Devices/Camera/Video/CameraFocusFrameProcessor.cs", "Native/opencv_helper/opencv_media_export.cpp"]
related: ["operations.camera", "engine.opencv-helper-api"]
---

# 对焦评价分析

在[本地相机管理](./camera.md#使用本地相机管理)以拍照模式连接带电机的相机，点击“海康取图测试”下方的 **对焦评价分析**。分析会实际移动电机和取图。开始前确认设备空闲、行程安全，固定样品、图案、光照、曝光和增益。

配置行程的下限须小于上限。仅 VID 串口电机支持负下限。扫描前、逐点和回程均校验回读是否在配置行程内。

1. 核对扫描区间和步长。模板范围与电机行程相交时预填交集。每轮从起点正向等距扫描，不超过上限。每轮至少 5 点，默认 3 轮，可设 2～20 轮，总计最多 10000 帧。
2. ROI 留空测全图，或填写原图像素坐标 `X,Y,宽,高`，最小 3×3。这里的 ROI 只影响评分。对照生产时用相同图案、视场、颜色顺序和位深。
3. 点击 **开始扫描**。每个位置先回读，再取一帧计算全部四项。完整扫描后返回原位置。停止或异常时不追加移动，请确认电机实际位置。
4. 可保存叠加曲线 PNG，或导出 CSV，按采样顺序查看每帧的轮次、电机目标和回读、四项原始分、曝光、增益和 ROI。全图用四个 0 表示。

## 选择评价方法

横轴是电机目标位置。每种评价按目标位置计算跨轮均分，再分别缩放到 0～1 叠图。表中保留峰值均分和该位置的平均回读。各方法量纲不同，不能直接比较原始分数大小。

- **峰位极差** 是各轮最高分对应目标位置的最大值减最小值，反映当前步长下的重复性。
- **分差 / 波动** 衡量能否分辨相邻点。分差取均值曲线峰顶减较高一侧邻点，波动取这三点各自跨轮的合并标准差。未观察到波动时不显示无穷大。
- 恒定、任一轮或均值峰在边界、相近多峰、极差超过一步、平顶或分差不足两倍波动时不推荐。峰附近三点的回读若未依次递增，也应检查步长和电机。全部不合适时不选。
- 优先选极差小的，再比较分差与波动的比值，最后看分差占曲线全幅的比例。表现相同可并列。这里的筛选条件仅供当前图案、区域和步长参考。**峰位稳定不能证明绝对焦点准确**，需用已知参考样品验证。分析不会改写模板。

## 生产评分与升级

本地视频预览、自动聚焦和分析共用 [`M_FocusScoreV1`](../../04-api-reference/engine-components/opencv-helper-api.md#m-calartculation)，保留原始像素尺度。SDK 旧分数不参与本地选点。

| 模板方法 | 计算 |
| --- | --- |
| Variance | 灰度总体方差 |
| Tenengrad | 横纵 3×3 Sobel 梯度平方和的均值 |
| Laplace | 3×3 拉普拉斯响应绝对值的均值，预览名为 Laplacian |
| CalResol | 最亮、最暗各 1% 像素的均值之差除以两者之和，全黑取 0 |

预览的 StandardDeviation 和 VarianceOfLaplacian 是独立选项。旧本地 Variance 实际计算 8 位标准差。升级需同步更新 `opencv_helper.dll`，按机台、图案和位深复核模板最低评价值、粗扫提前停止比例、寻峰结果和耗时。日志的 `ScoreModel=FocusV1` 标识本地新评分。
