---
knowledge_id: "engine.devices"
knowledge_type: "topic"
status: "current"
summary: "设备工厂、资源重载、显示装配与详情视图按需初始化；旧对象释放、集合重建和显示替换并非一个事务，记录存在、界面可见、服务在线和动作完成分别判断。"
aliases: ["设备打不开","本地滤轮设备","本地滤色轮","相机直控滤轮","设备服务","设备连接","设备资源有记录却不出现","如何新增设备服务","设备资源重载","设备资源过滤","设备类型字典","组关联资源","空设备树","管理员服务配置","进入采集窗口","LastSelectIndex","运行对象生命周期","显示集合","ServiceManager","t_scgd_sys_resource","t_scgd_sys_resource_group","DeviceServiceFactoryRegistry","ServiceTypes","LoadServices","LastGenControl","设备控制分组","CreateGroupCommand","设备行置顶","取消置顶","DisplayPinButton","设备详情按需初始化","ViewShell","EnsureInitialized","ViewCamera","ViewSpectrum","AlgorithmView","ViewCalibration","InspectDeviceServices","inspect_device_services","已加载设备目录","设备缓存状态","HeartbeatObservationKnown","UnknownDevices","心跳未观测"]
code_paths: ["Engine/ColorVision.Engine/Dao/SysResourceModel.cs","Engine/ColorVision.Engine/Dao/SysDictionaryModel.cs","Engine/ColorVision.Engine/Dao/SysResourceGoupModel.cs","Engine/ColorVision.Engine/Dao/VSysResourceDao.cs","UI/ColorVision.Database/BaseTableDao.cs","Engine/ColorVision.Engine/Services/WorkstationConfiguration.cs","Engine/ColorVision.Engine/Services/LocalConfigurationDao.cs","Engine/ColorVision.Engine/Services/ServiceManager.cs","Engine/ColorVision.Engine/Services/ServiceInitializer.cs","Engine/ColorVision.Engine/Services/WindowService.xaml.cs","Engine/ColorVision.Engine/Services/WindowService.xaml","Engine/ColorVision.Engine/Services/DevicePropertyWindow.xaml","Engine/ColorVision.Engine/Services/DevicePropertyWindow.xaml.cs","Engine/ColorVision.Engine/Services/Devices/DeviceServiceFactory.cs","Engine/ColorVision.Engine/Services/Type/TypeService.cs","Engine/ColorVision.Engine/Services/DeviceService.cs","Engine/ColorVision.Engine/Services/Devices/CfwPort","Engine/ColorVision.Engine/Services/Devices/Camera/Local/LocalCameraWheelBinding.cs","Engine/ColorVision.Engine/Services/Devices/Camera/DeviceCamera.cs","Engine/ColorVision.Engine/Services/Devices/Camera/DisplayCamera.xaml.cs","Engine/ColorVision.Engine/Services/Devices/Camera/Views/ViewCamera.xaml.cs","Engine/ColorVision.Engine/Services/Devices/Spectrum/DeviceSpectrum.cs","Engine/ColorVision.Engine/Services/Devices/Spectrum/DisplaySpectrum.xaml.cs","Engine/ColorVision.Engine/Services/Devices/Spectrum/Views/ViewSpectrum.xaml.cs","Engine/ColorVision.Engine/Services/Devices/Algorithm/DeviceAlgorithm.cs","Engine/ColorVision.Engine/Services/Devices/Algorithm/DisplayAlgorithm.xaml.cs","Engine/ColorVision.Engine/Services/Devices/Algorithm/Views/AlgorithmView.xaml.cs","Engine/ColorVision.Engine/Services/Devices/Calibration/DeviceCalibration.cs","Engine/ColorVision.Engine/Services/Devices/Calibration/DisplayCalibration.xaml.cs","Engine/ColorVision.Engine/Services/Devices/Calibration/Views/ViewCalibration.xaml.cs","UI/ColorVision.UI/Display/DisPlayManager.cs","UI/ColorVision.UI/Display/DisplayPinButton.xaml","UI/ColorVision.UI/Display/DisplayPinButton.xaml.cs","UI/ColorVision.UI/Display/DisPlayControlPanel.cs","UI/ColorVision.UI/Docking/DockPanelTitleAction.cs","UI/ColorVision.UI/Views/DockViewManager.cs","UI/ColorVision.Solution/Workspace/DockViewManager.cs","Engine/ColorVision.Engine/Services/CopilotDeviceServicesReader.cs","ColorVision/Copilot/Capabilities/CopilotDeviceServicesInspectionService.cs","ColorVision/Copilot/Capabilities/CopilotDeviceServicesInspectionService.Cursor.cs","ColorVision/Copilot/Agent/Tools/Application/CopilotInspectDeviceServicesTool.cs","ColorVision/Copilot/Mcp/CopilotMcpToolEnvironment.DeviceServices.cs","ColorVision/Copilot/Mcp/CopilotMcpToolDispatcher.DeviceServices.cs","ColorVision/Copilot/Skills/colorvision-flow-diagnostics/references/checklist.md","Engine/ColorVision.Engine/Services/CopilotDeviceContextFactory.cs","UI/ColorVision.Common/Interfaces/Copilot/CopilotBusinessContextBuilder.cs"]
related: ["engine.index","platform.runtime","operations.device-configuration","engine.mqtt","engine.rc-registration","engine.results","engine.spectrum-device","engine.pg-device","operations.camera","operations.motor","operations.smu","operations.calibration","operations.file-server","operations.flow-device","flow.session","ui.property-grid","ui.database"]
---

# Engine 设备资源与运行装配

`Services/` 中的设备服务不是通用 DI 服务。数据库资源经类型字典和工厂生成 `DeviceService`，设备列表、显示页、MQTT 通信和 Flow 再使用这些对象。**资源存在、设备被装配、显示页可见、服务在线、实际动作成功是不同状态。**

本页覆盖设备资源筛选、运行对象重建、显示装配与类型扩展。配置创建、导入、保存和删除见[设备资源配置与持久化](../../01-user-guide/devices/configuration.md)。

## 初始化与资源树

`ServiceInitializer.Order=5`；启动时物理相机、服务层级、待应用服务更新分别调度到 UI；设备卡片在同一次 UI 操作内创建，全部完成后一次性替换显示集合；启动与手工刷新共用同步入口，避免卡片构造之间的重复调度增加等待。详情按需初始化契约见下文。无论 MySQL 是否连接，都会初始化物理相机管理器、设备集合和显示控件（包括流程面板）。MySQL 工位读取指定数据库的资源树，本地工位读取 SQLite，以 `ServiceTypes` 建立类型列表。`ServiceManager` 构造器通过 UI Dispatcher 调用 `LoadServices()`，并订阅后续连接变化；创建单例不是无副作用的只读查询。

本地资源和许可证复用现有字段及窗口，写入 `%APPDATA%/ColorVision/Config/ColorVision.Local.db` 的配置文档。资源 ID 使用小于等于 -2 的本地身份，父子及组引用也使用本地 ID；已打开的本地对象恢复联网后仍保存到本地。MySQL 与本地配置独立，不复制服务器资源、不自动同步，也不修改服务端表结构。结果、图像、运行记录不写入这个配置库。

早到 RC 更新只在管理器实例不存在时暂存，每类保留最新引用；应用顺序与异常边界见[RC 服务快照](./rc-registration.md)。缓冲锁不代表远端一致快照，实例已存在也不代表本地资源已匹配。

`LoadServiceResourceSnapshot` 查询资源并建立本轮内存索引，`LoadServices` 按下列关系装配：

| 层 | 来源与过滤 |
| --- | --- |
| `TypeService` | `SysDictionaryModel` 的 `Pid=1` 字典项，`Value` 对应 `ServiceTypes`；字典查询不检查启用、删除、隐藏或租户字段，装配时再排除下文列出的类型 |
| `TerminalService` | 相同 Type 的根资源：`Pid=null`、`TenantId=0`、`IsDelete=false`；这一层没有检查 `IsEnable` |
| `DeviceService` | 终端的直接子资源：`IsEnable=true`、`IsDelete=false`、`TenantId=0`，按子资源自己的 Type 查工厂 |
| 设备子资源 | 按设备 ID 找直接子资源，要求启用且未删除，不检查 `TenantId`；`Group` 生成组，Type 30–50 生成校准资源，其余生成 `ServiceFileBase` |
| 组关联资源 | `SysResourceGoupModel.GroupId` / `ResourceId` 关联；目标存在即载入，不检查目标的启用、删除、租户或父级字段；普通关联生成 `ServiceBase`，组和校准资源继续按 Type 处理 |

组关联目标不存在时跳过；同一目标的重复关联不会自动去重。这些过滤条件不构成统一的租户或禁用隔离规则，不能把设备层的限制自动套到字典、子资源和组关联。本轮重载使用的私有 `LoadGroupResource` 遇到重复祖先 ID 时记录警告并停止继续递归；父调用仍会加入已创建的组节点，因此不是完全排除重复 ID 节点。另一个公开入口 `LoadgroupResource` 递归查库但没有此祖先集合，不能套用同一循环保护保证。

## 重载、旧对象与集合引用

`LoadServices()` 是重新装配，不是按 Code 原地刷新旧设备：清理后会通过工厂构造新的运行实例；即使 Code 相同，旧窗口或调用者持有的对象引用也不会被这段代码自动改指向新实例。

| 阶段 | 当前边界 |
| --- | --- |
| 读取配置 | 先取得字典、资源和组关联。重连触发的读取在后台执行，远程资源固定使用本次已验证的连接对象 |
| 清理旧对象 | 读取成功且请求仍是最新时，在界面线程清理设备 Copilot 上下文与映射并释放旧设备。释放失败记录警告后继续 |
| 清理上次生成集合 | `LastGenControl?.Clear()` 在应用新配置时执行。它可能引用 `DeviceServices` 或 `GenControl(collection)` 的调用者集合 |
| 重建 | 释放旧终端 MQTT 订阅，重建类型、终端、设备与子资源，最后发布 `ServiceChanged` |

字典或资源读取异常会记录失败并保留当前服务对象和集合。成功读到的空字典仍按空配置装配。重连时晚到的旧请求及来源已改变的结果会被丢弃。装配阶段发生异常时可能留下部分新集合，设备句柄及事件释放取决于具体实现。 [设备配置契约](../../01-user-guide/devices/configuration.md#导入、导出与删除)

构造器和显式 `LoadServices()` 同步读取并装配。本地工位跳过 MySQL 连接变更引起的目录重装，已打开的本地设备会话继续使用原设备实例。MySQL 工位在原库恢复时重新绑定配置连接，已有目录和设备实例继续使用。首次加载或显式重载才重建设备目录。连接到其他数据库时，配置读写等待原库恢复。

新装配的设备继承读取资源时的连接对象。相机自动结果和超时回查、光谱数据库结果均使用设备持有的目标，在查询前和显示前复核连接代次。旧设备排队的结果会在连接切换后作废。本地帧和旧版光谱内联回包可直接从消息显示。 [数据库连接契约](../ui-components/ColorVision.Database.md)

## 工厂存在不等于默认可见

`DeviceServiceFactoryRegistry.RegisterDefaults()` 是内置注册的来源，不是扫描所有 `Device*` 类自动发现。它注册 Camera、PG、Spectrum、SMU、Sensor、Algorithm、FilterWheel、Calibration、Motor 和 LightingControl。

默认类型树明确过滤 **FileServer、FocusRing、Flow、ThirdPartyAlgorithms、ThirdPartyAlgorithms32、PowerControl**；LightingControl（值 16）没有被该过滤排除。过滤发生在类型节点层，装配可见终端的子资源时仍按子资源自己的 Type 查工厂，不能将类型过滤说成全局禁止实例化。

遗留子资源的 Type 为 6 时，没有对应的内置工厂，默认返回 null，跳过创建而不删除资源记录。`ServiceTypes.FileServer = 6`、RC 对应协议值和设备文件保存配置的用途见[旧 FileServer 资源与文件保存配置](../../01-user-guide/devices/file-server.md)。

遗留子资源的 Type 为 12、13 或 14 时，没有对应的内置工厂，默认返回 null，跳过创建而不删除资源记录。协议值与旧流程节点读取的兼容用途见[旧 Flow 与第三方算法资源兼容](../../01-user-guide/devices/flow-device.md)。

`CreateService(resource)` 在工厂未注册时返回 `null`，该资源不会进入运行集合；工厂构造抛异常则会向外传播，不是同一种“跳过”行为。重复注册默认抛错，明确 `replace=true` 才替换既有工厂，不能无意覆盖其它模块的类型所有者。

## 设备树与显示区

打开 **工具 → 设备配置**（`WindowService`）查看设备平铺列表，选择设备即显示 `GetDeviceInfo()`。窗口隐藏服务层，运行时继续按类型、终端、设备的层级装配。点击 **创建设备** 选择设备类型并提交，父终端由配置库解析。 [创建设备](../../01-user-guide/devices/configuration.md#创建设备)

关闭窗口时比较打开时与当前资源树的设备和终端配置、实例身份和顺序，检测到配置变化才重新生成主显示区。各配置编辑器独立提交。显示更新失败时保留窗口并显示错误。

选择设备时，窗口发布该设备的 Copilot 业务上下文；窗口重新激活时会再次发布仍选中的设备，避免用户从其他业务页面返回后继续使用后一个页面的 Live Context。重新激活时没有设备选择则清除本窗口此前发布的来源；关闭窗口后清理设备来源，并重新发布主显示区当前上下文。此刷新只改变 Copilot 上下文，不连接、重启或操作设备。

自动设备上下文将心跳观测分为已观测 Online、已观测 Offline 和 Unknown。`DeviceService.IsAlive` 继续保持公开 `bool` 签名和默认 `false`；基类 setter 的显式 true／false 赋值记录观测，内部 `ObservedIsAlive` 为未观测保留 `null`，Factory 的 `HeartbeatObservation` 据此投影。未赋值时 Copilot 的单设备状态、runtime 字段及诊断上下文保持 Unknown，不能将默认 false 当作离线。时间戳可以作为原记录显示，但不产生心跳观测；MQTT 缓存 `OperationalStatus` 独立呈现，不转换为心跳状态，也不从 RC 终端时间合成设备存活或引入新的时间阈值。

公共 `CopilotDeviceHealthContextSnapshot` 默认新行的 `HeartbeatObservationKnown=false`；显式初始化 `IsAlive=true` 或 `false` 沿用旧的已观测语义，显式 `HeartbeatObservationKnown=false` 则优先，且不依赖初始化或 JSON 属性顺序。Factory 先对全部设备计算已知在线、已知离线及 `UnknownDevices`，再限制最多60条展示行；只有未知数大于0时才增加 Unknown 计数，纯已知场景保留原文本。这个自动上下文的观测投影不改变正式查询只读取缓存状态的范围。

`InspectDeviceServices`／`inspect_device_services` 通过 `CopilotDeviceServicesReader.CaptureCurrentAsync` 只读已加载的设备和可用的状态缓存。设备引用绑定当前对象和宿主，失效后须重新发现。插件对象仅提供资源信息，状态为 `unsupported`。缓存与心跳是独立证据，连通性和设备动作需现场核对。 [查询参数与输出](../../02-developer-guide/core-concepts/colorvision-mcp.md)

设备卡片的 **属性** 通过 `DevicePropertyWindow` 打开设备详情，并复用 `GetDeviceInfo()`。

滤色轮和光谱仪的主界面设备卡片在连接/状态行提供与 SMU 相同的配置齿轮。展开的卡片在未连接、离线或未授权时仍显示入口，点击直接执行该设备的 `EditCommand`，进入原有配置窗口；可执行性仍由原命令的管理员权限判断控制，确认后的保存沿用原设备逻辑。滤色轮服务模式的 SN 可选择相机或光谱仪许可证，“编辑”进入共用许可证管理；服务仍需能查询并验证所选 SN 的有效许可证，本地独立连接不使用此授权。

服务回报 `Unauthorized` 时，设备卡片默认显示“未授权”。客户端从该设备所属连接的许可证表按绑定 SN 读取许可，匹配到的许可原文均明确到期时显示“许可证过期”。查询在后台执行，并在服务持续拒绝期间限频刷新。两种提示沿用同一设备不可用状态和原配置入口。

滤色轮的 **修改配置** 在同一个 **设备与连接** 分组里编辑界面展示名称、本地开关、串口、孔位和读回参数。选择服务模式时显示许可证 SN 和自动连接。**使用本地滤色轮** 保存在本机 `DisplayCfwPortConfig.UseLocalCfwPort`。创建设备时如果没有已存的本机偏好，独立滤色轮优先走本地。旧配置缺少该字段时继续走服务。只改本机偏好不会写入设备资源或重启服务。切换后端前先关闭当前连接。本地卡片加载不打开串口。可手动连接，`FWNode` 的独立滤色轮类别支持按需打开。**光谱仪+ND** 的本地转发见[主程序光谱仪](./spectrum-device.md)。

本地滤色轮通过 `System.IO.Ports` 直连，串口与普通服务路径相同，使用 8N1，关闭握手、DTR 和 RTS。打开后主动发送 ASCII `NOW`，每次探测使用配置的超时。超时或孔位无效时按 `RetryCount` 在同一串口上重试，全部失败才关闭串口。只有返回的单字节孔位位于 0 到配置孔位数减一的范围内才发布已连接。切位后再次读回目标孔位才成功。`RetryCount` 表示首次探测、切位或读位失败后的额外尝试次数，`Delay` 只在切位后、读回前等待。单轮设备卡片一行依次显示固定宽度的孔位下拉框、切换按钮、已确认的孔位和刷新按钮。更改选项只保存下次切换的目标，点击切换后发送指令，刷新按钮只读位。流程编辑器的 `FWNode.Port` 在属性显示或展开下拉框时按设备及类别载入孔位名称，仍以整数保存位置。当前孔位提示来自设备已确认的状态，打开编辑器不发送设备指令。未绑定物理相机时保留默认六孔名称，12 孔额外显示位置 6–11，已绑定相机的自定义孔位映射继续优先。

**双轮显示**。独立滤色轮卡片默认显示一行。两只轮共用一个控制器并按连续孔号分组时，在卡片齿轮的 **设备与连接** 中把 **滤轮数量** 设为 2，填写两行名称及 **第二轮起始孔位**。例如总孔位数为 12，映射只使用 0–9 时，填 5 可将 0–4 分给 ND、5–9 分给光路。总孔位数仍按硬件配置。轮数和分组按设备保存在本机，确认后立即生效，无需重连。物理相机 CFW 页只配置一组三通道孔位。

每行的下拉目标独立保存。点击该行 **切换** 只发送所选孔位。共用刷新按钮仅查询一次 `NOW`，控制器每次只返回一个孔位。手动切位、相机兼容串口、流程和光谱仪每次成功切换或读位后只更新对应行的最近记录。未知位置显示“—”，未映射孔位单独提示。断开后清空两行记录，保留目标。现场可依次切 ND100、Spectra，检查两行是否分别保留位置。外部操作后应重新确认，记录不参与标定选择。

**本地滤轮设备**。使用配套相机 SDK，物理串口只由独立滤色轮打开。先停采，依次关闭相机、光谱仪和滤轮。在滤轮的 **设备与连接** 开启 **使用本地滤色轮**，选物理串口，关闭 **启用相机兼容串口**。物理相机 **CFW → 控制方式** 选 **本地滤轮设备**，选取同一配置源中编码唯一的滤轮。保存前核对三通道映射，直连配置仅保存首组三通道，不再写入旧服务的 ND 档位和串口参数。光谱仪仍绑定独立滤轮。无需虚拟串口对。

打开本地相机测量或从视频切到测量时，自动连接绑定的滤轮，已有本地连接则复用。初始化只读取当前位置。单独预览视频不连接滤轮。关闭相机后保留共享连接，手动断开滤轮后下次取图会重新连接。

直连时从取图前到恢复读位结束独占滤轮，期间不接受手动切换、流程切位、光谱校零或关闭请求。相机取图和光谱测量仍应顺序执行。缺少配套 SDK、串口被占用、绑定变更或读位失败时按提示处理，不能自动切到其他控制方式。切换控制方式前关闭相机。见 `LocalCameraWheelBinding.cs`、`DeviceCfwPort.Local.cs` 和 `LocalCfwPortSession.cs`。

**串口（兼容）**。在滤色轮的 **修改配置 → 设备与连接** 打开 **使用本地滤色轮** 和 **启用相机兼容串口**。例如物理滤轮接 COM13，已有 com0com 串口对 COM31 ↔ COM32 时，**兼容串口（滤轮端）** 选 COM31，物理 CV 相机的滤色轮串口选 COM32，波特率一致。先关闭旧服务的设备连接，打开本地滤色轮，再打开本地相机测量连接。相机初始化可能复位到 ND0，完成后再选择测量档。光谱仪绑定同一滤色轮。改端口需关闭重开，关闭时先断开相机。兼容端口未启用时本地滤轮只打开物理串口。

兼容开关和端口按设备保存在本机。旧设备 JSON 保留 `IsCVMode`、`EnableVSPHub`、`VirtualPort1Name`、`VirtualPort2Name`。编辑时可用旧服务的第一个虚拟端口预填，升级不会自动启用转发。物理口或兼容口打开失败会尝试释放两端。兼容口检测到对端 DTR 拉高后回送 ASCII `0`，握手不移动机构。相机发出的单字节孔位和 `NOW` 查询通过同一物理会话执行，切位读回相符才应答。忙、超时或读回不符时不回成功字节。相机通道切换只更新已确认位置，保留手选目标。兼容口按单条命令互斥，多通道取图和光谱采集须顺序执行。现场验证需覆盖虚拟串口断开重连、三色拍照、ND 切位和光谱仪复用。

**拍照后恢复原孔位**。物理相机 **CFW** 中打开此项（`RestorePositionAfterCapture`，默认关闭），本地 CV 直连和兼容串口测量会在取图前读位，整次取图结束后切回并再次读位。自动曝光加拍照只恢复一次，单独自动曝光也恢复。取消或取图失败仍尝试切回，恢复未确认会报错，此时先检查光路。视频预览不触发恢复。

双轮时配置上述分组。直连使用所选滤轮设备，兼容串口模式通过滤轮的 `SN` 匹配相机物理编码。相机通道须在同一组。若 `NOW` 返回另一组的 ND 档位，使用当前连接内相机轮最后确认的孔位。尚未确认时先在卡片切到目标光路。验收时先选 Spectra，再切 ND100，三通道拍照后应仍为 ND100 和 Spectra。实现见 `LocalCameraWheelRestore.cs`。

本地手动控制、Flow 和本地光谱校零共享设备会话。命令串行执行，关闭和释放等待在途串口指令返回。连接中取消时，串口会在发布已连接状态前关闭。释放失败保留串口占用标记并拒绝重新连接，需重启程序处理。同一程序内同串口的其它滤色轮以及已知的服务连接受互斥保护，服务离线不等于已关闭；模式偏好修改后，已打开的连接仍由原后端关闭。其它进程和相机直接占用串口不在该本地门禁内，连接失败应核对现场服务占用。光谱校零继续使用原占用及孔位确认机制，并等待本地串口指令完成后才释放占用，不套用 MQTT 的回执超时。实现见 `Engine/ColorVision.Engine/Services/Devices/CfwPort/Local/`。现场应核对 6/12 孔滤轮、接线和实际到位。

设备卡片与 Flow 设备选择器的属性按钮都绑定 `PropertyCommand`，分别使用 `ButtonProperty.OnDeviceRow` 和 `ButtonProperty`。卡片可能在挂入窗口前创建，也可能因隐藏或重排而脱离窗口。卡片属性按钮和相机的物理相机管理按钮以自身作为命令参数，执行时通过 `Window.GetWindow` 获取当前宿主。直接传入 `Window` 的调用仍使用指定窗口，无参数入口沿用活动窗口回退。

`GenDeviceDisplayControl()` 沿当前类型树生成主显示区；`GenControl(collection)` 使用指定设备集合。两者都先加入共享 `DisplayFlow`，只有设备 `GetDisplayControl()` 返回 `IDisPlayControl` 才追加该页，最后通过 `DisPlayManager.ReplaceControls` 替换显示集合。

同步 `LoadServices()` 最后发布 `ServiceChanged`。初始化器另行生成显示区，配置窗口在 `OnClosing()` 检测到变化时生成显示区，`OnClosed()` 负责上下文清理。MySQL 工位启动时未取得设备目录，原库恢复后首次成功装配会在界面线程应用[待处理的 RC 快照](./rc-registration.md)，随后同步生成主显示项。已有目录只重新绑定连接，继续使用原设备和显示项。新增资源后需分别核对设备列表、主显示区和 Flow 的设备 Code 绑定。

`ReplaceControls` 清空并重新填充显示集合，恢复分组、顺序、置顶、隐藏和开合状态后，优先按稳定 `PersistenceKey` 恢复选中对象，旧配置才回退到 `LastSelectIndex`；索引越界或原对象已隐藏时选择第一个可见项。内置设备使用 `Config.Code` 作为稳定键，工作流程使用固定 `Flow` 键；第三方实现不提供该属性时仍回退到 `DisPlayName`。这只替换显示集合，不调用旧控件的 Dispose。

显示控件装入设备控制面板时保留各自左右外边距，卡片下方留 1 DIP。卡片开合时标题文字和箭头位置固定，箭头方向指示状态。展开后的首行操作靠近标题，余下的留白放在卡片底部。分组标题和标题拖动能力继续保留；滚动内容底部不再创建“分组 / + 分组”页脚。主程序和 Engine 独立宿主都使用实现 `IDockPanelTitleActionProvider` 的 `DisPlayControlPanel`，标题栏的“+”由 `DisPlayManager.ManageControlsCommand` 打开统一管理窗口。该派生宿主显式解析原 `ScrollViewer` 的隐式主题，避免扩展标题动作后回退成系统默认的粗滚动条。各设备提供的 `IDisPlayControl` 无需实现标题命令，也不会多出自己的标题按钮。

相机的打开与视频入口按内容宽度靠左排列，设置入口位于右侧。相机、滤光轮、光谱和传感器连接行下方的可选参数块自带上边距，收起参数块时一并收回该间距。

### 设备控制管理、隐藏与开合

“设备控制管理”窗口统一管理分组的新建、重命名、删除和顺序，也可调整每个控制项的分组、顺序、置顶、展开和显示状态。“显示”开关同时控制左侧设备控制项和关联的右侧详情页：隐藏时关闭详情页，布局恢复和启动显示全部视图时也跳过隐藏页；重新显示时恢复对应页面，不主动抢占当前页面焦点。隐藏不删除 `IDisPlayControl`，不停止设备服务、连接或流程执行。重新显示控制项时保留原分组、基础顺序、置顶和开合状态。全部控制项都隐藏时管理窗口仍列出这些项，作为恢复入口。

分组标题的“+”新建分组，每行的“…”或右键菜单提供重命名、上下移动和删除；默认分组不能移动或删除。右侧始终列出全部控制项，通过行内分组选择、显示开关、置顶和展开图标调整状态。行尾箭头在同组、同一置顶状态内移动，可见项跳过隐藏项，隐藏项也可从管理窗口主动调序。行内操作直接作用于所在项，无需预先选中。

设备行的名称取自设备配置。点击名称旁的编辑按钮只输入新名称，保存后立即更新管理列表和设备卡片。设备身份与管理状态继续按原设备 Code 识别，工作流程等固定控制项沿用自身名称。持久化和权限见[设备资源配置](../../01-user-guide/devices/configuration.md#编辑、保存与远端应用)。

`DisPlayManagerConfig.HiddenControls` 和 `ControlExpandedStates` 与 `StoreIndex`、`PinnedControls`、`ControlGroups` 一样按 `PersistenceKey` 保存。标题开合、分组开合和管理窗口变更经过短延迟合写入配置，窗口关闭时刷新尚未写入的变更。展开状态只由 `ControlExpandedStates` 管理，没有记录的控件默认展开；旧的 `DisPlayName` 排序、分组、置顶、隐藏、开合和选择键会在遇到同一控件时复制到稳定键，兼容现有统一面板配置。

### 设备行置顶与顺序

同时提供属性和置顶的设备卡片通过 `DisplayControlHeaderActions` 交换两者的位置。未置顶时属性按钮在最右列，置顶后图钉在最右列。工作流程卡片只有图钉，始终在最右列。悬停设备行或键盘焦点进入该行时显示按钮，隐藏时保留按钮占位。已置顶的图钉常显并高亮，提示切换为“取消置顶”。图钉支持鼠标和键盘激活，点击时保留当前选中项和卡片开合状态。图钉与拖动和双击打开详情分别响应。

置顶只移动对应卡片，范围为所属分组，未建立分组时为整个设备列表。多项置顶保持原有相对顺序，可继续拖动调整，跨组拖动保留置顶状态。置顶不改变设备配置、连接或流程执行顺序。

`DisPlayManagerConfig.PinnedControls` 按稳定 `PersistenceKey` 独立保存置顶状态；旧配置缺少该字段时全部未置顶。`StoreIndex` 保留基础顺序，置顶和取消置顶不重写它；重建显示集合时也按基础顺序规范化索引，避免把置顶顺序固化。行尾箭头交换符合条件的相邻项在基础顺序中的位置，拖动按同一置顶状态的相邻项转换回基础顺序，拖回自身保持原位置。取消置顶后回到包含主动排序调整的基础顺序。置顶或拖动重排现有集合时保持当前选中对象，并同步索引和稳定选择键。

真实窗口的触控、多 DPI 和现场设备操作仍需单独验收。

### 设备详情视图按需初始化

相机、光谱、算法、校准和 SMU 设备保留完整的真实设备卡片；设备区仍能同时显示多个展开面板，`IsSelected` 继续表示选择和上下文。按需初始化只作用于对应的 `ViewCamera`、`ViewSpectrum`、`AlgorithmView`、`ViewCalibration`、`ViewSMU` 详情内容，不减少 `IDisPlayControls`，也不延迟设备服务或硬件初始化。

| 入口 | 详情初始化与兼容契约 |
| --- | --- |
| 设备卡片登记 | `AddViewConfig` 登记 `Device.ViewRegistration` 的工厂与稳定设备身份，不立即创建详情。注册在设备构造时就按设备 Code／旧名称读取隐藏配置，布局恢复和启动显示全部视图时跳过隐藏项 |
| 公开访问 | `Device.View` 先执行 `EnsureInitialized` 再返回；原公开详情构造函数也立即初始化。因此直接访问图像、列表和结果操作的既有调用方仍取得可用控件 |
| 显示详情 | `Loaded` 仅在 `IsVisible` 为 true 时初始化；`IsVisibleChanged` 仅在 `IsLoaded && IsVisible` 时初始化。未选中的 Dock 标签也可能先收到 `Loaded`，不能只用 Loaded 判断用户正在查看详情 |
| 算法详情 | 首次创建延迟初始化的 `AlgorithmView` 外壳时，后台准备进程共享的 `ImageAlgorithmPlatform.Runtime`，允许显示但未选中的标签也会触发。图像控件仍在首次使用时由 UI 线程创建，共享运行时的初始化异常在访问时仍会抛出 |
| 切换标签 | `EnsureInitialized` 防止重入及重复初始化；初始化后解除两种显示事件订阅，普通标签切换复用已有内容 |
| 隐藏与重新显示 | `DockViewRegistration.IsVisible` 表示是否允许设备界面出现，与控件当前是否可见分开。隐藏释放当前详情，重新显示创建新页面并补回标签，不主动激活；不回放关闭前的内存图像或列表，历史记录仍可查询 |

`ViewShell` 通过注册对象先切换到 UI Dispatcher，再取得或创建当前详情，避免后台线程持有构造锁等待 UI。详情控件和内部图形内容始终在 UI 线程创建，不在 `Task.Run` 中构造后跨线程挂载。空详情控件可能在进入 Dock 树时已触发 WPF `Initialized`，因此 `EnsureInitialized` 在 `InitializeComponent` 后显式调用原初始化处理函数，由该处理函数的状态保护避免执行两次。显式访问公开 `Device.View` 仍可构造控件，但显示管理器不会把隐藏设备的控件挂回文档；自动结果入口不使用此路径重建隐藏页。

相机、算法和校准详情在轻量构造时订阅 `ResultMessageBus`，远程持久化结果从匹配的原请求发布。相机详情另接收 MQTT 对焦进度。无设备参数的 `AlgorithmView` 用于历史查询。通知按设备、路由、结果类型及数据库来源过滤，再回到 UI Dispatcher 更新尚存在且允许显示的页面。未激活标签仍可接收结果，隐藏或关闭页面后停止追加和绘图。光谱、SMU 的 `PresentResult` 只为当前页面构造界面模型，执行排队回调前复核页面身份。结果的过滤和失败含义由设备主题及[结果交接链](./result-handoff-chain.md)维护。

这五类详情释放时解除自身的显示、配置、主题及结果订阅，清理其图像或图表、驻留结果和配置中可能保留页面的列引用；未初始化内容安全跳过。后续显示或排队回调不会重新初始化已释放详情。兼容的旧 `UserControl` 注册路径只撤下文档，实例仍由原 owner 管理；尤其工作流程页与运行图共享对象，隐藏不销毁流程图、不取消正在执行的流程。此边界不代表设备所有资源或第三方页面都有同等释放保证。

相机、算法和校准详情的底部结果列表提供 **在新窗口中打开图像**，对右键点击的结果行生效。算法和校准的结果工具栏也可打开选中行的图像。只有能取得实际图像的记录可单独打开。

算法设备卡片的手动计算下拉框隐藏 FOV2.0、MTF2.0、Ghost2.0 和键盘检测。旧配置若选中其中一项，卡片打开时改选列表首项。图像右键重算和历史结果调试继续使用已登记的服务算法。

## 各模块的独立契约

| 问题 | 所属实现 | 主题 |
| --- | --- | --- |
| 通用传感器、本地 TCP/串口和指令模板 | `Services/Devices/Sensor/` | [本地通用传感器](./generic-sensor.md) |
| PG 配置、本地连接与 GECS 回包 | `Services/Devices/PG/` | [PG 设备](./pg-device.md) |
| 相机服务、取图与运行参数 | `Services/Devices/Camera/` | [相机服务](../../01-user-guide/devices/camera.md) |
| 物理相机、许可、校准配置 | `Services/PhyCameras/` | [物理相机](../../01-user-guide/devices/camera-management.md)、[相机配置](../../01-user-guide/devices/camera-configuration.md) |
| 运动及位置状态 | `Services/Devices/Motor/` | [电机](../../01-user-guide/devices/motor.md) |
| 电压/电流与扫描输出 | `Services/Devices/SMU/` | [SMU](../../01-user-guide/devices/smu.md) |
| 本地校正与服务校准 | `Services/Devices/Calibration/` | [校准](../../01-user-guide/devices/calibration.md) |
| 旧 FileServer 资源装配与设备文件保存配置 | `Services/Devices/DeviceServiceFactory.cs`、`Services/Cache/FileServerCfg.cs` | [旧资源与文件配置](../../01-user-guide/devices/file-server.md) |
| 旧 Flow / 第三方算法资源的装配与读取兼容 | `Services/Devices/DeviceServiceFactory.cs` | [旧资源兼容](../../01-user-guide/devices/flow-device.md) |

PG、Spectrum、Sensor 等设备从 `RegisterDefaults` 定位具体配置、命令和显示实现；插件同名不等于同一个设备对象。MQTT 关联、返回与超时由[消息契约](../../02-developer-guide/engine-development/mqtt.md)维护，Flow 业务完成由[执行会话](../../01-user-guide/workflow/execution.md)维护。

## 扩展一个设备类型

1. 先核对已有 `ServiceTypes` 和资源语义，保持历史编号兼容；确有新类型才新增枚举及对应字典配置。加枚举不会自动生成数据库字典。
2. 在 `Services/Devices/<Module>/` 定义可兼容旧 JSON 的 `Config* : DeviceServiceConfig` 和 `Device* : DeviceService<Config*>`。通用配置加载/保存规则只在[配置契约](../../01-user-guide/devices/configuration.md)维护。
3. 用 `DeviceServiceFactory<TConfig>` 注册构造函数，通过可选的 `configureConfig` 设置该类型的默认配置。创建上下文传入 Code、Name 和终端主题，不能让新设备丢失通信身份。
4. 按实际需要实现 `GetDeviceInfo()`、`GetDisplayControl()` 和 `GetMQTTService()`；通常由 `MQTTDeviceService<TConfig>` 子类封装命令。基类 `GetDeviceInfo()` 抛 `NotImplementedException`，`GetDisplayControl()` 返回未实现 `IDisPlayControl` 的空控件，`GetMQTTService()` 返回 null；需明确实现需要的界面和通信能力。
5. 普通参数复用 [PropertyGrid](../ui-components/property-grid.md) 元数据；专用 Flow 补充面板归 `FlowProcessing/Editor/NodeConfiguration/`。客户判定、MES 和项目导出仍归项目包。
6. 在所属设备主题同步操作、配置、失败条件和源码/测试关联；通用装配与持久化规则通过链接复用。

## 失败定位与验证缺口

| 现象 | 先检查 |
| --- | --- |
| 类型或设备缺失 | 字典是否查询成功，再按上表分别检查各层过滤；空集合可能来自 DAO 失败回退 |
| 资源有记录但实例没生成 | 工厂注册、实际 Type、构造异常；保留加载阶段日志 |
| 列表存在但主区域没有页 | 信息页与显示页区别、`IDisPlayControl`、生成显示区的调用点 |
| 显示在线但动作失败 | 通信身份、具体命令/返回、真实设备状态；在线不是动作成功 |
| 手动成功但 Flow 失败 | 节点引用的设备 Code、模板版本和输入，再查共享会话完成条件 |
| 保存后异常或重启未生效 | 配置持久化和 RC 重启是不同阶段，进入[配置契约](../../01-user-guide/devices/configuration.md) |

验证应记录同一设备的资源 ID/Code、版本、父终端、配置来源和实际失败阶段，敏感配置须脱敏。真实 MySQL 装配与设备路径需按现场配置另行核对。

获得授权后的隔离验证还需覆盖：查询失败发生在 Dispose/集合清理之后、`LastGenControl` 与调用者集合共享引用、构造中途失败、显示生成前后的对象身份，以及 **进入采集窗口** 与标题栏关闭。字段、路径和检索校验不覆盖这些运行时行为。

真机验收另按[现场证据规范](../../01-user-guide/field-operation-acceptance.md)授权执行。电机运动、SMU 输出、相机触发、远端重启和文件写入都不是文档校验或设备列表查看的附带动作。
