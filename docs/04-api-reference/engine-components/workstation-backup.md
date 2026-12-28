---
knowledge_id: "engine.workstation-backup"
knowledge_type: "topic"
status: "current"
summary: "工位 .xbak 手动备份与定期自动备份。按清单恢复 MySQL、设备布局、主程序设置、前后处理、设备运行设置和 ARVRPro 流程，兼容旧 SQL。"
aliases: [".xbak", "定期自动备份", "手动备份", "AutomaticBackupService", "AutomaticBackupConfig", "ColorVision_Auto.xbak", "恢复后设备隐藏", "XBAK 工位备份", "双击恢复", "工位迁移", "跨机器同步配置", "仅提取 SQL", "WorkstationArchive", "WorkstationBackupWindow", "IWorkstationBackupProvider", "SettingsBackupProvider", "ApplicationSettingsBackupProvider", "ProjectARVRProBackupProvider", "PreProcessBackupProvider", "PostProcessBackupProvider", "DeviceRuntimeBackupProvider", "PreProcessConfig.json", "PostProcessConfig.json", "设备运行设置", "ConfigHandler.SectionTransfer"]
code_paths: ["Engine/ColorVision.Engine/WorkstationBackup", "Engine/ColorVision.Engine/Mysql/MySqlLocalServicesManager.Workstation.cs", "Engine/ColorVision.Engine/Mysql/MySqlLocalServicesManager.cs", "Engine/ColorVision.Engine/Mysql/MySqlToolWindow.xaml", "Engine/ColorVision.Engine/Mysql/MySqlToolWindow.xaml.cs", "UI/ColorVision.UI/Display/DisPlayManagerConfig.cs", "Engine/ColorVision.Engine/FlowProcessing/PreProcess/PreProcessManager.cs", "Engine/ColorVision.Engine/FlowProcessing/PostProcess/PostProcessManager.cs", "Engine/ColorVision.Engine/Services/DisplayConfigManager.cs", "UI/ColorVision.UI/ConfigHandler.Transfer.cs", "ColorVision/Settings/Maintenance/ApplicationSettingsBackupProvider.cs", "Projects/ProjectARVRPro/ProjectARVRProBackupProvider.cs", "Projects/ProjectARVRPro/Process/ProcessManager.Backup.cs", "ColorVision/App.xaml.cs", "ColorVision/MainWindow.Setting.cs", "ColorVision/SingleInstanceCommandLineTransport.cs", "src/ColorVisionServiceHost/Tasks/RegisterFileAssociations.ps1"]
related: ["engine.mysql-recovery", "engine.mysql-maintenance", "ui.configuration", "operations.exports", "flow.session", "projects.arvr-pro-processes", "engine.shell-extension", "platform.service-host"]
---

# 用 .xbak 备份与恢复工位

适用于 A 机已调通、B 机已安装配套主程序、插件及服务的场景。先确认有维护权限，停止采集、测试和其他写入，保存编辑并关闭前后处理与 ARVRPro 流程编辑器。预留原始 SQL、打包文件、临时解包和 B 机恢复前副本的空间。跨数据库与文件的备份没有统一快照。

## 自动备份和手动备份

- **自动备份**默认开启，每 7 天备份一次。在“视图 → MySQL 工具”中可关闭，或选择 1、3、7、14、30 天。升级保留本机已保存的开关和间隔，包括旧版已保存的关闭状态。自动和手动均只打包迁移所需的 MySQL 数据及可用设置。
- 开启时，主窗口初始化完成后立即检查一次，运行期间每分钟检查。手动启用或调整间隔时也会立即检查。没有旧文件时先备份一次，后续按上次成功文件的修改时间计算间隔，错过多期也只补一次。需有相应维护权限和 MySQL 连接。数据库维护、备份恢复窗口打开、流程正在执行或前后处理编辑器打开时等待。失败时会记录原因，15 分钟后重试。
- 自动备份固定写入“文档/ColorVision/Backup/Auto/ColorVision_Auto.xbak”。新包在同目录写完并逐项回读校验后才替换旧文件。下一次成功更新会清理该目录中上次中断遗留的自动备份临时包。上次有的模块这次缺失时保留旧文件，先检查配置和插件。若有意移除了模块，可将旧文件另存到手动备份目录，移出自动备份位置。关闭开关后仍可在自动备份区定位、还原原文件。
- **手动备份**每次生成独立的时间戳文件，显示在“备份记录”中。调参、升级或迁机前可手动留一份。单个自动文件会在下个周期更新，同盘副本无法防止硬盘损坏。重要版本请另外保存到其他存储。

## 从 A 迁到 B

1. 在 A 的“视图 → MySQL 工具 → 手动备份”中点“创建备份”。核对流程、资源和设置清单后，再点“创建备份”生成文件。没有可备份数据的模块会说明原因。历史检测结果需另行留存。
2. 在“工位备份与恢复”找到新文件，默认目录为“文档/ColorVision/Backup”。包内可能有设备授权、历史结果、命令与参数。请妥善保管，只恢复可信来源的备份。只需要 SQL 时打开包并选择“提取 SQL”，指定一个新文件名。
3. 在 B 核实目标数据库和服务，双击 `.xbak` 或使用“从文件恢复”。旧 `.sql` 从工具列表或文件选择器打开，只恢复 MySQL。打开和取消都不执行恢复。
4. 核对备份时间、程序和插件版本、数据库范围及实际目标。恢复范围由包内清单确定。缺少模块或数据版本不兼容时，整个恢复操作会被禁用。安装兼容版本后重新打开。建议先点“查看影响”，检查包内所有数据、设置字段、流程组、脚本和清理路径、设备编号及本机已加载的模板。该步骤不执行 SQL、不改配置、不操作服务，也不验证数据库权限或试跑设备。
5. **两台工位共库时，恢复 SQL 会影响所有共用该库的工位。** 先暂停写入，核实脚本来源和覆盖范围。点击“全部恢复”（旧 SQL 为“开始恢复”），在确认框复核目标库和替换范围。
6. 根据日志处理未完成项。重启后设备可能自动连接，重启前先核实硬件与连接设置。核对 Flow、服务、设备角色、相机授权、校正模板和本机文件，再用已知样本验证工艺。应用无法根据加载的模板名称判断相机和校正是否适用于 B。

## 备份和替换范围

| 项目 | 恢复内容 | 保留与另行处理 |
| --- | --- | --- |
| MySQL | 新包使用 `MigrationBackupTableNames` 及模板字典依赖，含相机授权和设备资源。旧全盘包仍能恢复，可能覆盖历史结果。执行后按 B 的连接同步服务配置并重启注册中心 | SQL 整段执行。旧包不含 SQL 时保留数据库和服务配置。外部图片、独立本地库等需另迁 |
| 主程序本地设置 | 设备控制布局、外观、语言、快捷键、状态栏、搜索偏好、流程编辑与结束延迟、模板浏览、Socket 解析与缓冲设置 | 保留 B 的自动备份计划、数据库连接、账号权限、程序路径、监听端点、开机运行等 |
| 流程预处理 | 整体替换公共动作、顺序、启停状态和配置，包括内联命令、脚本路径、参数、失败处理及缓存清理规则 | 外部脚本、解释器、工具和目录内容另备。检查脚本的工作目录及清理目标 |
| 流程后处理 | 整体替换公共 Flow 绑定、处理器、顺序、参数及失败策略 | 保留 B 的默认输出目录。规则里显式指定的路径会随规则迁移 |
| 设备运行设置 | 用包内设备列表和运行参数整体替换本机设备运行设置 | B 独有的设备项和字段一并清除。设备级校正索引、目录、串口细节、收藏的电机位置、滤色轮目标位置等未打包字段回到默认值，使用前核对 |
| ARVRPro 项目设置 | 项目测试与显示选项、输出策略，以及包中存在的完整流程组、活动组、步骤与顺序、实例配置、根配方、独立解析和光机档案 | 保留 B 的机号、VID 相机及本机修正值、输出目录、清理策略等。流程整体替换，保留包内步骤关系。只有项目设置而没有流程组时保留 B 的流程文件 |

### 前后处理与设备核对

- 主程序以控制项的稳定键保存设备显示、分组、置顶、展开、顺序和选择状态。恢复时整节替换 `DisPlayManagerConfig`，保留 A 主动隐藏的项。带 MySQL 和主程序设置的旧包若没有布局，会恢复默认布局并显示全部控制项，避免沿用 B 的隐藏名单。单独恢复 `.sql` 或没有布局的纯设置包时不改布局。重启后可在“设备控制管理”核对。

- 按项读取 `%APPDATA%\ColorVision\Config` 中已保存的 `PreProcessConfig.json` 和 `PostProcessConfig.json`。源文件缺失时该项不入包，B 的对应列表保留。已保存的空列表 `[]` 会入包并清空 B 的对应列表。
- “查看影响”按顺序列出动作、脚本与清理路径，不执行动作、探测路径或打印内联命令与参数。缺少对应处理器时，整包检查会失败。请先安装兼容插件。重启后第一次运行流程就可能执行命令或删除文件，开测前逐项复核。
- 后处理优先沿用 `FlowKey`。旧规则只有模板名时沿用原有绑定逻辑，预览不会补写标识。预览统计的是 B 当时已加载的模板，SQL 恢复或切换模板来源后应重新核实重名、缺失和内容差异。ARVRPro 步骤自身的解析配置随项目项迁移。
- 设备项以包中的 `Config.Code` 为键，重建并整体替换 `DisplayConfigManager`。相机带曝光、增益、采集、设备级对焦参数及旧流程仍会读取的对焦副本，校正带曝光选项，光谱仪带积分、平均和手工输入值，源表带本地测量参数与两通道的设定值及限值。PG 和传感器带超时设置，滤色轮带模式与自动连接。源表实测值不迁移。用前核对电机行程、搜索范围、源表通道、接线和限值。
- 导出时按设备字段识别类型。旧光谱仪和滤色轮都可能保存 `PortNum`，该字段不随包迁移，实际孔位须在现场确认。缺少识别依据的条目会跳过并计入摘要。类型字段相互冲突时停止备份，并提示设备编号。恢复时只校验包内类型及字段。B 原有的设备列表、编号大小写、类型和嵌套参数不参与恢复。例如 A 只有相机 `D`，B 有 PG `D` 和相机 `E`，恢复后设备运行设置只含 A 的相机 `D`。只有包中不含设备运行设置时，才保留 B 的这部分配置。
- 设备运行设置只写主配置文件。设备资源和相机授权由包内 MySQL 脚本决定。请核对对应的硬件、端口和校正文件。

### ARVRPro 与本地数据

未打开 ARVRPro 时，若只有旧共享流程文件且可识别为 ARVRPro，备份界面会提示先在项目中确认并保存。其他项目的旧文件不会进入包内，备份操作也不迁移或改写旧文件。

整套流程恢复无需按名称、显示顺序或重复 Flow 猜测对象对应关系。改名、重排、禁用状态随 A 的整套配置进入 B。遇到不含 SQL 的旧包时需另核对 B 的 Flow。模板列表可能尚未加载，或同名模板内容不同。`ColorVision.Local.db`、`ProjectARVRPro.db`、ProjectKB 设置、外部工具、报表及校正文件均不随包迁移。

## 写入顺序与失败处理

- 包内所有项目通过哈希、解码、字段、项目结构及目标配置检查后，才开始写入。将要替换的主配置、前后处理文件和项目文件先复制到配置备份目录下的 `BeforeRestore` 子目录。恢复包内 SQL 前先导出 B 已有基础表到 `BeforeRestore_*.sql`，无表则提示。旧 SQL 保留原行为，执行前自行留存可恢复副本。
- 先执行 [MySQL 导入与服务恢复](./mysql-recovery.md)，再应用包内的前后处理和项目文件，最后将主程序、设备及项目使用的共享配置文件一次写入。写入后回读核对。单文件替换、数据库执行和服务动作分别完成，没有全局事务和自动回滚。副本不覆盖外部文件、服务配置或未保存的编辑。
- SQL 报错仍可能部分写入。确认库内状态后再决定如何恢复。SQL 已导入而服务失败时，先排查配置路径、权限和服务状态，在同一窗口点“重试服务并继续”。服务恢复后自动继续写入剩余设置，重试过程不会重复执行 SQL。
- 设置阶段失败时，查看已经完成的步骤及副本路径，修复原因并核实本机状态。重新打开包再次确认恢复会从头执行，包括包内 SQL。应用实例可能仍持有旧引用，完成后及时重启。不要在重启前继续编辑、采集或开测。

## 包格式与模块接入

`.xbak` 是带固定目录规则的 ZIP。`backup.json` 记录 `ColorVision.WorkstationBackup`、包版本 1、备份编号、时间、程序版本、SQL 范围及各模块的标识、数据版本、生产者版本、摘要、路径、长度和 SHA-256。完整性检查用于发现损坏，文件未加密，也不提供来源认证。

| 固定标识 | 载荷 |
| --- | --- |
| `mysql` | `mysql/database.sql`，保持 SQL 字节。新包写入 `migration`，无数据库时标为 `none`。读取时兼容旧包的 `full` |
| `application` | `settings/application.json`，模块版本 2 增加设备控制布局。当前主程序也读取版本 1，旧程序需更新后才能恢复版本 2 |
| `preprocess` | `settings/preprocess.json`，全局预处理动作数组 |
| `postprocess` | `settings/postprocess.json`，公共后处理规则数组 |
| `device-runtime` | `settings/device-runtime.json`，按设备编号保存 `kind` 和 `settings`，字段由本机设备类型清单限定 |
| `ProjectARVRPro` | `settings/ProjectARVRPro.json`，含 `settings` 及可选的 `processGroups`。流程使用项目 v3 根结构，按已安装项目中的已知处理器与配方类型校验 |

新项目在已登记的程序集实现 `IWorkstationBackupProvider`，声明稳定的唯一模块标识和 `SchemaVersion`。用 `GetExportIssue` 说明不可用原因，`ExportAsync` 只写分配的载荷。`PrepareRestore` 只检查内容、说明依赖，登记需要保护的文件和执行动作。共享主配置可继承 `SettingsBackupProvider`，用 `ConfigHandler.SectionTransfer.Stage` 写入声明的字段。独占整节的模块可以将已校验的新实例交给 `StageReplacement`，一次替换该节及其旧名称。不要用类型全名猜测插件身份或让包指定目标路径。旧版 `.sql` 只映射到 `mysql`。新本地库接入时还需定义一致性导出与恢复策略，当前非 SQL 载荷限 JSON、单项 64 MiB。

宿主拒绝未知包版本、越界路径、重名或额外条目。模块通过 `SupportsSchema` 声明可读取的数据版本，默认只接受本模块当前版本。安装、更新 ARVRPro 仍使用 `.cvxp`。双击无响应时，核实主程序和 ServiceHost 均已更新，再在服务主机管理窗口使用“修复文件关联”。该操作也会更新其他受管关联，需相应权限。`.sql` 不注册系统关联。
