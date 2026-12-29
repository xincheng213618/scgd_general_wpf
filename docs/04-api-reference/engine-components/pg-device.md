---
knowledge_id: "engine.pg-device"
knowledge_type: "topic"
status: "current"
summary: "说明 PG 配置、本地 TCP/串口与旧节点兼容，以及 GECS.V2.4 回包、超时和电压电流结果。"
aliases: ["PG设备", "PG串口指令", "使用本地 PG", "UseLocalPG", "DevicePG", "PGConfigurationDraft", "LocalPGFlowExecution", "GECS.V2.4", "POWER.MEASURE"]
code_paths: ["Engine/ColorVision.Engine/Services/Devices/PG"]
related: ["engine.devices", "engine.sensor-device", "operations.device-configuration"]
---

# PG 配置、本地连接与 GECS 协议

PG 设备可以沿原服务通道运行，也可以用本机 TCP 或串口。设备类型决定指令和回包规则。通用配置授权、保存和重载见[设备资源配置](../../01-user-guide/devices/configuration.md#编辑、保存与远端应用)。

## 配置

**修改配置** 打开 `EditPG`。`PGConfigurationDraft` 编辑 `ConfigPG` 和 `DisplayPGConfig` 的副本，分别保留网口地址和端口、串口名和波特率、`CH431.I2C` 设备索引和地址。切换连接或设备类型时保留各模式输入，打开已有 I²C 配置也保留其索引和地址。网口支持 IP 和主机名，串口支持手填。本地模式填本机串口，服务模式填服务电脑的串口。

I²C 显示寄存器地址 `RegisterAddress` 和通信速率。GECS.V2.4 显示独立的字符串字段 `Channel`，缺省为 `01`，保留前导零。其他类型隐藏寄存器地址和通道。

确认时验证可见数值和需要应用的连接参数。TCP 端口为 1～65535，串口波特率须大于 0，I²C 索引须为非负整数，设备地址为 0～255。设备参数改动时将所选连接写回 `Addr` / `Port`，服务资源沿原链路重载。本机开关、连接超时及指令超时保存到 `DisplayPGConfig`，单独修改这些设置时服务无需重载。取消或校验失败保留现有设置。

## 本地运行和连接归属

通过创建设备入口添加且没有已保存本机偏好的 PG，默认开启 **使用本地 PG**。旧配置缺少 `UseLocalPG` 时仍使用服务。启用本地模式后，手动命令和旧 `PG`、`PG.For`、`PG.GECS`、`PG.GECS.Key`、`PG.GECS.Demura` 节点共用同一设备连接。手动点击“打开”，成功后卡片展开上电、切图和画面指令。服务未授权时点击“打开”会提示原因。流程未连接时尝试打开，沿用节点最大超时及停止取消。修改模式、地址、类型或通道后，需关闭并重新打开当前连接才使用新参数。`CH431.I2C` 继续通过服务使用。

本地 PG 与[本地通用传感器](./generic-sensor.md)共用 TCP/串口端点互斥。已知的服务占用应先由服务关闭，服务离线时仍可能占用。关闭本地连接或停止流程会取消在途请求。超时、断线、畸形或不匹配回包会关闭连接，防止残留数据串入下一条指令。后续执行可重新连接。

## 指令与回包

普通文本 PG 沿用设备类型的指令表，编号切图替换 `{0}`。写入成功表示指令已发送，设备动作结果需要另行确认。未配置的命令会失败。

`GECS.V2.4` 的帧结构依次为 `02 FF`、四位 ASCII 十六进制正文长度、ASCII 正文、`03`。内置上下电、上一图/下一图、指定编号、八种按键、Demura 擦除/写入/开关、DieId 和 OSC_TRIM 指令。接收端核对完整帧、通道、命令和成功回包。半包继续等待，`ALIVE` 和当前命令的 `processing` 都继续等待终态。电压电流命令验证九路电压和九路电流，返回 `CmdType=POWER.MEASURE`，JSON 字符串 `ResultData` 包含 `Channel`、`Voltages`、`Currents`。

内置 GECS 指令不会自动重发可能产生写入副作用的动作。PG 模板覆盖的命令按模板设置执行超时、延时、重试和回包判定。GECS 的 `CM_ReSetPG` 需配置已验证的模板，独立的 `KeyReset` 对应按键命令。

本地入口在 `DevicePG.Local.cs`，协议解析在 `LocalPGProtocol`。现场验收应在获授权的设备上核对端口、设备回包和烧录行为。
