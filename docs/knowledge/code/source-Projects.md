---
generated_knowledge_index: true
search: false
editLink: false
prev: false
next: false
---

# Projects 源码知识

> 自动生成的源码目录。修改主题 Markdown 的 `code_paths` 后运行 `node docs/.vitepress/scripts/knowledge.mjs generate`；不要手工编辑。

返回[知识总入口](../index.md)。只读与当前模块有关的主题，再核对其中的源码、测试和状态；`规划`、`历史`不代表当前能力。

以下关联用于按源码定位和变更复核，不是完整调用图或主题所有权。跨模块链接保留在地图中，网页侧栏只列地图入口。

## Projects/ 根目录与跨模块关联 {#module-50726f6a65637473}

- [客户项目与对接示例入口](../../04-api-reference/projects/README.md) — `projects.index`
  按客户业务代码、独立对接示例、旧项目归档与构建发布边界定位 Projects 的权威主题。

## Projects/ProjectARVRPro {#module-50726f6a656374732f50726f6a6563744152565250726f}

- [数据所有者与存储定位](../../01-user-guide/data-management/README.md) — `operations.data`
  按设置JSON、Engine MySQL、模块SQLite和结果文件定位数据所有者；有记录、有图片、已导出和已备份不是同一状态。

- [本地点阵畸变 V2](../../04-api-reference/algorithms/detectors/grid-distortion-v2.md) — `algorithms.grid-distortion`
  本地点阵畸变 V2 单次定位、TV/九点多口径及相对光学估计，覆盖 ImageView、Flow 和 ARVR 2.0 适配；光学估计不等同于标定结果。

- [白框横向色差](../../04-api-reference/algorithms/detectors/white-frame-chromatic-aberration.md) — `algorithms.white-frame-chromatic-aberration`
  白框横向色差的曲边搜索、红蓝同侧线心分离、光心与角度标定、质量提示和流程结果。

- [数据库清理窗口、能力接入与完成边界](../../04-api-reference/engine-components/database-maintenance.md) — `engine.database-maintenance`
  数据库维护窗口与provider能力：表统计不是删除预览；备份默认关闭，备份和清理不是事务且失败不自动恢复；清理、手动优化和迁移边界彼此独立。

- [用 .xbak 备份与恢复工位](../../04-api-reference/engine-components/workstation-backup.md) — `engine.workstation-backup`
  工位 .xbak 手动备份与定期自动备份。按清单恢复 MySQL、设备布局、主程序设置、前后处理、设备运行设置和 ARVRPro 流程，兼容旧 SQL。

- [Flow 测量接入](../../04-api-reference/algorithms/templates/flow-engine.md) — `flow.measurement`
  从工作区、计划任务或项目窗口启动测量，区分启动接受、图执行结果和业务最终化，核对批次归属、停止与超时。

- [配置 LUX 客户 CSV](../../04-api-reference/projects/project-arvr-pro-lux-export.md) — `projects.arvr-pro-lux-export`
  在 ARVRPro 客户报表中配置 LUX Current/Legacy 逐项 CSV，说明单 SN 文件、默认判定和两种格式的兼容边界。

- [配置 ARVRPro 流程、解析映射与 Recipe](../../04-api-reference/projects/project-arvr-pro-processes.md) — `projects.arvr-pro-processes`
  配置 ARVRPro 流程组、流程解析映射、实例 Recipe、外部相机参数与雷鸟切图，说明运行时覆盖、结果快照、配置保存和有效迁移规则。

- [ProjectARVRPro](../../04-api-reference/projects/project-arvr-pro.md) — `projects.arvr-pro`
  ARVRPro 项目入口、Socket 自动化、输出与历史结果查询；流程组、实例 Recipe 和 Demura 各有对应操作主题。

- [ProjectARVRPro.IntegrationDemo](../../04-api-reference/projects/project-arvr-pro-integration-demo.md) — `projects.arvr-pro-demo`
  独立 net48 ARVRPro TCP/JSON Demo 的公开字段、ACK、联机最终判定、切图确认和 JSON/CSV 导出。调用方仍须核对服务端确认的 SN。

- [Demura 烧录与 PG 通信](../../04-api-reference/projects/project-arvr-pro-demura.md) — `projects.arvr-pro-demura`
  ProjectARVRPro Demura 烧录的 PG TCP 连接、GECS 帧、配置默认值、逐步回包和故障定位；写入成功回包不等于光学效果验收。

- [ARVRPro TCP 通讯协议](../../04-api-reference/projects/project-arvr-pro-protocol.md) — `projects.arvr-pro-protocol`
  ARVRPro TCP/JSON 对接：初始化与 RunAll、流程启用设置、切图确认、AOI 切图节点、状态码和最终结果关联；说明分帧与并发会话限制。

- [项目横向速查](../../04-api-reference/projects/project-capability-matrix.md) — `projects.capabilities`
  比较 ARVRPro、KB 和 IntegrationDemo 的检测触发、测试完成判据、流程配置与结果出口。

- [LUX TCP 通讯协议](../../04-api-reference/projects/project-lux-protocol.md) — `projects.lux-protocol`
  ARVRPro 的 LUX TCP 文本入口：T0000 握手、VID、光学中心、光通量与 SocketCode 流程，以及回包和连接限制。

- [UI 包职责与依赖边界](../../04-api-reference/ui-components/component-handbook.md) — `ui.package-boundaries`
  UI类库的职责、依赖与目标框架/版本兼容；包版本可独立于主程序，ScottPlot与SkiaSharp保持已验证的资产组合。

## Projects/ProjectARVRPro.IntegrationDemo {#module-50726f6a656374732f50726f6a6563744152565250726f2e496e746567726174696f6e44656d6f}

- [ProjectARVRPro.IntegrationDemo](../../04-api-reference/projects/project-arvr-pro-integration-demo.md) — `projects.arvr-pro-demo`
  独立 net48 ARVRPro TCP/JSON Demo 的公开字段、ACK、联机最终判定、切图确认和 JSON/CSV 导出。调用方仍须核对服务端确认的 SN。

- [项目横向速查](../../04-api-reference/projects/project-capability-matrix.md) — `projects.capabilities`
  比较 ARVRPro、KB 和 IntegrationDemo 的检测触发、测试完成判据、流程配置与结果出口。

## Projects/ProjectARVRPro.SemiAuto {#module-50726f6a656374732f50726f6a6563744152565250726f2e53656d694175746f}

- [ProjectARVRPro SemiAuto](../../04-api-reference/projects/project-arvr-pro-semi-auto.md) — `projects.arvr-pro-semi-auto`
  独立 ProjectARVRPro SemiAuto 软件的 ARVR/GECS 双 Socket、可配置指令映射、PG 成功门禁、四页签操作界面、结果解析及客户 ZIP 验证边界。

## Projects/ProjectKB {#module-50726f6a656374732f50726f6a6563744b42}

- [数据库清理窗口、能力接入与完成边界](../../04-api-reference/engine-components/database-maintenance.md) — `engine.database-maintenance`
  数据库维护窗口与provider能力：表统计不是删除预览；备份默认关闭，备份和清理不是事务且失败不自动恢复；清理、手动优化和迁移边界彼此独立。

- [Flow 测量接入](../../04-api-reference/algorithms/templates/flow-engine.md) — `flow.measurement`
  从工作区、计划任务或项目窗口启动测量，区分启动接受、图执行结果和业务最终化，核对批次归属、停止与超时。

- [项目横向速查](../../04-api-reference/projects/project-capability-matrix.md) — `projects.capabilities`
  比较 ARVRPro、KB 和 IntegrationDemo 的检测触发、测试完成判据、流程配置与结果出口。

- [ProjectKB](../../04-api-reference/projects/project-kb.md) — `projects.kb`
  ProjectKB 的启动依赖、KB 算法本地执行与校正接线、Modbus/MES、Recipe 判定、背光修正、CSV 和生产统计。

- [UI 包职责与依赖边界](../../04-api-reference/ui-components/component-handbook.md) — `ui.package-boundaries`
  UI类库的职责、依赖与目标框架/版本兼容；包版本可独立于主程序，ScottPlot与SkiaSharp保持已验证的资产组合。
