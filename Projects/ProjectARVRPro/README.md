# ProjectARVRPro

ColorVision 的 AR/VR 光学检测项目包，运行时加载 `ProjectARVRPro.dll`。支持亮色度、视场角、棋盘格、MTF 与 VR 圆环分区、畸变、光学中心、圆环鬼影、方块拖尾宽度、AOI 与 Demura 等流程，按产品方案配置测试顺序、解析类型和 Recipe。

## 运行前提

- Windows x64 / .NET 10 WPF；项目依赖 `ColorVision.Engine` 及其 Flow、通信、图像和数据库运行组件，不能只复制项目 DLL 单独运行。
- 宿主版本要求读取随包 `manifest.json` 的 `requires`。项目版本独立于主程序；手工修改 `ProjectARVRPro.csproj` 的 `VersionPrefix`，打包器从主 DLL 同步 manifest 版本。
- 运行检测需要现场的 Flow 模板、设备服务、Engine MySQL 数据和匹配的 Recipe；本地结果保存在 SQLite。
- 测四方向拖尾时同步更新宿主和项目包。在 Flow 取图后接 **方块拖尾宽度** 节点并保存结果，项目选择 **ARVR → 缺陷检测 → 方块拖尾宽度**。使用布点时，先选 **搜索区域关注点**，再在 **布点 POI (Re)** 选择亮块中心模板。节点将点位映射到搜索矩形并按实际点序测量。未选区域模板或布点留空时按行列自动定位，默认 3×3。低、高阈值比例默认 0.3、0.8。项目显示每点四边最大值，点 **展开四方向明细** 复核左、右、上、下。仅整体 Max 卡控，Recipe 上限为 0 时仅测量，正数要求 Max 严格小于上限（px）。不同画面使用不同输出 Key。旧记录保留左右两边，需用原图重测才能获得上下值。
- W255 和按 Key 亮色度直接从至少两个有效 POI 计算亮度均匀性（最小 Y / 最大 Y）和色度均匀性（最大 Δu′v′）。旧模板的关注点分析结果名称不再生效。曾用自定义公式的工位请复核配方和限值。两项可分别显示为百分比或小数，配方仍使用原始比例。
- “算法实证”支持发光区、十字 RGB 和点阵畸变。按流程名称、报错或 NG 筛选后，可验证当前图像或整份筛选列表，换图不自动计算。AA 和旧版畸变从已注册的本机主服务定位 `CV_algorithm.dll`，需配套 `opencv_world401.dll` 和 VC++ 运行库，未找到时仍可用本地算法。参数默认使用参考值，复现历史结果需核对模板或导入 JSON。实证不回写检测结果。项目包需与宿主 Engine、FileIO、图像编辑器和云盘组件配套更新。
- “快速上传并分享”仅上传当前原图，生成 24 小时公开链接。“加入队列”留待手动上传。分享前请确认原图允许外发。
- 流程配置默认位于 `%APPDATA%\ColorVision\Config\ProjectARVRProProcessGroups.json`，结果库为同目录 `ProjectARVRPro.db`。首次升级仅在能确认旧共享 `ProcessGroups.json` 属于 ARVRPro 时复制迁移，原文件保留；Recipe 随流程或解析实例保存。
- 使用 LUX TCP 协议时，宿主 Socket 解析模式选 `Text`，在“流程处理配置 → 其他配置”填写 LUX 设备号和 VID 设置，并在活动流程组填写 `SocketCode`。使用 ARVRPro JSON 协议时选 `Json`。两种协议的 VID 测量默认使用第一台相机，也可在“其他配置”指定相机。VID/光通量指令不自动显示检测窗口。
- VID 使用本地相机。自动聚焦和微聚焦使用相机面板的本机参数。相机尚无本机参数时，首次 VID 聚焦前自动复制原来选中的共享模板，保留原模板。直接获取位置不触发转换。请同步更新 ColorVision 和插件，旧宿主仅支持共享模板。
- VID 修正在屈光度上执行 `C = (1000 / 原始毫米值) × K + B`。输出单位默认 `mm`，也可选 `m` 或 `D`，切换后按新单位核对上下限。曾按毫米直接拟合的非默认 K/B 升级后需用标准点复核。
- “图像保存”默认跟随“结果输出目录”。关闭“跟随结果输出目录”后可单独设置图像目录，标记图、原图和原图快捷方式仍按原来的日期及 SN 规则组织。
- 自动化本地 VID 聚焦的采样 CSV 需要 ColorVision 1.4.17.127 或更高版本。在“图像保存”启用“保存 VID 对焦图像”，CSV 与两张对焦图归档到所选图像目录下的同一测量文件夹。
- 同一张图同时测视场角和光学中心时，选择“ARVR → 光学与几何 → FOV + 十字”。同批需要各一条 FOV 与单十字 FindCross（模板 `optCenter`）。从 White 51 或视场角切换时保留原有 FOV 配置，默认画面 Key 分别为 `W51`、`Optical_Center`。保存前请按图像方向确认视场角和十字三轴的限值。
- 普通光学中心、光学中心（回包）与 FOV + 十字共用十字中心坐标。有效时输出 `OptCenterX`、`OptCenterY`（px），数值为全图坐标 × K + B，标记保留实测位置。每轴可独立设限，0 表示该侧不限。启用任一限值后缺少有效中心会报解析失败。
- 需要三轴回包的步骤选择“ARVR → 光学与几何 → 光学中心（回包）”，切换后核对 Recipe 限值和 K/B；已有配置不会自动换类型。选择类型即启用回包，设备号只决定前缀、可保持默认 `H03`，SocketCode 按步骤配置，避开 `00`、`01`、`31`。三轴回包只读本次流程快照，缺值不沿用旧结果。FindCross 模板仍使用 `optCenter` / `ImageCenter` 名称区分光学中心与图像中心。
- 畸变、光学中心分别写入 `DistortionTestResults[Key]` 和 `OpticCenterTestResults[Key]`。只有默认画面 `Distortion`、`Optical_Center` 同步写旧单值字段。自定义 Key 不再写入 `DynamicTestResults`，对接端请改读对应结果字典。导入旧动态配置时自动把名称转为 Key 并保留配方。
- 五点重影检测（线图）需同步更新宿主的 Flow 节点。方块和圆点仅用于定位。独立亮峰按质心测间距，部分重叠时可用增强后的拟合线测量。竖线图测 X、横线图测 Y，分别写入 `LineGhostTestResults["LineGhostV"]` 和 `LineGhostTestResults["LineGhostH"]`。自定义 Key 应分别命名。P1～P5 依次为左上、右上、中心、左下、右下，单位为相机原图 px。0 表示未分辨出稳定副线，缺测留空。旧测量需用原图重新计算。
- “棋盘格”的输出 Key 缺省或留空时使用 `Chessboard`，对外 JSON 同时写入 `ChessboardTestResult` 和 `ChessboardTestResults["Chessboard"]`。自定义 Key 只写入对应字典项，不覆盖默认值或其他画面。加载旧动态棋盘格流程时自动转为普通棋盘格，保留配置、配方和 Key。历史快照仍可读取。
- 畸变只使用 TV 点位绘图，本地点阵按实际行列连线。旧服务未提供行列时按 3×3 连接九点。没有 TV 点位时仍可判定其他实测项。
- 在“模组检测设置 → 结果保存”开启“保存客户报表”，选择 `LUX_Current_CSV` 或 `LUX_Legacy_CSV` 导出 LUX 客户报表。Legacy 的“MTF 点位格式”可选 058（0F/0.5F/0.8F，默认）或 048（0F/0.4F/0.8F）。LUX TCP 生成的 C_、VID 的 B_ 和光通量的 D_ 共用“结果输出目录”，在同一 Text 端口发送 JSON `set` / `get` 可设置或读取 `ResultSavePath`。普通 Pro 测试可设置独立报表目录，留空使用结果输出目录。POI 没有单独限值时用默认 `0/0` 计算 pass/fail，未生成的固定字段使用各格式定义的默认值。
- SZ 客户报表选 `SZ_CSV`，采用七列布局，按 `C_<SN>.csv` 保存。圆环鬼影 `GMR1`、`GMR2` 及白框色差 `DeltaA` 随本次测量结果逐项导出。
- 真实运行可能切换图案、控制设备及写入结果。Demura 默认“仅返回CSV”，W128 文件存在且可读取即通过；关闭该选项后，完整处理的 `BurnAfterGenerate` 默认开启，须核对源文件和目标设备操作范围。

旧 AOI 模板升级时，将仅用于中转的通用传感器切图节点替换为「ProjectARVRPro → 外部切图」，核对等待超时及完成后延时，并保留外部客户端的主 Socket 连接。旧服务端 Flow 需改为宿主进程内执行。模板不会自动迁移；确认无其它指令引用后再清理专用传感器配置。协议事件名保持 `AoiSwitchPG` / `AOITestSwitchImageComplete`。

JSON 联机测试忙碌时，宿主拒绝新的初始化和流程启动，保留当前 SN 和控制连接。仅等待普通外部切图确认时，客户端断线重连后可以重新初始化并开始新会话。

## 选择 MTF 处理类型

在 **ARVR → MTF** 中，048 和 058 各占一行。按采集图案选列，单张图同时测两个方向时选 HV，横竖条纹分开采集时分别选 H 和 V。

| 视场 | 同图双向 | 横条纹 | 竖条纹 |
| --- | --- | --- | --- |
| 0、0.4、0.8F | MTF 048-HV | MTF 048-V | MTF 048-H |
| 0、0.5、0.8F | MTF 058-HV | MTF 058-H | MTF 058-V |

13 组双向选 **MTF 0368-HV**，11 组双向选 **MTF 0478_5-HV**。中心和 0.7F 四角的五点条纹图分别选 **MTF 07-H**、**MTF 07-V**。

### 光机标定

1. 在 **流程处理配置 → 一键执行流程组** 选择流程组，点 **光机标定 → 新增标定**。用光机编号命名，按需要填写积分球光通量（lm）、均匀性（如 85% 填 85）和 MTF。
2. 在 Excel 复制九行 H、V，可带平均值及点号。在标定窗口用 **Ctrl+V** 粘贴。无表头时按 H、V、平均顺序，带表头时可换列或转置。有点号时按 P1～P9 排序。数值 0.8 和 80% 按比例粘贴，裸数字 80 先选 **粘贴百分数 0–100**。平均值仅留档。
3. 核对点位，选中本组要用的标定，点 **保存并应用**。其他组可复用同一份标定。编辑共享标定影响引用它的组，换光机建议新增。开测时保存版本和参数，历史结果沿用当时快照。选 **不启用标定** 后，MTF 048-H、048-V 只输出模组值。

固定 W255 和按 Key 亮色度在九个不同 POI 上计算波导光效（平均亮度 ÷ 光通量，nit/lm）和波导亮度均匀性（模组亮度均匀性 ÷ 光机均匀性）。两项可独立使用，原模组结果保留。Recipe 的波导限值默认 0，均匀性按比例填写。设置限值后缺相应标定或缺九点会报错。

### MTF 048 横竖条纹分开测量

竖线测水平 H，横线测垂直 V。旧版 048 的参考图和条纹说明相反，升级后请核对采集图与模板绑定，程序不会对调原有流程或历史值。原有通用 MTF 步骤需手动切换。每步取本批次结果 ID 最小的 MTF 2.0 记录。多条时只记日志，旧的结果名称不再筛选数据。首条失败时按失败处理。两步默认输出 Key 分别为 `MTFH`、`MTFV`，各含 9 项。

1. 在“解析点名”中核对 POI。默认 `P_1` 为中心，`P_2`～`P_5` 为 0.4F，`P_6`～`P_9` 为 0.8F。每圈按左上、右上、左下、右下排列。
2. 在每个方向的 Recipe 中逐点设置上下限、K 和 B。三个视场的默认下限依次为 0.5、0.4、0.3。升级时，原有三个下限自动分配到对应的九个点，之后可单独修改。
3. 光机基准统一在流程组的 **光机标定** 中设置。升级前若只在 Process 中填过基准，请把 H、V 各九点录入组标定。算法原值先换算为比例，按 `比例 × K + B` 修正并限幅至 0～1。未配置九点时输出修正后的模组 MTF，已配置时再除以该方向对应点的光机基准，商可大于 1。
4. 每点按 `下限 < 最终输出 ≤ 上限` 判定。等于下限不通过，上限填 0 表示不限。默认 K 为 1、B 为 0，基准留空时保留模组原值。
5. 每方向记录模组和波导最小值与点号。同一轮一组 H、V 齐全后显示整体最小值。波导最小值取逐点相除后的最小值，只有相应基准齐全才给出。

## 通用 MTF 单位与回包

1.1.8.142 起，通用 MTF 独立设置算法原值和配方单位。旧服务比率模板省略 `PercentageDisplay` 时按百分数读取。自动配方的任一限值大于 1 时按百分数，否则按比例。升级后请核对 B 与上下限的单位，特别是低于或等于 1% 的百分数限值。原值单位不明且超出 0～1 时会报错，请先核对算法输出。

显示单位为 `%` 的新结果仅在显示和标准 CSV 中使用百分数。上位机读取 `Value`、`LowLimit`、`UpLimit` 时仍使用比例，`DisplayAsPercentage=true` 表示 `TestValue` 已为百分数。多个启用的通用 MTF 步骤同名时，最后一步保留原 Key，较早的步骤按组内位置追加 `_StepN`，从 1 开始。建议按方向和频率配置各自的输出 Key。历史结果不会自动重判。

## W255 平均亮度对接示例

固定 W255 从项目包 1.1.8.140 起，在标准 `ProjectARVRResult` 回包中输出各 POI 修正后亮度的算术平均值，单位为 nit。单独配置平均亮度的 K/B 和上下限时，回包使用修正后的值和判定。下面的 C# 示例用 Newtonsoft.Json 读取数值，旧报文缺项时保留空值。

```csharp
var response = Newtonsoft.Json.Linq.JObject.Parse(json);
double? averageNit = (double?)response.SelectToken("Data.W255TestResult.AverageLuminance.Value");
```

## 查找功能说明

| 任务 | 文档 |
| --- | --- |
| 配置流程组、解析映射、Recipe 和雷鸟切图；选择处理类型 | [流程与解析配置](../../docs/04-api-reference/projects/project-arvr-pro-processes.md) |
| Socket 自动化、输出格式、历史结果图、结果统计 | [ProjectARVRPro](../../docs/04-api-reference/projects/project-arvr-pro.md) |
| 配置 LUX Current/Legacy CSV 与现场核对 | [LUX 客户报表](../../docs/04-api-reference/projects/project-arvr-pro-lux-export.md) |
| 对接外部产线控制程序 | [TCP 通讯协议](../../docs/04-api-reference/projects/project-arvr-pro-protocol.md) |
| 配置 Demura、生成 GECS 帧、定位烧录失败 | [Demura 烧录与 PG 通信](../../docs/04-api-reference/projects/project-arvr-pro-demura.md) |
| 查询版本变化 | [CHANGELOG](./CHANGELOG.md) |

完整功能文档需在匹配版本的源码仓库或文档站点查看；独立交付包中的 README 保留运行前提，仓库相对链接需要完整源码。

## 本地构建

在仓库根目录运行。构建会生成本地产物，并向宿主 Debug/Release 的插件目录复制项目文件，不上传项目包：

```powershell
dotnet build .\Projects\ProjectARVRPro\ProjectARVRPro.csproj -c Release -p:Platform=x64
```

测试入口与打包上传命令见项目主题。只有明确发布该项目时才使用 `Scripts\package_project.bat ProjectARVRPro`。
