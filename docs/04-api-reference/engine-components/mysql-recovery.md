---
knowledge_id: "engine.mysql-recovery"
knowledge_type: "topic"
status: "current"
summary: "MySQL 工具中的备份文件管理、SQL 导入后的配置同步和注册中心重启、重置时的资源保留与失败边界。"
aliases: ["MySQL数据库恢复", "加载SQL备份", "数据库重置", "资源迁移备份", "恢复失败但数据已改变", "恢复后重启", "MySQL工具", "备份重命名", "在文件夹中显示", "MySqlToolWindow", "Sensor字典ID重映射", "MySqlDatabaseMaintenanceService", "RestoreAndRestartAsync", "RestoreSqlFileAsync", "RestoreMysql", "ResetDatabaseFromSqlFileAsync", "SynchronizeInstalledServiceConfigs", "UpdateConfigFile", "MigrationBackupTableNames", "BuildMigrationDictionaryDependencyStatements", "SensorTemplateMigrationSqlBuilder", "MySqlRestoreProgressWindow"]
code_paths: ["Engine/ColorVision.Engine/Mysql/MySqlDatabaseMaintenanceService.cs", "Engine/ColorVision.Engine/Mysql/MySqlLocalServicesManager.cs", "Engine/ColorVision.Engine/Mysql/MySqlRestoreProgressWindow.xaml", "Engine/ColorVision.Engine/Mysql/MySqlRestoreProgressWindow.xaml.cs", "Engine/ColorVision.Engine/Mysql/MySqlToolWindow.xaml", "Engine/ColorVision.Engine/Mysql/MySqlToolWindow.xaml.cs", "Engine/ColorVision.Engine/Mysql/SensorTemplateMigrationSqlBuilder.cs", "Engine/ColorVision.Engine/Services/RC/RCInitializer.cs", "UI/ColorVision.Database/MySqlControl.cs", "UI/ColorVision.Database/MySqlSetting.cs", "UI/ColorVision.Database/MySqlProtocolDefaults.cs", "UI/ColorVision.UI/ServiceHost/IColorVisionServiceHostClient.cs"]
related: ["engine.workstation-backup", "engine.mysql-maintenance", "engine.database-maintenance", "plugins.windows-service", "platform.service-host", "operations.data", "engine.template-design", "flow.runtime"]
---

# MySQL SQL 恢复、重置与资源保留

`MySqlDatabaseMaintenanceService` 是 Engine 的 SQL 恢复、数据库重置和服务 MySQL 配置同步实现，虽在 `ColorVision.Database` 命名空间，文件实际位于 `Engine/ColorVision.Engine/Mysql/`。本主题区分它的底层接口与桌面编排；[结果清理](./mysql-maintenance.md)不负责重置，[WindowsServicePlugin](../plugins/standard-plugins/windows-service.md)负责服务版本到库名的选择、安装文件替换及业务账号授权。

恢复不是查看备份或撤销操作：SQL 可以修改数据库，后续还可能改服务配置、重启服务和应用。必须另行确认脚本来源、实际主机/库/账号、业务停写、可恢复副本和操作权限；文档核对不得调用这些接口、启动应用或连接用户数据库。这里没有统一 dry-run、恢复演练或全链回滚保证。

## 查找和重命名备份

“视图 → MySQL 工具”的“备份记录”列出备份目录顶层的 `.xbak` 和 `.sql`，可按文件名搜索、按创建时间或名称排序，支持复制、在文件夹中显示和删除。按 F2 或点“重命名”编辑名称，按 Enter 保存，按 Esc 取消。保留原扩展名，只能在原目录内改名，不可覆盖其他备份。删除会直接删除磁盘文件。

“手动备份”每次生成新文件。“自动备份”按间隔更新 `Auto/ColorVision_Auto.xbak`，可在自动备份区直接还原。两者均创建[工位备份包](./workstation-backup.md)，包含迁移所需的 MySQL 数据和所有可用设置，不包含历史结果。旧全盘包仍可恢复，需核对覆盖范围。恢复时会执行包内的完整 SQL，也可从已有包单独提取 SQL。维护窗口的“创建完整备份”仍生成[完整 SQL](./mysql-maintenance.md#维护门、完整备份与恢复的区别)。

## 入口决定执行范围

| 入口 | 当前行为 | 不包含的保证 |
| --- | --- | --- |
| 工具窗口“从文件恢复”、备份项“还原” | `RestoreAndRestartAsync` 打开恢复概览。核对并确认后导入包内 SQL、同步服务配置、重启注册中心 | 不自动停写，不自动重启 ColorVision。旧 SQL 不自动备份 |
| `MySqlLocalServicesManager.RestoreMysql` | 在管理器维护门内同步等待 SQL 导入，成功返回文件完整路径 | 不同步服务配置、不重启服务，没有桌面确认或进度协议 |
| WindowsServicePlugin 的 `RestoreDatabase` | 使用业务账号将 SQL 导入配置的目标库 | 不执行桌面的配置同步和服务重启编排 |
| `MySqlDatabaseMaintenanceService.RestoreSqlFileAsync` | 直接委托 `ExecuteSqlFileCoreAsync`，可选择是否在mysql参数中指定库 | 自身不取得管理器维护门、不提权、不验证脚本的业务范围 |
| `ResetDatabaseFromSqlFileAsync` | 检查源库是否存在；存在时保留源资源数据，同名源/目标都未创建时按新装初始化；然后执行安装SQL、检查目标连接并按需回写资源 | 不推导目标版本、不保证完整迁移，也不同步配置或启停服务；跨库更新缺少源库时拒绝执行 |

桌面恢复在开始时克隆 `MySqlSetting.Instance.MySqlConfig`，SQL 导入和配置同步共用该连接快照。mysql 工具使用 `Config.MysqlPath`，不自动切换 root 账号。重置使用调用者传入的 `rootConfig`，仍需核实实际账号与权限。安装插件如何构造配置和选择源、目标库，以插件专题为准。

## 手动恢复的阶段与完成含义

桌面恢复由 `WorkstationBackupWindow` 展示全部内容、只读检查、确认与执行日志。恢复包内 SQL 时先备份目标库已有基础表，旧 `.sql` 须自行准备副本。用户需先停止现场写入。`RestoreWorkstationDatabaseAsync` 非阻塞尝试进入[进程内维护门](./mysql-maintenance.md)，只约束使用该门的维护动作。底层恢复和重置接口不会自动加入该门。

导入成功后按连接快照同步服务配置。没有同步任何文件时停止重启。同步成功后调用 ServiceHost 重启 `RegistrationCenterService`（服务超时 60 秒，请求等待 90 秒）。请求超时不代表代理动作取消，见[本机权限代理](../../03-architecture/components/service-host.md)。

SQL、服务配置和重启没有联合事务。导入报错可能已部分写入。SQL 已导入而服务失败时，先核实当前状态，再用“重试服务并继续”重新同步并重启。成功后继续恢复剩余设置，不重放 SQL。日志中的数据库阶段成功不保证业务服务和模板就绪。入口的 `Task` 正常完成也可能只是用户取消或窗口已报告失败。

执行期间不支持取消和关闭。完成后由用户点击“重启 ColorVision”启动新进程 `-r`，创建进程成功后才关闭当前应用。

## 旧流程模板加载

SQL 还原和重置后的资源回写均不批量改写流程节点标识。恢复完成后重新打开模板，编辑器在加载时处理旧模型、重复实例 ID 和缺失节点的连线。仅打开模板不会写回这些兼容结果。含缺失节点的流程可查看和保存，运行前须恢复组件或替换、删除占位并核对接线。兼容范围见[节点类型加载](./FlowEngineLib.md#节点类型加载)。

## 重置前保留什么

重置不是“完整备份后安全覆盖”。`MigrationBackupTableNames` 当前恰为六张服务设置表与三张配置表，和结果清理白名单分离：

| 定义 | 表 |
| --- | --- |
| `ServiceSettingTableNames` | `t_scgd_algorithm_poi_template_detail/master`、`t_scgd_buz_product_detail/master`、`t_scgd_mod_param_detail/master`；这里的detail/master表示各两张表 |
| `ServiceConfigurationTableNames` | `t_scgd_camera_license`、`t_scgd_sys_resource`、`t_scgd_sys_resource_group` |

源码数组是准确表名的权威位置。它不含算法结果、测量批次/结果、外部图片、其它库或项目SQLite。重置先查源库 `BASE TABLE` 并取上述白名单交集；没有匹配表就跳过资源导出，不要求九张表全部存在，也不验证每张表有行。新工位包和旧的 `BackupMysqlResource` 均直接使用完整白名单。

重置的私有备份使用唯一 `color_vision_resources_<时间>_<GUID>.sql.part`，调用 `RunMysqlDumpAsync(dataOnly: true, replaceExistingRows: true)`：显式加 `--single-transaction`、`--quick`、`--skip-triggers`、`--skip-lock-tables`、`--skip-add-locks`、`--no-create-info`、`--complete-insert`、`--replace`。这不是schema或触发器备份，也不证明跨表引擎、跨阶段的一致快照。普通 `BackupMysqlResource` 没有传 `dataOnly: true`，不能套用这些参数。

导出后追加字典依赖再将part改名为SQL；失败尝试删除part，已完成的SQL文件不因后续重置失败而自动删除。这条私有备份链不加入管理器 `Backups` 列表，也没有普通 `CreateMySqlBackupFile` 的显式非空文件门禁；外部工具正常退出不等于内容完整或可恢复。

`BuildMigrationDictionaryDependencyStatements` 为普通模板补充实际引用的字典主档和明细，使用 `INSERT IGNORE` 并排除 `mod_type=5` 的传感器分类。`SensorTemplateMigrationSqlBuilder` 将原属标准分类的模板绑定到目标库已有的 `50 / Sensor.Default`，并按指令 symbol 恢复分类下的明细引用。旧的第二组及识别出的历史传感器模板保留 ID、名称、指令和读写参数，将 `mm_id` 和指令的 `cc_pid` 置空，防止旧数字 ID 指向新库占用该 ID 的其他类型。迁移 SQL 只查询标准传感器分类，模板内容和设备配置来自原资源备份。

依赖 SQL 在 dump 后另行查询，两者使用独立事务。服务升级备份包含模板主档及明细时，传感器依赖构建失败会在执行重置 SQL 前中止。工位包的迁移备份遇到传感器或普通字典依赖构建异常均中止生成。旧的独立迁移 SQL 路径仍记录异常并按原策略处理。标准组命令缺少旧字典明细时，引用指向目标库现有的 `defaultcommand`，无可用定义时将引用置空，指令内容由资源备份恢复。

## 重置执行与失败位置

`ResetDatabaseFromSqlFileAsync` 的顺序是：

1. 拒绝空源/目标库名及不存在的脚本。`rootConfig` 空值、路径解析等发生在内部try之前，不能承诺所有错误都返回false。
2. 使用不指定业务库的服务器连接查询 `INFORMATION_SCHEMA.SCHEMATA`，区分“源库不存在”和服务器/凭据连接失败。查询本身失败由外层捕获并返回false，不会被当成新装初始化。
3. 源库存在时备份实际存在的资源表。备份同时包含模板主档和明细时须成功生成传感器依赖 SQL。同名源库和目标库都未创建时按新安装执行脚本，跨库更新缺少源库或备份失败时在重置前返回 false。
4. 调用底层导入，`selectDatabase: false`，不把源库作为mysql的默认数据库参数；实际创建、删除或选库由脚本内容决定，并非helper自动替换脚本中的库名。
5. 脚本执行后，对传入目标库执行连接/`SELECT 1` 检查。失败返回false，**不撤销已经执行的脚本**；检查通过只说明能连接，甚至不证明该库由本次脚本新建或schema正确。
6. 有保留 SQL 时以 `selectDatabase: true` 回写目标库。没有保留 SQL 或属于新安装初始化则直接返回 `true`。导入异常返回 `false`，可能已有部分写入，没有整体事务、自动重试或回滚。

`true` 表示这条代码路径的检查通过，不证明所有源数据、表关系、业务账号权限或模板可用。源与目标的主机/凭据由传入配置克隆，方法不支持通过两个独立连接配置声明跨服务器迁移。

## 服务配置同步的实际保证

`SynchronizeInstalledServiceConfigs` 从 `ServiceConfig.Instance` 取注册中心、x64主服务、dev主服务的路径，按顺序定位各自 `cfg/MySql.config`。未配置路径或文件不存在只记录并跳过，不创建文件；已有文件解析/写入异常向上传播，之前写过的文件不回滚。返回列表只统计本次调用了 `UpdateConfigFile` 并正常返回的路径，不是三个服务配置齐全的证明。

`UpdateConfigFile` 要求已有 `configuration/appSettings`，仅更新已存在的、大小写精确为 `Host`、`Port`、`User`、`Password`、`Database` 的add项，其它项保留。它不补缺失键；空appSettings、缺部分键也可以保存并算一次更新。保存直接写原文件，没有临时文件替换或自动备份。不能从“更新1个文件”推出连接参数完整、所有服务已加载配置或写入失败时原文件完整。

这里同步的是服务XML配置，不是模板迁移，也不负责保存应用设置或重载数据库连接。实际内容含凭据，不要把原文件或未经脱敏的日志写入文档/诊断回答。插件的其它MQTT/WinService配置同步仍归插件专题，不由本接口覆盖。

## SQL执行与验证范围

工位包内 SQL 走独立的命令行参数，使用 `--no-defaults`、`--protocol=TCP`、`--binary-mode` 和 `--local-infile=0`。旧 SQL 与重置脚本沿用原有参数。底层导入只检查路径、`.sql`扩展名、存在和非空，按流输入 `mysql.exe`；默认库参数不会限制脚本中的 `USE`、DDL或跨库语句。成功返回脚本完整路径，不返回业务行数校验结果；进程非零/流失败可能发生在部分SQL已经执行之后。字符集、密码传递、两小时预算及尝试终止子进程树的规则见[外部工具边界](./mysql-maintenance.md#外部工具与错误边界)，终止客户端不构成数据库回滚。

在获授权的隔离环境演练真实 dump/import，核对依赖、配置缺键及部分写失败，验证并发切配置或服务重启失败后的恢复。
