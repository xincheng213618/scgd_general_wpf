# ProjectARVRPro 客户对接 Demo

这个目录是给外部系统、客户 MES、PLC 上位机或自动化中控使用的最小对接示例。它是 .NET Framework 4.8 + WPF 窗口项目，不依赖 ColorVision、ARVRPro 内部项目、算法 DLL、数据库、流程配置或 NuGet 包，只保留可以公开给客户的通信和结果契约。

Demo 版本为 `1.0.8`，使用 ProjectARVRPro 的标准嵌套结果。Socket 协议版本仍为 `1.0`。ZIP 内的 `package-info.json` 记录打包时的插件版本，现场联调结果需单独核对。

它演示五件事：

1. 通过 TCP 连接 ARVRPRO 默认端口 `6666`。
2. 发送 `ProjectARVRInit` / `SwitchPGCompleted` / `RunAll` / `AOITestSwitchImageComplete`。
3. 同步发送 `SwitchGroup` / `GetProcessEnable` / `SetProcessEnable` 管理命令并读取对应响应。
4. 用 WPF 窗口查看 `ProjectARVRResult`、测试项表格和 `W51TestResult`。
5. 收到最终 `ProjectARVRResult` 后自动保存原始 JSON 并导出扁平 CSV。

## 读取 35 点畸变

[畸变专用样例](Samples/distortion-35-points.json) 用 7 行 5 列合成点阵生成。中心为第 18 点，坐标为 (500, 700) px，D 为 0。第 19 点的 D 约为 −0.036%。样例含 11 个判定项，逐点和四边明细直接从 [DistortionTestResult](Contracts/Process/Distortion/DistortionTestResult.cs) 读取。

在本项目内，可用以下代码解析收到的完整报文 `json`。样例使用默认画面，现场请按实际 Key 读取。

```csharp
var data = ResultParser.Parse(json).Data;
if (data?.DistortionTestResults != null &&
    data.DistortionTestResults.TryGetValue("Distortion", out var grid))
{
    foreach (var p in grid.Points)
    {
        string d = p.D.HasValue ? p.D.Value.ToString("F5") + "%" : "缺测";
        Console.WriteLine($"P{p.Point} ({p.Row}, {p.Column})  X={p.X}  Y={p.Y}  D={d}");
    }
    foreach (var (name, edge) in new[] { ("Top", grid.Top), ("Bottom", grid.Bottom),
                                        ("Left", grid.Left), ("Right", grid.Right) })
    {
        if (edge != null)
            Console.WriteLine($"{name}  {edge.Length} px  {edge.Angle}°  {edge.Distortion}%");
    }
}
```

## 读取方块拖尾和五点重影（鬼影）

启动 Demo 后会自动加载 `Samples/project-arvr-result.json`。在测试项表格或导出 CSV 的 `Screen` 列查找下面的默认画面名。现场改过输出 Key 时，请使用实际名称。

| 项目 | 标准回包中的位置 | 样例核对 |
| --- | --- | --- |
| 方块拖尾 | `Data.TrailingWidthTestResults["TrailingWidth"]` | `MaxTrailingWidth.Value` 为 4 px，来自第 8 点上边 `Points[7].Top.Value`。上限 5 px，判定通过 |
| 五点重影，竖线测 X | `Data.LineGhostTestResults["LineGhostV"]` | 中心 `P3.Value` 为 0 px，表示未分辨出稳定副线 |
| 五点重影，横线测 Y | `Data.LineGhostTestResults["LineGhostH"]` | 中心 `P3.Value` 为 0.75 px |

方块拖尾使用 [TrailingWidthTestResult.cs](Contracts/Process/Ghost/TrailingWidthTestResult.cs)。从 ProjectARVRPro 1.1.8.166 起，遍历 `Points` 即可读取所有点。`Point` 是从 1 开始的点号，`Top`、`Bottom`、`Left`、`Right` 分别对应上、下、左、右。点数由 Flow 决定，九点样例共 37 项。CSV 保留 `P1_T` 等项名。

每边和整体最大值共用 `UpLimit`。例如 `Points[0].Top` 的 `Value` 为 1 px，`UpLimit` 为 5 px，`TestResult` 为 true。达到或超过正上限即失败，0 表示仅测量。缺测时 `MaxTrailingWidth.MeasurementUnavailable` 为 true，`Points` 为空。整机放行仍须核对 `Code` 和 `Data.TotalResult`。

五点重影的 `P1`～`P5` 依次为左上、右上、中心、左下、右下。`DragGhostTestResults` 保存历史拖影亮度比。

```csharp
var data = ResultParser.Parse(json).Data;
double? Px(ObjectiveTestItem item) => item?.MeasurementUnavailable == false ? (double?)item.Value : null;
if (data?.TrailingWidthTestResults?.TryGetValue("TrailingWidth", out var width) == true && width != null)
{
    double? maxPx = Px(width.MaxTrailingWidth);
    foreach (var p in width.Points)
    {
        Console.WriteLine($"POI{p.Point} 上 {Px(p.Top)} 下 {Px(p.Bottom)} 左 {Px(p.Left)} 右 {Px(p.Right)} px");
        double? topLimit = p.Top?.UpLimit;
        bool? topPassed = p.Top?.TestResult;
    }
}
double? centerXPx = null, centerYPx = null;
if (data?.LineGhostTestResults?.TryGetValue("LineGhostV", out var vertical) == true &&
    vertical?.P3?.MeasurementUnavailable == false)
    centerXPx = vertical.P3.Value;
if (data?.LineGhostTestResults?.TryGetValue("LineGhostH", out var horizontal) == true &&
    horizontal?.P3?.MeasurementUnavailable == false)
    centerYPx = horizontal.P3.Value;
```

## 下载源码和读取 W255 亮度

在 ProjectARVRPro 打开 **流程处理配置 → 外部对接**，点击 **刷新版本**，再点击 **下载最新版**。解压 ZIP 后可直接运行 `ProjectARVRPro.IntegrationDemo.exe`。已有 C# 项目可复制整个 `Contracts` 目录。固定 W255 类在 [W255TestResult.cs](Contracts/Process/W255/W255TestResult.cs)，按画面的亮色度类在 [LuminanceChromaticityTestResult.cs](Contracts/Process/KeyedResults/LuminanceChromaticity/LuminanceChromaticityTestResult.cs)。

固定 W255 的亮度字段位于 `Data.W255TestResult`。按 Key 亮色度从 `Data.LuminanceChromaticityTestResults[画面 Key]` 读取。两者均支持 `AverageLuminance`、`MaximumLuminance`、`MinimumLuminance`，单位为 nit。三项中与 `White` 对应项完全相同的兼容副本只在测试项表格和 CSV 中显示一次，原始 JSON 与强类型对象保留两份。旧报文缺项时保留 `null`，实测零值照常读取。

```csharp
var data = ResultParser.Parse(json).Data;
double? averageNit = data?.W255TestResult?.AverageLuminance?.Value;
double? maximumNit = data?.W255TestResult?.MaximumLuminance?.Value;
double? minimumNit = data?.W255TestResult?.MinimumLuminance?.Value;
```

在解压目录运行以下命令可离线核对 [固定 W255 九点样例](Samples/w255-nine-points.json)。平均亮度为 98 nit，最大为 110 nit，最小为 90 nit，中心点为 100 nit。

```powershell
.\ProjectARVRPro.IntegrationDemo.exe --parse-file .\Samples\w255-nine-points.json
```

## 公开代码边界

可以直接给客户看的对接模型在：

- [Contracts/ObjectiveTestResult.cs](Contracts/ObjectiveTestResult.cs)
- [Contracts/ObjectiveTestItem.cs](Contracts/ObjectiveTestItem.cs)
- [Contracts/Process/OpticCenter/RgbCrossViewResult.cs](Contracts/Process/OpticCenter/RgbCrossViewResult.cs)
- [Contracts/Process/W51/W51TestResult.cs](Contracts/Process/W51/W51TestResult.cs)
- [Contracts/Process](Contracts/Process)
- [Contracts/Socket](Contracts/Socket)
- [Contracts/MVVM/ViewModelBase.cs](Contracts/MVVM/ViewModelBase.cs)

其中包含请求/响应壳、`SwitchPG`、当前标准 `ObjectiveTestResult`，以及按 ARVRPro 目录拆分的各类 `*TestResult`：

```csharp
public class W51TestResult : ViewModelBase
{
    public ObjectiveTestItem HorizontalFieldOfViewAngle { get; set; }
    public ObjectiveTestItem VerticalFieldOfViewAngle { get; set; }
    public ObjectiveTestItem DiagonalFieldOfViewAngle { get; set; }
}
```

这份契约代码只描述 JSON 字段，并内置了一个可独立复制的 `ViewModelBase`，不依赖 ARVRPro 的流程、算法、数据库、UI 或任何内部项目。

当前标准 `Data` 使用以下三类结果：

| 类型 | 顶层字段 | 说明 |
| --- | --- | --- |
| 键化结果 | `BlackTestResults`、`FieldOfViewTestResults`、`DistortionTestResults`、`OpticCenterTestResults`、`LuminanceChromaticityTestResults`、`LuminanceChromaticityYWTestResults`、`ChessboardTestResults`、`LineGhostTestResults`、`TrailingWidthTestResults`、`RingGhostTestResults`、`StrayLightTestResults`、`DragGhostTestResults`、`MTFHV0478_5TestResults`、`DynamicMTFHV058TestResults`、`MTFH07TestResults`、`MTFV07TestResults` | 第一层 Key 是流程配置的输出名称，应枚举实际返回的画面。YW 结果内分别保存 12X7、8X7 两组 POI，以及各组平均亮度、亮度均匀性和色度均匀性。 |
| 动态结果 | `DynamicTestResults`、`DynamicPoixyuvDatas`、`DynamicScreenDefectResults`、`DynamicRgbCrossResults` | 分别承载动态 `ObjectiveTestItem`、POI 光色数据、屏幕缺陷汇总/缺陷框，以及十字 RGB 边缘和 G 基准通道对比结果。 |
| 固定与兼容结果 | `W51TestResult`、`W255TestResult`、`BlackTestResult`、`ChessboardTestResult`、`MTFHVTestResult`、`MTFHV048TestResults`、`MTFHV058TestResults`、`DistortionTestResult`、`OpticCenterTestResult` | 默认画面保留兼容字段。只返回旧字段的历史报文仍可解析。 |

按实际画面 Key 读取 `Data.DistortionTestResults` 和 `Data.OpticCenterTestResults`。仅默认 `Distortion`、`Optical_Center` 同步写入旧单值字段。自定义 Key 只写专属字典，旧报文的动态数组仍可读取。实测十字中心位于 `OptCenterX` 和 `OptCenterY`（px）。

从 `DistortionTestResults[Key].Points` 按原图顺序读取 `Point`、`Row`、`Column`（从 1 开始）、`X`、`Y`（px）和 `D`（径向偏差百分比，中心点为 0，其他点缺测时为空）。`Top`、`Bottom`、`Left`、`Right` 的 `Length`、`Angle`、`Distortion` 分别是原始边长（px）、倾斜角（°）、九点畸变（%）。上述明细仅供强类型读取，不参与判定或测试项展开。旧报文可能缺少这些字段。

旧 `OpticCenterTestResult` 使用自身的 `Key`，为空或缺省时按 `Optical_Center` 读取。样例中默认画面同时包含光学中心和图像中心的 X 倾角、Y 倾角、旋转角，`Optical_Center_G` 只包含光学中心三轴。

W51 和视场角流程默认分别写入 `FieldOfViewTestResults["W51"]` 和 `FieldOfViewTestResults["White"]`。两者都能更新 `W51TestResult`，多画面时应按 Key 取值。黑场默认写入 `BlackTestResults["Black"]` 和 `BlackTestResult`。每个黑场包含 `PoixyuvDatas`，未计算对比度时 `FOFOContrast` 可为空。结果表与 CSV 只展开一次兼容副本，原始 JSON 保留全部字段。

`LuminanceChromaticityTestResults[实际配置 Key].ColorCenterRmsToD65` 和 `W255TestResult.ColorCenterRmsToD65` 表示有效 POI 相对 D65 的均方根色度距离，与 `ColorUniformity` 是两个独立测试项。亮色度 Key 为 `White` 时，该指标也同步到 W255 兼容结果。当前服务端为兼容历史数据，`ColorUniformity.Name` 可能返回历史拼写 `Conlor_Uniformity(Δu'v'max)`；对接程序应按 JSON 属性 `ColorUniformity` 取值，不要把内部 `Name` 字符串当成固定键。`ChessboardTestResult` 当前包含 `ChessboardContrast` 和 `AverageBlackLuminance`。光学畸变使用 `DistortionTestResult.OpticDistortion`，兼容旧字段 `Optic_Distortion`。

### 标准结果与 Legacy 结果

标准结果和 Legacy 结果是两个独立的 `Data` 形态，不是同一对象里同时出现的新旧字段：

- 未启用 `UseLegacyARVROutput` 时，`Data` 是本页描述的现代嵌套 `ObjectiveTestResult`。
- 启用 `UseLegacyARVROutput` 时，ProjectARVRPro 会先转换为扁平的 `LegacyARVRObjectiveTestResult`，再把这个独立对象放进 `Data`。
- 本目录的样例 JSON 使用标准结果形态。对接 Legacy 现场时，应以该现场实际报文和旧版字段清单为准，不能把本样例的嵌套路径套到 Legacy `Data` 上。

## 窗口版

无参数启动会打开 WPF 窗口：

```powershell
dotnet run --project Projects/ProjectARVRPro.IntegrationDemo
```

如果已经编译或发布，也可以直接运行：

```powershell
.\ProjectARVRPro.IntegrationDemo.exe
```

窗口里可以：

- 加载样例 JSON。
- 打开客户现场保存的 `ProjectARVRResult` JSON。
- 直观看到 `W51TestResult` 的三个字段。
- 查看所有 `ObjectiveTestItem` 的扁平表格，表格列可拖动调整，长字段可横向滚动。
- 查看键化结果、动态 POI 和屏幕缺陷数据；POI 会展开为光色测试项，屏幕缺陷汇总与每个缺陷框的标量字段也会进入表格和 CSV。
- 设置输出目录、接收超时秒数和最大消息数。
- 连接 ARVRPRO TCP Server，执行 `ProjectARVRInit` 或 `RunAll`。
- 点击“仅连接”建立连接但不启动测试，再选择 `SwitchGroup`、`GetProcessEnable` 或 `SetProcessEnable`，填写 Params 后发送同步命令；响应显示在通信日志中。
- 自动去重确认 `SwitchPG` / `AoiSwitchPG`，避免同一切图请求被重复确认。
- 收到 `ProjectARVRResult` 后自动保存 JSON 并导出 CSV，路径会显示在通信日志里。
- 窗口只保存当前连接收到的最终结果。断开或重连会使旧连接已排队的回调失效。
- 在“字段说明”页查看常用光学参数含义。
- 手动保存当前扁平 CSV。

也可以显式指定窗口模式：

```powershell
dotnet run --project Projects/ProjectARVRPro.IntegrationDemo -- --ui
```

## 离线解析样例

先不连接设备，只验证解析方式：

```powershell
dotnet run --project Projects/ProjectARVRPro.IntegrationDemo -- --parse-file Projects/ProjectARVRPro.IntegrationDemo/Samples/project-arvr-result.json
```

编译后 exe 用法：

```powershell
.\ProjectARVRPro.IntegrationDemo.exe --parse-file Samples\project-arvr-result.json
```

输出目录默认为 `output`，会生成：

- `ProjectARVRResult_*.json`：保存后的原始响应
- `ProjectARVRResult_*_items.csv`：扁平化后的测试项清单，包含 `Description` 字段说明列

自动保存和离线解析使用相同的命名规则。JSON 或 CSV 的名称已被占用时，两份新文件的基名一起追加 `_2`、`_3` 等序号，已有文件保留。

随项目提供的样例包含上表中的键化结果、动态 POI、屏幕缺陷和十字 RGB 结果，并覆盖 `W255TestResult.ColorCenterRmsToD65` 和 `ChessboardTestResult.AverageBlackLuminance`。离线解析后，键化 `ObjectiveTestItem`、YW 两组 POI 光色项、动态 POI、屏幕缺陷汇总和每个缺陷框的标量字段都会进入扁平 CSV，并保留可追溯到原始 JSON 的 `Path`。十字结果按强类型模型保留在 `ObjectiveTestResult.DynamicRgbCrossResults`。

## 光学参数说明

| 字段/参数 | 含义 | 常见单位 |
| --- | --- | --- |
| `HorizontalFieldOfViewAngle` | 水平视场角，画面水平方向可观察范围。 | degree |
| `VerticalFieldOfViewAngle` | 垂直视场角，画面垂直方向可观察范围。 | degree |
| `DiagonalFieldOfViewAngle` | 对角线视场角，画面对角方向可观察范围。 | degree |
| `LuminanceUniformity` | 亮度均匀性，通常按最小亮度/最大亮度*100% 计算，越高越均匀。 | % |
| `ColorUniformity` | 色度均匀性，通常取各测点最大 Delta u'v'，越小越均匀。 | 无 |
| `ColorCenterRmsToD65` | W255 有效 POI 相对 D65 的 RMS Delta u'v'，越小越接近 D65。 | 无 |
| `CenterLuminance` | 键化亮色度结果中的中心点亮度。 | cd/m^2 |
| `CenterLunimance` | W255 兼容结果中的历史拼写。 | cd/m^2 |
| `AverageLuminance` | 各测点修正后亮度的算术平均值，按平均亮度配方修正。 | nit |
| `MaximumLuminance` / `MinimumLuminance` | 最大、最小亮度，分别应用各自的配方。 | nit |
| `CenterCorrelatedColorTemperature` | 中心相关色温 CCT。 | K |
| `CenterCIE1931ChromaticCoordinatesx/y` | 中心点 CIE 1931 色品坐标 x/y。 | 无 |
| `CenterCIE1976ChromaticCoordinatesu/v` | 中心点 CIE 1976 色品坐标 u'/v'。 | 无 |
| `FOFOContrast` | 白场/黑场对比关系。 | % |
| `ChessboardContrast` | 棋盘格亮暗区域对比度。 | 由配置决定 |
| `AverageBlackLuminance` | 棋盘格本地修正后的暗区平均亮度；数据库结果模式下可能为空。 | cd/m^2 |
| `HorizontalTVDistortion` / `VerticalTVDistortion` | 水平/垂直 TV 几何畸变比例。 | % |
| `OpticDistortion` | 光学畸变，兼容旧字段 `Optic_Distortion`。 | % |
| `MaximumTiltDegrees` / `MaximumEdgeLengthDifferencePercent` | 四边最大倾斜角、最大对边长度差比例。 | ° / % |
| `GMR1` / `GMR2` | 一级、二级圆环鬼影相对主像的亮度比。 | % |
| `DistortionTop/Bottom/Left/Right` | 九点法上/下/左/右局部畸变。 | % |
| `KeystoneHoriz` / `KeystoneVert` | 水平/垂直梯形畸变。 | % |
| `ImageCenter*` | 图像中心偏移、倾斜或旋转。 | degree |
| `OptCenter*` | 光学中心偏移、倾斜或旋转。 | degree |
| `MTF_*` | 调制传递函数，描述成像清晰度/解析力；H/V 表示方向，0F/0.3F/0.6F/0.7F/0.8F 表示视场位置。 | % |
| `DynamicPoixyuvDatas` | 按输出名称分组的 POI 光色数据，包含 XYZ、xy、uv、CCT 和波长。 | 按子字段 |
| `DynamicScreenDefectResults` | 按输出名称分组的屏幕缺陷汇总和缺陷框参数。 | 像素/算法值 |
| `DynamicRgbCrossResults` | 按输出名称分组的十字 RGB 分离结果；`Comparisons` 使用 `R-G`、`B-G` 表示相对 G 基准的边缘偏移和判定。 | pixel |

`ObjectiveTestItem.Value` 是数值，`TestValue` 是显示文本，`Unit` 是单位，`TestResult` 是单项判定。`ExclusiveLowerLimit` 或 `ExclusiveUpperLimit` 为真时，等于对应的 `LowLimit` 或 `UpLimit` 也不通过。`MeasurementUnavailable=true` 表示缺测，表格和 CSV 将数值留空。

## 联机测试

联机初始化、RunAll 和切图确认会推进现场测试，切换组和设置启用状态会修改宿主配置。执行前确认目标 host/port 和现场操作权限。

WPF 默认勾选两类自动确认，“仅连接”也会接收并自动回复切图请求。Demo 不控制或核验实际画面；需要人工或其它系统完成切图时，连接前取消自动确认，完成后再发送确认。CLI 默认询问，启用下方自动确认参数则直接回复。

标准外部触发流程：

```powershell
dotnet run --project Projects/ProjectARVRPro.IntegrationDemo -- --host 127.0.0.1 --port 6666 --sn SN001 --mode init
```

收到 `SwitchPG` 后，CLI 模式会提示是否发送 `SwitchPGCompleted`。如果现场想自动确认：

```powershell
dotnet run --project Projects/ProjectARVRPro.IntegrationDemo -- --host 127.0.0.1 --port 6666 --sn SN001 --mode init --auto-confirm-switchpg --auto-confirm-aoi
```

一键执行流程：

```powershell
dotnet run --project Projects/ProjectARVRPro.IntegrationDemo -- --host 127.0.0.1 --port 6666 --sn SN001 --mode runall
```

联机 CLI 和 WPF 主动测试按请求 `MsgID` 从 `RunAll Code=0` 或初始化的首条 `SwitchPG` 取得服务端确认的实际 SN。它们会跳过带其他 SN 的 `ProjectARVRResult`，确认先于或晚于终态均可匹配。旧端始终未给出可用确认时，收到断开、等待超时或达到消息上限后处理首条暂存终态。空 SN 终态仍按兼容方式接收。WPF 的“仅连接”按当前连接直接接收终态。

WPF 主动测试收到与原请求事件和 `MsgID` 相符的负 `Code` 时结束本轮，显示服务端原因并丢弃暂存终态。初始化被拒绝时的回复事件是 `ProjectARVRInit`。

最终 `Data.TotalResult` 明确为 `true` 才能成功退出，兼容布尔字符串 `"true"`。本轮收到可解析的负 `Code`、最终判定失败或缺失，或等待结束仍无可用终态时，CLI 以非零退出码结束。

通过 `Code` 检查的最终报文先保存 JSON 和 CSV，再检查判定。MES 还须核对会话、服务端确认的 SN 和所选标准或 Legacy 结构，再执行放行。

### 同步管理命令

三个管理命令仍使用同一个 `6666` TCP JSON 连接。请求外壳不变，差异只在 `EventName` 和字符串类型的 `Params`：

| EventName | Params | 成功响应 Data |
| --- | --- | --- |
| `SwitchGroup` | 非空流程组名称，例如 `Model_A_Group` | `{GroupName, MetaCount}` |
| `GetProcessEnable` | 空字符串 | `{ActiveGroupName, Count, Items}`；每项含 `Index`、`Name`、`FlowTemplate`、`ProcessTypeName`、`IsEnabled` |
| `SetProcessEnable` | 推荐使用 `{"Items":[{"Index":0,"IsEnabled":true}]}` JSON 字符串 | `{ActiveGroupName, Applied, NotFound}`；全部应用时 `Code=0`，部分索引不存在时 `Code=1` |

`SetProcessEnable.Params` 在 TCP 外层报文中仍是字符串，而不是嵌套对象；序列化后的报文会把内部双引号转义。服务端也接受直接数组 `[{"Index":0,"IsEnabled":true}]` 或单个 `{ "Index":0,"IsEnabled":true }`，但建议统一使用 `Items` 外壳。索引应先从当前组的 `GetProcessEnable` 响应读取；Legacy 模式可能改变索引偏移，不要自行按列表位置猜测。

CLI 用法：

```powershell
dotnet run --project Projects/ProjectARVRPro.IntegrationDemo -- --host 127.0.0.1 --port 6666 --switch-group Model_A_Group
dotnet run --project Projects/ProjectARVRPro.IntegrationDemo -- --host 127.0.0.1 --port 6666 --get-process-enable
dotnet run --project Projects/ProjectARVRPro.IntegrationDemo -- --host 127.0.0.1 --port 6666 --set-process-enable '{"Items":[{"Index":0,"IsEnabled":true}]}'
```

每次 CLI 调用只发送一个同步命令；它只把 `EventName` 和 `MsgID` 都与请求一致的报文视为对应响应，同名但 `MsgID` 不同的报文会跳过并继续等待。匹配后会打印 `Code`、`Msg` 和完整 JSON；`Code < 0` 时以非零退出码结束，其他响应正常结束。同步命令不能和 `--mode init|runall` 同时使用。`Code=1` 部分应用、缺失或不可解析的 Code 都不会被负数判断拒绝；应检查 `Applied` / `NotFound` 和响应必需字段。该响应匹配是 CLI 行为，WPF 只发送并显示通信日志。

可按现场情况调整等待保护：

```powershell
dotnet run --project Projects/ProjectARVRPro.IntegrationDemo -- --host 127.0.0.1 --port 6666 --sn SN001 --timeout-seconds 300 --max-messages 200
```

等待参数默认分别为300秒、200条。超时针对**每次读出一个完整JSON对象**，不包含建连、发送或 CLI 的人工确认等待，也不是整轮测试总时限；其它事件和重复消息同样占用消息数。超时会释放本地流，没有发送停止测试命令。WPF 收到最终结果或达到消息上限后结束本轮接收，需要重新连接才能开启下一轮接收。

自动确认在当前连接内优先按 `EventName + MsgID` 去重；MsgID 为空时用 `EventName + SerialNumber + ARVRTestType`。去重只约束自动确认路径，手动按钮不经过该集合；发送前已登记的键也不会因发送失败自动恢复，不能将去重理解为对端已收到。

## 发布给客户

客户只需要 Windows + .NET Framework 4.8 Runtime。建议发布为一个普通文件夹：

```powershell
dotnet publish Projects/ProjectARVRPro.IntegrationDemo/ProjectARVRPro.IntegrationDemo.csproj -f net48 -c Release -p:Platform=x64 -o artifacts/ProjectARVRPro.IntegrationDemo
```

普通发布目录包含可执行文件和 `Samples`。需要源码时，请使用“外部对接”页的完整 ZIP。复用通信和解析代码时应一并复制以下文件。

- `Contracts` 整个文件夹
- `Program.cs` 中的通信及解析类型、`ArvrResultCorrelation.cs` 和 `JsonStreamMessageReader.cs`。`ResultParser` 依赖同文件的 POI 转换器、解析结果、行模型和字段说明类型。

这些代码不依赖本仓库其他文件。十字结果还会用到 `Contracts/Recipe/RecipeBase.cs` 中的判定参数快照，该文件已经包含在整个 `Contracts` 目录内。WPF 窗口只是演示壳，客户自己的 WinForms 软件可以只复用通信和解析部分。

### 发布到 ColorVision 下载服务

仓库提供了独立的 Demo 发布入口。它会发布 `net48/x64`、运行样例解析冒烟检查、生成版本化 ZIP 和 `latest.json`，并在上传后重新下载核对文件大小与 SHA-256：

```powershell
# 只构建和校验，不上传
.\Scripts\publish_project_arvrpro_integration_demo.bat --validate-only

# 上传 ZIP，校验成功后再更新 latest.json
.\Scripts\publish_project_arvrpro_integration_demo.bat
```

如需保留本地制品，可增加 `--output-dir artifacts\ProjectARVRPro.IntegrationDemo`。远端目录固定为 `Tool/ProjectARVRPro.IntegrationDemo/`；ProjectARVRPro 的“外部对接”页读取其中的 `latest.json`，再通过现有 HTTP 下载服务获取 ZIP。采用 HTTP 时传输不加密；面板下载后比较清单中的大小与 SHA-256，失败时不报告成功并尝试删除文件。该校验比较内容与清单，不验证发布者身份。元数据 `verifiedProjectARVRProVersion` 取自构建时插件项目版本，发布脚本的离线解析检查不等于该版本已完成联机联调。

## 报文说明

请求是 UTF-8 JSON 字符串，不额外追加换行符：

```json
{
  "Version": "1.0",
  "MsgID": "req-001",
  "EventName": "ProjectARVRInit",
  "SerialNumber": "SN001",
  "Params": ""
}
```

最终结果是 `ProjectARVRResult`：

```json
{
  "Version": "1.0",
  "EventName": "ProjectARVRResult",
  "Code": 0,
  "Msg": "ARVR Test Completed",
  "SerialNumber": "SN001",
  "Data": {
    "FieldOfViewTestResults": {
      "White": {
        "HorizontalFieldOfViewAngle": {
          "Name": "Horizontal_Field_Of_View_Angle",
          "Value": 95.2,
          "LowLimit": 90,
          "UpLimit": 100,
          "Unit": "degree",
          "TestResult": true
        }
      }
    },
    "ChessboardTestResult": {
      "AverageBlackLuminance": {
        "Name": "AverageBlackLuminance",
        "Value": 5.7,
        "UpLimit": 8.0,
        "Unit": "cd/m2",
        "TestResult": true
      }
    },
    "TotalResult": true,
    "TotalResultString": "PASS"
  }
}
```

结果解析分为以下部分：

- 强类型契约：见 `Contracts` 文件夹，适合客户在自己的 C# 项目里直接复制当前标准结果字段模型。
- 通用扁平化：递归遍历自定义 Key，并按 `ObjectiveTestItem` 的形态识别测试项；对象里需包含 `Value`，并且包含 `LowLimit` / `UpLimit` / `TestResult` 中至少一个字段。
- 结构化展开：把 `PoixyuvDatas` / `DynamicPoixyuvDatas` 转成 Lv、Cx、Cy、u'、v'、CCT、Wave 等行，并把 `DynamicScreenDefectResults` 的汇总字段与 `Defects[i]` 标量字段转成带原始 `Path` 的行。

结构化展开只覆盖约定的 POI 和屏幕缺陷字段，不会把任意 JSON 标量都当成测试项。强类型解析失败会记录错误并继续尝试通用展开，因此生成 CSV 不证明强类型模型完全匹配。Legacy `Data` 是另一套扁平契约，应按现场模式单独解析。

自动保存先暂存 JSON 和 CSV，再依次保存到结果目录。输出重名时两份文件一起追加序号。离线 `--parse-file` 的退出码反映解析与文件保存结果。

## 对接建议

- 业务判定读 `Data.TotalResult`，界面可显示 `Data.TotalResultString`。
- 详细测试项读取 `ObjectiveTestItem.Value`，单位读 `Unit`，上下限读 `LowLimit` / `UpLimit`。
- 键化字典的 Key 来自流程配置；按返回的 Key 枚举，不要只处理示例中的 `White`。
- 对接前确认现场输出的是标准结果还是 Legacy 结果，并固定对应解析路径。
- 修改流程启用状态时先调用 `GetProcessEnable`，再把响应中的 `Index` 原样用于 `SetProcessEnable`。
- TCP 是流式协议，客户端读取时要能处理半包和粘包；本 demo 的 `JsonStreamMessageReader` 用大括号配平方式拆 JSON 对象。
- 联机等待应设置超时和最大消息数，避免流程中断后客户端一直卡住。
- 现场联调时，建议保存完整原始 JSON。字段变化时，原始报文比截图和口头描述更容易定位问题。
