---
knowledge_id: "projects.arvr-pro-protocol"
knowledge_type: "reference"
status: "current"
summary: "ARVRPro TCP/JSON 对接：初始化与 RunAll、流程启用设置、切图确认、AOI 切图节点、状态码和最终结果关联；说明分帧与并发会话限制。"
aliases: ["ARVR TCP 协议","ARVRPRO TCP 通讯协议手册","ProjectARVRInit","SwitchPG","SwitchPGCompleted","SwitchGroup","RunAll","GetProcessEnable","SetProcessEnable","ARVRTestType","Partial applied","No enabled ARVR flow","ARVR test is busy","ProjectARVRResult","AoiSwitchPG","AOITestSwitchImageComplete","外部切图","ExternalImageSwitchNode","UseLegacyARVROutput","SNlocked"]
code_paths: ["Projects/ProjectARVRPro/Services/SocketControl.cs","Projects/ProjectARVRPro/Services/LuxDeviceMeasurements.cs","Projects/ProjectARVRPro/Services/LocalVidFocus.cs","Projects/ProjectARVRPro/Services/RunAllSocket.cs","Projects/ProjectARVRPro/Services/SwitchGroupSocket.cs","Projects/ProjectARVRPro/Services/ProcessEnableSocket.cs","Projects/ProjectARVRPro/Flow/ExternalImageSwitchNode.cs","Projects/ProjectARVRPro/Services/ExternalImageSwitchService.cs","Projects/ProjectARVRPro/Services/AOITestSwitchImageCompleteHandler.cs","Projects/ProjectARVRPro/ARVRWindow.xaml.cs","Projects/ProjectARVRPro/ProjectARVRProConfig.cs","Projects/ProjectARVRPro/ObjectiveTestResult.cs","Projects/ProjectARVRPro/LegacyARVR/","UI/ColorVision.SocketProtocol/SocketManager.cs","UI/ColorVision.SocketProtocol/SocketJsonDispatcher.cs","UI/ColorVision.SocketProtocol/SocketConfig.cs"]
related: ["projects.arvr-pro","projects.arvr-pro-processes","projects.arvr-pro-demo","ui.socket-protocol"]
---

# ARVRPro TCP 通讯协议

外部产线控制程序通过 TCP/JSON 初始化 ARVRPro 测试、切换流程组、确认画面切换并接收测试结果。本页说明服务端报文和执行条件；可复用的客户端、离线样例及其限制见 [Integration Demo](./project-arvr-pro-integration-demo.md)。接入前记录实际项目包版本，不能只凭报文中的 `Version` 判断兼容性。

## 建立连接

1. 在 ColorVision 中加载 `ProjectARVRPro`，确认[活动流程组、Flow 模板、解析器和 Recipe](./project-arvr-pro-processes.md)已配置，所需设备与 Flow 服务可用。
2. 在“通信协议”设置中启用 Socket Server，选择 **Json**。默认监听 `0.0.0.0:6666`，默认接收缓冲区为 10,240 字节；服务默认未启用。
3. 客户端连接现场配置的地址和端口，以 UTF-8 发送 JSON。端口、防火墙和协议模式不一致时，先排查[通用 Socket 服务](../ui-components/ColorVision.SocketProtocol.md)。
4. 保持一个控制连接，串行完成当前产品的测试，再开始下一个 SN。`SocketControl.Current.Stream` 保存异步切图和结果的回包连接。初始化、`RunAll` 或旧版流程启动被忙碌拒绝时，拒绝回复发给请求方，当前 SN、测量状态和控制连接保留。普通切图确认须来自正在等待的连接。仅 LUX 握手或查询同样保留该连接。最终结果在发送前读取当前 Stream，发送失败会记录异常。

现场调度联调需接入相机和光谱仪，核对控制连接归属及切图断线后的恢复。

### TCP 消息边界

主服务把每次 `NetworkStream.Read` 得到的内容直接反序列化为一条 JSON 请求，没有长度头、分隔符或半包缓存。客户端应串行发送小报文，避免主动拆分或拼接请求；**一次 TCP Write 仍不能保证服务端恰好一次 Read 完整收到**，这是当前接收实现的限制。

服务端发送的 JSON 也没有额外结束符。客户端接收必须缓存半包，并从连续字节流中提取完整 JSON 对象，不能把每次 Read 当成一条最终结果。Demo 提供这种客户端读取示例，但不会改变服务端的接收限制。联调应覆盖真实网络条件下的分包、粘包和断线；不能仅用本机一次往返证明可靠性。

## 报文字段

请求示例：

```json
{
  "Version": "1.0",
  "MsgID": "req-001",
  "EventName": "ProjectARVRInit",
  "SerialNumber": "SN12345678",
  "Params": null
}
```

| 字段 | 请求与响应约定 |
| --- | --- |
| `EventName` | 请求必填，按大小写精确匹配 handler；响应可能换成下一动作，例如初始化返回 `SwitchPG` |
| `MsgID` | 客户端可提供请求标识；直接响应通常回显，普通切图和最终结果推送使用空字符串，外部切图节点生成唯一请求 ID。它不是所有服务端事件的统一去重键 |
| `Version` | 客户端建议填 `1.0`；当前未做版本协商/校验，部分直接响应未赋值而返回 `null`，主动推送一般为 `1.0` |
| `SerialNumber` | 初始化或 RunAll 建立产品 SN；后续确认不负责切换 SN。最终报文携带当前 SN，客户端需核对归属 |
| `Params` | 字符串或 `null`。需要对象参数时，将 JSON 序列化后放入这个字符串，不能直接传嵌套对象 |
| `Code` / `Msg` | 响应状态和说明；按具体事件解释，不以正负号统一判断成功 |
| `Data` | 响应的附加对象；没有附加数据时可为 `null` |

下文示例只展示与动作有关的字段。未设置的引用字段可能序列化为 `null`，客户端不应把它们一律视为必填。

## 选择执行方式

| 方式 | 交互流程 | 适用条件 |
| --- | --- | --- |
| 外部逐步切图 | `ProjectARVRInit` → `SwitchPG` → 外部切图 → `SwitchPGCompleted`；重复到 `ProjectARVRResult` | 外部控制程序掌握每一步普通 PG 画面切换 |
| 一键运行 | `RunAll` → 开始确认 → 等待 `ProjectARVRResult` | 活动组及每步内部切图、设备和预处理已配置好 |
| 旧版指定模板 | 两个空格的 `EventName`，`Params` 填写流程模板键 | ARVRPro 窗口已打开 |
| 单次 VID | `MeasureVID` → 等待同名结果 | 相机已配置 VID 映射及测量方式 |

RunAll 自行初始化本轮会话，不需要先发 `ProjectARVRInit`，执行过程中也不等待普通 `SwitchPGCompleted`。AOI Flow 内部的外部切图节点可以出现在任一种方式中，见[AOI 切图](#aoi-切图)。

### 初始化：ProjectARVRInit

发送上面的初始化请求。存在启用步骤时，服务端打开/复用项目窗口，清空本轮累计结果与执行位置，尝试使用去除首尾空白后的 SN；SN 为空则自动生成。`SNlocked` 开启时配置保留原有 SN，客户端应核对服务端确认值，不假定请求 SN 已被采用。成功直接返回第一条启用步骤的切图请求：

```json
{
  "MsgID": "req-001",
  "EventName": "SwitchPG",
  "Code": 0,
  "SerialNumber": "SN12345678",
  "Data": { "ARVRTestType": 0 }
}
```

`ARVRTestType` 是活动组中步骤的**外部索引**，不保证从 0 开始，也不是固定测试类型枚举。首条启用步骤可能位于组中间；Legacy 输出还会使索引加 1，具体见[查询与设置启用状态](#查询与设置启用状态)。

没有启用步骤时，返回 `EventName=ProjectARVRInit`、`Code=-2`、`Msg="No enabled ARVR flow"`。步骤启动、流程运行、RunAll 执行、批次回写或结果导出期间，初始化返回 `Code=-4`、`Msg="ARVR test is busy"`，保留原会话。仅等待外部普通切图确认时，仍可用重新初始化建立连接。客户端应等上一轮结束后再开始其他产品。

### 普通切图：SwitchPG 与 SwitchPGCompleted

收到 `SwitchPG` 后，客户端按 `Data.ARVRTestType` 找到配置对应的画面，实际切图完成后发送：

```json
{
  "Version": "1.0",
  "MsgID": "req-002",
  "EventName": "SwitchPGCompleted",
  "SerialNumber": "SN12345678"
}
```

项目窗口存在时不返回单独 ACK。服务端从当前执行位置之后查找下一条启用步骤，按配置切图/预处理并启动 Flow，处理结果后推送下一条 `SwitchPG` 或最终 `ProjectARVRResult`。后续 `SwitchPG` 的 `MsgID` 为空，`Msg` 一般为 `Switch PG`，允许失败后继续时可能带上一流程失败说明。

窗口继续运行时，成功步骤完成批次回写和结果保存后，服务端解除本步骤的回写保护，再发送下一条 `SwitchPG` 或最终 `ProjectARVRResult`。客户端收到 `SwitchPG` 后可回送切图确认，收到最终结果后可发起下一轮。

同一 TCP 连接写入 `SwitchPG` 成功后才开始等待确认。服务端只处理该连接对当前待确认切图的一次确认。其它连接、无待确认切图、回写及收尾期间的确认会被忽略。断线后需重新初始化。确认中的 `MsgID`、SN 和索引仍沿用原约定，客户端应确保每次切图只确认一次，避免上一条确认在下一次 `SwitchPG` 发出后才到达。项目窗口不存在时返回 `Code=-3`、`Msg="ProjectARVR Wont Open"`。

### 一键运行：RunAll

```json
{
  "Version": "1.0",
  "MsgID": "req-runall",
  "EventName": "RunAll",
  "SerialNumber": "SN12345678"
}
```

接受后返回 `EventName=RunAll`、相同 `MsgID`、解析后的 SN、`Code=0`、`Msg="RunAll started"`。工站正在切图、运行、保存结果或执行 LUX / JSON VID 等占用操作时，返回 `Code=-4`、`Msg="ARVR test is busy"`。忙碌判据由 `IsTestExecutionBusy` 维护。

**开始确认不等于测试完成或 PASS。** 客户端应从建连起持续处理报文并等待最终事件，不依赖开始确认与异步推送的固定先后顺序。组中没有启用步骤也可能先被接受，然后产生失败的最终结果。

RunAll 启动时取当前启用步骤列表，依次运行。`AllowTestFailures` 决定切图、预处理、执行或解析失败后是否继续；最终保留首次流程失败。测试中不要切换组或修改启用状态，管理接口并未统一拒绝这些操作。

### 旧版指定模板启动

旧版入口保留由两个 ASCII 空格组成的 `EventName`。`Params` 必须与已加载的流程模板键精确匹配。流程沿用窗口当前 SN，请求中的 `SerialNumber` 不会更新它。宿主返回原 `MsgID` 和 `Code=0` 时已预留一次待派发的启动。派发选择请求中的模板，首次图加载和超时重试均使用该模板。

已有待派发启动或测试忙碌时返回 `Code=-4`，窗口未打开时返回 `Code=-3`。模板不存在或其已配置的处理器无法加载时返回 `Code=-2`，并在 `Msg` 给出原因。请求排队期间保留原控制连接，实际派发时才接管。派发前窗口已更换或原连接已关闭时，待启动请求会被丢弃。

## 单次 VID 测量

在 Json 模式发送一条 `MeasureVID`，需要产品 `SerialNumber`。服务端完成后在同一连接回一条 JSON，回显 `MsgID` 和 `SerialNumber`，沿用本页的 TCP 消息边界。

```json
{"Version":"1.0","MsgID":"vid-001","EventName":"MeasureVID","SerialNumber":"SN001"}
```

```json
{"Version":"1.0","MsgID":"vid-001","EventName":"MeasureVID","SerialNumber":"SN001","Code":0,"Msg":"OK","Data":{"VID":123.45,"Pass":true}}
```

在 **流程处理配置 → 其他配置** 设置 **VID 相机**、测量方式、K/B 和限值，与 LUX `T0001` 共用配置。默认使用设备列表中的首台相机。VID 测量需要本地相机。手选相机找不到或设备代码重复时，测量失败并提示检查配置。JSON 命令独立执行本次 VID 测量。

**自动聚焦** 和 **微聚焦** 使用相机面板的**本机参数**。相机尚无本机参数时，首次 VID 聚焦前自动复制原来选中的共享模板，保留原步进计算、清晰度阈值和超时。此后修改共享模板不会影响本机副本。缺少有效参数或转换保存失败时，本次测量失败。**直接获取位置** 不读取或转换聚焦参数。

自动转换需要同时支持此功能的 ARVRPro 和 ColorVision。旧版插件仍读共享模板。新版插件在缺少 `PrepareSelectedAutoFocus` 的宿主上仍可使用共享模板，若已选本机参数则提示更新宿主。

原始 VID 为有符号毫米值。修正后的屈光度为 `C = (1000 / 原始 VID) × K + B`，其中 K 无单位、B 的单位为 D。**VID 输出单位**默认 `mm`，三个选项分别输出 `1000 / C`（mm）、`1 / C`（m）和 `C`（D）。JSON 和 LUX 文本回包沿用原数值字段，LUX `B_<SN>.csv` 记录所选单位。上下限也使用该单位，填 `0` 表示关闭对应限值。原始 VID 为 `0` 或非有限值时测量失败。修正到 `0 D` 时可直接输出 `0 D`，输出为距离时按测量失败处理。

本地聚焦的原始 VID 默认按最终移动成功后的实际电机位置换算。对应相机启用 **使用本地相机** 时，可在 **修改配置 → 设备与连接** 关闭 **VID 使用电机到位读数**，改用对焦选中的目标位置换算。此选项自 ColorVision 1.4.17.129 起可用。

若宿主开启[对焦点去重（24 小时）](../../01-user-guide/devices/camera-configuration.md#对焦点去重-24-小时)，完整自动聚焦按输出坐标换算 VID，再沿用上述单位、修正和限值。输出坐标可能与电机实际位置不同。微聚焦和直接获取位置不受影响。

在 **模组检测设置 → 图像保存** 开启 **保存 VID 对焦图像** 后，`MeasureVID` 和 LUX `T0001` 将本地聚焦的 `VID.png`、`FocusCurve.png` 和 `FocusSamples.csv` 一起归档到图像保存目录下的 SN 和测量时间文件夹。图像保存目录默认跟随结果输出目录。两图标注回包使用的 VID 及对应位置。CSV 按采样顺序记录位置 `MotorPosition` 和评价值 `Sharpness`，去重仅替换选中点的坐标，保留原评分。CSV 需要 ProjectARVRPro 1.1.8.110 和 ColorVision 1.4.17.127 或更高版本。支持双图的旧宿主仍可保存双图。保存失败记录日志，保留测量回包。

| `Code` | 结果 |
| --- | --- |
| `0` | 得到有效 VID。`Data.VID` 是应用 K/B 后的数值。`Data.Pass` 表示是否符合限值，超限时仍返回数值 |
| `-1` | 缺少 SN |
| `-2` | 测量失败、取消或缺少有效 VID，`Data=null` |
| `-4` | 项目正在执行或等待切图，当前请求未启动测量 |

## 切换流程组：SwitchGroup

```json
{
  "Version": "1.0",
  "MsgID": "req-group",
  "EventName": "SwitchGroup",
  "Params": "Model_A_Group"
}
```

组名按忽略大小写匹配，取第一条匹配组；不要配置重名组，也不要在名称两端添加额外空格。成功响应：

```json
{
  "MsgID": "req-group",
  "EventName": "SwitchGroup",
  "Code": 0,
  "Msg": "Switched to Model_A_Group",
  "Data": { "GroupName": "Model_A_Group", "MetaCount": 5 }
}
```

`MetaCount` 是该组全部步骤数，包括禁用步骤，不是本轮已执行数量。空名称返回 `-1 / GroupName is empty`；未找到返回 `-2 / Group not found: <名称>`；处理异常返回 `-99` 和异常消息。切换后重新查询索引，再开始新产品测试。

工站执行测试、处理结果，或当前控制连接仍有待发送或待确认的普通切图时，`SwitchGroup` 和 `SetProcessEnable` 返回 `-4 / ARVR test is busy`。原流程组、步骤启用状态和控制连接保留。`GetProcessEnable` 仍可查询。测试收尾或待切图连接断开后可重试设置。

## 查询与设置启用状态

### GetProcessEnable

```json
{ "Version": "1.0", "MsgID": "req-get", "EventName": "GetProcessEnable" }
```

成功返回 `Code=0`、`Msg="OK"`，`Data` 包含：

| 字段 | 含义 |
| --- | --- |
| `ActiveGroupName` | 当前活动组名 |
| `Count` | 活动组全部步骤数 |
| `Items[]` | 每条步骤的 `Index`、`Name`、`FlowTemplate`、`ProcessTypeName` 和 `IsEnabled` |

外部索引取决于 `ViewResultManager.Config.UseLegacyARVROutput`：关闭时为组内零起始位置，开启时为组内位置加 1。禁用步骤仍占据位置；`SwitchPG.Data.ARVRTestType`、`GetProcessEnable.Items[].Index` 和 `SetProcessEnable` 使用同一约定。组排序、增删步骤或更换输出模式后要重新查询，不能长期把索引硬编码为某个画面。

### SetProcessEnable

推荐将 `Items` 对象序列化为 `Params` 字符串：

```json
{
  "Version": "1.0",
  "MsgID": "req-set",
  "EventName": "SetProcessEnable",
  "Params": "{\"Items\":[{\"Index\":0,\"IsEnabled\":true},{\"Index\":999,\"IsEnabled\":false}]}"
}
```

假设标准索引模式中存在步骤 0、不存在步骤 999，响应中的相关字段为：

```json
{
  "Version": "1.0",
  "MsgID": "req-set",
  "EventName": "SetProcessEnable",
  "Code": 1,
  "Msg": "Partial applied",
  "Data": {
    "ActiveGroupName": "Default",
    "Applied": [
      { "Index": 0, "Name": "White1", "FlowTemplate": "White1_Test", "ProcessTypeName": "PoiDynamicProcess", "IsEnabled": true }
    ],
    "NotFound": [999]
  }
}
```

- 全部索引存在时 `Code=0 / OK`；有任一不存在时 `Code=1 / Partial applied`。有效项已经生效，不会因另一项不存在而回滚。
- 请求先解析整批，再按顺序设置。重复索引会重复应用，最终状态取最后一项；`Applied` 会保留每次应用记录。
- 兼容参数形态包括根数组、单个条目对象，以及用 `Enabled` 代替 `IsEnabled`；两字段同时提供时优先 `IsEnabled`。新客户端统一使用上述 `Items` 形态。
- 缺少参数、空数组、缺少 `Index` / `IsEnabled` 等返回 `Code=-1` 和具体消息；类型转换等未被解析器归为参数错误的异常会进入 `-99` 分支。
- 应用后调用流程配置保存。保存方法可能只记录磁盘错误，成功响应因此不能证明重启后一定保留；需要持久化时同时核对[配置保存与恢复](./project-arvr-pro-processes.md)。

## AOI 切图

AOI 使用本地 Flow 的「外部切图」节点（右键添加节点 → ProjectARVRPro → 外部切图），复用已经由 `ProjectARVRInit` / `RunAll` 等建立的项目控制连接。无需另建 TCP 监听或传感器连接；外部程序仍须连接主 Socket。

```text
外部切图节点 -- AoiSwitchPG --> 外部控制程序
外部切图节点 <-- AOITestSwitchImageComplete -- 外部控制程序
```

节点发送以下报文，其中每次请求的 `MsgID` 都不同，`SerialNumber` 是当前产品 SN，而不是 Flow 内部的测量批次编号：

```json
{ "Version": "1.0", "MsgID": "aoi-request-001", "EventName": "AoiSwitchPG", "SerialNumber": "SN12345678", "Code": 0, "Msg": "AoiSwitchPG", "Data": { "TestType": 0 } }
```

调用方自行约定 `Data.TestType` 对应的画面，例如用 `0` 和 `1` 区分 W128 与 W255。节点配置独立于模板顺序、普通 `SwitchPG.Data.ARVRTestType` 和 Legacy 索引偏移。旧客户端可忽略该字段，完成确认无需回传 `TestType`。

外部程序实际切图完成后，使用同一连接回复：

```json
{ "Version": "1.0", "MsgID": "aoi-request-001", "EventName": "AOITestSwitchImageComplete", "SerialNumber": "SN12345678" }
```

完成事件不返回单独 ACK。节点收到有效确认并等待配置的稳定延时后才继续下游；写入 Socket 成功不等于切图完成。节点不改变上游图像或测量结果。

| 节点属性 | 行为 |
| --- | --- |
| 切图类型 `TestType` | 原样作为整数发送到 `Data.TestType`，缺省值为 `0`，包括未配置该属性的旧模板 |
| 等待超时 `TimeoutMs` | 默认 5000 ms，必须大于零；覆盖发送请求和等待确认。到期失败，不自动重发 |
| 完成后延时 `DelayMs` | 默认 0 ms，不得为负；从收到确认后开始，等待画面稳定，不计入确认超时 |
| 严格匹配 `RequireMatchingMsgId` | 默认关闭以兼容旧客户端自建确认 ID；开启后必须回显请求的 MsgID |

全项目一次只允许一个切图节点执行，包含完成后延时；并行请求直接失败，不排队或覆盖前一个等待。确认必须来自本次发送使用的、仍处于活动状态的连接；报文携带非空 SN 且节点产品 SN 非空时还必须一致。没有等待、已经确认、错误连接或严格模式下 ID 不匹配的确认被忽略，确认事件本身不会切换项目的控制连接。

**旧客户端兼容模式不能区分同一连接上迟到的上一次确认与当前请求。** 客户端必须每次切图只确认一次；需要排除这种误确认时，开启严格匹配并让客户端回显 MsgID。现有 IntegrationDemo / SemiAuto 自动确认自行生成 MsgID，使用它们时保持兼容模式，或先适配客户端的回显行为。

流程停止会取消确认等待及完成后延时。主 Socket 检测断线并关闭流后，节点结束等待并清理状态，重连后可再次执行。查询或 LUX `T0000` 握手保留仍有效的切图连接，其他执行命令若覆盖活动控制连接，当前切图会失败。

迁移旧模板时，手动将专用于中转的通用传感器切图节点替换为「外部切图」，保留连线并核对超时和完成后延时。此节点需要在宿主进程运行。确认没有其他指令引用后，再清理专用传感器连接配置。

## 最终结果：ProjectARVRResult

完成或终止本轮测试时，服务端尝试向当前控制连接推送 `ProjectARVRResult`。下面是标准模式的**结果摘要**，完整 `Data` 还包含各测试项：

```json
{
  "Version": "1.0",
  "MsgID": "",
  "EventName": "ProjectARVRResult",
  "SerialNumber": "SN12345678",
  "Code": 0,
  "Msg": "ARVR Test Completed",
  "Data": { "TotalResult": true, "TotalResultString": "PASS" }
}
```

| 条件 | 含义与处理 |
| --- | --- |
| `Code=0` | 未记录流程执行/解析失败；仍需检查最终判定。Recipe 不合格可以是 `Code=0`、`TotalResult=false` |
| `Code=-1` | 流程、启动、预处理、解析等失败的常用码，查看 Msg |
| `Code=-2` | 记录的流程超时失败；若此前已有另一失败，最终 Code/Msg 保留首次失败 |
| `MsgID=""` | 最终结果不回显原始请求 MsgID；按当前连接会话与确认的 SN 关联 |
| 断线或发送失败 | 界面/本地记录可能已经产生，客户端收不到并不代表没有测试；没有重连后自动补发的保证 |

`UseLegacyARVROutput=false` 时，Data 为 `ObjectiveTestResult`。接收端应枚举各结果字典的实际画面 Key，再按测试项属性读取 `Value`。同一字典的同 Key 后写覆盖前值。旧报文没有对应字典项时再读取兼容字段，避免重复计入。

| 流程 | 默认画面路径（相对于 Data） | 兼容字段 |
| --- | --- | --- |
| White 51 | `FieldOfViewTestResults["W51"]` | `W51TestResult` |
| 视场角 | `FieldOfViewTestResults["White"]` | `W51TestResult` |
| 黑画面 | `BlackTestResults["Black"]` | `BlackTestResult` |
| 五点重影检测（线图） | `LineGhostTestResults["LineGhostV"]`（竖线测 X）、`LineGhostTestResults["LineGhostH"]`（横线测 Y） | 无 |
| 方块拖尾宽度 | `TrailingWidthTestResults["TrailingWidth"]` | 无 |
| 畸变 | `DistortionTestResults["Distortion"]` | `DistortionTestResult` |
| 光学中心 | `OpticCenterTestResults["Optical_Center"]` | `OpticCenterTestResult` |
| 亮色度 | `LuminanceChromaticityTestResults["White"]` | `W255TestResult` |
| 棋盘格（按 Key） | `ChessboardTestResults["Chessboard"]` | `ChessboardTestResult` |

White 51 和视场角均以默认 Key 执行时，字典保留两份结果，兼容字段取后写入的一份。White 51 显式配置为 `White` 也会更新兼容字段。其他自定义画面从字典读取。黑场每项包含 `PoixyuvDatas` 和可空的 `FOFOContrast`，未测得对比度时不能按零处理。

标准回包中，`Data` 下按画面分组的结果字典无数据时保留空对象 `{}`。客户端按实际画面 Key 取值，不能仅凭字典字段存在判断步骤已执行或通过。旧版回包可能缺少部分字典字段。

五点重影只写 `LineGhostTestResults[Key]`。自定义 Key 不追加方向后缀，横竖两步应使用不同的 Key。`P1`～`P5` 依次为左上、右上、中心、左下、右下。先检查 `MeasurementUnavailable`，为真时按缺测处理。有效的 `Value` 为主、副线间距（相机原图 px）。独立峰按亮度质心测量，部分重叠时可用增强后的拟合线测量。0 表示未分辨出稳定副线。定位标记不参与测量。

方块拖尾从 1.1.8.166 起只写 `Data.TrailingWidthTestResults[Key]`，不再写 `DynamicTestResults`。画面内 `MaxTrailingWidth` 是所有点四边的最大宽度（px）。`Points` 按 Flow 点序排列，`Point` 从 1 起。逐点读取 `Top`、`Bottom`、`Left`、`Right`，例如 `Points[0].Top.Value`、`.UpLimit`、`.TestResult` 分别为首点上边宽度、上限和判定。四边和整体共用上限，0 表示仅测量，达到正上限即失败。缺测时 `Points` 为空，`MaxTrailingWidth.MeasurementUnavailable` 为真且判定失败。

启用光机标定时，`Data.OpticalCalibration` 保存本轮 `Id`、`Name`、`Version`、光通量 `FluxLumens`、均匀性比例 `Uniformity` 和 P1～P9 的 `Points`（H、V、Average）。只标定光通量或均匀性时点表为空。W255 和按 Key 亮色度新增可选 `WaveguideEfficiency`（nit/lm）和 `WaveguideUniformity`（比例），沿用原项目的显示单位规则。Legacy 回包不扩展。

分图 048 保留 `DynamicTestResults` 的逐点判定。`Data.Mtf048.H` 与 `V` 各带 `OutputKey`、九项 `Module`、`Waveguide` 和两个最小值 `ModuleMin`、`WaveguideMin`。最小值含 `Point` 和 `Value`。无基准的波导值为 null，基准不全不报对应的波导最小值。仅同轮单组 H、V 且输出 Key 不同时，`Data.Mtf048` 下的最小值汇总两方向。完整标定时标准 CSV 增加扣除前后数值、最小值和点号。

畸变和光学中心的 Key 为空、缺省或仅大小写与默认名不同时，统一为表中默认名，同时写入字典和旧字段。自定义画面只写入 `DistortionTestResults[Key]` 或 `OpticCenterTestResults[Key]`，包括光学中心（回包）和 FOV + 十字中的十字分支。对接端应从这两个字典读取，`DynamicTestResults[Key]` 仅用于兼容历史几何结果或其他动态测量。

畸变的 `DistortionTestResults[Key]` 和默认画面兼容字段在原有测试项后附带实测明细。明细不应用配方修正，不设限、不判定，也不增加 CSV 测试项。

- `Points` 按 `TV_distortion.finalPoints` 的原图顺序输出。V2 从左到右、从上到下编号，`Point`、`Row`、`Column` 从 1 开始，`X`、`Y` 单位 px。7 行 5 列共有 35 点，中心是 `Points[17]`。旧记录无行列时仅九点按 3×3 推定，其他点的行列为空。无有效 TV 点位时数组为空。
- `D` 按原始点 ID 关联 `Analysis.Optical.Samples[].RadialPercent`，是 V2 相对投影参考的有符号径向偏差（%）。中心点固定输出 `0`。其他点有唯一且有效的样本就输出，没有时为 `null`。拟合残差超限时仍保留可计算的 `D`，仅供参考，不参与判定。整体 `OpticDistortion` 仍遵循原有质量门限。详见[点阵畸变 V2](../algorithms/detectors/grid-distortion-v2.md)。
- 最后依次为 `Top`、`Bottom`、`Left`、`Right`。各边包含 `Length`（角点间距，px）、`Angle`（相对图像水平或垂直方向的倾斜角，°）和 `Distortion`（九点法该边原始有符号畸变，%）。缺项为空，全缺时省略该边。依旧从 `DistortionTop` 等测试项读取修正值和判定。

十字中心有效时，光学中心结果增加 `OptCenterX`、`OptCenterY`，单位 px，零值有效。缺测时省略两项，不采用 `ImageCenter` 或双目融合数据补值。LUX 三轴回包不含像素坐标。Legacy 扁平模式仍只取默认画面的 `HorizontalTVDistortion`、`VerticalTVDistortion`、`FlowDistortionTestReslut`、`XTilt`、`YTilt`、`Rotation` 和 `FlowOpticCenterTestReslut`。

固定 W255 从项目包 1.1.8.140 起在 `Data.W255TestResult` 中同时输出 `AverageLuminance`、`MaximumLuminance` 和 `MinimumLuminance`，单位为 nit。读取平均亮度用 `Data.W255TestResult.AverageLuminance.Value`，旧报文缺项时保留空值。按 Key 亮色度在对应画面下输出这三项，`White` 同步到 `W255TestResult`。

Demura 的 W128 源文件放在 `Data.DemuraTestResults` 字典，Key 是流程配置的“输出Key”（`DemuraProcessConfig.Name`，默认 `Demura`），Value 只包含 `FileName` 和 `Data`：`FileName` 是不含目录的原文件名，`Data` 是按 UTF-8 读取的文件文本，不是 Base64；JSON 会转义换行、引号和反斜杠，解析后恢复文本。读取发生在 DemuraTool 准备之前，不依赖 W255 或 `G128.csv` 是否生成。每次执行先清除对应 Key 的旧结果，未找到 W128 时不写入该 Key；读取异常按解析失败处理，避免回传旧文件。不同 Key 可以并存，相同 Key 后写覆盖。文件内容不作为测量项导出；默认开启的 **仅返回CSV** 以 W128 文件存在且可读取作为本步骤通过条件，完整处理模式的配置与判定见 [Demura 说明](./project-arvr-pro-demura.md)。

W128 文件可能达到数 MB，调用端应按「TCP 消息边界」累计接收完整 JSON，不能把单次读取缓冲区当作报文长度上限。Integration Demo 使用 8 KB 读取块，跨读取保留 UTF-8 解码及 JSON 字符串、转义和嵌套状态，只扫描新增内容并提取完整对象；JSON 解析器的 `MaxJsonLength` 为 `int.MaxValue`。其他调用端需核对自身的报文长度和超时设置。

`UseLegacyARVROutput=true` 时，Data 整体换为扁平 `LegacyARVRObjectiveTestResult`，不能用标准嵌套样例直接解释。完整字段以 `ObjectiveTestResult.cs`、`LegacyARVR/LegacyARVRObjectiveTestResult.cs` 和对应处理器为准；客户端字段展开与样例见 [Demo 的公开代码边界](./project-arvr-pro-integration-demo.md#公开代码边界)。

客户程序应在所选 schema 中验证必需字段、服务端确认的 SN 和明确的最终判定后，再执行产线放行动作。Demo 和 SemiAuto 的联机 CLI 用匹配启动请求的回复取得服务端 SN，跳过携带其他 SN 的终态，并要求 `Data.TotalResult` 明确为 `true` 才成功退出。终态先到时暂存。旧端始终未给出可用确认时，收到断开、等待超时或到达消息上限后会处理首条暂存终态。空 SN 终态仍按兼容方式接收。

两个 WPF 客户端主动启动时，收到原请求 `EventName` 和 `MsgID` 均匹配的负 `Code` 即结束接收并丢弃暂存终态。初始化拒绝的事件为 `ProjectARVRInit`，成功的首条回复为 `SwitchPG`。

### 自定义 MTF

新增流程、切换处理类型或编辑解析映射时，选 **ARVR → MTF → MTF 自定义组合**，在右侧 **处理配置** 点 **编辑视场与点位**。套用 0478_5 布局后，把左右两点所在行改成 `0.65`，四角行改成 `0.8`，或直接套用狮子布局。点 **应用配置** 预览当前草稿，再点外层 **保存** 生效。外层取消会放弃本次修改。已保存的步骤也可在流程右侧直接编辑。配置只解析已有测量结果，采样区域和图卡仍须在上游 Flow 中核实。

- H、V 读取 MTF 2.0 的 `result[].mtfValue`。HV 按组读取 `resultChild[].horizontalAverage`、`verticalAverage`。如批次中多个结果都匹配，填写唯一的 MTF 结果名称。
- 默认源点名如 `Left_0.65F`，单向追加 `_H` 或 `_V`，也可映射到 `P_9` 等名称。原始值按结果参数转换为比例，再乘 K 加 B。每个方向独立判定，等于任一限值或缺测均失败。先检查 `MeasurementUnavailable` 再读取 `Value`。
- 标准回包按 `Data.CustomMTFTestResults[画面 Key][指标名]` 返回 `ObjectiveTestItem`。标准和 SZ CSV 分别以画面 Key 和指标名作为画面和测试项。Legacy 和 LUX 定制报表不扩展。
- 每个启用步骤使用不同画面 Key。**导出解析** 合并当前步骤和同组其他启用的自定义 MTF 画面。独立解析映射只导出当前画面。同名结果类须有相同的指标集合。修改方向、位置、视场或画面 Key 后重新导出，更新接收端的 C# 定义。

例如 `MTF048S` 和 `MTF048T` 可共用 `MTF048TestResult`，狮子画面使用 `MTFLionTestResult`。生成代码可直接访问 `reply.Data?.CustomMTFTestResults?.MTF_Lion?.MTF_H_Left_0_65F`。含特殊字符的 Key 由生成代码映射到 C# 属性。

## 错误与无响应排查

| 现象 | 首查内容 |
| --- | --- |
| 返回 `400 / Invalid request` | 请求是否为空或缺少 EventName；这是 JSON 响应中的 Code，不是 HTTP 状态 |
| 返回 `404 / Handler not found for event: ...` | EventName 大小写、Json 模式、项目 handler 是否已加载 |
| 返回 `-1` 和 JSON/类型异常 | 报文是否完整，Params 是否误传成对象，是否出现半包或粘包 |
| 初始化 `-2 / No enabled ARVR flow` | 活动组是否存在启用步骤 |
| 初始化或 RunAll `-4 / ARVR test is busy` | 上一轮步骤启动、流程执行或结果处理是否仍在进行 |
| 设置 `1 / Partial applied` | 对照 Applied/NotFound，重新查询活动组和索引；不能当成全量成功 |
| 确认后没有独立回包 | 两个切图完成事件成功路径本来不发 ACK，等待后续切图/结果并查执行日志 |
| 结果到了另一个连接 | 是否有其他客户端发送了 ARVR 请求，覆盖共享控制流 |
| AOI 卡住 | 模板是否使用外部切图节点、主 Socket 活动连接、完成事件及 SN/MsgID 是否匹配、节点超时和稳定延时 |

客户端需要业务超时和断线处理。超时后先确认当前项目执行状态与结果记录，再决定是否重试；服务端没有用 MsgID 保证幂等，重复命令可能再次初始化、改配置或推进流程。

## 实现与验证边界

初始化/确认看 `Services/SocketControl.cs`，RunAll 看 `Services/RunAllSocket.cs`，组切换和启用状态看 `SwitchGroupSocket.cs` / `ProcessEnableSocket.cs`，主动推送看 `ARVRWindow.xaml.cs`，AOI 节点看 `Flow/ExternalImageSwitchNode.cs`，发送等待看 `Services/ExternalImageSwitchService.cs`，完成确认看 `Services/AOITestSwitchImageCompleteHandler.cs`。共享 Socket 的分派、读取与错误包装由 `UI/ColorVision.SocketProtocol` 负责。

联调应覆盖切图编号与画面的对应、旧模板默认 `0`、旧确认格式、严格关联、并发拒绝、超时不重发、停止取消及连接变化。还需覆盖标准/Legacy 索引、空组、忙状态、部分应用、普通切图和 AOI 确认、Code 为 0 但判定失败、最终 SN、半包/粘包、多连接及断线。会推进真实测试或修改配置的命令，应在获得对应现场操作授权后运行；文档和检索校验不替代这些验收。
