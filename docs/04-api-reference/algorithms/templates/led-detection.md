---
knowledge_id: "algorithms.led"
knowledge_type: "reference"
status: "current"
summary: "区分灯条、灯珠强类型与 JSON V2 模板、事件、POI 输入和结果限制。"
aliases: ["LED灯条和灯珠检测该用哪个模板","TemplateLedCheck","TemplateLEDStripDetectionV2","ViewHandleLedCheck"]
code_paths: ["Engine/ColorVision.Engine/Templates/LEDStripDetection/AlgorithmLEDStripDetection.cs","Engine/ColorVision.Engine/Templates/LedCheck/AlgorithmLedCheck.cs","Engine/ColorVision.Engine/Templates/LedCheck/ViewHandleMTF.cs","Engine/ColorVision.Engine/Templates/Jsons/LEDStripDetectionV2","Engine/ColorVision.Engine/Templates/Jsons/LedCheck2"]
related: ["algorithms.index","algorithms.json-templates","engine.results"]
---

# LED 检测模板

## 亚像素级灯珠检测

算法设备卡片不提供 **亚像素级灯珠检测** 的直接计算入口。流程中的 **LED定位** 仍使用 `TemplateLedCheck2` JSON 模板，编码为 `FindLED`，字典号为 `18`。已有流程可继续计算，点阵结果由 `ResultOLED_RebuildPixelsMem` 解析。编辑 JSON 模板的方式见[模板菜单与配置宿主](./template-menu-entries.md)。

手动计算可在 **算法分析台 → 服务 → 定位算法 → 亚像素级灯珠检测** 中点击 **运行**，也可从图像右键菜单重算。两处均通过 `Event_OLED_FindDotsArrayMem_GetData` 发送模板、颜色、FDA 类型和四个固定 LED 点位。

规则灯珠阵列的本地定位和不亮、偏暗检验见[灯珠定位与完整网格判定](../detectors/light-beads.md)。该流程使用本次运行的内存 POI 点集，可接本地 POI 测量。

## 历史模板与结果

灯条检测和像素级灯珠检测保留模板数据和历史结果读取路径，供旧流程包解析与历史结果排查。区分同编码模板时同时核对模板类型、字典号和请求事件。

`OLED_FindDotsArrayOutFile`（类型 26）的历史预览依次查找原库明细附件、本条记录的结果图和源图。选用路径存在且有对应打开器的文件。没有可用文件时清空预览。

| 历史模板 | 标识 | 请求区分 |
| --- | --- | --- |
| `TemplateLEDStripDetection` | `LEDStripDetection`，字典 `21` | `Event_LED_StripDetection` 的旧版参数 |
| `TemplateLEDStripDetectionV2` | `LEDStripDetection`，字典 `26` | 同事件，`Version = "2.0"`，可附 POI 模板 |
| `TemplateLedCheck` | `FindLED`，强类型 | `Event_LED_Check_GetData`，使用灯珠模板和 POI 模板 |

`ViewHandleLEDStripDetectionV2` 从历史明细引用的 JSON 文件读取点位。`result: []` 表示未检出灯条，可导出只有表头的 CSV。明细缺失、文件不可读或点位数据无效时，导出报错并保留已有 CSV。恢复明细或文件后，可对同一条历史记录重新导出。`ViewHandleLedCheck` 的 `CanHandle` 为空，自动分发不接管其专用历史结果显示。
