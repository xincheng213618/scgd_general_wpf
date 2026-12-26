---
knowledge_id: "projects.arvr-pro-lux-export"
knowledge_type: "guide"
status: "current"
summary: "在 ARVRPro 客户报表中配置 LUX Current/Legacy 逐项 CSV，说明单 SN 文件、默认判定和两种格式的兼容边界。"
aliases: ["LUX CSV", "LUX Current", "LUX Legacy", "LUX_Current_CSV", "LUX_Legacy_CSV", "SZ_CSV", "狮子报表", "旧Lux导出", "CSV导出格式", "保存客户报表", "一个SN一个文件"]
code_paths: ["Projects/ProjectARVRPro/Exports/Lux/", "Projects/ProjectARVRPro/Exports/Sz/", "Projects/ProjectARVRPro/Exports/CustomTestResultExportService.cs", "Projects/ProjectARVRPro/Exports/ITestResultCustomExporter.cs", "Projects/ProjectARVRPro/Exports/CustomTestResultExportOptions.cs", "Projects/ProjectARVRPro/ARVRWindow.CustomerExports.cs", "Projects/ProjectARVRPro/ARVRWindow.Lux.cs", "Projects/ProjectARVRPro/ViewResultManager.cs"]
related: ["projects.lux-protocol", "projects.arvr-pro", "projects.arvr-pro-processes"]
---

# 配置 LUX 客户 CSV

ARVRPro 提供 `LUX_Current_CSV` 和 `LUX_Legacy_CSV` 两种逐项报表格式，覆盖 W51、W255、棋盘格、MTF、畸变和十字/光学中心。`SZ_CSV` 是独立的报表格式，使用相同的七列表头，按 SN 保存多行测量结果。金星 XLSX 和旧版 ARVR 横向输出有各自的配置。

SZ 启用[杂散光解析](./project-arvr-pro-processes.md#杂散光-poi)后，按流程的输出 Key 写入 `Lstray light`、百分数值、Recipe 上限和判定。默认上限为 `0.1%`，缺测值留空并记 `fail`。

SZ 导出实测的水平、垂直、对角 FOV，省略未测项。独立绿图按输出 Key 写入 `Test_Screen`，例如 `FOV_Green`。输出 Key 为 `White` 时对应 `W255` 分组。棋盘格优先使用已保存的均值，缺项时按保存的行列、左上角颜色和实测 POI 坐标计算原始白格、黑格均值。无法计算时对应值留空并记 `fail`。对比度沿用流程结果。

SZ 的 `W255` 分组写入 `Maximum_Luminance` 和 `Minimum_Luminance`（`cd/m^2`），沿用已测值、Recipe 限值和判定，历史结果缺项时省略对应行。

狮子（`SZ_CSV`）的 `Test_item` 保留半角括号。点位色度后缀为 `(u)`、`(v)`，例如 `Light_max` 的 `P_9(u)`、`P_9(v)` 和固定白场的 `P9(u)`、`P9(v)`。D65 色差项使用 `Color_Center_RMS_To_D65(DeltaUV)`，避免按不同编码读取时 `Δ` 显示乱码。固定白场和旧结果中带单引号的中心坐标名使用 `Center_CIE_1976Chromatic_Coordinates_u` 和 `Center_CIE_1976Chromatic_Coordinates_v`。按名称取值的程序需同步点位、中心坐标及 D65 色差名称。测量仍使用 CIE 1976 u′、v′，均匀性名称及 LUX Current / Legacy 均保持原样。

## 现场配置

1. 更新 ARVRPro 项目包，并满足随包 manifest 的宿主版本要求。
2. 打开 **模组检测设置 → 结果保存**，开启 **保存客户报表**。
3. **报表格式** 按现场约定选择。LUX 使用 `LUX_Current_CSV` 或 `LUX_Legacy_CSV`，SZ 使用 `SZ_CSV`。
4. 选择 `LUX_Legacy_CSV` 时，按项目设置 **MTF 点位格式**。默认 **058（0F / 0.5F / 0.8F）**，需要旧名称的项目选 **048（0F / 0.4F / 0.8F）**。设置只决定报表点位名称，实际数据和 Recipe 来自流程。
5. 按客户要求选择 **亮度均匀性格式**。普通 Pro 测试使用 **报表保存目录**，留空时使用结果输出目录。LUX TCP 使用 **结果输出目录**，可通过协议的 `ResultSavePath` 修改。两种客户 CSV 文件名均按 SN 生成。
6. 核对流程的输出 Key、Recipe 和实际 POI，再用同一 SN 完成多条命令，确认 `C_<SN>.csv` 更新为该 SN 的累计结果；换 SN 产生另一个文件。

普通 Pro 测试完成时，客户 CSV 与标准 CSV 分别受自己的保存开关控制。LUX 文本流程选择上述任一格式后，每条成功的普通测量命令会更新客户格式的 `C_<SN>.csv`。未开启客户报表或选用其他格式时使用内置 C_ 格式。C_、VID 的 B_ 与光通量的 D_ 共用 **结果输出目录**。TCP 回包格式与时机由测量协议决定，CSV 写入错误单独记录日志。

## 格式与数值

表头保持：

```text
Test_Screen,Test_item,Test_Value,unit,lower_limit,upper_limit,Test_Result
```

| 内容 | Current | Legacy |
| --- | --- | --- |
| W255 | 沿用旧 Current 字段顺序与可见字段 | 使用旧兼容固定字段集合，包含对角 FOV |
| W255 亮度均匀性（百分比） | 数值及限值由比值转换为百分数，单位 `%` | 同样转换数值及限值，单位沿用旧 Legacy 的空值 |
| W255 亮度均匀性（小数） | 数值及限值使用比值，单位沿用 `%` | 数值及限值使用比值，单位沿用空值 |
| 048 / 058 MTF | `P1_H1`、`P1_horizontal` 等点号名称 | 按点位格式输出 `0.5F_LeftUp_horizontal`（058）或 `0.4F_LeftUp_horizontal`（048）等位置名称，单位 `%` |

LUX 白框命令取得有效角差时按配方判定。测量失败、最终超时或模板缺失时，刷新同一 SN 报表，保留其他项目，白框行的测量值留空并标为 `fail`。该行保留至同项复测产生新结果。SZ 报表按本次已生成的结果输出圆环鬼影和白框色差。默认圆环鬼影画面 `RingGhost` 输出 `GMR1` 和 `GMR2`，单位 `%`。白框色差画面 `LCA` 输出 `DeltaA`，单位 `degree`。项目名、限值及判定沿用结果中的配置。

两种数值格式都使用 `Luminance_Uniformity(min_max_100)`，供客户解析器按固定名称读取。旧配置继续使用百分比。此设置独立于流程的均匀性显示格式，并在下次生成 `C_<SN>.csv` 时生效。MTF 数值沿用现有 MTF 结果，Legacy 的 `%` 标签不触发额外乘以 100。角度符号 `°` 在客户 CSV 中统一为 `degree`，避免电子表格按不同编码打开时显示乱码。格式投影不修改测量值、Recipe 或主程序的总判定。

SZ 的 [MTFHV 0478_5](./project-arvr-pro-processes.md) 默认画面为 `MTFHV0478_5`，依 0F、0.4F、0.7F、0.85F 和组内点位顺序输出 22 行。多组测量时，为同一一键流程组内每个启用的该类型步骤填写不同的 **输出 Key**。一键执行前会检查重复，比较时忽略大小写和首尾空白。每组通过自己的 Key 写入 `Test_Screen`。每点写 `<point>_H`、`<point>_V`，例如 `Center_0F_H` 和 `Center_0F_V`。测量值用小数比例表示，如 `0.65`。每行使用该点的 Recipe 上下限和严格边界判定。缺测或无效方向的 `Test_Value` 留空，`Test_Result` 为 `fail`。

048、058 流程在客户报表中均只输出所选 LUX 格式的 54 项。水平、垂直平均值沿用当前结果和限值，原始四分量使用本次流程快照中的原值，缺少快照时使用报表默认值。不同处理类型及各次未命名结果分别匹配，058 的自定义输出 Key 取最新快照。采样位置取自流程保存的点位 Key，048 和 058 决定报表点位名称。

W255 的九点取值兼容 `P1` 与 `P_1`。LUX 和 SZ 的 `Average_Luminance` 优先使用快照保存的平均亮度、限值和判定。旧快照缺项时取白场 POI 的 Y 均值，没有 POI 时保持默认值，无效亮度不会被过滤成有效平均值。LUX Current 和 Legacy 的中心 u′ 统一为 `Center_CIE_1976Chromatic_Coordinates_u'`，只输出一项。棋盘格从本次流程快照读取 POI 明细、对比度和限值，默认分组按点数对应旧 `Chessborad_4x4` / `Chessborad_5x5` / `Chessborad_6x6`，自定义输出 Key 保留。畸变与光学中心保留旧项目名称。

LUX 和 SZ 将默认视场角合并到 `W255` 分组。仅运行 White 51 时沿用这一分组。同时存在 `White` 和 `W51` 两个视场角画面时，`White` 并入 `W255`，`W51` 单独输出。黑场按输出 Key 分组，默认 `Black`。每个画面只导出一次。

POI 和原始 MTF 分量没有独立限值时，按默认 `0/0`（两侧不限）计算 `pass/fail`。固定字段没有对应结果时使用零值和默认限值。非有限数据输出失败。客户 CSV 不使用 `None` 作为判定或单位。

同 SN 的 C_、B_、D_ 文件在新内容写完后才替换，写入失败时保留上一份报表。文件名替换 Windows 非法字符，数值使用小数点，含逗号或引号的字段按 CSV 规则转义。

排查切机和重工回传时，在反馈包的 `AppLogs/` 中搜索 `ArvrConfigurationSaved` 核对流程组、目录和报表格式变更，再用 SN 查 `LuxCsvWrite` 的落盘结果与目标路径。独立 VID 命令没有流程批次，`BatchId` 留空。保存成功记录使用 INFO，现场采集前保留 INFO 级别。

## 维护与验证

`Exports/Lux/` 专门维护 LUX 投影、固定字段契约和 CSV 命名。客户报表注册、设置、输出目录及空间保护仍由共享导出服务管理；金星 XLSX 继续按原格式保存。旧 `IsSaveCustomXlsx` 等配置字段保留，已有客户配置不会自动切换到 LUX。

现场需将 Current/Legacy 各导出一份，与此前同类结果核对项目名、单位、限值和判定。
