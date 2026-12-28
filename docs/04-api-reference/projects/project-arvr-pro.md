---
knowledge_id: "projects.arvr-pro"
knowledge_type: "reference"
status: "current"
summary: "ARVRPro 项目入口、Socket 自动化、输出与历史结果查询；流程组、实例 Recipe 和 Demura 各有对应操作主题。"
aliases: ["现场数据库离线查看", "打开现场数据", "打开资料文件夹", "ArvrOfflineDataSource", "ARVR 历史原图删了还能看结果吗", "保存结果图会不会重复画标记", "ProjectARVRPro", "ResultImageFileCandidates", "SavedSourceImageFileName", "SavedResultImageFileName", "结果统计", "平均单侧运行时间", "平均全批次运行时间", "统计日期记忆", "CycleTimeStatisticsWindow", "ARVR 项目", "算法实证", "同图算法比对"]
code_paths: ["Projects/ProjectARVRPro/Offline/", "Projects/ProjectARVRPro/ARVRWindow.xaml", "Projects/ProjectARVRPro/TestResultViewWindow.xaml", "Projects/ProjectARVRPro/ThunderbirdSerialDebugWindow.xaml", "Projects/ProjectARVRPro/ARVRWindow.xaml.cs", "Projects/ProjectARVRPro/ARVRWindow.StatusBar.cs", "Projects/ProjectARVRPro/ArvrFlowBatchReceipt.cs", "Projects/ProjectARVRPro/FlowRuntimeEstimateCache.cs", "Projects/ProjectARVRPro/FlowRunningNodeTracker.cs", "Projects/ProjectARVRPro/ResultImagePresentation.cs", "Projects/ProjectARVRPro/ResultImageUploadMenu.cs", "Projects/ProjectARVRPro/ProjectARVRReuslt.cs", "Projects/ProjectARVRPro/ViewResultManager.cs", "Projects/ProjectARVRPro/Services/SocketControl.cs", "Projects/ProjectARVRPro/Services/SwitchGroupSocket.cs", "Projects/ProjectARVRPro/Services/RunAllSocket.cs", "Projects/ProjectARVRPro/Flow/ExternalImageSwitchNode.cs", "Projects/ProjectARVRPro/CycleTimeStatisticsWindow.xaml", "Projects/ProjectARVRPro/CycleTimeStatisticsWindow.xaml.cs", "Projects/ProjectARVRPro/ResultStatisticsTheme.xaml", "Projects/ProjectARVRPro/ResultStatistics.cs", "Projects/ProjectARVRPro/ResultTimeline.cs", "Projects/ProjectARVRPro/ProjectARVRProConfig.cs", "Projects/ProjectARVRPro/AlgorithmEvidence", "UI/ColorVision.ImageEditor/Algorithms/Evidence"]
related: ["projects.index","projects.arvr-pro-demo","projects.arvr-pro-protocol","projects.arvr-pro-processes","projects.arvr-pro-demura","projects.capabilities"]
---

# ProjectARVRPro

`Projects/ProjectARVRPro/` 是当前主力 AR/VR 专业测试项目包，运行时以 `ProjectARVRPro.dll` 加载。维护时优先看流程组、Socket 自动化、切图、Recipe 和输出格式。

排查整组取图、切图和流程耗时时，在反馈窗口选择“ARVRPro 测试与阶段耗时记录”和“ARVRPro 流程配置”。前者默认收集最近 7 天的本地结果库，后者脱敏后保留当前已保存的流程组、切图设置、相机覆盖参数与 Recipe。入包的新批次可附带请求结束时间前同会话键、同 SN 的步骤，包括请求起点前的步骤。旧批次的补充步骤按原库的 SN、流程结果 ID 边界和批次起止时间核对，仅收录无会话键的步骤。只有时间可供关联的旧批次沿用按时间收集。导出只读，结合节点、MQTT 和 Socket 记录归因。 [反馈诊断](../ui-components/ColorVision.UI.Desktop.md)

## 按任务查找

| 现场问题 | 第一检查点 |
| --- | --- |
| 项目包没出现 | `manifest.json`、`ProjectARVRPro.dll`、插件目录、主程序版本要求 |
| 配置流程、Recipe 或解析映射 | [流程组与解析配置](./project-arvr-pro-processes.md) |
| 初始化后没有下一步 | 当前 `ProcessGroup` 是否有启用的 `ProcessMeta` |
| 外部系统触发无反应 | [TCP 协议、请求字段与错误排查](./project-arvr-pro-protocol.md) |
| 切图失败 | `PictureSwitchConfig`、雷鸟串口、返回值和超时 |
| RunAll 只跑一部分 | `AllowTestFailures`、Flow 模板名、切图和预处理错误 |
| CSV 或 Socket 字段不对 | `UseLegacyARVROutput`、标准 CSV、Legacy 输出、客户 XLSX |
| AOI 流程卡住 | 主 Socket、外部切图节点的等待状态、`AOITestSwitchImageComplete` |
| Demura 烧录失败 | [PG 连接、GECS 指令及烧录诊断](./project-arvr-pro-demura.md) |
| 重启后配置丢失 | `%APPDATA%/ColorVision/Config/ProjectARVRProProcessGroups.json` 和 Recipe 配置；升级时核对旧共享文件迁移日志 |

状态栏右侧依次打开物理相机管理（需管理权限）、Socket 连接管理器、文件管理和图像保存目录。悬停 Socket 图标查看服务状态与监听地址，未启用时仍可进入管理器。宿主未提供文件管理时，文件夹图标打开结果输出目录。中间的图像摘要只跟随本窗口，点击可查看详情，有文件路径时可定位原图。

结果工具栏的“缓存管理”显示进程缓存并标记本窗口的截图缓存。可释放当前窗口或全部缓存，已保存文件与在用帧受保护。结果图片按数据库路径命中缓存时无需原文件仍在磁盘。 [缓存与图像读取](../engine-components/ColorVision.FileIO.md)

## 项目边界和版本

| 入口 | 通信方式 | 流程组织 | 典型风险 |
| --- | --- | --- | --- |
| Pro JSON | JSON `EventName` | `ProcessGroup` + `ProcessMeta` | 切图回执、Legacy 输出、控制连接归属 |
| Pro LUX | 文本命令 | 活动流程组 + `SocketCode` | 文本返码、客户命令映射 |

客户项目判定逻辑应留在 `Projects/ProjectARVRPro/Process/` 和 Recipe 体系里，不要回写到 Engine 通用模板或 UI 基础库。手工维护项目 `ProjectARVRPro.csproj` 的 `VersionPrefix`；打包器从主 DLL 的文件版本生成 manifest 版本，不手工同步 `manifest.json`。最低宿主要求读取 manifest 的 `requires`。

使用 LUX 文本协议时，将“通信 → 服务设置”的解析模式设为 `Text`，再在“流程处理配置 → 其他配置”填写设备号和 VID 参数，在流程组填写 `SocketCode`。设备号用于生成回包前缀。使用 ARVRPro JSON 协议时选择 `Json`。 [LUX TCP 协议](./project-lux-protocol.md)

`T0000` 可在窗口创建前回握手。`T0001` 和 `T0031` 通过后台实例测量，窗口已打开时显示状态与耗时，并在测量期间锁定测试和配置。 [单次 VID 测量](./project-arvr-pro-protocol.md#单次-vid-测量)

协议入口位于 `Services/LuxSocketDispatcher.cs`，设备调用位于 `Services/LuxDeviceMeasurements.cs`，单流程适配位于 `ARVRWindow.Lux.cs`。

## 主链路

外部系统发送 `ProjectARVRInit`，或用户在窗口输入 SN 后，`ARVRWindow` 选择当前 `ProcessGroup` 并找到下一个启用的 `ProcessMeta`。步骤启用 `PictureSwitchConfig` 时先切图，再运行绑定的 FlowEngine 模板。该次启动选定的处理实例通过 `IProcess.Execute(ctx)` 读取 Engine 结果并应用自身 Recipe，最后写入 `ObjectiveTestResult`，按配置保存 SQLite、CSV、Legacy CSV、客户 XLSX，并通过 Socket 返回下一步或最终结果。

上方“测试”按钮在单流程实际运行时显示“停止”，启动准备和结果收尾期间暂不可点击。手动停止只取消本批次的令牌，仍等待该批次的 `FlowEngineRun.Completion`。停止生效时，本次运行按 `Canceled` 收尾，即使启用 `AllowTestFailures` 也不再发送下一项 `SwitchPG`。若引擎已提交结果，延迟送达的通知保留原终态，同一次运行只收尾一次。实际执行失败仍按 `AllowTestFailures` 决定是否继续。“一键执行”期间上方按钮不提供停止操作。工站准备、执行及收尾期间拒绝起点直接启动。空闲时由起点命令启动的图也可用此按钮停止，停止操作只绑定当时的运行。

节点诊断由 `FlowNodeExecutionRecorder` 按运行编号收尾，旧流程的迟到事件不能关闭新一轮。新批次启动前会收尾停止流程的残留记录。诊断落库超时或失败记日志，操作员可继续启动下一轮。

单步和一键执行共用 `ViewResultManagerConfig.CreateFlowCode`。按 `CodeUseSN` 拼接 SN 与 `CodeDateFormat` 时间部分，规范为 Windows 文件名片段，再加 16 位随机十六进制后缀。设置页拒绝保存空白时间格式，旧空配置加载时使用 `yyyyMMdd'T'HHmmss.fffffff`。预处理、Flow、算法、解析、回调和诊断与 MySQL 批次共用 `Code`，MySQL 保留 `idx_code` 唯一索引。

`BatchResultMasterDao.InsertForFlow` 创建批次并捕获 MySQL 连接，`StartMeasurementAsync` 在派发节点前绑定该批次。终态按批次 ID 和 `Code` 匹配，只更新状态、耗时与结果。后处理按批次读取主记录、明细和采集图并回填尺寸。数据库不可读或批次缺失时报告失败。

“ARVR结果查看”后处理沿用 Engine 批次的原库。SQLite 已存结果只有数据库来源、批次 ID、Code 和流程名都匹配时才可直接复用。来源由服务器、端口和库名生成，不含凭据。新重放的步骤、压缩正文和摘要在同一事务写入。同一原始流程重复打开时复用已存结果，重放不计入完成批次统计。旧记录缺少来源时从能够确认的原库重新解析。主窗口和结果统计的“流程结果查询”继续核对 MySQL 批次的来源与身份。“流程分析”按本地 `BatchId + Code` 读取 `FlowNodeRecords.db`。清空 MySQL 后仍可查看留存的诊断。旧结果缺少 Code 时，以同一批次 ID 下唯一匹配产品 SN 或 `SN_` 前缀的运行编号打开，缺失或歧义会提示。

项目结果列表的删除命令在确认后按选中步骤记录的身份删除该条 SQLite 结果。整轮判定记录、Engine MySQL 批次和已导出的文件各有独立的管理入口。

宿主提供 `QueueFlowRunAsync` 时，成功流程的 SQLite 诊断记录在后台收尾，生产批次和结果仍按原顺序保存。诊断队列积累到四轮时，最多等待最早一轮 5 秒，超时后后台仍继续写入。结果页和节拍统计里的“流程分析”会先等待选中批次的诊断写入，超时可稍后重试。`ARVRFlowPhaseTiming` 的 `FlowDiagnosticsDeferred=True` 表示 `FlowRunRecordMs`、`NodeRecorderFlushMs` 记录入队耗时。实际写入结果见同一序列号和批次的 `ARVRFlowDiagnosticsCompletion`，节拍上等待诊断队列的时间单独记录为 `FlowDiagnosticsBackpressureMs`。

`ARVRFlowPhaseTiming.ResultSqliteWrites` 分别记录明细、整组汇总和完成时间的保存阶段。`GateWaitMs` 是本进程的数据库维护锁等待，`BeginMs` 包含 SQLite 开启事务时的等待，`RowMs` 是字段写入，`CompressionMs` 和 `PayloadMs` 分别是 GZip 压缩与 BLOB 写入。整组汇总的 JSON 序列化也计入 `CompressionMs`，`PrepareMs` 记录批次元数据的准备耗时。`CommitMs` 记录显式提交。完成时间使用单条语句，隐式提交计入 `RowMs`。明细的 `PublicationMs` 包含提交后的列表检查和同步界面回调。未取得耗时的阶段为空，`Succeeded` 记录保存调用的结果。

## 界面主题

“空间不足时自动清理”默认关闭。启用后按各输出盘的剩余空间下限检查，默认 100 GiB。`ResultStorageSpaceManager` 按实际写入的结果、图像或客户报表目录，从旧到新删除已识别的导出文件，达到阈值即停止。原始采集、数据库、快捷方式目标、未知文件、当前 SN、在途输出和当天汇总受保护。清理后 SQLite 历史仍在，历史图像需核对候选文件。

清理仅支持本地磁盘目录，跳过根目录、符号链接、联接和挂载点。阈值不小于总容量时跳过。占用、权限或容量不足等问题见清理日志，保存按原错误处理继续。CSV/XLSX 保存完成后才发送最终响应，保存期间拒绝下一轮初始化与启动。

标准 CSV、旧版兼容 CSV、历史和明细 CSV 均在同目录完成暂存后再发布。写入或替换失败时，已有同名报表保留。

金星 1.0 抽检报表按项目和日期追加到 `yyyy-M-dTestResults+{项目名}.xlsx`。同一 Windows 会话中的多个进程按日报绝对路径协调写入。每次持锁读取最新工作簿、追加并原子替换，等待超过 30 秒报告超时。新内容先写入同目录暂存文件，写入并关闭成功后才替换日报。写入或替换失败时保留原日报，暂存文件按失败路径清理。

底部“设置”进入“检测设置”，结果栏齿轮进入“结果保存”，均打开“模组检测设置”。“结果保存”设置结果目录、CSV、兼容格式、客户报表和编号。“图像保存”默认跟随结果输出目录，关闭“跟随结果输出目录”后可单独选择图像目录。日期和 SN 子目录规则沿用现有设置，留空时使用结果输出目录。在流程处理配置中点击“连接与切屏”，可设置串口参数并手动切屏。

检测结果有原图路径时才保存快捷方式。写入并核对链接指向本次原图后，才替换同名快捷方式。准备目录、写入或替换失败时，日志记录流程、SN 和图像保存目录。已解析的测量判定和结果图标记仍可查看。

`Ctrl+F` 搜索设置，`Esc` 清空。可用原图格式取决于源图的 BMP 支持。

“图像保存”按通道配置命名，旧配置沿用原命名。标记图默认 `{FlowName}`，原图默认 `{FlowName}_source`。可选 PNG 格式，例如 `White51_Test.png`。模板支持固定文字、`{FlowName}`（流程模板名）和 `{SN}`（序列号）。路径与本次输入图冲突时（含目录联接或符号链接）追加通道后缀。标记图和原图重名时给原图追加 `_source`。重测可覆盖上次导出。

启用“标记图使用热力图底图”后，按输出灰度范围生成 Jet 底图并叠加标记。仍保存一张同名、同格式、同尺寸标记图，`HeatmapMs` 记录额外处理耗时。

用 `BatchId` 和 `ResultId` 关联同一次后台图像保存的日志。核对连续生产时的节拍，查看发起与结束时的在途数量，以及最后一次导出何时完成。各层的总耗时包含各自子段。

- `ARVRImageSnapshotTiming` 记录 UI 捕获的 `CaptureMs`。随后 `ImageSnapshotExportTiming` 将 `QueueMs` 中的工作槽等待和渲染线程等待分别记为 `EncodeSlotWaitMs`、`StaWaitMs`。从提交编码到编码回调启动的 `EncodeDispatchWaitMs` 已包含在 `EncodeWriteMs`。未进入的等待阶段为 0。准备成功时 `PixelAlignedRgb48Png` 表示是否使用全尺寸 RGB48 对齐路径。`AdaptivePng=True` 表示大尺寸带标记结果图通过透明度及压缩采样检查并采用了快速无损 PNG 编码，解码像素、DPI 及 ColorVision 显示记录沿用原有结果图约定。
- `ARVRImagePublicationTiming` 记录空间检查 `StorageWaitMs`、后台处理 `SnapshotPipelineMs`、正式文件替换和暂存清理 `FilePublishMs`、结果路径回写 `ResultPathPersistMs`。`TotalMs` 从 UI 捕获之后的导出提交计至任务结束。结合发布标志和 `PathUpdateStatus` 区分正式文件落盘与路径回写完成。

全尺寸和半尺寸的大幅 RGB48 标记图都可使用快速 PNG 编码，压缩样本较密集的半尺寸结果图使用 WPF 编码。`HalfPrescaledRgb48=True` 表示底图逐像素对齐且宽高可精确减半，WPF 先缩放底图再叠加原有标记。

设置逐项自动保存，文字和数字在结束输入时提交。无效值标红，保存失败恢复该项运行值并可重试。关窗时确认是否放弃未保存项。恢复默认经确认一次写入。未编辑项、雷鸟参数及旧文本路径保留，在途导出沿用启动时的设置。

执行状态栏显示当前节点与整数毫秒耗时。“详情”可复制完整错误、流程名和精确耗时，并查看历史估计。错误保留至后续执行更新。界面的“流程执行完成”只表示 Flow 完成，产品判定以 PASS/FAIL 结果为准。

完成记录的结果标题显示该条记录的时间，缺少时间时显示 `-`。选中失败、超时或取消的检测记录时，右侧结果区显示该记录的流程、SN、时间和可复制的失败详情，历史记录也适用。流程超时尝试以失败保存。重试成功时，整轮仍按原判定规则汇总。点阵未识别到完整网格时，界面会解释识别失败并保留原始错误。后续步骤执行完成后，悬停在红色步骤上仍可查看该步骤的异常提示。

“正在执行”列出尚未结束的并行节点。重叠执行的同一节点全部结束后才移除，悬停和详情可看完整列表。上一轮迟到事件不改变当前状态。

页面使用动态画刷，结果、连接和图像标记保留业务色含义。 [ColorVision.Themes](../ui-components/ColorVision.Themes.md)

## 长期运行与结果视图刷新

主窗口实时最多保留最近 1,000 条，列表淘汰不删除 SQLite 或在途导出的结果。手动历史查询仍按配置数量，恢复实时追加后重新限量。

在主窗口结果表用鼠标左键拖动列头可改变列顺序，例如将 `SN` 拖到第一列。关闭模组检测窗口时保存列顺序，重新打开时恢复。已有配置缺少列顺序时沿用默认布局，升级新增的列追加在已保存列之后。

`ARVRFlowPhaseTiming` 的待快照数和未结束导出数都不能视为实际并发编码数。排查短时卡顿优先看 `FlowPerformanceSample` 的窗口 GC 停顿，进程累计百分比会稀释短时事件。页面错误数包含软缺页，需独立证据区分磁盘换页。

结果工具栏的“视图刷新管理”汇总已接入的 `AutoRefreshView` 开关，同类设备合并显示并列出影响范围。

逐项调整或“一键关闭全部刷新”后点击“确定并保存”才生效，取消或保存失败恢复原状态。只有已加载且仍开启的项目计入运行警示。关闭自动刷新保留视图与查询配置。

## 关键目录和配置

| 目录/文件 | 作用 |
| --- | --- |
| `ARVRWindow.xaml.cs` | 主窗口、初始化、单步执行、RunAll、结果完成 |
| `ProjectARVRProConfig.cs` | 全局运行配置，例如 SN、重试、失败策略 |
| `Process/` | `IProcess`、流程组、流程步骤、各测试项解析 |
| `Recipe/` | 限值和 `y = Kx + B` 修正 |
| `Services/SocketControl.cs` | `ProjectARVRInit`、`SwitchPGCompleted` 等 JSON handler |
| `Services/RunAllSocket.cs` | Socket 触发一键执行 |
| `Services/SwitchGroupSocket.cs` | 外部切换流程组 |
| `Flow/ExternalImageSwitchNode.cs` | 向外部 Client 请求切图并等待完成确认的本地节点 |
| `ObjectiveTestResult.cs` | 聚合结果模型 |
| `ViewResultManager.cs` | 本地结果、SQLite、CSV 和输出配置 |
| `TestResultViewWindow.xaml.cs` | 结果查看和导出 |

步骤、解析映射、Recipe 和配置迁移见[流程与解析配置](./project-arvr-pro-processes.md)。

## Socket 自动化

JSON 请求、切图确认、最终结果和并发边界见 [TCP 通讯协议](./project-arvr-pro-protocol.md)。可运行的客户端见 [Integration Demo](./project-arvr-pro-integration-demo.md)。

## 输出和兼容

标准 CSV 为七列，文本按规则转义，数值用小数点。批量横向 CSV 用首条有指标的记录定列。`UseLegacyARVROutput` 影响 CSV 和 Socket `ProjectARVRResult.Data`，改字段前先确认客户格式。

Socket 保留产品 SN 原值，用于显示、回传和汇总 CSV 内容。汇总 CSV 文件名另行规范化。自动保存同名文件时递增编号，手动另存为可替换所选文件。

畸变默认同时输出 `DistortionTestResult` 和 `DistortionTestResults["Distortion"]`。光学中心默认同时输出 `OpticCenterTestResult` 和 `OpticCenterTestResults["Optical_Center"]`，详见[对接协议](./project-arvr-pro-protocol.md)。嵌套畸变结果的属性和测试项 `Name` 都是 `OpticDistortion`。Engine 映射算法原始字段 `Optic_Distortion`。`DistortionTestResult` 也可读取历史项目结果中的 `Optic_Distortion`，并优先采用非空的 `OpticDistortion`。

W255 和 `LuminanceChromaticityTestResults[配置 Key]` 输出 `ColorUniformity` 和 `ColorCenterRmsToD65`。D65 指标对色度修正后的有效 POI 等权计算，独立于 `PoiAnalysis` 的均匀性结果，再应用本项 Recipe 的 K/B 和非零限值。上下限默认 `0`，表示不限。缺少有效 POI 时记录警告并保留默认测试项。Key 为 `White` 时同步到 W255 兼容结果。公式和样本边界见 [CVCIE POI 结果数值](../engine-components/cvcie-results.md#色彩中心与-d65-rms)。

## 历史结果图回退与持久化

历史记录的原始图像不在原路径时，继续尝试已保存的图像。`Projects/ProjectARVRPro/ResultImagePresentation.cs` 按下列顺序检查并打开候选图，跳过重复路径。打开任务报告解码失败时立即检查下一候选。打开器迟迟未发布图像时，每个候选最多等待 30 秒。用户切换选择会取消当前请求。

| 顺序 | 字段/条件 | 显示规则 |
| --- | --- | --- |
| 1 | 原始 `FileName` | 打开原图并按历史结果重新绘制 overlay |
| 2 | `SavedSourceImageFileName` | 打开保存的原位深原图并重新绘制 overlay |
| 3 | `SavedResultImageFileName` | 直接显示已经含标记的结果图，`RequiresOverlayRendering=false`，不能重复绘制 overlay |
| 4 | 候选均不可用，但能确认结果宽高 | 使用相同尺寸的白色画布承载历史标记 |
| 5 | 候选均不可用且尺寸未知 | 清除旧底图并记录失败，不能继续显示上一条结果的图 |

`ARVRWindow.xaml.cs` 负责实际加载、请求版本仲裁和 `RenderResultImage` / `ShowSavedResultImage` 分流。选中结果时先记录三个图片路径。每张候选图的存在性检查在后台执行，当前候选缺失或打开失败时才检查下一张。快速切换时，已取消的请求等正在执行的文件检查返回后即停止，随后处理当前选择。两个保存路径是 `ProjectARVRReuslt` 的可空列；`ViewResultManager` 通过现有 `CodeFirst.InitTables<ProjectARVRReuslt, ObjectiveTestResultRecord>()` 为旧库补列，不能要求用户删库或手工编辑 SQLite。旧磁盘 PNG 不会被自动扫描回填；只有实际成功导出的通道才更新对应路径。

内置解析器复用当前批次已经读到的图像尺寸，需要时仍回查数据库兼容外部解析器和历史缺失值。查不到宽高仍可保存结果。实现见 `IProcessExecutionContext` 和 `ViewResultManager.Save`。

在主窗口历史记录或本机 PG 明细上右键，选 **上传原图并分享（公开 24 小时）**。请先确认允许外发。悬停可核对路径，点击后只上传该行原图，原图缺失时使用无标记备用图。仅有标记图、缓存与磁盘版本不符或文件已变化时不上传。云盘忙时自动排队接续。完成后在云盘的文件所在行复制链接。离线资料窗口不提供此命令。

在主窗口结果工具栏、右键菜单或本机 PG 明细打开“算法实证”。项目包需与宿主 Engine、FileIO、图像编辑器和云盘组件配套。现场资料只读窗口不开放该功能。历史图按照原图、无标记备用图的顺序读取，跳过缺图。也可拖入本地图像或用 Ctrl+O 多选。

1. 选择算法类别。先按已记录的流程类型归类，类型无法识别时按名称匹配。顶部报错数来自当前历史查询快照。流程名称按报错数降序列出。可指定名称，或按 Ctrl+F 搜索流程名、SN、文件名和错误信息。多个关键词用空格分隔。左侧数字随筛选更新。
2. “报错”包含流程失败和超时，排除主动取消。F8 和 Shift+F8 跳到下一条或上一条报错，详情可复制。“NG”仅筛选已完成且检测不合格的记录。“全部”包含该范围内的所有状态。
3. 勾选算法后用 F5 验证当前图像，或用 Shift+F5 按顺序验证筛选列表。Esc 请求停止，保留已完成的结果。点击列表可回看同图对比，分别开关叠图。
4. “验证异常”可按具体算法筛选拒绝或调用失败的图像，另列读取或验证失败。调整参数或勾选后保留上次异常的筛选范围，便于只重试这些图像。切换算法类别会清空列表中的实证状态，导出报告仍保留本次窗口的运行记录。

发光区可比 RobustV2、经典兼容和服务端 AA。以首个有效四角为基准，显示各算法对应角点欧氏距离的最大值（px），仅用于目视比较。十字 RGB 显示逐点 R-G/B-G 及覆盖、饱和信息。点阵畸变可比本地 GridV2 和服务端旧版本，各用自己的参数。如果两版公式或点位不同，应分别读原值。

AA 与旧版畸变通过 `ServiceAlgorithmLocator` 从本机主服务 `CVMainService_x64` 的 `plugin/Algorithm` 目录定位 `CV_algorithm.dll`，实证还可回退到已注册的 `CVMainService_dev`。未找到插件时服务端选项禁用，本地算法仍可用。需配套 `opencv_world401.dll` 和 VC++ 运行库。默认使用**参考参数（非历史参数）**，可选模板或导入 JSON。报告记录库路径、SHA256、实际参数及原始结果。只接受 8/16 位 Gray/BGR，BGRA 去 alpha，浮点图不自动缩放。不输出调试图、不请求设备或改写 POI、历史结果。

本地 AA 对照会在加载原生库前检查参数。若提供 `aaLocationWay`，须使用整数。方式 `2` 还须提供正整数 `Ar_V1.resize_scale`。遇到相关提示时，请核对模板或导入文件中的参数，保留与库版本匹配的完整 `Ar_V1` 配置。方式 `0` 和 `1` 不要求这组缩放参数。

同一路径的算法库在进程内复用，每次计算独立创建并释放算法句柄。换图不触发计算。更换算法或参数后需重新验证。失败、缺库或无效几何不叠加，迟到结果不画到新图。原生 DLL 崩溃可终止宿主，主服务应安装可信且匹配的库。算法接受状态不能作为客户产品判定。

“导出报告”包含本次窗口已处理的样本、来源、算法身份、参数、错误和缺图清单，不重新采集或写库。“快速上传并分享”只上传当前实际读取的原图并生成 24 小时公开链接。“加入队列”留待手动上传，详见[云盘传输](../../02-developer-guide/backend/file-transfer.md)。

## 结果统计与查询记忆

### 启动准备与预计时间

“上次执行 / 预计剩余时间”按同一窗口、同名称和相同内容的已完成模板估算，不查询历史库。缓存未命中先显示实际经过时间；估计不参与稳定等待、判定、超时或保存。

圆环显示启用步骤顺序与运行进度，未知耗时使用旋转弧。完成、失败和停止使用各自状态，后续未执行的步骤仍保持原状。

双击步骤或按 Enter 编辑模板，右键“编辑配置”进入该 `ProcessMeta` 的 Recipe/Process/切图。执行、切图等待和导出期间配置入口禁用。

### 统计口径与阶段归因

在结果统计页签旁勾选“L/R 联合统计”，首页即显示全批次指标，并可打开“全批次记录”。只配对相邻、主体 SN 相同的 L→R 完整记录。本机开关存于 `CycleTimeStatisticsWindowConfig`，离线开关只在当前窗口生效。

首页可切换累计或每小时产量。小时产量按结束时间归入 `[整点, 下一整点)` 并包含 PASS 和 FAIL，平均 CT 只按实际完成批次计算。空小时产量为 0，CT 留空。“全部”仍按月汇总。切换统计图只重绘现有查询结果。

点顶部数据源名称，在资源管理器中选中当前读取的数据库。本机定位到运行库，现场窗口定位到只读副本。点“打开现场数据”旁的箭头可复制数据库路径，现场窗口还可用“定位原始资料”找到原 ZIP 或导入时选定的源库。

用“打开现场数据”（Ctrl+O）选择反馈 ZIP 或 `ProjectARVRPro.db`。下拉菜单的“从文件夹导入”接受直接或通过 `Database` 子目录包含该库的文件夹。也可将单个文件或文件夹拖入窗口。`ArvrOfflineDataSource` 从副本读取可用的配套库，数据库文件或目录导入包含已提交 WAL。

现场窗口的“最新”和“重置”按各页数据定位，批次取最近完成批次（兼容旧库未标记完成的记录），流程取最近流程。仅有流程记录时直接打开流程查询。本机仍以当天为准。流程查询无结果时，“查看全部日期”保留流程名和结果筛选。

导入失败或最后一个使用副本的窗口关闭且未完成的读取、导出结束后，程序自动回收本次副本。遇到异常退出或持续占用，可用“清理副本”查看预计释放空间，确认后清理不限日期的闲置副本及遗留空目录。正在使用的副本、原 ZIP、源数据库和聚合资料保留。文件缓存管理的“现场数据副本”仍按所选保留期清理。

同一设备的多次反馈可用 `Scripts/merge_feedback.py` 手动聚合，以扩展可查询的历史范围。需要 Python 3.11 或更新版本，仅使用标准库。从仓库根目录运行 `py .\Scripts\merge_feedback.py "D:\Feedback\<机器名>"` 只预览；需要生成或更新时手动加 `--apply`。`--feedback-id <原始 feedbackId>` 可重复使用以选择部分反馈。脚本核对 `SystemInfo.txt` / 反馈元数据中的机器名与设备目录名，以原始 `feedbackId` 识别来源，按 `serverReceivedAt`、旧 `createdAt`、目录时间依次确定快照顺序，不使用文件修改时间，也不使用反馈上传客户端的版本代替采集时主程序版本。接收反馈、启动程序和打开统计窗口均不会触发聚合。

执行后在设备目录下建立 `_aggregate`：`Sources/<feedbackId>/` 保存各次日志、配置和导出说明；`versions/<版本>/Database/` 保存结果、节点、Socket 和 MQTT 的聚合只读资料；`aggregate.json` 指向最近完整发布的版本，记录原 ZIP 路径、SHA-256、接收时间、各库导出范围及去重计数。原反馈文件不改写。重复行保留原编号，先核对运行身份，通常选用较晚接收的快照。同一 ARVR 批次同时有明确已完成与未完成的快照时，采用已完成版本并保留两份反馈的来源关联。匹配行中已知的会话键随聚合保留，两个已知键不同时作为身份冲突停止。同 SN 的不同执行不按 SN 合并，缺失的新字段不编造值。每行保留来源关联，原始正文可追溯到原包。编号对应的身份不同、字段类型不兼容、导出失败或已导入原包发生变化时停止，不自动重新编号、跨机器拼接或覆盖旧聚合。较早无结果库的反馈仍保存日志，但无法补出不存在的结果记录；各库时间覆盖仍须查看清单，不能把区间并集视为无缺口的连续数据。

重复执行只导入尚未合并的反馈。更新先准备并校验独立版本，再替换清单指针。`.pending_*` 仅供排查，已发布版本会保留并占用磁盘。用“从文件夹导入”选择 `_aggregate`，或用“打开现场数据”选定某个版本的 `Database/ProjectARVRPro.db`。窗口读取打开时选定的副本。

离线窗口复用整轮结果、PG 明细、时间轴与导出。提供 Socket 或 MQTT 库时，选中一轮后可在“批次记录”表头打开“本轮相关消息”。按本轮前后各 1 秒筛选候选消息，必须结合 SN、MsgID 和连接地址核对。MQTT 列表显示命中窗口的一侧，两侧均命中时显示请求时间，选中记录可核对两侧时间。PG 明细右键的“流程分析”在配套节点库使用 `BatchId + Code`，旧记录缺少 Code 时沿用唯一 SN 匹配。节点历史、消息正文和流程切换仍限定同一数据源。离线窗口禁止清除业务记录、查询批次 MySQL 或打开现场绝对图片路径。各库是独立导出快照，缺库或缺记录不表示现场没有执行，反馈不含原图。

离线库兼容旧 TEXT 和 gzip。可选阶段字段缺失显示不可用，缺少必要表或关联字段则拒绝打开并说明原因。初始化只读，无需补列或建索引。

本机旧库首次打开时自动补齐列和索引并保留原记录，大库可能打开较慢。多个实例打开同一个库时，SQLite 写事务会串行检查和升级表结构。升级失败时整笔回滚，下次打开可以重试。统计首页的单侧汇总和趋势共用一个已提交数据快照，查询可与本机 WAL 写入并行。批次记录的总条数、页码和列表也取自同一快照。请求超出最后一页时，显示最后一页的记录。离线资料保持只读。

批次收尾时将当前判定、正文和完成状态一起写入 SQLite，保留该批次的原开始时间。首笔摘要保存失败时，收尾可用仍在库且会话键与 SN 匹配的最后步骤完成摘要。已取得记录 ID 的摘要被清理后保持删除。整笔写入失败时，历史仍标为未完成，旧摘要不会计入完成批次统计。

新检测的批次摘要和每个流程步骤首次写入 SQLite 时共用同一个 `ObjectiveSessionKey`。历史明细、统计和 CSV 按会话键及 SN 关联，即使同 SN 在不同进程中同时运行、步骤 ID 交错也能区分。旧批次继续用原 ID 或时间规则，只关联无会话键的步骤。已有历史的未知归属保留原状。

按保留月份清理 ARVRPro SQLite 时，会保留仍属已保留批次的较早步骤。新批次按会话键及 SN 核对，旧批次按清理前的流程结果 ID 范围核对。只有过期旧批次保留原批次 ID、SN 和最后流程结果 ID 作为归属边界；查询使用最近的有效旧边界。缺失或非正的流程结果 ID 不会覆盖该边界。截止时间起的流程均保留。边界不出现在批次列表或产量中，全部清理时也会删除。反馈仅附带本次涉及的 SN 边界。旧版本已删除的边界无法恢复。

在批次记录或全批次记录选中一轮，下方时间轴用相同的起止区间展示各流程，悬停阶段可查耗时。右键流程明细可打开“流程分析”或测试结果；离线资料中的本机文件位置和 MySQL 查询入口不可用。

联合统计只读结果库。全局记录按 ID 相邻、均已最终化、SN 主体相同且后缀依次为 `_L_HHmmss` 和 `_R_HHmmss` 的两条记录组成全批次。单侧记录均保留在“批次记录”。全批次仅在两侧均 PASS 时为 PASS，按 R 最终化时间归入所选周期。跨期时也按 R 的实际前一条记录确认配对，允许 L 在范围外完成。

全批次 CT 从 L 收到 Init 并创建记录，到 R 结果最终化，包含两侧 CT 和 L 完成到 R Init 的等待。全批次时间轴标出 L Init、L 完成、R Init、R 完成。联合视图仍保留单侧指标，趋势切换为全批次口径。

首页的“平均单侧运行时间（不含 PG）”按批次明细的归属规则汇总每条最终化批次的 `RunTime`，再按所选周期取平均。旧批次无有效结果 ID 区间时，步骤数和运行时间都按同 SN 的批次起止时间回退，已有的最后步骤 ID 仍作为上限，只关联无会话键的步骤。“平均全批次运行时间（不含 PG）”先合计每个完整 L/R 配对的左右流程运行时间，再按全批次取平均。运行时间仅包含流程实际执行，不包含 PG 应答、切图与准备、执行后处理或 L→R 等待。无关联流程记录的单侧批次或任一侧缺记录的全批次不计入平均值，无可用样本时显示 `-`。

整组 CT 是 `ObjectiveTestResult.SessionStartTime` 到结果记录最终化的墙钟时间。统计界面中的“PG→执行结束”累计各步从 `SwitchPG` 发送到流程执行结束的耗时，仅在各步边界都位于整组范围内且周期互不重叠时显示。该耗时包含 PG 应答、启动准备和流程执行，不能再与绿色执行时间相加。整组 CT 减去这些 PG 周期后，才是执行结束后的结果处理、保存与无法归因空档。后台结果图导出可与后续流程重叠，也不能仅凭单张导出耗时推断其占用了同等 CT。

新记录在 `ProjectARVRReuslt` 的可空阶段时间字段中保存精确边界；本机运行库通过现有 CodeFirst 初始化自动补列，离线资料只读映射可用字段：

| 时间段 | 字段边界 | 时间轴含义 |
| --- | --- | --- |
| PG 应答（PG 周期子段） | `SwitchRequestedAt` → `SwitchAcknowledgedAt` | 发出 `SwitchPG` 到 ARVR 在 UI 线程处理 `SwitchPGCompleted`；包含接收后的存储、派发和 UI 调度，不是物理 PG 单独计时；RunAll 可为空 |
| 流程准备 | `SwitchAcknowledgedAt` → `PictureSwitchStartedAt` | 确认后选择/刷新模板、捕获运行上下文和读取运行内预计时间缓存；缺任一边界时保持未归因 |
| 本地切图/稳定 | `PictureSwitchStartedAt` → `PictureSwitchCompletedAt` | `PictureSwitchService` 调用和配置的稳定等待 |
| 预处理/准备 | `PictureSwitchCompletedAt` → `PreProcessingCompletedAt` | Flow 启动前预处理；边界间没有记录的部分仍显示为未归因 |
| 流程执行 | `FlowStartedAt` → `FlowCompletedAt` | 与流程运行 stopwatch 对应的主执行段 |
| 执行后处理/保存 | `FlowCompletedAt` → `ResultProcessingCompletedAt` | 流程收尾、客户结果读取与解析、结果记录保存；旧日志不能把整段等同于纯解析耗时 |

`ARVRFlowPhaseTiming` 用 `SN + Model + BatchId` 关联耗时。`FlowFinalizeMs` 已包含运行记录、批次回写和节点刷新，不应与子段重复相加。数据库慢调用对照 `DatabaseCommandTiming` 区分打开连接和 SQL；核对阶段终点是否落盘再分析时间轴。

`ResultImageDimensionsFromProcessCache` 为 `false` 时，保存可能因兼容回退再查 MySQL，可结合 `ViewResultSaveMs` 及图像尺寸定位。

支持批次传递的宿主在流程启动前把已插入的批次 ID 交给本轮动作。本地相机、本地校正及使用 `LocalFlowResultPersistence` 的节点用该 ID 写入结果。旧入口、批次编号或数据库连接不匹配，以及插入后经过本进程 MySQL 维护的情况，沿用按编号查询。动作携带的批次信息只在本进程内使用。

成功流程的批次终态在后台回写，解析器等待回写结束后再读取批次。回写和结果收尾期间，新测试返回忙碌。操作员关闭窗口时，当前步骤先完成回写、解析和结果保存，再关闭窗口，后续步骤停止启动。宿主强制退出时会等待已开始的 MySQL 写入结束。`BatchFinalizeMs` 包含任务调度和恢复处理的等待，`DatabaseCommandTiming` 继续单独记录连接与 SQL 执行。

启动阶段的字段以 `ARVRWindow.xaml.cs` 中 `ARVRFlowPhaseTiming` 为准。`StartupWorkMs` 可能省略单步方法进入之前的步骤选择。`RefreshTotalMs` 已包含服务发送、解绑、图加载和事件挂接。`BatchCreateMs`、`NodeRecorderStartMs` 属于 `FlowMs`，不计入启动段。服务发送时间不能用来估算设备应答。

原始回包到业务派发应结合宿主的 [Socket 计时](../ui-components/ColorVision.SocketProtocol.md#回包派发与界面刷新计时)，不能把消息列表后台排队时间重复计入 PG 或 CT。

`ARVRSwitchDispatchTiming` 通过 `MsgID` 和 `SerialNumber` 对照 `SwitchPGCompleted` 的 Socket 日志。`DispatcherQueueMs` 统计请求派发到 UI 回调开始的等待，`DispatcherCallbackMs` 统计 UI 回调返回前的同步工作。后续异步启动使用 `ARVRFlowPhaseTiming` 分析。`BatchIdBeforeDispatch` 对应回调进入时窗口持有的流程结果，窗口尚无流程结果时为空。

旧记录没有上述阶段字段时，时间轴只用 `CreateTime - RunTime` 推算流程执行段，并把剩余部分明确显示为“未归因间隔”；旧数据不能事后可靠拆分切图、预处理和结果保存。任何缺失、逆序或超出整组范围的阶段边界都不能被强行归类。

- 本机统计在程序启动后首次打开时默认“按天／今天”。同一次程序运行中关闭、重新打开窗口，保留当前标签、周期、日期和筛选条件。
- 查询条件只保存在运行内的 `ProjectARVRProConfig.ResultStatisticsWindowState`（`[JsonIgnore]`）。历史结果保存在结果库。
- 手动切换仍支持按天、按周、按月和全部。按天使用所选日期的 `00:00` 到次日 `00:00`，按周使用周一到下周一，按月使用月初到下月初，统一为包含起点、不含终点的区间；不是滚动 24 小时或最近 7 天。
- “今天／本周／本月”返回当前周期并保留筛选，“全部”隐藏日期导航。“重置”清空筛选。SN 和流程名按字面子串匹配，`_`、`%` 作为普通字符。
- 首页与批次记录按整组结束时间统计，流程查询使用流程 `CreateTime`。跨午夜的整组记录归入完成日。流程查询的条数和分页来自同一数据库快照，若清理使当前请求超过末页，界面直接显示仍存在的末页。

## 验收

| 验收项 | 通过标准 |
| --- | --- |
| 项目装载 | 菜单入口出现，`ARVRWindow` 能打开 |
| 流程组 | 切换、保存、重启后步骤顺序和启用状态恢复 |
| Socket 初始化 | `ProjectARVRInit` 返回第一条启用步骤的 `SwitchPG` |
| 切图确认 | `SwitchPGCompleted` 后运行绑定 Flow 和 `IProcess` |
| RunAll | 当前组启用步骤按顺序执行，失败策略符合配置 |
| Recipe | 限值、修正、PASS/FAIL 和窗口显示一致 |
| 输出 | SQLite、CSV、Legacy、客户 XLSX、Socket 结果都符合当前配置 |
| 外部切图节点 | 请求、完成确认、超时/停止和稳定延时可追踪；验证客户端回执归属 |
| 交付包 | `.cvxp` 内含 DLL、manifest、README、CHANGELOG |

## 本地构建与测试

以下命令写入本地编译产物。项目版本读取 `ProjectARVRPro.csproj` 的 `VersionPrefix`，与主程序版本独立。

```powershell
dotnet build Projects/ProjectARVRPro/ProjectARVRPro.csproj -c Release -p:Platform=x64
```

## 打包上传（需明确发布授权）

只有明确要求发布 ProjectARVRPro 时才运行以下命令。wrapper 会重新构建、生成并上传 `.cvxp`，随后清理本地包；不支持 `--no-upload`。打包器由主 DLL 的 `FileVersion` 同步 manifest 版本，不要另行手工同步 manifest。发布完成还需核对远端元数据和可下载包，不能以本地 build 成功代替。

```powershell
.\Scripts\package_project.bat ProjectARVRPro
```
