---
knowledge_id: "operations.device-configuration"
knowledge_type: "topic"
status: "current"
summary: "终端与设备配置引用、创建、保存、重启和删除清理；保存不保证远端已应用配置，未保存的活对象改动可影响运行，删除不保证显示项和通信对象一并释放。"
aliases: ["创建设备","添加设备","保存设备","删除设备","设备配置引用","通信订阅清理","设备Code","设备配置保存失败","配置审计","配置审计记录","SettingsChanged","RestartRCService","SaveConfig","DeviceService","DeviceServiceConfig","DeviceServiceCreateContext","TryDeserializeConfig","txt_value","SQL修改设备配置"]
code_paths: ["Engine/ColorVision.Engine/Dao/SysResourceModel.cs","Engine/ColorVision.Engine/Services/DeviceService.cs","Engine/ColorVision.Engine/Services/DeviceConfigurationAudit.cs","Engine/ColorVision.Engine/Services/Core/ServiceObjectBaseExtensions.cs","Engine/ColorVision.Engine/Services/Core/MQTTServiceBase.cs","Engine/ColorVision.Engine/Services/Devices/MQTTDeviceService.cs","Engine/ColorVision.Engine/Services/Devices/DeviceServiceConfig.cs","Engine/ColorVision.Engine/Services/Devices/DeviceServiceFactory.cs","Engine/ColorVision.Engine/Services/PhyCameras/Licenses/PhyLicenseDao.cs","Engine/ColorVision.Engine/Services/Devices/SMU/DeviceSMU.cs","Engine/ColorVision.Engine/Services/Devices/SMU/MQTTSMU.cs","Engine/ColorVision.Engine/Services/CreateDeviceWindow.xaml.cs","Engine/ColorVision.Engine/Services/DeviceCreationSession.cs","Engine/ColorVision.Engine/Services/Terminal/TerminalDeviceCreation.cs","Engine/ColorVision.Engine/Services/Terminal/TerminalService.cs","Engine/ColorVision.Engine/Services/RC/MQTTRCService.cs"]
related: ["engine.devices","engine.mqtt","engine.rc-registration","ui.property-grid","operations.acceptance"]
---

# 设备资源配置、保存与重启

在“工具 → 设备配置”底部查看本次配置来源。管理员可为下次启动选择 **本地 SQLite**、**MySQL** 或 **启动时按连接选择**。未设置的工位默认在启动时根据 MySQL 连接结果选择一次。跳过数据库初始化时，在首次使用设备或模板配置时确定来源。选择本地的工位在 MySQL 断开或重连后继续使用原设备和本地流程、POI 模板。修改这个选项后重启 ColorVision 生效。设备的本地 SDK / 远程执行和测量结果保存仍按各自配置处理。

设备配置保存到设备加载时所属的配置库，配置 JSON 存在 `SysResourceModel.Value`。保存本地设备不发送 RC 重启请求。

资源怎样进入列表和主显示区见[Engine 设备装配](../../04-api-reference/engine-components/device-service-chain.md)。本页覆盖通用终端/设备资源，不替代物理相机、客户项目或具体硬件参数契约。

设备与终端已接入的关键配置入口通过 `ServiceAuthorization` 使用 Common 动作策略，默认要求应用管理员。动作分别为设备配置 `device.configure`、终端名称配置 `service.configure`、创建终端 `service.create`、创建设备 `device.create` 和删除资源 `resource.delete`；设备和终端资源通常使用 Code，无 Code 的通用资源路径回退到 `resource:` 加资源 ID，创建终端使用服务类型身份。打开窗口和执行提交分别检查；事务属性窗口通过 `Submitting` 在复制回原配置前拒绝撤权后的提交，PG/Spectrum 的独立配置草稿在真正 `Apply` 前检查。

这些检查保护实际接入的界面/命令和提交入口，不把通用 `Save()`、DAO 或任意直接配置赋值变成全产品统一授权拦截。原有公开保存接口继续承担持久化与通知；宿主新增业务入口时仍应在副作用前请求对应动作，并保留数据库、远端服务、Windows 权限及设备许可各自的边界。

注册中心默认参数、节点令牌与设备状态见[RC 注册契约](../../04-api-reference/engine-components/rc-registration.md)。

## 无 MySQL 时创建相机与许可证

1. 点击设备控制面板标题栏的 **＋（添加/配置设备）**，进入设备配置。点击 **创建设备**，再点击 **相机** 进入配置，填写所需信息后提交。空本地库也可执行此操作，入口要求管理员权限。标题栏齿轮用于管理已有控制项的显示与分组。
2. 在物理相机管理中创建相机，或者扫描后从结果列表创建，并配置 Camera ID、型号、模式及物理相机绑定。
3. 从许可证管理导入已有许可证。许可证记录保存在本地；同一相机续期仍保留原有物理配置。SDK 需要的 `.lic` 文件继续通过原有导出入口写入程序使用的 `lincense` 目录，原生校验规则不变。
4. 新建的本地相机默认优先本地连接，打开相机后可在本机拍照；流程可使用现有 MQTT 开始节点连接“相机取图”和结束节点，见[离线执行边界](../workflow/execution.md)。

配置库不保存测试结果或图像，也不自动把远端设备搬到本地。校准模板、算法模板和需要远端服务的硬件功能不因设备配置可离线编辑而自动具备离线执行能力。

物理光谱仪管理也使用工位的资源和许可证存储。本地工位可以注册、查看和续期本地记录，相同 SN 的相机许可证不会被光谱仪许可证覆盖。管理窗口与设备编辑窗口固定使用打开时的存储，导入或续期过程中连接变化不会改写另一库。在线下载许可证本身仍需要访问许可证服务。

## 资源与配置身份

设备树右侧的属性操作由[通用命令生成器](../../04-api-reference/ui-components/property-grid.md#命令属性页自动生成)依据命令元数据生成，按设备与连接、校准与校正、采集与显示、数据与日志、服务与维护归类。不同设备使用同一套紧凑按钮布局和更新窗口主题规则，仅显示自身拥有的命令。按钮显示操作名称，说明保留在工具提示和无障碍帮助文本中。修改配置和删除来自基类元数据，重启服务通过设备右键菜单执行。点击设备配置窗口顶部 **创建设备** 后面的 **配置路径**，打开统一编辑 **数据基础路径** 的窗口。没有命令的分类不显示。页面不会因展示按钮而自动执行设备操作。

设备卡片或上下文菜单中的 **属性** 在独立窗口显示设备名称、Code 和属性操作。设备配置的右侧详情复用同一设备页与命令。

| 对象/字段 | 含义 |
| --- | --- |
| `SysResourceModel.Id` / `Pid` | 数据库资源身份及父终端关系，不是服务类型编号 |
| `SysResourceModel.Type` | `ServiceTypes` 编号，用于查工厂和服务类型字典 |
| `Code` / `Name` | 运行身份与显示名称；不要只按相同名称判断同一设备 |
| `Value` | 具体 `Config*` 的 JSON |
| `SendTopic` / `SubscribeTopic` | 通信主题；资源可见并不证明主题、token或远端服务有效 |

`DeviceService<T>` 构造时用 `TryDeserializeConfig<T>` 建立默认对象，再用 JSON 填充，JSON 的 null 值被忽略。空文本或解析异常会返回默认配置；异常写日志，不阻止对象构造。随后以资源列覆盖 `Config.Code` / `Config.Name`。因此“配置页能打开”不能证明旧 JSON 成功恢复，看到默认值时先保留原始 Value 并查反序列化日志，不要直接保存覆盖证据。

## 创建设备

设备配置只显示设备列表。顶部 **创建设备** 与列表空白处的右键入口打开同一向导。默认高亮可创建的相机，点击任一可用类型直接进入配置。也可用方向键选择，按 Enter 或点 **下一步** 进入。配置页可修改名称，按类型填写连接、自动连接及常用测量参数。回到上一步后再次进入同一类型会保留草稿。点 **创建设备** 保存时分配设备标识，列表会选中新设备并显示详情。高级设置和物理设备管理仍通过设备配置页进入。

- 创建时在原配置库查找同类型、未删除的根终端。已加载的终端匹配原记录时，沿用其当前通信主题，否则从终端记录读取。旧库存在多个同类型根终端时，按最早的记录创建新设备，已有设备继续使用各自的终端。
- 该类型首次创建时，使用 `SVR.{Type}.Default` 作为根终端 Code，由类型、终端 Code 和 RC 名称生成 CMD/STATUS 主题。根终端和首台设备在同一事务提交；关闭创建窗口或事务失败时不写入配置。
- 创建入口和提交检查设备创建权限，自动创建根终端时还检查该类型的终端创建权限。填写设备参数时也检查新设备标识对应的配置权限。提交时在原配置库复核终端、设备标识和所选物理相机。新建相机、光谱、算法和校准设备时，本机配置的数据基础路径写入设备的 `FileServerCfg.DataBasePath`。提交后创建运行实例、初始化显示配置并更新设备列表。
- 新建支持本地后端的设备优先使用本地。已有本机显示配置的设备 Code 沿用保存的选择；新建 PG 和独立滤色轮的本地偏好也保存在本机显示配置中。支持本地后端且有自动连接选项的新设备默认关闭自动连接，既有设备按原配置加载。
- 使用相机许可证的设备从当前配置库的有效许可证中选择 SN，默认选到期时间最晚的一份。同到期时间按 SN 排序，候选依据许可证内容中的型号和到期时间。显式改选的许可证在保存时重新校验。相机和校准从物理相机列表关联，光谱仪从已登记的物理光谱仪列表选择。没有候选时可以先创建设备，再补充配置。首次创建唯一物理相机时仍按现有规则补齐数据库预置设备的空 SN 或 CameraCode。签名与硬件授权由原生驱动验证。
- 新建设备默认按类型命名，例如 `Camera`，名称已被当前已加载设备使用时依次取首个可用的 `Camera1`、`Camera2`，也可以手动改名。保存时在原配置库的同一事务内分配 `DEV.{Type}.Default` 形式的设备 Code，遇到已分配的标识时取首个可用数字后缀。
- 提交前原配置库失效时，创建事务回滚。提交后若运行实例未注册，界面提示重新加载设备配置，已写入的记录可在重新加载后使用。

远端配置提交成功后，首次创建根终端时按类型请求登记中心加载。复用终端时从原库解析终端类型和 Code，发送带新设备 Code 的定向重载请求。本地设备跳过远端请求。

## 编辑、保存与远端应用

`DeviceService<T>.Config` 是运行对象持有的配置，不是天然的待保存副本。`MQTTDeviceService<T>` 的 `DeviceCode`、收发 Topic 和 `ServiceToken` 直接读取它持有的 Config；例如 `MQTTSMU` 构造时接收 `DeviceSMU.Config` 的同一引用。直接修改这个共享对象，后续取值即可变化，不以 `Save()` 为内存生效开关。但字段变化不证明新主题已经订阅、配置已持久化或远端设备已经应用，通信状态仍按[消息契约](../../02-developer-guide/engine-development/mqtt.md)核对。

`Save()` 的基类流程不调用 `LoadServices()` 或重建显示区，默认 `OnConfigChanged()` 为空；具体设备可覆盖或订阅通知。不能承诺保存后所有运行对象自动重建，也不能统一建议“再重载一次”——重载对旧对象及集合的影响见[运行装配](../../04-api-reference/engine-components/device-service-chain.md#重载、旧对象与集合引用)。事务属性窗口的工作副本与提交边界仍只在[属性契约](../../04-api-reference/ui-components/property-grid.md)维护，不把直接改 Config 的语义套到所有编辑窗口。

设备配置窗口在确认时核对打开时的设备、运行配置对象和配置库。切库、重载、更换配置对象后，原窗口拒绝提交，需从当前设备重新打开。直接保存也验证设备及其配置库。

设备配置审计默认关闭。内部代码 `DeviceConfigurationAudit.Mode` 控制记录方式，界面和配置文件没有此选项。关闭审计不影响设备配置或本机选项保存。没有 `SettingsChanged` 记录不能说明现场没有修改过配置。

启用审计后，设备配置写入成功才记录设备 Code、资源 ID、写入来源和字段前后值。旧值取自本次写入读取的配置行。`CachedJsonMatched=false` 表示写入前设备缓存与库中 JSON 文本不同，格式差异也可能导致此值为假。本机选项记录编辑前后的值，来源为 `DisplayConfig`。

明文模式按路径记录新增、删除和修改，例如 `ConfigSpectrum.ShutterCfg.OpenCmd`。数组长度发生变化时保留变更前后的完整数组。**明文日志及包含日志的反馈包可能含有密码、令牌和授权信息。** 脱敏模式只保留非敏感的数值和布尔值，字符串和结构化值隐藏。

在「设备控制管理」点击设备名称旁的编辑按钮，可以只修改设备名称。操作沿用设备配置权限，在原配置库更新资源名称和配置 JSON 的 `Name`，保留其余字段。保存后更新设备的界面标题，设备连接和运行继续，服务无需重启。

源表、PG、通用传感器和独立滤色轮开启本地模式后，配置窗口隐藏 **SN** 和 **自动连接**。切回服务模式时，这两项恢复显示原值。相机和光谱仪沿用各自的配置界面。

相机、校正和算法的 **修改配置** 使用同一单页布局，字段集中在 **设备与连接**。相机、光谱仪和校正模块同时提供各自的本机设置。设备配置仍保存到原配置库，本机选项继续按设备 Code 保存在 `DisplayConfigManager`。只修改本机选项时，无需写入设备配置库或重启服务。设备面板的界面状态和内部运行值继续由各自的功能管理。

相机和校准设备保存时，从同一配置库读取物理相机参数。设备配置写入成功后才同步许可证关联，更新范围限于对应的相机或校准设备 ID。光谱的暗校正与 SP100 参数窗口沿用即时编辑，关闭时复核原设备后保存。

| 阶段 | 代码行为 | 不能据此推断 |
| --- | --- | --- |
| 编辑对象 | 控件修改传入 Config；具体窗口决定直接编辑或事务副本 | 关闭一定撤销、字段变化已经落盘 |
| `SaveConfig()` | 验证原记录的 ID、Code、Type、Tenant 和 Pid，再更新 Code、Name 和 JSON。找不到原行或归属变更时拒绝写入 | 与写库同时发生的其它业务动作已完成 |
| `RestartRCService()` | 保存成功后从原库解析设备所属终端和服务类型，使用该次请求的 MQTT 连接。排队期间设备或连接失效时停止发送 | 远端已经重启或应用新配置 |
| 本地通知 | `OnConfigChanged()`，再发 `ConfigChanged` | 各设备全部对象已经重建或硬件已健康 |

直接 SQL 修改 `t_scgd_sys_resource` 不调用上述保存、重启和通知流程，也不会自动更新已经载入的 Config。已存在的设备对象稍后执行 `SaveConfig()`，还可能把旧 Code/Name/JSON 覆盖回数据库。核验 SQL 修改时应分别确认目标行与实际使用该配置的运行对象；不能把数据库写入成功当成界面刷新或远端生效。

上述步骤不是 MySQL 与远端服务的分布式事务。后续阶段出错不会自动回滚已经成功的数据库更新；顺序中抛异常会阻止更后的通知。

RC 未连接或无有效令牌时跳过请求。命令发送后通过原连接刷新服务列表。需要确认远端参数生效时，核对设备端的应用结果。

设备右键“重启服务”的 `RefreshCommand` 实际调用 `Save()`，也会尝试把当前 Config 写入数据库，不是只读刷新。不要把设备级与终端级操作视为相同范围。

终端名称的编辑使用 `TerminalService.Rename()`。提交时验证原终端和配置库，读取当前已保存的 JSON，更新其中的 Name 和资源名称。

`TerminalService.Save()` 在原配置库更新该终端的 Name、Code 和配置 JSON。`TerminalService.TryReloadDevices()` 从原库解析类型字典、终端 Code 和启用的直属设备，为每台设备发送带终端 Code 和设备 Code 的定向配置重载请求。登记中心收到缺少设备 Code 的请求时会按类型重启，因此该方法发送完整标识。重载无数据库写入，本地终端跳过远端请求。

## 导入、导出与删除

| 操作 | 通用实现及限制 |
| --- | --- |
| 导出 `.config` | 将当前 Config JSON 写入选定文件；不包含设备树、数据库关系或硬件校准全量备份，分享前检查敏感字段 |
| 导入 `.config` | 文件选择完成后复核原设备和配置库，再复制到现有 Config 并调用 `Save()`。导入可改变设备 Code 和通信主题，并请求远端重启 |
| 数据基础路径 | 从设备配置顶部的 **配置路径** 打开独立窗口。**应用设置** 将路径保存到本机，并同步到当前设备的 `FileServerCfg.DataBasePath`。保存和重载行为见[文件保存配置](./file-server.md#文件保存配置与输出) |
| 删除设备 | 确认后复核权限和原配置库，以 ID、Code、Type、Tenant 和 Pid 核对目标。删除该行提交成功后，移出设备树、注销原显示控件并释放设备 |
| 删除终端 | 在原配置库的同一事务中删除终端和直属资源。提交后移出终端树与直属设备，注销原显示控件并释放运行对象与终端连接 |

确认期间原数据库连接失效、设备或终端被重载替换、权限被撤销时，取消删除。本地记录始终使用其原 SQLite 库。缺少原记录或写库失败时保留树和显示。终端删除只覆盖一层直属资源。相机单独删除后，再从原库更新对应许可证关联。

具体设备的会话、订阅及打开的视图由其 `Dispose()` 实现释放。`MQTTServiceBase.Dispose()` 负责退订该通信对象、释放计时器并结束待处理记录。数据库提交成功后，运行时释放或许可证更新失败会另行记录。

具体 `Device*` 可以覆盖上述方法，操作前应核对实际类型。PropertyGrid 的编辑会话、确定与关闭语义只在[属性契约](../../04-api-reference/ui-components/property-grid.md)维护；按钮是否可用不扩大 AI 的执行授权。

## 定位与验证

保存/创建失败时，分别记录：当前数据库和目标资源 ID/Type/Pid/Code、旧 Value 备份、编辑模式、数据库阶段结果、RC 连接与重启请求、设备端最终状态。只读诊断可以审查代码、脱敏日志与既有记录；不要通过改 Code、清库、重新导入或点击“重启服务”试探。

创建、保存与重启需在隔离环境核对旧 JSON 恢复、坏 JSON 保留证据、缺失目标行、RC 离线和后续阶段失败。分别确认数据库已提交、远端已生效和真实设备动作。

不访问真实数据库或操作设备。

验证共享 Config 的即时取值，以及删除设备时显示实例和通信订阅释放。
