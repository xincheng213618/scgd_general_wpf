---
knowledge_id: "algorithms.local-native-analysis"
knowledge_type: "topic"
status: "current"
summary: "ImageView 在算法分析台运行本地 Ghost、表面缺陷（Mura）、旋转模板匹配和双目标定融合时的参数、选区与结果生命周期。"
aliases: ["直接native分析", "P2", "GhostLocalAnalysis", "M_DetectGhosts", "RotatedTemplateLocalAnalysis", "M_MatchRotatedTemplate", "StereoFusionDebugWindow", "M_CalStereoBinocularFusion", "P2JsonAnalysisWindow", "本地Ghost检测", "旋转模板本地匹配", "双目标定融合", "Ghost 本地分析", "设为旋转匹配模板", "运行融合", "P2 复制结果", "表面缺陷检测（Mura）", "M_DetectSurfaceDefects", "框选模板"]
code_paths: ["UI/ColorVision.ImageEditor/EditorTools/Algorithms/Calculate/P2", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/Calculate/DefectConfigurationEditor.cs", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/Calculate/SurfaceDefect", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/Workbench/WorkbenchDefectEditor.cs", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/Workbench/WorkbenchP2Editor.cs", "UI/ColorVision.ImageEditor/EditorToolFactory.cs", "UI/ColorVision.ImageEditor/EditorTools/Algorithms/AlgorithmsContextMenu.cs", "UI/ColorVision.ImageEditor/ImageView.xaml.cs", "UI/ColorVision.ImageEditor/ColorVision.ImageEditor.csproj", "UI/ColorVision.Core/OpenCVMediaHelper.cs", "UI/ColorVision.Core/HImageExtension.cs", "Native/include/algorithm.h", "Native/include/opencv_media_export.h", "Native/include/custom_structs.h", "Native/opencv_helper/opencv_media_export.cpp", "Native/opencv_helper/exports/p2_export.cpp"]
related: ["algorithms.platform", "ui.image-editor", "engine.native-integration", "algorithms.led", "algorithms.light-beads"]
---

# 本地 P2 分析

在 ImageView 打开图像，从右侧工具栏进入 **算法分析台 → 高级**。选择算法后在右侧编辑参数，按 `Ctrl+Enter` 运行。工作台直接调用 `OpenCVMediaHelper`，无需 MQTT。这里的本地适配器独立于[统一算法平台](../../02-developer-guide/core-concepts/image-algorithm-platform-v1.md)的 Catalog 和 Runner，结果标记仍由编辑器按文档和源图版本管理。

## 运行前提

准备 Windows/x64 环境、匹配的 `opencv_helper.dll` 及其依赖。列表中能找到算法并不能证明该环境或像素格式可用。首次构建和 ABI、发布边界见 [native 集成](../../02-developer-guide/engine-development/opencv-integration.md)。

## 灯珠定位 {#flow-内存点集与本地测量}

灯珠定位、完整网格不亮与偏暗判定、运行内存 POI 和可选 CSV 的说明见[灯珠定位与完整网格判定](./detectors/light-beads.md#algorithm-principles)。

## P2 定位、缺陷与双目测量

| 高级页算法 | 本地调用 | 工作台结果 |
| --- | --- | --- |
| 缺陷与鬼影 → 鬼影检测（Ghost） | `GhostLocalAnalysis` → `M_DetectGhosts` | 亮源和鬼影候选数量、最大严重度、平均置信度 |
| 缺陷与鬼影 → 表面缺陷检测（Mura） | `SurfaceDefectAnalysis` → `M_DetectSurfaceDefects` | 缺陷总数、暗缺陷和亮缺陷数量、最大和平均严重度 |
| 定位与几何 → 旋转模板匹配 | `TemplateMatching.Run` → `M_MatchRotatedTemplate` | 匹配数、整图中心、角度、尺度、分数和四角标记 |
| 双目与视区 → 双目标定融合 | `StereoFusionInput` → `M_CalStereoBinocularFusion` | 有效点数、平均深度、重投影误差和置信度 |

Ghost、旋转模板和双目融合的导出在 `p2_export.cpp`，表面缺陷的导出在 `opencv_media_export.cpp`。**表面缺陷检测（Mura）** 使用独立配置和缺陷明细，需与[显示计量](./detectors/display-metrology.md)中的亮暗点、线缺陷和 Mura 检测区分。双目标定融合需要两张图和相机标定，单图 `M_CalBinocularFusion` 的参数不适用。

### 执行 Ghost 或旋转模板匹配

Ghost、表面缺陷、旋转模板和双目标定融合默认使用全图。选择 **矩形 ROI** 后可在原图拖框，点 **用已选图形** 取轴对齐矩形，或点 **沿用选区** 取同一版本图像上的矩形快照。也可直接点 **选区并运行**，按 `Esc` 取消。移动原图形后需重新取选区。

- **鬼影检测（Ghost）** 与 **表面缺陷检测（Mura）** 通过 `DefectConfigurationEditor` 在参数表单和 JSON 间切换。Ghost 可调亮源网格、阈值、面积、遮罩和多尺度设置。表面缺陷可设置背景尺度、暗亮阈值、检测项和等级阈值。表单只回写编辑过的字段。确认输入有效再运行，需要主图标记时勾选 **绘制 Overlay**。**查看详情** 带入本次配置和结果，共用只读的配置、明细及 JSON 页。改参数和重跑都在工作台进行。
- **旋转模板匹配** 的 **框选模板** 用于取参考图，页面上方的 **矩形 ROI** 用于限定搜索范围。也可导入参考图或自包含的 `.cvtm`。运行后点 **查看详情** 核对全部匹配和结果 JSON。**恢复默认参数** 保留参考图和名称。配置分享、节点导入和搜索规则见 [Matching 模板匹配](./templates/matching-template.md)。

已绘矩形的右键菜单可将区域带入工作台的 Ghost、表面缺陷或旋转模板匹配页。选 **设为旋转匹配模板** 仍提取参考图，选 **在此 ROI 执行旋转模板匹配** 带入搜索范围。换图后旧菜单失效。

### 执行双目标定融合

1. 在编辑器打开左图，核对工作台显示的左图尺寸。在 **右图** 和 **标定 JSON** 两行分别选择或拖入文件。
2. 核对左右内参、畸变、旋转、平移与当前相机、成像尺寸和单位一致。局部执行时，在左图框住待测目标及其可能的视差范围。左右图均完整送入算法，搜索使用相同的原图像素矩形。选区须完全落在两张图内，不按右图 DPI 或尺寸重缩放。标定矩阵、点位和视差沿用原图坐标。**示例焦距 1000、零畸变、单位旋转和平移 [-60, 0, 0] 仅用于调试，不能用于真实测量。**
3. 运行后点 **查看详情**，在只读的左右预览、三维点表及 JSON 中核对五点的 `valid`、视差、毫米坐标和重投影误差。复制配置或结果只写入剪贴板。更换输入后需重新运行。

### 参数、模板和标定的真实来源

Ghost 初始配置来自 `GhostLocalAnalysis.CreateDefaultConfig`。默认关闭曝光归一化、背景核和方向置信度增强，多尺度层数为 1。表面缺陷初始配置来自 `SurfaceDefectConfig`。

旋转模板从 `ImageFrameLease.Image` 按行复制参考区原始像素，伪彩和预览归一化不写入模板。工作台和流程节点共用 `TemplateMatchingEditor`。空参考图可以编辑，无法保存或运行。**导入模板** 替换图像、名称和参数，**导入参考图** 只更新图像。当前编辑器中框选的参考图可用于对另一张图匹配，切换图像后需重新确认搜索范围。

双目导入带 `calibration` 对象的文件时替换整份配置。仅导入标定对象时，保留已有左右检测等参数。重新选择右图时，只有未替换的示例标定随尺寸更新，已加载或手工编辑的标定需由用户确认仍然适用。**恢复默认参数** 保留右图及当前标定，重置检测与三角化选项。

通过 `P2BitmapLoader` 导入右图或参考图时，读取 WPF 第一帧，支持列表外的像素格式转为 Bgra32。后续由 `P2ImageSnapshot` 调用 `ToHImage` 复制。RGB、调色板和预乘 Alpha 等布局仍应结合实际输入和 native 入口验证。

### 完成、取消与临时叠加

工作台按运行时的图像版本取帧并等待后台计算。源图改变或编辑器释放后丢弃迟到结果。双目还校验右图及配置，旋转匹配还校验参考图。取消框选不会发起本次计算。已经进入 native 的调用不会因关闭窗口立即中断，输入租约和快照在调用结束后释放。

工作台把标记注册到当前源图的临时叠加层。重跑替换本算法的上一轮标记，关闭详情仍可回看。Ghost 和表面缺陷详情内可单独清除此轮标记。**隐藏标记** 暂时改变可见性，**清空标记** 移除分析标记。测量保持原图像素不变，JSON 和图片不会自动保存。

`P2NativeJson.Invoke` 检查返回长度及指针，按 UTF-8 读取对象 JSON 并释放结果内存。请同时核对 `success`、`statusCode`、`message`、`warnings` 和点的 `valid`。存在 JSON 或历史读数不足以证明本次成功，常量模板等无效输入也可能返回结构完整的失败信息。

## 验证依据与缺口

现场验收应使用真实相机标定与业务样张，核对左、右图方向、模板替换、选区坐标、算法运行中换图和关窗后的结果与标记。
