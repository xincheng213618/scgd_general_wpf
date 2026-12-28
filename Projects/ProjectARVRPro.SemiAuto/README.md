# ProjectARVRPro SemiAuto

独立的 ARVR + GECS 半自动操作软件。它通过两条 TCP 连接调用 ARVR 和真实 PG，不依赖 ColorVision 主程序或 ProjectARVRPro 插件运行。

它与 `ProjectARVRPro.IntegrationDemo` 是两个产品：

- `IntegrationDemo`：提供给外部客户的轻量协议和结果解析示例。
- `SemiAuto`：面向操作员的半自动软件，包含真实 PG 指令、配置持久化、执行门禁和结果查看。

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

## 运行

```powershell
dotnet run --project Projects/ProjectARVRPro.SemiAuto
```

或运行发布目录中的：

```powershell
.\ProjectARVRPro.SemiAuto.exe
```

窗口包含四个页签：

- `运行`：ARVR/PG 状态、连接操作、当前任务和通信日志。
- `配置`：连接参数、配置文件和指令映射。
- `结果`：测试摘要、测试项、原始 JSON 和 CSV 导出。
- `高级`：同步命令、直接确认、GECS 自定义指令和契约字段。

按实际画面 Key 读取 `Data.DistortionTestResults` 和 `Data.OpticCenterTestResults`。仅默认 `Distortion`、`Optical_Center` 同步写入旧单值字段。自定义 Key 只写专属字典，旧报文的动态数组仍可读取。实测十字中心位于 `OptCenterX` 和 `OptCenterY`（px）。五点重影从 `Data.LineGhostTestResults[Key]` 读取 `P1`～`P5`，`MeasurementUnavailable` 为真表示缺测。

从 `DistortionTestResults[Key].Points` 按原图顺序读取 `Point`、`Row`、`Column`（从 1 开始）、`X`、`Y`（px）和 `D`（径向偏差百分比，中心点为 0，其他点缺测时为空）。`Top`、`Bottom`、`Left`、`Right` 的 `Length`、`Angle`、`Distortion` 分别是原始边长（px）、倾斜角（°）、九点畸变（%）。上述明细仅供强类型读取，不参与判定或测试项展开。旧报文可能缺少这些字段。

旧 `OpticCenterTestResult` 使用自身的 `Key`，为空或缺省时按 `Optical_Center` 读取。样例中默认画面同时包含光学中心和图像中心的 X 倾角、Y 倾角、旋转角，`Optical_Center_G` 只包含光学中心三轴。

方块拖尾从 ProjectARVRPro 1.1.8.166 的 `Data.TrailingWidthTestResults[画面 Key]` 读取。每点 `Point` 从 1 起，`Top`、`Bottom`、`Left`、`Right` 分别提供上、下、左、右宽度（px）。各方向与 `MaxTrailingWidth` 共用上限，达到正上限即失败，0 表示仅测量。缺测时点列为空，最大值留空。

## 半自动流程

运行页的“PG 联动运行”是现场完整入口，执行顺序固定为：

```text
GECS POWER ON（携带 SN）
  -> 连接 ARVR 并发送 ProjectARVRInit
  -> ARVR SwitchPG
  -> EventName + ARVRTestType 匹配配置并发送 GECS 切图指令
  -> GECS END,OK 后发送 SwitchPGCompleted
  -> 重复切图，直到 ProjectARVRResult
  -> GECS POWER OFF
```

“内部运行全部”只发送 ARVR 原有的 `RunAll`，保留用于内部流程调试，不负责外部 GECS PG 切图。联动运行不依赖“自动执行”和“成功后确认”复选框，它会固定执行 PG 并仅在 PG 成功后确认 ARVR。

“暂停”在安全边界生效：已经发送的 PG 指令会完成，下一条 `SwitchPG` 会保持待处理，点击“继续”后再切图并确认。“取消”不再发送下一条确认，在当前 PG 指令或 ARVR 测试到达下一切图/最终结果边界后下电并断开。通信日志右上角“清除”只清空界面日志。

PG 切图回包只用于发出该指令的待处理请求。重连或收到新的切图请求后，旧回包不会替新请求发送确认。“断开 PG”期间暂停切图和确认，独立的 ARVR 连接可继续接收。ARVR 重连或启动联动会等上一轮电源收尾。如果上电回包仍在途，先等待回包，上电成功后向原 PG 和通道下电，再开始新一轮。

手动/可选自动流程仍可使用：

```text
ARVR SwitchPG
  -> EventName + ARVRTestType 匹配配置
  -> 首张图前 GECS POWER ON（携带 SN）
  -> 操作员点击“执行并确认”或启用自动执行
  -> GECS PG 返回 processing / END,OK / END,NG / ERROR
  -> 仅 END,OK 且成功匹配时确认 ARVR
  -> 收到最终 ProjectARVRResult 后 GECS POWER OFF
```

无映射、`END,NG`、`ERROR`、非法帧、断线、超时或 ARVR 确认发送失败时，不推进 ARVR 流程。

## 配置

首次启动读取 `Profiles\semi-auto-profile.sample.json`，默认提供 3 条禁用的 `SwitchPG` 切图映射。切图数量可在配置页新增或删除；保存后使用程序目录下的 `semi-auto-profile.json`。

主要字段：

| 字段 | 用途 |
| --- | --- |
| `ArvrHost` / `ArvrPort` | ARVR Socket 地址 |
| `PgHost` / `PgPort` | GECS PG Socket 地址 |
| `NetworkNumber` | GECS Network Number，范围 0–255 |
| `Channel` | PG Channel，范围 01–54 |
| `PgResponseTimeoutSeconds` | PG 单次回包等待时间 |
| `HeartbeatSeconds` | `ALIVE` 心跳间隔，0 表示禁用 |
| `AutoExecuteMappedPgCommand` | 收到请求后自动执行启用的映射 |
| `ConfirmArvrAfterPgSuccess` | PG 成功后自动确认 ARVR |
| `ManagePgPowerForRun` | 首次切图前自动开电、最终结果或异常结束后自动关电 |
| `Mappings` | `EventName + ARVRTestType` 到 GECS 指令模板的映射 |

指令模板支持 `{channel}`、`{testType}`、`{sn}`。`ARVRTestType` 必须按现场活动流程组核对；`*` 表示该事件的通配映射。

配置可以离线校验：

```powershell
.\ProjectARVRPro.SemiAuto.exe --validate-profile Profiles\semi-auto-profile.sample.json
```

## 协议

ARVR 使用无分隔 UTF-8 JSON。读取器处理 TCP 半包、粘包和连续 JSON 对象，忽略对象间及连接结束前的空白。对象收到一半时断开连接会报告报文截断。

GECS 使用：

```text
STX(0x02) + Network Number(1 byte) + Message Length(4 byte HEX-ASCII)
+ Message Text(ASCII) + ETX(0x03)
```

`processing` 会继续等待最终结果；`,END,NG` 和 `ERROR` 直接判为失败。成功回包优先按 `SuccessContains` 连续文本匹配；为兼容现场回包中的图片编号，也支持逗号字段按顺序匹配，但回包开头必须与实际发送的 PG 指令一致。例如配置 `,PATTERN,INDEX,END,OK` 可以匹配 `PG,01,PATTERN,INDEX,1,END,OK`，但不会误收图片编号 2 的回包。

收到映射请求时，日志先以 `Prepared (not sent)` 显示变量展开后的命令、Network、4 位 HEX 长度、正文/整帧字节数和完整 HEX；真正执行后再以 `Sent` 记录实际发送帧，以 `Received` 记录原始回包，并用 `Result [OK]` / `Result [NG]` 显示最终判定。`ALIVE` 仍按配置发送并参与读帧，但正常收发不写日志；只有心跳失败保留错误日志。

## 结果

收到 `ProjectARVRResult` 后保存原始 JSON 并导出扁平 CSV。键化结果、动态 POI、屏幕缺陷和常用标准结果均保留可追溯 `Path`。

黑场按 `BlackTestResults` 的画面 Key 展开点位和可选的 FOFO 对比度，默认 Key 为 `Black`。W51 和视场角流程在 `FieldOfViewTestResults` 中默认使用 `W51` 和 `White`。结果表与 CSV 保留各画面的值，跳过重复的 `BlackTestResult` 和 `W51TestResult` 兼容副本。只有旧字段的历史报文仍可读取。

自动保存和 `--parse-file` 共用结果命名。已有 JSON 或 CSV 占用名称时，两份新文件的基名一起加上 `_2`、`_3` 等序号，保留此前文件。

PG 联动、主动初始化和 RunAll 按原请求 `MsgID` 匹配成功回复。初始化读取首条 `SwitchPG`，RunAll 读取 `RunAll Code=0`。窗口和联机 CLI 用回复内的实际 SN 识别终态，跳过带其他 SN 的终态。终态先到时暂存。旧端一直没有可用确认时，收到断开、等待超时或达到消息上限后处理首条暂存终态。空 SN 终态和仅连接模式继续兼容旧端。

窗口收到与原请求事件和 `MsgID` 相符的负 `Code` 时结束本轮，显示服务端原因并丢弃暂存终态。若已联动上电，窗口尝试下电，并单独显示下电失败。

联机 CLI 检查本轮最终报文的 `Code` 并保存报文，再检查 `Data.TotalResult`。判定明确为 `true` 才能成功退出。离线解析的退出码反映解析与文件保存结果。

窗口在尝试 PG 下电并归档本轮最终报文后显示本轮状态。明确属于其他 SN 的终态会跳过下电、归档和状态收尾。明确通过且两项收尾均成功时显示绿色。测试失败、判定未确认、关电失败和归档失败会分别显示。

## 验证

```powershell
dotnet build Projects/ProjectARVRPro.SemiAuto/ProjectARVRPro.SemiAuto.csproj -c Release -p:Platform=x64
dotnet test Test/ProjectARVRPro.SemiAuto.Tests/ProjectARVRPro.SemiAuto.Tests.csproj -c Release -p:Platform=x64
cmd.exe /d /c Scripts\publish_project_arvrpro_semi_auto.bat --validate-only
```

`--validate-only` 会生成并校验临时 ZIP，但不会上传。

## 现场启用

1. 核对 ARVR 和 PG 地址。
2. 核对活动流程组中的 `ARVRTestType`。
3. 填写并单独验证 GECS 指令及成功回包特征。
4. 启用对应映射。
5. 先使用“执行并确认”逐项核对，再使用“PG 联动运行”完成整轮现场验收。
