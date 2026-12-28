---
knowledge_id: "plugins.windows-service"
knowledge_type: "topic"
status: "current"
summary: "WindowsServicePlugin的在线选包与缓存、本机完整安装、数据库版本切换和恢复边界；下载、日志完成、备份与实际服务状态不能互相替代。"
aliases: ["Windows 服务管理器", "CVWindowsService 本机安装", "服务包在线下载", "WindowsServicePlugin", "ServiceInstallViewModel", "ServiceManagerAppProvider", "ServiceManagerConfig", "ServicePackageVersionResolver", "ServiceDatabaseVersionMap", "ServiceHostWindowsServiceController", "InstallServiceManager", "AutoUpdateDatabase", "UpdateServerUrl", "DownloadLocation", "IsFullServicePackageZip", "FindCachedCvWindowsServicePackage", "GetLatestCvWindowsServicePackageAsync", "ServiceManagerWindow", "ServiceOperationLog"]
code_paths: ["Plugins/WindowsServicePlugin/WindowsServicePlugin.csproj","Plugins/WindowsServicePlugin/manifest.json","Plugins/WindowsServicePlugin/App.xaml.cs","Plugins/Directory.Build.props","Plugins/WindowsServicePlugin/ServiceManager","Plugins/WindowsServicePlugin/Menus","UI/ColorVision.UI/Menus/MenuManager.cs","UI/ColorVision.UI/Marketplace/MarketplaceConfig.cs","ColorVision/MainWindow.xaml.cs","Engine/ColorVision.Engine/Mysql/MySqlDatabaseMaintenanceService.cs"]
related: ["plugins.index", "plugins.getting-started", "delivery.cvwindowsservice", "platform.service-host", "engine.mysql-recovery", "ui.menus", "ui.wizards"]
---

# WindowsServicePlugin：选包、本机安装与恢复

本主题负责客户端如何选取 `CVWindowsService` 包，以及本机安装、数据库切换、配置和恢复；Backend 发布、版本/包选择与下载响应由 [CVWindowsService 发布与下载](../../../02-developer-guide/backend/cvwindowsservice.md)维护。服务端成功返回不代表客户端校验、安装或启动成功。

必须区分三个制品：`WindowsServicePlugin.dll` / `.cvxp` 是插件；`CVWindowsService[版本]...zip` 是业务服务包；[ColorVisionServiceHost](../../../03-architecture/components/service-host.md) 是许多安装/启停操作调用的后台权限代理。发布插件不等于发布服务ZIP，也不等于授权安装或变更数据库。

## 入口、依赖与权限

项目和 `Plugins/Directory.Build.props` 定义 Windows WPF、x64、`net10.0-windows` 及 Engine/UI 依赖。manifest身份为 `WindowsServicePlugin`，入口 `WindowsServicePlugin.dll`；插件发布版本取编译DLL的FileVersion。[插件产物与交付](../../../02-developer-guide/plugin-development/getting-started.md)负责HostCopy、manifest和.cvxp规则。

- 从“帮助 → 服务管理器”可打开非模态窗口，访客也可使用此入口。安装和维护操作仍按 Windows 权限、目录 ACL 与后台代理授权执行。
- `Menus` 中的服务日志菜单提供 localhost REST 日志导出入口，不属于 Backend CVWS API。
- `InstallServiceManager` 是向导步骤，点击“安装”直接打开模态 `ServiceInstallWindow`，确认安装目录及 MySQL、MQTT、服务组件后再执行安装。关闭窗口后刷新描述与配置状态；`ConfigurationStatus` 仅检查 BaseLocation 非空且目录存在，不检查数据库、服务安装或健康。
- `ServiceHostWindowsServiceController` 将安装/卸载/启停交给 `ColorVisionServiceHostClient`，返回bool并记录代理缺失、旧版本或失败。执行仍需兼容的代理及服务、文件、数据库权限。
- “终止”通过权限代理按服务进程白名单结束进程树，随后核对服务状态。常规启停使用服务控制器。 [通用进程终止](../../../03-architecture/components/service-host.md#通用进程终止)
- 项目虽为WinExe，当前 `App.Application_Startup` 初始化配置/日志/主题、加载Engine后即Shutdown，不是另一套独立服务管理器交付入口。

安装、SQL、备份恢复和服务启停均须明确目标与授权。查看主题或下载元数据不授权这些动作；配置和日志可能含敏感内容，不为排障打印实际密码或完整配置。

## 窗口与操作分层

- “管理设置”提供目录、更新配置与状态刷新入口。服务行提供启停和重启，单项安装、卸载、终止和日志清理位于“更多操作”。窗口与样式由 `ServiceManagerWindow.xaml`、`ServiceInstallWindow.xaml` 和 `ServiceManagerStyles.xaml` 定义。
- “安装与更新”打开安装窗口，可选择目录、服务包、组件和数据库选项。窗口内的“安装日志”由 `ServiceOperationLog` 实时显示服务管理模块的操作记录，关窗后停止采集。安装期间禁用表单，成功后自动关闭，失败时保留窗口供查看日志和重试。
- “管理设置”中的“一键清空服务日志”清理三个受管理服务的磁盘日志，服务行可单独清理。磁盘清理需确认，并通过 ServiceHost 停止后恢复原本运行的服务。注册中心先停后启，避免提前拉起主服务。
- `ServiceLogCleanup` 仅清理目标 `log` 目录内的普通文件，保留目录并跳过重解析点。由安装根目录推导出的路径必须位于根目录内。单文件删除失败会汇总，恢复启动失败时需核对服务状态。

## 在线选包、回退与缓存

打开安装窗口时，若已启用且能找到 Everything，后台从下载目录和本地索引查找 `CVWindowsService*.zip`，MySQL 行可见时同时查找 `mysql*.zip`。有候选的行显示下拉框，按文件名和目录自行选择。查找只提供路径，不解压、不预选、不触发安装，也不覆盖已手动选择或下载的文件。没有结果时保留原路径栏。可随时点“选择”浏览未索引的 U 盘。实际安装仍沿用手选包流程。

当前安装窗口有 `DownloadServicePackageCommand` / `OnlineDownloadCommand`，不是只有本地选ZIP。`ServiceManagerConfig.UpdateServerUrl` 默认取Marketplace默认地址；`DownloadLocation` 默认位于 `Environments.DirToolPackageCache/CVWindowsService`。

`GetLatestCvWindowsServicePackageAsync` 的客户端顺序是：

1. 依次尝试配置源与 `MarketplaceConfig.DefaultServiceBaseUrl`，按authority去重；`BuildServerRoot` 只保留authority，丢弃配置URL的路径、query和fragment，不是任意子路径API前缀配置。
2. 每源先请求 `/api/tool/cvwindowsservice/releases`，读取latestVersion，在同版本packages中按数值suffix降序选择；没有可用downloadUrl仍可构造该版本download路径。
3. releases获取/解析未成功才读 `/latest-version`，接受版本文本或含version/latestVersion的JSON，构造 `/download/<version>`；该源两路失败才转下一源。
4. 绝对downloadUrl原样使用，相对URL按源authority解析；这一解析层没有同源或强制HTTPS门禁。服务包和工具列表的元数据请求统一使用 `UpdateHttpClientProvider`，遵循“更新时禁用系统代理”设置；每次请求超时15秒，暂态失败最多尝试3次，服务包元数据仍失败后转下一分支，不在这里发送下载凭据。

取得候选即结束元数据源遍历，后面的实际下载或包校验失败不会重新尝试另一个源。`FindCachedCvWindowsServicePackage` 在下载目录顶层查 `CVWindowsService[版本]*.zip`，只取本地修改时间最新的一个，再通过下述目录识别；无效时进入下载，不逐个尝试更旧缓存。不与远端suffix、大小或摘要比对。下载委托 `IDownloadService` 的显式文件名重载，该调用authorization参数为null，并等待回调路径。`CvwsPackageInfo` 保留Version/DownloadUrl/FileName，优先使用发布元数据的fileName，缺失时使用URL中的ZIP文件名，否则生成 `CVWindowsService[版本].zip`，避免版本接口被保存为纯版本号；工具包同样传递列表中的真实文件名。仍未消费服务端hash/size，不能宣称此消费者已做发布签名或SHA-256核验。

单独下载成功仅设置 `ServicePackagePath` 并勾选服务安装，不自动安装。在线下载并行取得服务包与当前可见的MySQL/MQTT/VC++ 2013组件，每项成功即回填路径和勾选状态；等待全部任务后汇总失败组件名称与底层错误，保留其它成功结果。安装是独立命令；关闭安装窗口只释放日志绑定，没有取消这些后台下载/安装任务的逻辑。

## “完整包”识别不是完整性认证

`IsFullServicePackageZip` 只打开ZIP并检查顶层名称包含RegWindowsService，以及CVMainWindowsService_x64 / CVMainWindowsService_dev至少一个；不要求目录内exe、cfg、SQL或CommonDll齐全，不验证签名/摘要。名称符合不等于包可信、可运行；该工作流仍以完整包而非增量包为交付契约。

`ServicePackageVersionResolver` 优先读取包中服务exe的FileVersion，失败回退文件名中的 `CVWindowsService[版本]`；读取版本会临时提取文件，但不执行它。无法得到版本则终止安装。解压后若能读版本就比较一致性，读不到时只记日志并继续使用包版本，不是每个成功路径都完成二次版本核验。

安装清理枚举包内实际顶层名称，经名称和路径范围检查后删除BaseLocation下对应文件/目录，再解压覆盖；不限于三个服务目录。因此要确认包来源及每个实际顶层目标，“仅包内顶层”不是业务文件白名单。

## 安装、数据库与配置顺序

`ExecuteInstallAsync` 先检查所选MySQL版本与运行库、解析现有/目标服务版本和数据库，再安装所需运行库，依选择安装组件、替换文件、注册服务、执行数据库步骤、同步配置、启动服务；不是跨文件、服务注册和数据库的原子事务。

MySQL页的“ZIP全安装”和“注册服务”会在调用后台前检查运行库；完整安装窗口也使用同一版本规则。版本读取实际 `mysqld.exe` 文件信息，ZIP只临时提取其中的程序读取版本，不执行它、不依赖ZIP文件名判断。无法读取版本时提示并停止。MySQL 5.7.37及之前的5.7版本需要VC++ 2013 x64，5.7.38/39仍需要2013；5.7.40及之后和MySQL 8不会被这项检查拦截。这只是2013运行库检查，不代表已验证这些版本的全部依赖。

运行库检测沿用x64系统目录中的 `msvcr120.dll` 与 `msvcp120.dll`，两者都存在才通过；仅安装x86运行库不足以通过。MySQL页缺少运行库时会弹窗提示到“服务安装管理”下载或选择VC++ 2013 x64并安装，本次操作停止。完整安装窗口已选择有效运行库安装程序时先安装并复查；未提供安装程序时在停服务或替换目录之前提示并停止。显式勾选VC++ 2013仍按用户选择安装，不因MySQL 8跳过该选择。

| 阶段 | 当前约束与失败边界 |
| --- | --- |
| 版本与数据库 | `ServiceDatabaseVersionMap` 以主版本4为分界：低于4使用color_vision，4及以上使用color_vision_4xx；版本已知时优先于配置库名，未知时才沿用配置或默认4xx库 |
| 数据库升级选择 | AutoUpdateDatabase初始为true。已有MySQL且跨库名边界时，关闭该选项会在替换文件前拒绝 |
| 停止与替换 | 尝试停止受管理服务；普通停止失败不一定阻止清理，归档服务卸载失败则阻止包更新 |
| CommonDll与注册 | CommonDll存在时复制到已存在的三个服务目录再删源目录；不存在或复制异常只记日志。选中服务安装时，三个服务目录对应的exe均为必需项：缺exe、后台安装返回false或抛异常都会汇总，全部尝试结束后统一使安装失败 |
| SQL与业务账号 | 新装MySQL走初始化。其它勾选升级时由插件MySqlServiceManager委托Engine的MySqlDatabaseMaintenanceService.ResetDatabaseFromSqlFileAsync。同名源库和目标库都尚未创建时直接初始化。跨库更新缺少源库时停止。安装要求找到color_vision_all.sql，数据库步骤成功后为业务账号授权，并使用该账号连接目标库验证。授权或验证失败会中止配置同步和服务启动 |
| 配置与启动 | 数据库步骤后才ApplyDatabaseName、ApplyConfigAndRefreshAfterInstall。桌面端当前连接直接更新为业务账号并持久化，安装维护的root凭据由MySqlServiceConfig独立保存。有服务/MySQL/MQTT安装工作便自动调用启动，不存在独立可选启动开关；MySQL、MQTT和已安装的三个业务服务会分别尝试启动，返回false或抛异常均汇总，任一必需服务失败都使安装失败 |

MySQL ZIP安装位置与服务根同级，默认业务用户cv。服务安装沿用已有的非root业务凭据。插件缺少密码时可从同一MySQL端点的旧桌面配置迁移匹配的业务用户名和密码。仍缺少业务密码时，安装器为配置的业务账号生成随机密码并应用，账号尚不存在时会创建。业务用户名配置为 root 时使用默认业务账号 cv。MySQL 应用密码后立即保存凭据，验证目标库连接成功后同步桌面和服务配置。

`MySqlServiceHelper` 将带UTF-8 BOM的SQL按UTF-8读取，其余先严格UTF-8解码、失败回退GB18030，再向mysql.exe传UTF-8。[Engine重置与资源保留](../../engine-components/mysql-recovery.md)负责保留表、字典依赖和SQL失败语义。安装器要求SQL存在，而直接调用部分MySQL helper找不到SQL时会记录跳过并返回true。

MySQL 页的 root 和业务密码都可先随机生成，也可输入指定值。密码输入在对应操作中应用并保存。点击“应用root密码”时留空会生成新密码，可用的密码直接保存，其他情况走强制重置。重置前等待 `mysqld` 退出，超时会记录进程 ID。桌面端已使用同一端点的 root 连接时同步该连接的密码。

点击“创建/更新用户”会应用输入的密码，留空时为当前业务用户名生成新密码。数据库应用成功后保存凭据，连接目标库验证后同步桌面端和现有受管理服务的 MySQL 配置。

服务管理器将数据库配置写入服务目录的 `cfg/MySql.config`，将与桌面端共用的 MQTT 和注册中心默认参数写入现有的 `cfg/MQTT.config` 和 `cfg/WinService.config`。注册中心启动时以数据库监控列表为准并回写本地文件，因此常规配置同步将 `MySQL,CVMainService_x64,CVMainService_dev` 同步到默认注册中心 `RC_local` 对应的 `t_scgd_sys_config_monitor` 记录和本地 `Monitor.Services`，缺少本地键时补齐。数据库缺少记录或匹配多条记录会使同步失败。其它已存在的受管理配置写异常也可传播到安装编排、阻止后续启动，缺少配置文件时跳过该文件。

服务管理器的 CVWindowsService 页在“注册中心服务”的“更多操作”菜单中提供“移除归档服务”。`ServiceManagerViewModel.Monitoring.cs` 优先从已注册的注册中心程序路径定位 `cfg/WinService.config`，未注册时回退到安装根目录。`RegistrationCenterMonitorConfiguration` 从默认注册中心对应的数据库列表中移除 `CVArchService` 并同步到本地文件，保留其它监控服务及检测周期。文件中的非空 `NodeName` 必须与默认注册中心名称一致。缺文件、缺监控记录或匹配多个记录均报错。

从仍使用可编辑 RC 配置的版本升级时，需同步更新已安装的 Windows 服务管理插件。旧插件依赖主程序原有的 RC 配置类型。

确认后，先通过 ServiceHost 停止原先运行的注册中心。保存监控配置成功后，如果本机仍安装 `CVArchService`，通过 ServiceHost 停止并卸载它。保存或卸载失败时也会尝试恢复原先运行的注册中心，原来停止的注册中心保持停止。数据库提交失败时尝试恢复原配置文件，两处恢复状态由错误提示说明。卸载失败时保留已保存的监控配置并提示重试。归档数据库和文件保留。执行需要数据库和目录写权限及兼容的后台代理。

`ServiceManagerConfig.BaseLocation` 是安装根，`MySqlPort` 默认3306；安装窗口的 `InstallServiceChecked/InstallMySqlChecked/InstallMqttChecked` 直接代理同名配置字段，初始缺省分别true/false/false。`AutoUpdateDatabase` 和所选包路径则是安装ViewModel自己的状态，不能把勾选项一律当作已保存配置或已完成动作。

窗口只有在所选安装阶段及必需服务安装/启动汇总均通过后才将进度设为“安装完成”，刷新组件状态后自动关闭安装窗口；任一必需服务失败会显示安装失败及失败服务列表，并保留窗口供查看日志和重试。该结果仍只覆盖编排收到的返回值，还须分别核对服务状态、版本、配置及数据库结果；日志、progress=100、窗口关闭或某次ServiceHost成功均不替代整条安装验收。

插件MySQL页另有独立入口，由 `ServiceManagerViewModel.MySql.cs` 编排：`RunSqlScriptAsync` 调用 `ExecuteSqlFile`，遇到 `color_vision_all.sql` 会进入同源/目标库的Engine资源保留更新，之后只记录结果并刷新状态，不同步服务配置；专用“重置数据库”要求root密码、找到非空安装SQL并确认主机与目标库，再清除目标库、导入安装SQL，确认目标库已创建关键资源表后才报告重建成功。它不备份或回写旧流程、模板和资源；若导入或验证失败，数据库可能已清除或部分写入，日志会说明阶段。成功后同步受管理配置；该同步失败会单独提示，不把数据库重建当作整条操作完成。同步成功后先询问是否通过ServiceHost重启注册中心服务，等待结果后再独立询问是否重启ColorVision；服务重启失败会提示实际状态待核对，软件重启仅在用户选择后启动新进程 `-r`，创建成功才关闭当前应用。`RunSqlScriptAsync` 不会触发这两个提示。

## 备份和恢复不等于自动回滚

安装窗口提供数据库“立即备份”和“恢复备份”手动操作。备份默认写入“我的文档/ColorVision/Backup”，使用当前配置的数据库。MySQL 未运行时只记录日志并跳过。文件存在或完成日志不能代替恢复演练。

`RestoreDatabase` 使用业务账号将 SQL 导入配置的目标库，不同步服务配置、不重启服务。插件与宿主需配套升级。使用已移除批量节点更新接口的旧插件（如 1.4.3.54）与新版 Engine 混用时，恢复可能因找不到方法而失败。1.4.3.55 的恢复入口只负责 SQL 导入。还原后重新打开模板，由[流程加载器](../../engine-components/mysql-recovery.md#旧流程模板加载)识别旧节点。数据库更新时的资源保留与回写见[Engine 重置与资源保留](../../engine-components/mysql-recovery.md#重置前保留什么)。

服务包更新前检测到已有 `CVArchService` 时，通过 ServiceHost 停止并卸载，卸载失败或仍被系统占用时停止更新。它仅作为旧部署退役清理保留；安装成功及失败路径均不重新注册或恢复该服务，启动时的缺失服务补装也只处理注册中心与 x64/dev 主服务。ServiceHost 对 `CVArchService` 仅开放卸载，不开放安装、启动或重启。卸载服务不会删除历史归档数据库或归档数据。

## 构建、发布与验证

插件构建、.cvxp上传和CVWindowsService服务ZIP发布是不同动作。以下从仓库根目录运行。本地构建写构建/HostCopy产物，不执行安装器：

```powershell
dotnet build .\Plugins\WindowsServicePlugin\WindowsServicePlugin.csproj -c Release -p:Platform=x64
```

仅在明确授权发布插件时执行下面的wrapper；它会构建、上传并清理本地.cvxp，不是普通验证命令：

```powershell
.\Scripts\package_plugin.bat WindowsServicePlugin
```

在获授权的隔离 Windows 环境核对源回退、包识别与下载中断、服务安装及失败汇总、真实 SQL 迁移和备份恢复。
