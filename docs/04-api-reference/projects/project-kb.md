---
knowledge_id: "projects.kb"
knowledge_type: "reference"
status: "current"
summary: "ProjectKB 的启动依赖、KB 算法本地执行与校正接线、Modbus/MES、Recipe 判定、背光修正、CSV 和生产统计。"
aliases: ["Modbus 写 1 不触发 KB 测试","KB MES 返回 N 是成功吗","ProjectKB","ProjectKBWindow","KBItemMaster","KBItemMasterExtensions","KB CSV","KBLVSacle","KB生产统计","KB统计日期记忆","KBProductionStatisticsWindow","KB Socket","OpenSocketConfigCommand"]
code_paths: ["Projects/ProjectKB/App.xaml.cs","Projects/ProjectKB/ProjectKBWindow.xaml.cs","Projects/ProjectKB/KBItemMasterExtensions.cs","Projects/ProjectKB/Modbus/","Projects/ProjectKB/MesDll.cs","Projects/ProjectKB/","Engine/ColorVision.Engine/FlowProcessing/Nodes/Compatibility/Algorithm/AlgorithmKBNode.cs","Engine/ColorVision.Engine/Services/Devices/Algorithm/Local/LocalKeyboardExecution.cs","Engine/ColorVision.Engine/Services/Devices/Algorithm/Local/KeyboardAlgorithmLibrary.cs","Engine/ColorVision.Engine/Services/Devices/Algorithm/Local/KeyboardLayout.cs","Engine/ColorVision.Engine/Services/Devices/Algorithm/Local/KeyboardCalculation.cs","Engine/ColorVision.Engine/Templates/Jsons/KB/AlgorithmKB.cs"]
related: ["projects.index","projects.capabilities"]
---

# ProjectKB

`Projects/ProjectKB/` 是键盘背光检测项目包，运行时加载 `ProjectKB.dll`。它把 FlowEngine、KB/POI 结果、Recipe 判定、背光自动修正、Modbus 触发、MES DLL 和 CSV/summary 留痕串成一条产线流程。

## 先查什么

| 现象 | 第一检查点 |
| --- | --- |
| Modbus 写 `1` 后不触发 | 连接状态、IP/端口、holding register、SN 空值策略 |
| 流程结束寄存器没回 `0` | 本次 `FlowEngineRun.Completion` 是否返回，项目收尾是否走到 Modbus 回写 |
| 输入 SN 被 MES 拦截 | `Summary.AutoUploadSN`、`Summary.Stage`、`CheckWIP` 返回值 |
| Flow 成功但没有键位结果 | 批次内是否有 `KB`/`KB_Raw` 和 `POI_Y`/`POI_Y_V2` |
| 某些按键缺失 | POI 名称、宽度、KB 模板键名、`KeyScale`、`KBLVSacle` |
| 亮度整体偏移 | `KBLVSacle`、Recipe 限值、背光自动修正 Q1/Q3 |
| CSV/summary 没生成 | `ViewResultManager.Config` 保存开关、路径权限、模型名 |
| MES 上传失败 | `FunTestDll.dll`、`FunTestDllConfig.INI`、`Collect_test` 参数 |

## manifest

项目身份为 `ProjectKB`，入口程序集为 `ProjectKB.dll`。发布版本和最低宿主版本会随交付变化，维护和打包时直接读取 `Projects/ProjectKB/ProjectKB.csproj` 与 `manifest.json`，不要在说明页复制一份版本号。

项目同时声明 `WinExe`，`App.xaml.cs` 有独立启动入口：初始化配置、授权、日志、主题与语言后，显式加载 `ColorVision.Engine.dll`，按 `Order` 执行发现的 `IInitializer.InitializeAsync()`，再打开 `ProjectKBWindow`。这不等于免依赖的独立交付；独立运行仍需相应程序集、配置及运行环境。当前 `.csproj` 的直接项目引用是 `Engine/ColorVision.Engine/ColorVision.Engine.csproj`；`ColorVision.Engine.Templates` 是命名空间，不是另一个被引用的项目。

## 运行链路

`ProjectKBWindow` 初始化 FlowEngine；选择 Flow 模板时，用模板名调用 `RecipeManager.SetCurrentTemplate(Name)`。`AutoModbusConnect` 打开时，窗口启动后连接 Modbus 并订阅 `StatusChanged`。PLC 把寄存器写为 `1` 后触发 `RunTemplate()`；SN 为空且启用 `IgnoreAutoRunWhenSnEmpty` 时，本次自动触发会被忽略并写回 `0`。Flow 完成后 `ProcessResultAsync()` 读取 `KB`/`KB_Raw` 和 `POI_Y`/`POI_Y_V2`，计算每个按键亮度、局部对比度、均匀性和不良点，保存数据库、txt、summary、CSV，按条件调用 MES `Collect_test`，然后请求 Modbus 写回 `0`。

一轮检测在启动时固定流程模板、流程图和 Recipe。准备、执行和收尾期间拒绝起点直接启动。检测与直接命令共用同一引擎，运行结束后再按最新选择加载待刷新的流程图。`FlowRunResult.Succeeded` 表示图执行成功，键位结果仍需按 Recipe 判定。超时恢复清理本轮流程图后，也按最新选择加载。

项目用 `BatchResultMasterDao.InsertForFlow` 创建批次并保留数据库连接信息，通过 `StartMeasurementAsync` 绑定本批次。回写时按批次 ID 和流程编号匹配，只更新状态、耗时及流程结果。算法主记录、键位模板、POI 和失败预览图也从原批次所在的库读取。后处理遇到原批次缺失或连接失败时保存失败结果。

创建批次后，启动拒绝或异常按同一轮的执行失败收尾。原批次和本地检测历史使用相同流程编号并记录失败原因，同一次运行只收尾一次。窗口关闭导致的启动取消沿用关闭清理。

预处理在创建测量批次前拒绝时，该次尝试以 `PreProcessFailed` 写入本地检测历史，归入生产会话的执行失败。记录没有测量批次或产品判定，跳过结果导出和 MES 上报。

流程失败后若本地检测历史写入出错，原批次终态和节点诊断仍会收尾。本地历史在收尾后重试一次，仍写入失败时在原流程失败原因旁显示历史写入错误。

算法主记录有正的模板 ID `TId` 时，在原库键盘模板字典中按 ID 定位。原模板改名仍可找到，ID 失效则按缺模板处理。未记录有效 ID 的历史结果继续按原模板名称查找。读取使用模板当前保存的内容。

流程启动时固定产品 SN，批次、结果、导出和 MES 都使用这个原值。结果处理中录入的下一个不同 SN 会保留在输入框。生成测试记录 txt 与生产汇总 txt 的文件名时，使用公共 Windows 文件名规范化规则处理非法字符。执行流程的 `Code` 继续使用独立时间戳，并与 MySQL 批次、诊断记录和完成回调保持一致。

### KB 算法本地执行

原“KB算法”流程节点和 KB 单文件调试都能在 ColorVision 进程内执行。关闭 CV 主服务后，仍需保留本机 `CVMainService_x64` 的安装注册、`plugin\Algorithm\CVAlgorithm.dll` 和配套依赖。数据库和 MQTT 继续使用。

部署时同步更新 Engine 和随包的 `runtimes/win-x64/native/opencv_world401.dll`。如果相机或光谱使用后 KB 提示无法加载 DLL，检查 [OpenCV 4.0.1 的 photo 模块](../../02-developer-guide/engine-development/opencv-integration.md#opencv401-kb)。

**单文件调试**可从算法分析台的“服务”页选择“键盘检测”，也可在 KB 历史结果上点击“调试”并选择文件。保留算法设备配置以确定模板库和历史归属。设备服务状态为“未知”时可计算，未授权时仍禁用。图像须能解码为 8/16 位单通道或三通道 RAW，例如 CVRAW、灰度 PNG 或 TIFF。选择已保存的键盘模板，点击运行或计算。单文件调试只在本机执行，缺少算法库、输入不适用或模板无效时直接提示，不向服务发起请求。

调试结果以独立的 `KB_Raw` 写入所选设备的算法历史，不关联生产批次。分析台预览前 50 个键位的按键与光晕灰阶，缺失值显示为“—”。完整明细和标注图可在算法历史查看。

**生产流程接线**

1. 使用本地相机或“加载图片”提供方向已确定的 8/16 位单通道或三通道 RAW 帧。KB 节点的“图像文件”留空，选用键盘模板。持久化流程从批次所在库的字典 150 读取模板。
2. KB 按模板顺序输出两行灰阶，第一行是按键，第二行是光晕。将 KB 输出接到校正节点，校正结果接实时 POI 的 `IN_CIE`，同一次 KB 输出另接 `IN_POI`。原校正和实时 POI 节点需在对应校正设备上启用“使用本地校正”。使用本地“校正+实时 POI”时，将 KB 输出同时接到 `IN_IMG` 和 `IN_POI`，并选择校正模板。
3. ProjectKB 的亮度判定使用单通道亮度校正。验收时核对同批次的 `KB_Raw`、标注图、两行 CVRAW 与 `POI_Y_V2`，确认 `POISourceMasterId` 指向该 KB 主记录。每个键位保留按键和光晕两组读数及各自的有效像素数，空区域记录为 `PixNumber=0`、`Y=-1`。判定时由 ProjectKB 应用 `KeyScale` 和 `KBLVSacle`。

流程节点自身的“图像文件”非空、输入帧不适用、模板无法匹配或算法库不可用时，节点仍会走原服务。已调用本地 SDK 后的失败不会再次发给服务。停服验收还需确认流程中其余节点均能本地执行，并检查是否有守护程序自动拉起服务。

## 界面主题

测试工具栏下方与 ARVRPro 共用 `ColorVision.UI.Controls.FlowExecutionStatus` 紧凑状态栏，普通提示一行、长错误最多两行，状态文字和提示保持相同行高。窄窗口优先显示提示，完整内容通过“详情”查看、选择和复制。管理员自动退出、空 SN 触发忽略和服务重启提示继续显示，MES 返回仍追加到当前提示并在详情内保留原文；控件不解释 MES 返回码，也不改变业务判定、上传及结果持久化。流程完成后停止计时，排队刷新不得覆盖最终状态。

主界面的分隔线、搜索框边框和测试按钮，以及 Recipe、登录和密码窗口的操作按钮，使用 [ColorVision.Themes](../ui-components/ColorVision.Themes.md) 的主题样式与动态画刷。Recipe 已配置提示在窗口打开期间随黑白主题更新。PASS/FAIL、权限状态和键位图像标记保留原有业务颜色；主题配色不改变检测判定或标记含义。

## 外部集成

| 通道 | 关键点 |
| --- | --- |
| Modbus TCP | 默认 host `127.0.0.1`、port `502`、register `0x00`；读到 `1` 请求触发，回写 `0` 的分支见下文 |
| MES DLL | 固定从 `Plugins/ProjectKB/FunTestDll.dll` P/Invoke |
| TCP Socket | 状态栏提供配置入口，当前尚未接入检测启动链 |

Modbus 轮询读失败时将连接标为断开。操作员重新连接成功后，由同一个轮询恢复寄存器监视。上次连接迟到的读取结果不会写入新连接的状态，只有寄存器值实际变化才发出状态通知。

在 Modbus 设置窗浏览、编辑和删除预设都作用于草稿。测试连接读取点击时所选草稿的主机、端口和寄存器，并在反馈中显示目标。确定后，所选配置成为当前配置，列表中其余配置保留为预设。取消或关闭会放弃草稿。生产轮询绑定最近一次成功连接的目标，每次写回在开始时固定同一组主机、端口和寄存器。尚无成功连接时，写回使用已保存的当前配置。

PLC 自动触发在收到寄存器 `1` 时固定来源工位，手动检测在接纳时固定当时的默认工位。检测结束的回写使用本轮工位，即使期间已连接到其他工位。空 SN 触发被忽略时向触发来源回写。寄存器 `0` 表示发出回写请求，检测结果和 PLC 实际值需分别核对。窗口仍异步发出请求，异常或提前返回可能未到达回写分支。

状态栏“Socket”由 `OpenSocketConfigCommand` 打开管理员配置编辑器，只编辑 `SocketConfig`。当前 ProjectKB 初始化和主窗口没有创建 `SocketControl`，也没有把它的 `StatusChanged` 绑定到检测流程；启用配置不会自动启动监听。`Services/SocketControl.cs` 中检查消息包含 `#` 和 `*` 的接收代码不能视为已经可用的客户触发协议。

手动或自动上传 SN 时执行 `CheckWIP(Stage, SN)`，返回 `"N"` 记录为当前 SN 和站别的通过凭据。启用 MES 时，仅对匹配本次检测 SN 和站别的通过凭据调用 `Collect_test(...)`，参数含站别、SN、PASS/NG、设备号、线别、工号。主窗口串行调用 MES DLL。

启用 MES 时，正常检测结束若未上报，状态和日志会区分匹配审核仍在等待、审核未通过、审核无有效回执及无匹配审核。已有审核回执原文保留在详情。收尾按当时已取得的审核结果继续，不等待迟到的回执。

客户 DLL 返回约定变更时，先改 MES 判断，不要先改 Flow 或 Recipe。

## 结果和判定

`KBItemMaster` 是单次测试主结果，核心数据包括 SN、批次、模板、每个按键的亮度/色度/局部对比度、平均亮度、最小/最大亮度、亮度均匀性、不良点数量、结果图和最终 PASS/FAIL。

运行时保存结果的像素尺寸优先读取实际结果图；图像不可读时只使用本轮批次的图像元数据。原批次没有可用尺寸时仍保存结果，宽高留空。已有有效宽高继续用于历史叠图。

历史记录没有已存宽高时，先尝试读结果图。需要从数据库补回宽高时，在同一个连接核对已保存的批次 ID 和完整批次编码。优先采用同一路径记录中一致的有效尺寸。该路径没有有效尺寸时，仅在批次内的有效尺寸唯一时采用。旧记录缺少批次编码或同号批次的编码不符时，保留已有尺寸字段。

历史列表没有选中记录或所选明细无法读取时，清除上一条的结果文字及图像。所选明细读取成功后，即使缺图也可继续查看和复制本条文字。复制按键明细按列分隔，含 `]` 的键名保持完整。

右键“流程执行分析”按历史记录的批次 ID 和完整批次编码核对对应批次。缺少身份、批次不存在或编码不符时显示找不到批次提示。分析窗口以已读取的批次编码查询本机诊断 SQLite。

计算判定前，模板中的每个按键都需要在本批次的 `POI_Y` 或 `POI_Y_V2` 中按名称和宽度找到有效的亮度记录。大写 `Y` 是亮度，只有小写 `y` 的历史记录仍兼容。`PixNumber` 缺省为 1，显式提供时须为正整数。同条明细出现重复 JSON 字段或大小写不同的多个 `PixNumber` 时，该条明细无效。有效记录的亮度可以为零。缺少批次、无法加载键位模板或有按键缺少有效亮度时，本地检测历史记录为执行失败并显示原因，跳过自动结果导出和 MES `Collect_test`。生产统计将这些记录计入执行失败。

结果处理发现缺测或无效数据时，界面先标记失败并显示原始原因。若本地历史写入也失败，状态和弹窗会附上写入错误。原始测量批次按流程自身的终态记录。

每次判定使用本批次唯一可用的 `KB` 或 `KB_Raw` 主记录及其模板、结果图。执行码为零或历史未填执行码时可作为候选。全部执行失败或有多条可用主记录时，保存执行失败和原因。

按键匹配使用本批次执行成功或旧版未写执行码的 POI 主记录。`Params.POISourceMasterId` 明确指向同批次其他 `KB` 或 `KB_Raw` 主记录的 POI 不参与判定，即便其来源记录执行失败。旧记录缺少来源或使用独立 POI 来源时继续参与匹配。同名同宽的多个有效候选在换算后数值一致时合并。数值有冲突时，检测历史记录为执行失败，并列出冲突键位和宽度。该次结果跳过正式 CSV 和 MES 上报。

按键亮度按以下公式换算。

```text
按键亮度 = POI 亮度 * PixNumber / Area * KeyScale * KBLVSacle
```

背光自动修正由 `BacklightAutotuneService.Apply()` 处理，使用 Recipe 中的 Q1/Q3 和 sigmoid 斜率。单项修正范围无效时保留该项原始测量；斜率无效时使用默认值 5。输出明细区分 raw 与 adjusted，原始 Recipe 仍保存在结果快照中。

`ProjectKBWindow.ProcessResultAsync()` 按 `EnableKeyLvLimit`、`EnableAvgLvLimit`、`EnableUniformityLimit`、`EnableKeyLcLimit` 分别启用判定；上下限使用 `>=` / `<=`，不是严格大于/小于。均匀性和局部对比度的 Recipe 百分数要除以 `100` 后比较。整体判定的最小亮度、平均亮度、均匀性通过 `BacklightAutotuneService.GetOriginal*` 取原始值，最大亮度与局部对比度则读取当前结果；不能把所有指标一概称为修正值判定。

CSV 契约由 `KBItemMasterExtensions.SaveCsv()` 维护：除固定列外，按 `Items` 追加键名列；`KBCsvDataType.Lv` 的动态列导出键位亮度，`Lc` 导出局部对比度乘 `100`，两者共享固定汇总字段，限值来自结果携带的 Recipe 快照。当前新生成的数据行中 `ColorDifference` 和 `StrayLight` 两列为空，占位字段不代表已完成色差/杂光测量；同表头的既有数据行会保留，不能据此推断所有历史行也为空。排查列内容时核对这个实现，不从表头推断能力。

重建旧记录的 Recipe 快照时，先在当前已加载的 Recipe 字典中按原机种名精确匹配。只在去首尾空格、忽略大小写后有唯一匹配时使用兼容名称。存在歧义时快照留空，已有快照保留。重建的快照标记为 `RebuiltFromCurrentRecipe`。

自动导出优先使用 `<Model>_<yyyyMMdd>-LV.csv` 或 `-LC.csv`。当天目标的表头变化时，追加到同目录的 `<Model>_<yyyyMMdd>_<表头 SHA-256 前 12 位>-LV/LC.csv`。如目标已有不同机种，使用原始机种名与表头的哈希分流，保留已有记录及其 Fallout。实际路径见 `writecsv` 日志。标准命名须与导出的 LV 或 LC 类型一致，手动导出遇到类型或表头不匹配时提示另选文件。新版导出在读取至替换期间独占该目标的临时锁文件，并在完整写入临时 CSV 后替换目标。同一目标持续占用时会提示稍后重试，已有 CSV 保留。

追加支持带或不带 BOM 的 UTF-8，以及带 BOM 的 UTF-16 和 UTF-32。已有 CSV 含无效编码字节时，导出报告目标路径和编码并保留原文件。合法记录追加后仍按现有约定保存为带 BOM 的 UTF-8。

手动重导到标准日报或其哈希分流文件时，目标已有其他机种记录会提示另选文件，原文件保留。同机种可以继续追加。使用非日报命名的自定义文件仍可汇总多个机种。

手动重导使用点击时选中的检测记录。权限验证期间的自动刷新可以更新界面选择，导出仍使用点击时的记录。

有效检测的本地历史写入失败时，状态和弹窗显示产品判定及数据库错误。如果数据库已提交而列表更新失败，则提示记录已经保存。这两种情况均在输出文件和外部交付之前停止。

本地历史主记录、按键明细和 Recipe 快照在同一事务写入。明细更新未成功写入记录时，整次保存回滚，已有历史保持原值。

检测历史写入并更新列表后，各项已启用的本地文件分别尝试保存。状态和日志会标出失败的 TXT、Summary、LV CSV 或 LC CSV。启用的 TXT 或任一 CSV 写入失败时，界面显示输出失败，本次停在本地输出阶段，成功写入的文件和产品判定保留。只有 Summary 失败时继续原有的 MES 和寄存器回写流程。

简版 TXT 与 Summary 的目标在 Windows 下规范化为同一路径，或通过目录 junction、硬链接、符号链接指向同一文件时，简版 TXT 保留原名，Summary 写完整后以原文件名加 `_Summary` 发布。已有同名汇总文件时依次使用 `_Summary_2` 等空闲文件名，保留先前的汇总。两种输出目标不冲突时沿用原文件名。

执行失败、超时或取消的记录保留在检测历史中，重新导出 LV 或 LC CSV 时会提示检测未完成并保留目标文件。已完成的产品 NG 继续导出并计入 CSV Fallout，未记录执行状态的旧数据沿用原有导出行为。

已完成的检测须有按键测量明细才可导出。缺少明细时保留检测历史和已有 CSV，恢复原记录的明细后可重新导出。

压缩载荷或旧 `ItemsJson` 里出现 `null` 键位条目时，历史读取和 CSV 导出会报告明细损坏并保留已有 CSV。修复原记录后可对同一记录重新读取和导出。

历史键位条目须有明确记录的 `Lv` 和 `Lc`。缺字段时报告记录编号和字段名，并保留已有 CSV 或待迁移的旧明细。修复原记录后可重试。显式零值照常读取和导出。

历史预览的绘制、点击命中和局部对比度邻域只使用宽高均为正数的键位矩形。缺少有效矩形的键位仍保留测量值，照常参与 CSV 导出。

## 生产统计与查询记忆

`KBProductionStatisticsWindow` 的首页、小时产量、天产量、生产会话和检测记录共用一组周期、机种、SN 和结果筛选。界面采用启动恢复窗口及 ARVRPro 结果统计的标题层级、弱边框圆角卡片与浅色/深色配色；`ResultStatisticsTheme.xaml` 随 KB 程序集编译，不引用宿主或 ARVRPro 的资源文件。筛选组可随窗口宽度换行，“生产信息”入口位于标题右侧。

- 每条 `KBItemMaster` 记录一次检测尝试。有效产量计入 `FlowStatus.Completed`，同 SN 的重复检测仍逐条计数。执行失败、超时和取消在“全部”结果中按流程状态显示，产品结果留空，且不进入 PASS 或 FAIL 筛选。`Ready` 状态的旧记录仍按原结果字段查询。
- 同一次软件运行内关闭、重新打开统计窗口，保留周期、日期、机种、SN、结果、标签和页码。软件重启后默认首页、按天、今天、第 1 页及空筛选（机种显示“全部机种”）。
- `ProjectKBConfig.ProductionStatisticsWindowState` 标注 `[JsonIgnore]`，旧配置中的查询状态不再恢复，关闭统计窗口仅捕获内存状态。这个边界不涉及生产信息配置和数据库中的生产会话、目标产量、检测记录，不会清除历史数据。
- 手动查询仍支持按天、按周、按月和全部。按天为所选日期 `00:00` 到次日 `00:00`，按周为周一到下周一，按月为月初到下月初，按 `KBItemMaster.CreateTime` 使用包含起点、不含终点的范围；不是滚动最近 24 小时或最近 7 天。
- “今天／本周／本月”按当前周期返回本周期并查询第 1 页，不清空其它筛选；全部模式下日期导航隐藏，快捷按钮显示“全部”。首页图表及各页表格沿用同一组筛选，“今日／本小时产量”是所选范围中落入当前日期/小时的子集。
- 机种和 SN 去掉输入首尾空白后按字面包含匹配。`_`、`%` 和反斜杠都按原字符查询，检测记录、总数和统计沿用 SQLite 的 ASCII 大小写不敏感行为。机种条件也用于生产会话和目标产量，SN 条件筛选检测记录。
- 每次刷新按提交时的筛选条件，从同一个 SQLite 读取快照获取统计、总数和检测页。页码超出最新范围时回到最后一页，结果为空时回到第一页。列表和统计只读取所需字段，检测明细按需加载。
- 跨日完成的检测按记录时间计入所选日期，并在原生产会话下显示该期间的产量。目标产量按会话开始日计入日和总目标。按期限清理历史时，只要还有保留的检测引用会话，就保留对应的会话和生产信息。找不到会话的历史检测仍显示在“未关联”行。

维护窗口的 KB SQLite 完整备份通过完整性检查后，以可独立打开的单个数据库文件发布到 `ProjectKB.Backups`。相同时间戳的备份分别保存，新增备份失败时保留已经发布的备份。

生产验收需检查现场 Modbus/MES，以及实际统计界面在浅色、深色和最小宽度下的筛选、日期输入与分页。用真实数据核对查询和生产信息修改。

## 关键配置

| 配置 | 作用 |
| --- | --- |
| `TemplateSelectedIndex` | 当前 Flow 模板 |
| `AutoModbusConnect` | 窗口打开后是否自动连接 Modbus |
| `IgnoreAutoRunWhenSnEmpty` | 自动触发时 SN 为空是否跳过 |
| `TryCountMax` | Flow 超时最大重试次数 |
| `KBLVSacle` | 键位亮度整体缩放系数，字段名按源码保留 |
| `SNlocked` | SN 上传成功或手动锁定后防止改写 |
| `Summary.UseMes` | 是否启用 MES DLL |
| `Summary.AutoUploadSN` | SN 改变后是否自动调用 `CheckWIP` |
| `AppendFalloutSummary` | CSV 是否附加失败汇总 |

Recipe 重点看单键亮度、平均亮度、亮度均匀性、局部对比度和背光自动修正。`KBLVSacle`、Recipe、历史数据解释要一起交付。

## 本地构建与测试

下列命令只编译和执行本地测试，不上传项目包；会写入本地构建/测试产物。真实 Modbus/MES 烟测另需现场操作授权，测试项目通过不证明生产设备链路已验证。

```powershell
dotnet build Projects/ProjectKB/ProjectKB.csproj -c Release -p:Platform=x64
```

## 打包上传（需明确发布授权）

只有用户明确要求发布 ProjectKB 时执行。wrapper 会构建、上传并清理本地 `.cvxp`，不支持 `--no-upload`；仅询问构建或诊断不能运行该命令。

```powershell
.\Scripts\package_project.bat ProjectKB
```

交付包必须包含 `FunTestDll.dll`、`FunTestDllConfig.INI`、manifest、项目图标、默认配置，并和现场 Modbus 地址一致。

## 交付验收

| 验收项 | 通过标准 |
| --- | --- |
| 项目装载 | 主程序发现项目包，`ProjectKBWindow` 能打开 |
| Flow/Recipe 对齐 | 选择 KB Flow 后能切到对应 Recipe |
| 手动运行 | 输入 SN 后生成 `KBItemMaster` 和 PASS/FAIL |
| Modbus 触发 | 寄存器写 `1` 自动测试，结束写回 `0` |
| SN 空值策略 | 空 SN 自动触发被忽略时仍能复位寄存器 |
| MES CheckWIP | 返回 `"N"` 时 SN 锁定成功 |
| 结果解析 | `KB`/`POI_Y` 数据能填充每个键位 |
| 背光自动修正 | raw 和 adjusted 都保留，判定符合 Recipe |
| 输出留痕 | 按配置生成数据库、txt、summary 和带 `-LV.csv` 或 `-LC.csv` 后缀的日报 |
| 交付依赖 | MES DLL、INI、README、CHANGELOG 随包交付 |
