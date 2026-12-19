# CHANGELOG

## [1.4.7.34] 2026.12.19

- 适配 ColorVision 1.4.18.161。参考图的保存格式不变，已有参考图可继续使用。

## [1.4.7.33] 2026.12.19

- 插件市场和分析窗口改用青绿色光学镜头图标。

## [1.4.7.32] 2026.12.16

- 流程采集显示无法启动或执行失败的具体原因。必需的后处理失败时跳过自动取图，仅有警告时仍可查看测量图像。
- 请配合 ColorVision 1.4.18.137 或更高版本使用。

## [1.4.7.31] 2026.12.16

- 流程采集按本次执行结果显示停止或失败信息，仅在成功完成后查找测量文件。

## [1.4.7.30] 2026.12.14

- 切换通道时保留手动缩放和平移，切换标签页时按当前图像显示参考线和处理参数。
- 修正极坐标曲线在快照和 CSV 中的坐标轴标注，避免编辑其他参数时丢失参考角度和色度坐标精度。
- 关注点模板跟随工位的存储设置，防止不完整点集覆盖原模板。请使用 ColorVision 1.4.18.4 或更高版本。

## [1.4.7.29] 2026.12.11

- 主窗口和 MVS 相机窗口的设置按钮点击时不再旋转。

## [1.4.7.28] 2026.12.01

- 优化参考图校准、角度曲线、对比度预览和除尘处理，减少大图分析时的内存占用。

## [1.4.7.27] 2026.11.28

- 统一相机视图设置按钮的图标和黑白主题样式。

## [1.4.7.26] 2026.11.18

- 简化极角刻度，增强方位线和极角圆的对比度。
- 伪彩色条叠放在图像右下方，保留完整图像显示区域和右侧 0° 方位标记。

## [1.4.7.25] 2026.11.18

- 极坐标图显示从圆心到外圈的极角刻度，伪彩色条移到图像旁，避免遮住右侧 0° 方位角。
- 恢复左图右键「截屏」，保存的 PNG 包含可见刻度、参考线和伪彩色条。

## [1.4.7.24] 2026.11.17

- 修复 MVS 观察相机丢弃部分图像格式导致的空画面，连续采集配置失败时显示错误。

## [1.4.7.23] 2026.11.11

- 改善与不同主程序版本的相机取图兼容性，打开 CVRAW 时减少大图内存占用。

## [1.4.7.22] 2026.11.01

- 适配 ColorVision 1.4.17.86，请先升级主程序。

## [1.4.7.21] 2026.10.14

- 流程完成后优先打开本批次最新有效图像，支持直接分析光谱参考校正后的 CVRAW。
- 需要先更新 ColorVision 主程序至 1.4.16.32。

## [1.4.7.20] 2026.10.08

- 修复打开插件窗口时主题资源加载失败的问题，适配 ColorVision 1.4.16.5。

## [1.4.7.19] 2026.10.07

- 随 ColorVision 1.4.16.1 更新，适配新版图像处理组件；需要先升级主程序。

## [1.4.7.18] 2026.10.03

1. 支持读取缓存中的 CVRAW，并完善带色度参数图像的分析与导出。

## [1.4.7.17] 2026.10.03

- 随 ColorVision 1.4.15.54 同步更新插件包。

## [1.4.7.16] 2026.10.02

- 随 ColorVision 1.4.15.51 同步更新插件包。

## [1.4.7.15] 2026.09.26

1. 流程与 POI 模板管理支持平铺浏览，查找和切换更方便。

## [1.4.7.14] 2026.09.19
- 亮度角分布支持按发光直径或面积估算发光强度，包含 cos 角度换算。
- 新增上下左右镜像填充，可框选局部遮挡区域，同时对比填充前后的曲线。
- 新选项默认关闭，源图和原有结果保持不变，分析参数随曲线保存。

## [1.4.7.13] 2026.09.19
- 新增亮度角分布分析，一次对比四方向截线与 360° 方位平均，显示峰值角和半高全宽。
- 曲线对比支持按峰值归一化显示，导出和会话仍保留原始亮度数值。

## [1.4.7.12] 2026.09.15
- 新增空工作区开始页，可直接打开数据或前往采集；未打开文档时精简主页操作，打开文档后自动恢复完整视图与导出功能。

## [1.4.7.9] 2026.09.09
- 在 H/V(Azimuthal) 之外新增 North Polar 与 East Polar 显示，按 EZCom 第 7 章的不同旋转顺序分别计算正反变换、有效域、坐标网格、探针和参考曲线。

## [1.4.7.8] 2026.09.09
- 新增 Polar/H/V 图像坐标切换：按 Horizontal-Vertical 角度关系生成 2049px 上限的缓存预览，绘制 H/V 网格并将鼠标探针、CIE 联动和方位/极角参考曲线反算到原始全分辨率 XYZ；首版暂不转换关注点或新增 H/V 数据导出。

## [1.4.7.7] 2026.08.24
- 移除关注圆拖拽、属性编辑和测量文字更新后的重复显式渲染，复用主程序统一的属性变更刷新链路，保持交互与显示效果不变并降低重绘开销。
- 最低主程序版本更新为 `1.4.13.6`。

## [1.4.7.6] 2026.08.20
- 撤销 ConoscopeView/ConoscopeWindow 仅按方法类别拆分的机械 partial 结构；删除 17 个实现碎片，以单一组合点暴露真实调用关系。
- 新增 `ConoscopeDocument` 独占 X/Y/Z Mat、Y-first 分阶段加载、取消和 latest-wins 提交，并补齐取消/预处理异常路径的释放规则。
- 预处理设置页改为直接 TwoWay 绑定，删除重复设置窗口、手工控件镜像和配置刷新风暴；活动 View 的持久语义状态开始直接绑定 Ribbon，坐标轴样式修改不再触发整张大图重渲染。
- 统一显示与导出的通道可用性：Contrast 只要求 Y 与对侧参考，衍生通道失败不再用 Y 静默冒充，ImageCenter 色差参考按数据版本缓存。
- 保留轻量 `ConoscopeImageHost`，将关注点 visual/工具/菜单/边界收进内部 editor，增加互斥交互模式和明确的“新文档重置/同文档换图”语义。
- POI 数据库事务移出 View；全局参考 Store 通过事件通知 UI，移除 View 到静态 Window 的反向刷新调用。
- 增加 Document、State、通道能力和机械 partial 约束测试，并支持用真实 CVCIE 样本记录逐通道性能数据。

## [1.4.7.5] 2026.08.08
- 默认高斯滤波核由 55 调整为 7，减少大图打开耗时；设置界面仍允许按需要调回 55 或其他奇数。
- 大型 CVCIE 改为按通道异步读取：Y 通道先显示，X/Z 后台顺序补齐；连续打开时只允许最新请求回写，并移除重复 Y 处理和强制全局 GC。
- 优化伪彩分位数、色差和 3D 蒙版渲染，显著减少 6200×6200 图像的临时内存与等待时间；测量和导出仍使用原始数据。
- 每个文档统一使用一个 `ConoscopeViewState`，删除隐藏控件状态、无消费者配置转发层和重复的模块 View 注册表。
- 合并参考曲线、分析会话和高级导出模型，修正 180–360° 关注点编辑方向，并消除拖动参考线时的重复采样。
- 重新整理设置与高级导出界面，补齐中/英/繁资源和 35 项 Conoscope 回归测试；架构文档改为五块职责和实际数据流。
- 移除已废弃帮助窗口遗留的文档嵌入配置；README 和 CHANGELOG 仅作为插件元数据保留。

## [1.4.7.4] 2026.07.28
- Conoscope 流程采集改用 `FlowEngineManager` 的统一执行入口，不再依赖 `DisplayFlow` UI 壳，适配内置的 `ViewFlow` / `FlowExecutionSession` 运行结构。

## [1.4.7.3] 2026.07.26
- 适配新版 FlowProcessing 流程运行时命名空间，保持 Conoscope 采集流程和窗口入口兼容。

## [1.4.6.1] 2026.05.26
- 架构治理第一阶段：新增 CONO-00 ~ CONO-60 编号化架构分层文档（Docs/ARCHITECTURE.md）。
- 抽出 ConoscopeAnalysisWorkflow 应用服务，将色域/对比度分析的状态管理和计算编排从 ConoscopeWindow.AnalysisRibbon.cs 迁移至 Application 层。
- ConoscopeAnalysisWorkflow 返回纯结果对象（AnalysisWorkflowResult<T>），不依赖 WPF 控件，可独立测试。
- 新增 Test/Conoscope.Tests 测试项目，覆盖 workflow 状态判断、数据完整性校验和计算编排。
- ConoscopeWindow.AnalysisRibbon.cs 职责缩减为：按钮状态管理 + UI 反馈 + 结果窗口创建。
- 架构治理第二阶段：减法重构。
  - 抽出 FocusPointMeasurementService（Application/Analysis/），从 FocusPoint.cs 提取 ROI 圆形均值计算、坐标转换、测量构建等纯计算逻辑。
  - ConoscopeView.FocusPoint.cs 减少 125 行（1152→1027）。
  - ConoscopeView.Export.cs 精简：内联薄委托方法、合并重复的截面导出流程。
  - ConoscopeView.ReferenceAxis.cs 中 GetFullAzimuthAngle/GetPolarRadiusAngle 统一委托至 FocusPointMeasurementService，消除重复。
  - 新增 FocusPointMeasurementServiceTests / ConoscopeViewExportRulesTests 等测试用例，并补充版本一致性与 Application 层约束测试。
  - 测试发现修复：xUnit v3 需启用 `TestingPlatformDotnetTestSupport` 才能被 `dotnet test` 发现（MTP 模式）。
  - 架构治理第三/四阶段：内联 ConoscopeExportContextFactory 至 ConoscopeView.Export.cs，合并 ConoscopeAnalysisWorkflow 5 个 Record 方法为 RecordCapture，清理薄封装。

## [1.4.2.22] 2026.05.14
- 新增 Conoscope 帮助窗口，并在 Help 菜单和窗口页提供帮助入口，直接读取 README.md 与 CHANGELOG.md。
- 重写 README.md 为当前版本的用户帮助文档，覆盖主页快捷控制、关注点圆、参考图形、色域/对比度流程与旧窗口入口。
- 主分析流程统一为“当前活动 View 记录关注点批次数据 + 独立结果窗口展示”，色域与对比度结果从主界面拆分显示。
- 同步修正插件版本元数据，统一 Conoscope.csproj、manifest.json 与文档中的版本号。

## [1.4.2.2] 2026.04.28
- 代码重构：提取Conoscope/子目录，新增Layout/和Menus/子目录
- 新增ConoscopeModuleService模块服务，支持工作区标签页集成
- 新增DockLayoutManager布局管理器（AvalonDock布局持久化）
- 新增ConoscopeManager管理器（单例模式）
- 重构导出服务ConoscopeExportService，新增CieX/CieY/CieU/CieV通道支持
- 新增ConoscopeConfigWindow配置编辑窗口
- 新增布局菜单项（保存/应用/重置布局、面板切换）
- 菜单系统重构：ConoscopeMenuIBase基类统一管理锥光镜窗口菜单
- ExportChannel枚举扩展：新增CieX, CieY, CieU, CieV
- 项目引用更新：ColorVision.Solution替换ColorVision.UI

## [1.1.1.0] 2025.12.10
- 初始版本，基础锥光镜功能和模块
