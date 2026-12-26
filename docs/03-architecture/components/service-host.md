---
knowledge_id: "platform.service-host"
knowledge_type: "topic"
status: "current"
summary: "ColorVision 服务主机的状态刷新、安装修复、日志诊断、身份票据与就绪条件；自动刷新只更新日志，客户端超时不取消命令，服务停止超过两分钟仍等待排空，服务启动成功日志不证明后台清理和启动完整性检查完成。"
aliases: ["ColorVisionServiceHost", "ColorVision 服务主机", "ColorVision Service Host", "服务主机安装记录", "ServiceHostLogReader", "后台权限代理", "本机特权服务", "服务宿主", "命名管道", "SCM停止预算", "broker ticket", "ServiceHostProtocol", "ColorVisionServiceHostClient", "IColorVisionServiceHostClient", "ServiceHostPipeClient", "ServiceHostCallerIdentity", "ServiceHostBrokerTicketService", "ServiceHostCommandHandler", "ServiceHostPipeServer", "ColorVisionServiceHostService", "ColorVisionServiceHostManager", "ServiceHostStatus", "ServiceHostRuntimeIntegrityChecker", "ServiceHostStartupUpdateChecker", "ServiceHostManagerWindow", "ColorVisionServiceHostWizardStep", "Program.BeginConsoleShutdown"]
code_paths: ["src/ColorVisionServiceHost", "UI/ColorVision.UI/ServiceHost/ServiceHostProtocol.cs", "UI/ColorVision.UI/ServiceHost/IColorVisionServiceHostClient.cs", "UI/ColorVision.UI/ServiceHost/ProcessTerminationBroker.cs", "UI/ColorVision.UI/ServiceHost/ServiceRecoveryInitializer.cs", "ColorVision/ServiceHost", "ColorVision/StartWindow.xaml.cs", "Engine/ColorVision.Engine/Services/StartupManagedService.cs", "Engine/ColorVision.Engine/MySqlInitializer.cs", "Engine/ColorVision.Engine/MQTT/MqttInitializer.cs", "Engine/ColorVision.Engine/Services/RC/RCInitializer.cs"]
related: ["platform.system", "platform.startup-integrity", "delivery.update", "delivery.update-scan-protection", "plugins.windows-service", "engine.shell-extension", "engine.mysql-recovery", "ui.socket-protocol"]
---

# ColorVisionServiceHost：本机权限代理与生命周期

`ColorVisionServiceHost` 是独立的 Windows 后台权限代理，不是 Engine、`WindowsServicePlugin` 插件或 `CVWindowsService` 业务服务ZIP，也不是远程运维HTTP接口。本主题负责桌面管理器、共享管道客户端和服务进程之间的契约；具体业务动作分别看[服务包安装](../../04-api-reference/plugins/standard-plugins/windows-service.md)、[缩略图与关联注册](../../04-api-reference/engine-components/ColorVision.ShellExtension.md)、[MySQL恢复](../../04-api-reference/engine-components/mysql-recovery.md)、[主程序更新](../../02-developer-guide/deployment/auto-update.md)和[Socket 程序防火墙放行](../../04-api-reference/ui-components/ColorVision.SocketProtocol.md#查看与设置防火墙)。

源码工程位于 `src/ColorVisionServiceHost/ColorVisionServiceHost.csproj`，目标为 `net10.0-windows` / x64，维护脚本随输出复制到 `Tasks/`。桌面管理与就绪编排在 `ColorVision/ServiceHost/`；共享请求、响应和客户端在 `UI/ColorVision.UI/ServiceHost/`。主题中的源码路径用于本地定位，不能把程序集引用当作运行完成证明。

## 入口与有状态操作

| 入口 | 实际职责与前提 |
| --- | --- |
| `ServiceHostManagerWindow`、`ColorVisionServiceHostManager` | 查看状态，以及明确执行安装/卸载/启停、自更新和维护；安装/启停等管理路径可启动提权PowerShell，不是只读诊断 |
| `ColorVisionServiceHostWizardStep` | 必需的启动向导步骤，以 `IsReadyForPackagedVersion` 判定可继续；配置动作调用 `EnsureReadyAsync`，刷新动作查询状态 |
| `ServiceHostStartupUpdateChecker.CheckBeforeServiceRecoveryAsync` | 常规启动和安全启动在运行初始化器前等待一次 `EnsureReadyAsync`。服务未注册时优先安装，已停止时按版本与完整性选择启动或修复，可能请求管理员权限 |
| `ColorVisionServiceHostClient` | 向本机命名管道发送请求；通用发送方法不自动安装服务或调用 `EnsureReadyAsync` |
| 服务进程普通非交互启动 | 由 `ServiceBase` 进入SCM服务生命周期；默认交互启动只显示帮助，不负责安装/卸载 |
| 服务进程 `--run` / `--send <command>` | 前者启动真实管道与更新扫描保护，后者发送真实请求；都不是无副作用的文档验证命令 |

安装、更新、注册、目录ACL修改、服务/进程控制必须分别确认目标和授权。界面可见、应用内角色、Windows提权、管道ACL与命令票据是不同层，不能互相代替。状态和日志可能含SID、用户名、PID、主机名和路径，不把现场原文默认作为可公开诊断数据。

`--send` 走服务工程自己的 `ServiceHostPipeClient`，不是共享桌面客户端：实际业务请求仅携带命令、不传 `Data`，免票据名单也只有 `ping` / `status` / `issue-broker-ticket`。它会为 `self-update` / `prepare-application-update` / `application-startup-status` 申请票据，被服务端以 `broker_ticket_target_not_allowed` 拒绝；不能当成桌面调用的等价入口。Program传入的3秒只用于连接等待，没有共享客户端的整体等待超时逻辑。

## 检查状态与查看安装记录

通过 **帮助 → Servicee Host** 打开“ColorVision 服务主机”窗口。

键盘可按 `Alt+H` 后按 `S` 打开，初始焦点位于“刷新状态”。Tab / Shift+Tab 在窗口内循环，空闲时 Esc 关闭；已有操作忙碌时忽略该关闭快捷键，不将 Enter 指定为服务启停、安装或卸载的全窗口默认动作。

管理窗口提供“状态与日志”“支持与诊断”和“系统维护”三个页面。服务主机不再查询或管理虚拟串口，现有驱动和串口对由系统保留。

1. 点击“刷新状态”，同时查看“运行状态”“安装完整性”和“服务连接”。运行状态来自SCM；连接正常只表示读到了运行版本，是否就绪还要核对运行路径和文件完整性，条件见后文。
2. 查看“运行日志”“安装记录”和“操作记录”。前两项读取安装目录下 `ColorVisionServiceHost.log` 与 `install.log` 的最近一段，操作记录显示管理页面的调用与响应。默认勾选的“自动刷新”每2秒刷新日志，**不重新查询服务状态**；外部启停或更新服务后仍需点击“刷新状态”。
3. 确认目标后选择恢复动作。“系统维护 → 服务控制”提供“启动服务”和“后台更新服务”等独立操作；概览中的安装、修复或重新安装按钮均调用 `InstallAsync`，不是自动选择启动/自更新的 `EnsureReadyAsync`。安装按钮要求程序包可用且完整、不会降级，并且页面没有正在执行的操作；具体权限和就绪条件见后文。
4. 操作结束后检查新的状态与日志。需要诊断资料时，先刷新再到“支持与诊断”复制摘要；摘要来自最近一次成功查询。“发送反馈”打开反馈窗口并预选存在的运行日志与安装记录，提交前检查资料中的现场信息。

安装脚本在覆盖运行文件前停止已有服务，并释放查询服务时取得的 `ServiceController`。已有服务执行 `sc.exe config` 返回错误码 `2` 时，视为SCM注册无法正常配置：脚本只在这一特定错误下删除旧注册，接受“已经不存在”或“正在删除”的竞态结果，最多等待10秒后重新创建并启动服务。其他配置错误不会触发删除；超过等待期限会提示重启Windows后重试，不能把反复点击安装当成注册已恢复。

“上次安装未完成”取自当前读到的安装日志末段：后续出现安装完成记录才清除该段中的失败提示。它不等于本次SCM状态，也不证明当前服务仍未运行。界面不展示完整历史；“打开文件”会在资源管理器中定位日志，选中“安装记录”时定位 `install.log`，其他日志页定位运行日志。

桌面服务安装、启停、卸载和代理后台自更新优先使用 `ProgramFiles/PowerShell/7/pwsh.exe`；该文件不存在才使用系统目录下的 Windows PowerShell 5.1。终端默认 shell 不改变这些进程的选择，其它维护任务的 PowerShell 调用不受此规则影响。后台自更新的“已安排”响应仍只表示已启动更新助手，不表示新服务已经就绪，完成状态由 `EnsureReadyAsync` 后续检查。

部署脚本非零退出即形成明确错误，保留十进制和十六进制退出码以及可读取的原始 stderr；`0xC0000005` 标为访问冲突，`0x80131506` 标为 .NET 运行时内部错误，stderr 为空也不会隐藏失败。本次应用进程内的最近一次部署错误在概览优先显示，刷新状态、刷新日志或重新打开窗口都保留它，下一次成功的部署操作清除；操作失败弹窗切换到操作记录。脚本在开始写日志之前崩溃时，旧 `install.log` 不能证明本次安装成功。

## 协议、身份和票据

`ServiceHostProtocol` 与服务端 `ServiceHostContracts` 定义协议版本2、camelCase JSON、UTF-8无BOM编码。服务名和管道名均为 `ColorVisionServiceHost`。共享客户端连接本机 `.`；一个连接只发送一行请求、接收一行响应，随后释放，不是多请求长连接。请求有 `RequestId`、`OperationId`、`Command`、`Data` 和可选 `BrokerTicket`；响应有 `RequestId`、`Success`、`Message`、`Data`。

生产管道ACL给予LocalSystem和Administrators完全控制、Interactive读写权限；能够连接并不表示命令可执行。服务端对所有命令（包括 `ping` / `status`）先从管道获取调用进程PID，再查询该进程token的SID/用户名和实际可执行文件路径，并读取文件SHA256；这些身份字段不是相信请求JSON自报。

`ServiceHostCallerIdentity` 当前要求路径绝对且文件存在：主程序只检查文件名为 `ColorVision.exe`；Host自调用还要求完整路径与当前运行Host一致。这里**没有主程序安装目录白名单或发布者签名验证**。SHA256用于票据绑定，不等于已认证的发布版本。这是当前边界说明，不是安全审计通过或可扩大系统操作授权的结论。

### 命令分类不能按名称猜测

无需broker ticket的六个命令是 `ping`、`status`、`application-startup-status`、`issue-broker-ticket`、`self-update`、`prepare-application-update`，其余命令默认要求票据。共享UI客户端与服务端的 `RequiresBrokerTicket` 必须保持一致；独立CLI的现有差异见入口段落。

免票据不等于免身份检查或只读：`application-startup-status` 更新内存启动状态，另要求主程序调用者和已知状态；`prepare-application-update` 使用调用者目录与SID修改目录权限；`self-update` 会进入代理自身更新链。`status` 返回代理进程信息，不检查全部业务服务、数据库或设备健康。

需要票据时，客户端先以目标命令和同一 `OperationId` 请求 `issue-broker-ticket`，收到可用票据后再开第二个连接发送原命令和原 `Data`，两次请求的 `RequestId` 不同。签发只拒绝为上述免票据命令申请票据，不是另一份已支持命令白名单；未知命令也可能先取得票据，最后由分派器拒绝。

### 单次票据的准确含义

`ServiceHostBrokerTicketService` 使用实例内随机密钥HMACSHA256签名，票据期限60秒，绑定目标命令、`OperationId`、调用者SID、PID和可执行文件SHA256。它**不绑定 `Data`、`RequestId` 或原始 `ProcessPath`，也不是用户确认凭据**。密钥和已消费ID只存在内存；实例重建后旧票据不能继续使用。

签名、期限和绑定通过后立即消费TicketId，再执行命令分派；后续参数错误、业务失败或未知命令不会恢复票据。相同票据并发消费只能成功一次，但重新申请票据可以再次执行；`OperationId` 不是持久化幂等账本，不提供业务恰好一次、参数冻结、重试安全或回滚保证。

协议版本错误返回 `unsupported_protocol_version`；身份解析返回false时响应 `untrusted_pipe_client`；票据失败区分 `broker_ticket_required`、`invalid_broker_ticket`、`broker_ticket_scope_mismatch_or_expired`、`broker_ticket_replayed`。命令handler通常将异常转为失败响应，但畸形JSON、身份文件hash读取异常或连接关闭等可能只记日志并结束连接，不能假定每次失败都有结构化错误。

## 本机服务注册恢复

主程序在 `PreparingServiceHost` 阶段检查 Windows 服务注册、运行文件和管道响应。即使随包文件与已安装文件版本相同，也可能缺少服务注册。检查通过后，初始化器才通过带票据的 `service-check-and-restore` 提交本地 MySQL 实例、`RegistrationCenterService`、`CVMainService_x64` 和 `CVMainService_dev` 的服务名。

如果安装失败、取消提权或服务未就绪，主程序记录原因并提示一次。本次启动的 `ServiceRecoveryInitializer` 实例跳过上述恢复请求及通过代理启动 mosquitto 的操作，仍尝试连接 MySQL、MQTT 和注册中心。主窗口按 `Degraded` 完成启动，不在空闲时再次安装。可在“帮助 → Servicee Host”手动修复。已就绪后发出的服务请求仍使用原有超时。

服务已注册时，代理从 Windows 读取实际程序路径和启动信息到 `HKLM\SOFTWARE\ColorVision\ServiceHost\ServiceRecovery`。通过代理安装成功后也刷新记录。通过代理卸载时先记录当前注册，原文件与恢复记录继续保留。

Windows 注册缺失时，代理按服务名用保存的原程序重新注册并启动。MySQL 复用现有的 `mysqld --install`，沿用原选项文件及数据目录。成功时主程序静默继续。已使用的服务恢复失败时提示原因，原程序文件缺失显示“服务未安装”并标出原路径。未曾安装的可选 CV 服务没有记录时保持安静。

主程序启动检查本机 `CVMainService_x64` 成功后，权限代理按服务 EXE 的实际目录将 `plugin\Spectrum\glaDevSys64.dll` 改名为 `glaDevSys64.dll.bak`，避免旧服务探测 FTDI 串口。缺少原文件或已有备份时跳过。代理在操作前写入 `HKLM\SOFTWARE\ColorVision\ServiceHost\GaolitongBackupAttempted`，每台机器只尝试一次，失败后查看 `ColorVisionServiceHost.log`。运行中的 x64 服务会短暂停止再启动，已停止的服务保持停止。此操作不区分光谱仪型号，使用高利通的工位需手动切换到本地光谱仪。

## 客户端超时与服务停止

### 通用进程终止

`IColorVisionServiceHostClient.TerminateProcessAsync` 通过既有 `SendAsync`、管道身份验证和单次权限票据调用 `process-terminate`。接口接收 PID、启动时间和可执行文件路径；服务端只允许结束固定清单中的目标程序：`ColorVision.exe`、`RegWindowsService.exe`、`CVMainWindowsService_x64.exe`、`CVMainWindowsService_dev.exe`、`mysqld.exe`、`mysql.exe`、`mosquitto.exe`。业务服务程序名复用 `ServiceHostCommandHandler.ServiceExecutableNames`，另允许主程序和 MySQL 客户端。新增程序需修改代码并更新服务，清单不限制安装目录。调用方负责选择目标；服务固定目标进程句柄并复核启动时间和实际路径，只结束该 PID，不结束进程树。代理自身不能通过此接口结束。

白名单限制的是被结束的目标程序，不是调用程序的安装目录。移动 ColorVision 或使用便携目录不需要新增授信；调用者准入、票据和服务更新入口沿用前述契约，不增加指纹登记、证书或逐次 UAC。目标白名单限制操作范围，并未把原有文件名准入升级为发布者身份认证。

`ProcessCommandService` 发出强制结束请求后最多等待 5 秒，只有确认进程退出才返回成功。`process_target_not_allowed` 表示目标程序不在白名单；`process_identity_mismatch` 表示目标身份不匹配；`process_still_running` 表示请求已发出但进程仍存活。请求携带 `notAfterUtcTicks`，服务在执行前拒绝过期请求或超过 30 秒的执行期限，防止客户端超时后遗留很晚才执行的结束请求。共享终止方法在实际结束前再次检查目标程序名，MySQL 清理等内部调用也不能绕过该清单。

共享客户端为每次终止请求设置 10 秒期限。发送前取消不调用服务；发送后等待响应或期限，再把控制权交回调用方，已经发出的结束请求不能撤回。服务版本较旧、返回未知命令时，客户端复用现有 `self-update` 更新随包提供的权限服务，最多观察就绪 30 秒，确认 `status.supportsProcessTermination=true` 后再发送一次目标终止请求。不会通过此接口安装不存在的服务；服务不可用、更新失败或结束失败交由调用方显示处理结果。

单实例启动只是该能力的一个调用方：它在直接结束遭遇访问拒绝后调用通用接口；旧实例筛选、多实例选择及窗口行为见[单实例启动恢复](../../00-getting-started/first-steps.md#旧进程未退出时重新启动)。白名单内的程序复用相同服务命令，清单外程序必须先更新服务中的白名单。

服务管理器已有的 `TerminateServiceAsync` / `service-terminate` 保留协议兼容入口，内部复用 `ProcessCommandService.TerminateProcess`，并使用既有 `ServiceExecutableNames` 检查服务名及其对应的可执行文件名；未知服务或不匹配的程序返回 `service_target_not_allowed`。旧部署的 `CVArchService` 仅保留 `service-uninstall` 入口，用于停止并卸载；安装、启动、重启及进程终止命令不接受该服务名。已注册服务按系统报告的服务 PID 选择目标，并核对注册可执行路径，避免按同名进程误伤另一安装或其它服务；白名单内未注册的残留程序仍按调用方提供的完整可执行路径选择。该兼容入口保留结束进程树的行为，按 `timeoutSeconds` 等待每个目标退出（默认 20 秒，限制为 5–180 秒），并复核服务是否仍运行；“停止服务”仍是独立的正常停止命令。MySQL 安装清理也复用同一终止实现，其业务目标选择仍由安装流程负责。服务安装、启停等其它命令的准入契约不由进程终止接口改变。

### 通用发送与停止排空

`ColorVisionServiceHostClient.SendAsync` 把同步pipe发送放入任务，再用延时和调用方取消令牌控制等待。已经进入同步发送后，取消/超时不会向服务端handler传递取消令牌；票据申请与实际命令各自的连接超时也不是业务整体执行期限。当前客户端反序列化响应后没有核对响应 `RequestId` 与请求一致，不能把这个字段当作已完成关联校验的保证。

`ServiceHostPipeServer` 将通过准入门的命令以 `CancellationToken.None` 执行。客户端断开、超时或服务取消pipe I/O，都不等于命令取消；传输层没有自己的业务超时、自动回滚或请求去重。收到超时后应先确认实际完成阶段和目标状态，不能自动重试注册、复制、SQL或服务操作。

停止顺序是关闭命令入口 → 取消pipe I/O → 等待已接纳命令完成 → 等待所有客户端任务结束。检查准入与登记命令在同一锁内，停止后不接纳新命令；已接纳命令尚未结束时，`StopAsync` 不会完成。`RunAsync` 与重复/并发 `StopAsync` 返回同一个完成任务，停止后的同一server实例不重启；完成前不能Dispose。

SCM `OnStop` 的两分钟是正常耗时预算，不是强杀或提前报告Stopped的截止点。超预算只记录并继续等待，通过wait hint报告进度；组件停止失败时仍等待其它组件并尝试释放资源。单个handler异常不自动使整个pipe server故障，不能把一条失败请求等同于服务已停止。

SCM启动会启动更新扫描保护 `ApplicationUpdateScanProtectionService`、启动完整性监视器 `ApplicationStartupIntegrityMonitor` 和pipe；后台启动任务完成不是“Service started”日志的前提。控制台 `--run` 没有启动SCM路径中的完整性监视器，两种启动方式不完全等价。控制台停止入口 `Program.BeginConsoleShutdown` 取消pipe token并请求扫描保护停止；控制台finally另行等待pipe和扫描保护的停止任务，再Dispose，不取消已接纳命令。后台组件分别见[临时扫描排除与清理](../../02-developer-guide/deployment/update-scan-protection.md)和[启动失败上报与缺依赖告警](./startup-integrity.md)，pipe停止完成不等于排除项已全部撤销或主程序健康。

SCM 的 pipe 开始运行后，服务在后台检查待应用的机器级组件版本，停止服务时等待当前操作结束。小版本更新沿用现有 ServiceHost 自更新机制，新服务启动后即能运行随版本发布的集成代码，旧版主程序生成的更新脚本无需识别新组件。该入口使用服务内固定代码和随服务交付的资源，只处理检测到的每计算机 ColorVision 安装。

系统组件版本独立于主程序版本。收到同一组件版本已完成的记录后跳过执行；只有注册目标、文件和系统状态都就绪才写完成记录。完整安装和后台应用需要使用相同的系统目标、完成记录与互斥方式。服务将集成失败写入运行日志，失败版本留待下次服务启动重试，主程序更新仍按原流程完成。当前集成见 [CVRAW 详细信息](../../04-api-reference/engine-components/ColorVision.ShellExtension.md#cvraw-详细信息)。

## 包、运行实例与就绪判定

`ServiceHostProtocol.PackageDirectory` 优先向上最多8级寻找 `src/ColorVisionServiceHost/bin`，在首个有候选的祖先下递归选修改时间最新的Host可执行文件；没有源码构建候选才回退主程序目录的 `ServiceHost/`。这不是最高语义版本选择，也不能总是假定正在使用安装包附带版本。安装目标是Windows `CommonApplicationData/ColorVision/ServiceHost`，与源码输出及主程序附带包是不同目录。

`QueryStatusAsync` 组合包/安装文件版本、内容hash、运行时文件检查、SCM状态，以及运行中代理通过pipe报告的版本和路径，不启动或修复服务；读取与RPC仍可能失败和产生日志。包/安装内容hash优先取同名托管DLL，缺失才取EXE，不是整包hash或签名。SCM查询的 `InvalidOperationException` 映射为 `NotInstalled`，其他捕获异常映射 `Unknown`；不要忽略 `RawOutput`，仅凭枚举断言机器上绝无服务。

`ServiceHostRuntimeIntegrityChecker` 检查包内核心文件、非 PDB 文件和依赖清单声明的资产。已装版本相同或更旧时，按程序包检查安装目录的缺失文件和内容差异。同版本文件不一致仍会触发修复。程序包目录不可用时 `CanEvaluate=false`，不会宣称已经核对文件。

回退主程序后，已装权限服务可能高于随程序附带的版本。此时按已装服务自己的依赖清单检查核心文件、依赖和客户端需要的维护脚本，核对服务程序集、清单和运行进程版本。跨版本不逐文件比较哈希。服务正常响应且路径和文件检查通过时继续本机服务恢复，不提示修复或降级。服务停止时先启动现有版本。缺失依赖、清单异常、路径错误或管道无响应仍会中止本次本机服务恢复。增量回退和快照还原还会保留应用目录内较新的服务文件，兼容仍逐文件比对的旧版主程序。

| 判定 | 当前条件与限制 |
| --- | --- |
| `IsReady` | SCM为Running、pipe返回可解析运行版本、运行路径匹配安装目标，且没有已检测出的运行时不完整；仅SCM Running不够 |
| `IsReadyForPackagedVersion` | `IsReady` 且不需更新、没有已检测出的包缺失；包不可用但已装代理满足条件时仍可为true，不保证包被验证 |
| `NeedsUpdate` | 包存在且版本可解析，并检测到安装版本缺失、包较新、同版本内容hash不同或安装运行时不完整等条件 |
| `CanSelfUpdate` | Running、需更新、运行路径正确、运行版本至少1.4.10.5，且没有已知不完整包或降级风险；仍只是候选条件，不是自更新已完成 |
| `WouldInstallDowngrade` | 包版本低于已装或运行版本；编排避免用旧包修复覆盖新版本，但已装新版停止时可先尝试启动 |

`EnsureReadyAsync` 先查询；已经就绪直接返回，否则要求可用、版本可解析且完整的包。停止但已装版本合适时先启动；支持自更新时先请求自更新；失败或未就绪才可能回退提权安装/修复，并保留拒绝降级门禁。成功动作后轮询就绪，默认单次就绪等待30秒，不是整个工作流、安装脚本或SCM停止的硬期限。直接 `SelfUpdateAsync` 的成功响应与新进程通过就绪检查不同；此检查属于 `EnsureReadyAsync` 后续阶段。

因此“检查器返回失败”不证明没有启动过、没有改文件或没有继续运行的更新；这里没有整条工作流的事务回滚。单独调用底层安装/更新接口，也不能据编排的门禁推断底层自动具备同样保护。

## 源码核对与验证缺口

真实 ACL 与调用方准入、提权安装、更新中断与停止排空、业务部分失败后的恢复，应在获授权的隔离 Windows 环境中验收。对目录执行 `icacls` 会改写 ACL，核对范围后再运行。
