---
knowledge_id: "platform.runtime"
knowledge_type: "topic"
status: "current"
summary: "启动顺序与故障恢复：软件渲染兼容参数在 WPF 窗口前生效；初始化进度和ready不代表全部成功，一次性插件跳过不绕过真实故障。"
aliases: ["启动链路", "App.xaml.cs", "启动界面", "启动动画", "StartWindow", "启动页独立渲染", "StartupVisualHost", "StartupSurface", "StartupScene", "StartupUiTrace", "COLORVISION_STARTUP_TRACE", "StopAndReport", "首帧耗时", "首次使用耗时", "启动恢复", "故障恢复", "初始化向导", "安全启动", "启动进度", "初始化失败", "StartupRegistryChecker", "StartupMaintenanceController", "StartupMaintenanceSearchProvider", "StartupRecoveryWindow", "StartupRecoveryPluginScanner", "StartupInitializersCompleted", "MainWindowInitializer", "MainWindowFactory", "CompactMainWindow", "LoadingPlugin", "startup-maintenance", "startup-skip-plugins", "wait-for-process", "safe-start", "skip-plugins", "software-rendering", "StartupRenderingMode", "WPF软件渲染", "ToDesk白屏", "验证并回退"]
code_paths: ["ColorVision/EntryClass.cs", "ColorVision/App.xaml.cs", "ColorVision/Startup/StartupRenderingMode.cs", "ColorVision/BuiltInModules.cs", "UI/ColorVision.UI/AssemblyHandler.cs", "UI/ColorVision.UI.Desktop/LanRemote/LanRemoteControlService.cs", "UI/ColorVision.UI.Desktop/Operations/OperationsSecureHostService.cs", "ColorVision/ProgramTimer.cs", "ColorVision/StartWindow.xaml", "ColorVision/StartWindow.xaml.cs", "ColorVision/StartWindow.Presentation.cs", "ColorVision/Startup/StartupVisualHost.cs", "ColorVision/Startup/StartupSurface.xaml", "ColorVision/Startup/StartupSurface.xaml.cs", "ColorVision/StartupScene.cs", "ColorVision/StartupUiTrace.cs", "ColorVision/Startup/StartupSession.cs", "ColorVision/Startup/MainWindowInitializerRunner.cs", "UI/ColorVision.UI/Startup/StartupInitializerRunner.cs", "UI/ColorVision.Common/Interfaces/IInitializer/IInitializerDependencies.cs", "ColorVision/Startup/StartupText.cs", "ColorVision/Startup/StartupResources.resx", "ColorVision/Startup/StartupResources.en.resx", "ColorVision/Startup/StartupResources.zh-Hant.resx", "ColorVision/MainWindow.xaml.cs", "ColorVision/MainWindowFactory.cs", "ColorVision/CompactMainWindow.cs", "ColorVision/MainWindowConfig.cs", "ColorVision/SingleInstanceStartupPolicy.cs", "ColorVision/SingleInstanceStartupCoordinator.cs", "ColorVision/SingleInstanceStartupWindow.xaml", "ColorVision/SingleInstanceStartupWindow.xaml.cs", "UI/ColorVision.UI.Desktop/Update/ApplicationUpdateProcessCoordinator.Startup.cs", "ColorVision/StartupFileOpenPolicy.cs", "ColorVision/OperationsApplicationRestartController.cs", "ColorVision/App.StartupMaintenance.cs", "ColorVision/Recovery", "UI/ColorVision.UI/Plugins/PluginLoader.cs", "UI/ColorVision.UI.Desktop/Plugins/PluginRecoveryBackupService.cs"]
related: ["platform.architecture", "platform.startup-integrity", "delivery.update", "plugins.model", "ui.discovery", "ui.wizards", "ui.localization", "ui.themes", "ui.search", "operations.main-window", "engine.devices", "engine.rc-registration", "flow.architecture"]
---

# 启动、初始化与故障恢复

本页说明桌面主程序如何选择启动路径、执行初始化和进入恢复窗口，以及运行期间如何打开维护入口。启动进度完成、主窗口出现和设备可用是不同状态；具体功能是否就绪仍需查看它的初始化与业务结果。

## 启动路径与顺序

启动从 `ColorVision/EntryClass.cs` 的 `App.Main` 进入，WPF 的 `Application_Startup` 位于 `App.xaml.cs`。下表按正常路径排列；提前返回的分支不会继续执行后续步骤。

| 阶段 | 行为与分支 |
| --- | --- |
| 进程入口 | 处理故障重启和 `--wait-for-process`，通常按 `--software-rendering` 或保存的偏好渲染。直开单张 CVRAW/CVCIE 时，日志与启动检查并行，临时 STA 线程预热 WPF 渲染通道，UI 线程建立通道后临时线程退出。首窗用软件渲染。已有预览时，在构造编辑器前恢复渲染偏好。没有预览时，等首次打开结束再恢复。窗口已关闭时跳过恢复 |
| 更新交接 | App 先检查同安装目录的活动更新。普通启动可推迟，安装包请求遇到活动更新会失败。手动更新包相对路径按调用方目录解析，早于普通单实例替换和配置装载 |
| 本次启动记录 | `StartupRegistryChecker.CheckAndSet()` 收集未完成尝试并创建当前记录；此时还没有加载主配置和内置模块 |
| 基础装配 | 配置维护重置规则，由 `BuiltInModules.Register` 登记内置模块。加载配置、暂关自动保存，应用日志和界面语言。常规启动同步应用主题 |
| 独立文件路径 | `export` 优先。`StartupFileOpenPolicy` 将 `.cvraw` / `.cvcie` 交给独立窗口。读图、建窗和预加载内置类型与算法并行。可直显的 RAW 先在黑底画布显示原图，编辑器接管时恢复窗口模板。PNG、JPEG、TIFF 继续常规启动，详见[文件启动与验证](../../00-getting-started/first-steps.md) |
| 单实例与宿主入口 | 根据调试器和多实例配置决定是否替换较早实例；完成交接后处理配置重载/自动保存；此时尚未装配 MCP 与 LAN 运维入口 |
| 恢复选择 | 上次尝试未完成、更新中断、显式请求 `recovery` 或无参数启动时单独按住 Shift，均在外部插件装载前显示恢复窗口。继续时应用渲染选择、插件跳过和向导策略 |
| 外部扩展与窗口 | 先显示 `StartWindow`，首帧后装配宿主与允许的插件，或记录 `PluginsSkipped`；宿主阶段之间和各插件之间让出 UI，封存模块目录后进入向导或初始化器。向导完成后再进入常规初始化器，不重复装载插件 |
| 权限服务 | 运行常规初始化器前显示“正在准备 ColorVision 权限服务”。主程序先检查并按需安装、启动或更新 [ColorVisionServiceHost](../components/service-host.md#本机服务注册恢复)。失败时跳过本次依赖代理的服务恢复，保留连接尝试并记录启动降级 |

正常启动且无需向导时，`AssemblyHandler.PreloadBuiltInTypesAsync` 与启动窗口显示并行，只预读已登记的内置程序集类型。进入宿主装配前等待预读结束。预读不实例化扩展，也不发布程序集发现结果。只有完整类型列表进入缓存，读取失败或只能加载部分类型时，由原发现流程在插件装载后重试。恢复、维护与向导路径跳过预读。

局域网运维关闭时，仍初始化本地任务存储并处理应用重启交接。启动窗口无需加载运维证书或创建中继客户端。启用时，`LanRemoteControlService` 在打开任一监听端口前准备主机身份与中继，失败时可再次启用。显式读取 `HostId` 或 `CertificateSha256` 也会初始化身份，读取 `Relay` 会同时初始化中继。

单实例分支由 `SingleInstanceStartupPolicy` 根据 `Debugger.IsAttached` 与 `APPConfig.AllowMultipleInstances` 决定。`AllowMultipleInstances` 默认关闭，旧 `IsMute` 键不迁移。`SingleInstanceStartupCoordinator` 负责重试、取消和收尾。显示 `SingleInstanceStartupWindow` 期间，`App` 使用显式关闭模式。确认旧实例退出并取得单实例锁后重载磁盘配置。重载失败时记录错误并保持自动保存关闭。`SingleInstanceReplacementListener` 接收兼容的命名管道关闭请求。 [单实例启动恢复](../../00-getting-started/first-steps.md#旧进程未退出时重新启动)

普通启动在 `WizardCompletionKey=false` 时进入向导；维护请求或恢复选择也可要求显示向导。向导步骤、保存与重启见[配置向导](../../04-api-reference/ui-components/wizards.md)。启动语言读取及设置中更换语言的区别见[界面语言](../../04-api-reference/ui-components/localization.md)。

单实例直接结束遇到访问拒绝时，调用 `IColorVisionServiceHostClient.TerminateProcessAsync` 复用权限服务；服务检查目标程序白名单及 PID、启动时间和实际路径，旧实例范围与多开决策仍由启动调用方承担。白名单包括 `ColorVision.exe`，不固定安装目录。服务接入、旧版自更新和请求期限见[权限代理契约](../components/service-host.md#通用进程终止)。

## 启动界面与动画边界

`StartWindow.xaml` 以 `820 × 460` WPF 逻辑单位为设计尺寸居中显示，以入射光束、三片镜片、焦点与采样点阵展示成像过程，不显示品牌大图或滚动日志。窗口采用不透明背景和 `WindowChrome`，整个窗口区域可拖动，不允许手动调整大小，不单独显示任务栏按钮。`MaxWidth`、`MaxHeight` 按 `SystemParameters.WorkArea` 限制窗口尺寸，外层 `Uniform` Viewbox 同时等比缩放背景、文字与进度条，以适应高 DPI 或较小工作区。

窗口、拖动、取消、异常提示、向导和主窗口交接由主 UI 线程管理。常规硬件加速且启用动画时，`StartupVisualHost` 通过 `HostVisual` 和 `VisualTarget` 把独立 STA 线程上的 `StartupSurface` 合成到原窗口。它拥有自己的 Dispatcher、局部样式、光场动画和进度计时器。主线程在启动画面就绪后再进入宿主与插件准备阶段，初始化器只投递阶段文字和权重数值。主线程同步构造业务控件时，已有的动画和进度估算可以继续，但下一阶段仍由实际初始化进度决定。隐藏窗口会暂停光场，关闭时异步卸载画面并退出专用 Dispatcher。

启动时若处于高对比度、关闭客户端动画、软件渲染、Tier 0 或有自动化客户端监听实时区域，则在窗口原有 Dispatcher 上显示同一份 `StartupSurface`。独立画面创建失败时也回退到该路径。无障碍监听场景保留原生文字和进度条控件树。

`StartWindow.Presentation.cs` 在构造时捕获 `ThemeConfig.StartupTheme`，默认固定深色；只有选择 `FollowApplication` 才读取 App 在前序阶段已应用的 `ThemeManager.Current.CurrentUITheme` 并跟随后续实际配色变化。固定深浅忽略应用主题变更，设置中的新选择留到下次启动读取。配置默认值、旧配置兼容和设置入口见[启动页主题](../../04-api-reference/ui-components/ColorVision.Themes.md#启动页主题)。这只决定启动窗口呈现，不改变 App 应用主题或初始化流程。

深色采用 `#050A14`，浅色采用 `#F8FAFC`；文字、边界、进度条及光场场景同步配色。窗口没有主题切换按钮，不重新加载或写入配置。启动图标由 `Window_Initialized` 加载。跟随软件通过实际 UI 主题事件更新，不直接跟随 Windows 配色。呈现层同时监听高对比度变更，使用系统背景、文字和进度色并隐藏装饰光场；关闭时从最初订阅的主题发布者解绑，并移除系统设置订阅。

界面保留版本、单行状态和细进度条；默认状态为“正在准备工作空间”，初始化循环结束时显示“正在打开工作空间”。运行中按当前初始化器显示连接基础服务、载入工作空间、加载检测模板、装配设备面板、准备计算资源或加载扩展组件六类状态。`UpdateStartupProgress` 将状态与进度一并投递到画面所属的 Dispatcher，仅在文字变化时更新同一个元素，不追加日志。阶段更新与 `CompleteStartupProgressAsync` 的最终状态、进度完成操作都按 `Normal` 优先级投递，保持先入先出的顺序，防止此前排队的阶段状态覆盖“正在打开工作空间”。

标题、主句候选、能力说明、阶段状态和进度辅助功能名称由 `StartupText` 与独立的 `StartupResources.resx`、`.en.resx`、`.zh-Hant.resx` 提供。每次创建启动画面时，从当前界面语言的六条主句中等概率选择一条；候选均采用视觉标题格式，不保留句末句号。其余构造期界面文案通过 `x:Static` 读取 `CultureInfo.CurrentUICulture`，运行阶段在原有状态更新入口读取对应属性；`GetStage` 只按初始化器类型名选择文本，未知类型仍显示加载扩展组件。中文文化使用简繁父文化回退，其他文化仅在启动组件内回退英文，不修改全局语言、格式文化或语言配置，也不添加即时语言切换事件。资源读取和主句选择不改变初始化器排序、执行或进度完成语义。

`StartupScene.cs` 是纯 WPF 绘制控件，不依赖视频或外部位图素材。首次布局时按已选配色创建五个 `DrawingLayer`，避免浅色启动先构建一次深色场景。各层的 `DrawingGroup`、`StreamGeometry`、画笔和画刷冻结后复用。背景与固定镜组保留矢量绘图，光束、调焦镜片和沿光轴移动的亮点分别使用 `BitmapCache`。三组动画通过缓存外的 `RenderTransform` 实现，目标帧率为 `30`。没有逐帧回调、逐帧几何重建或布局动画。`IsDark` 或高对比度变化时停止动画、移除旧层与缓存，再重建配色并按当前状态恢复动画；高对比度仅保留一个系统背景层。系统关闭客户端区域动画、WPF 渲染等级为 Tier 0 或通过 `--software-rendering` 强制软件渲染时显示静态画面，状态和进度仍正常更新。隐藏或 `Unloaded` 时停止动画，卸载时同时解除系统设置与渲染等级事件订阅。

这些约束减少启动界面本身的分配、布局与日志文本刷新开销，不改变 initializer 的工作量。业务控件仍由主 UI Dispatcher 构造。服务阶段之间以 Background 优先级让出 UI。模板加载器和主窗口必要初始化按约 32 ms 时间片让出，短步骤合并执行，避免每项都重新排队。设备卡片保留单次批量创建和集合替换，避免逐卡片调度增加首帧等待。独立显示仍受 CPU、GPU 和进程垃圾回收影响，目标帧率不保证启动全程流畅，也不代表实际启动耗时已经缩短。视觉预览应只承载 `StartupScene` 或隔离的窗口视觉，不触发真实 `StartWindow.ContentRendered` 初始化链。验证线程隔离时，在宿主线程同步构造和布局一批 WPF 控件，观察该期间窗口内的光束变化及进度填充，结束后确认画面已卸载且专用 Dispatcher 已退出。

准备宿主和插件时显示当前阶段文字，进度条保持空条；初始化器开始执行后，按步骤和历史耗时权重估算进度。填充始终从左侧增长，不使用往返等待动画；阶段切换或并行短步骤完成时，较小的估算值不能让已显示进度回退。具体完成语义见下节。窗口初始化时摘除并关闭 `ProgramTimer.InitAppender` 的早期内存缓冲，不附加 UI 日志 appender；文件日志沿用既有 log4net 配置，定位方式见[日志来源与读取](../../01-user-guide/interface/log-viewer.md)。单项初始化失败仍记录后继续，启动链或主窗口创建的外层异常记录完整错误并保留错误弹窗；界面不显示日志不等于没有诊断记录。

## 初始化完成不等于所有功能就绪

| 路径 | 执行与完成含义 |
| --- | --- |
| `StartWindow` 的 `IInitializer` | 首次渲染后在后台发现并构造实例；按 `--skip` 中逗号分隔的精确 Name 排除，再按 Order、Name 排序。实现 `IInitializerDependencies` 的步骤按显式依赖并行，其余步骤作为串行屏障。单项 InitializeAsync 异常记录后继续，并返回包含异常及耗时的结果；循环结束记录 `StartupInitializersCompleted`，这不表示每项成功 |
| 功能启动器 | `--feature` 先按 Header、再按类型名匹配 `IFeatureLauncher`；匹配后执行并清理启动记录，未找到则交给主窗口工厂。Execute 返回不证明该功能后续的异步业务完成 |
| 主窗口选择 | 未指定 `--feature` 或未匹配功能时，`MainWindowFactory.Create()` 按 Windows build 22000 门禁选择窗口：Windows 11 使用 `CompactMainWindow`，Windows 10 使用普通原生 `MainWindow` |
| 主窗口初始化 | 主窗口首帧后执行必要的 `IMainWindowInitialized`，按 Order、Name 排序并返回 Task；文件打开只等待工作区。实现 `IBackgroundMainWindowInitializer` 的更新检查、启动问候在必要初始化后独立运行，不计入必要就绪条件 |
| 启动健康标记 | 普通主窗口由 `StartupSession` 汇总首帧与必要初始化结果，两者完成后仅发布一次 Ready 或 Degraded 并清理本次尝试记录；必要初始化器缺少公共无参构造、构造失败、读取排序元数据失败或执行异常传播到宿主时均为 Degraded。失败类型和原因进入结果，其余可用步骤继续执行。后台主窗口初始化器失败只记日志。Degraded 不安排健康启动备份。正常返回但离线的连接步骤仍不等于设备可用；功能启动器继续按 Execute 返回的独立边界处理 |

`IInitializer` 的实例构造发生在 `--skip` 过滤之前，跳过其 InitializeAsync 不保证没有构造副作用。程序集过滤、provider 构造及各消费者缓存见[扩展发现与排查](../../04-api-reference/ui-components/ui-runtime-handoff.md)；插件的清单、条件依赖预检和装载失败规则只在[插件装载](../../02-developer-guide/plugin-development/overview.md)中维护。

`IInitializerDependencies.Dependencies` 使用精确的 initializer Name 声明顺序关系。MySQL、工作区、更新源本地配置和 MQTT 可独立开始。RC 等待 MySQL 与 MQTT，模板等待 MySQL、工作区与 RC。调度前检查重复名称和循环依赖。未声明依赖的旧插件仍等待前面全部步骤，后续步骤等待它。`--skip` 排除的依赖不会被重新启用。单项失败保留日志和结果，后续支持离线的步骤继续执行。完成顺序不保证连接成功或硬件就绪。

`SolutionManagerInitializer` 等待其创建管理器的 UI 操作；工作区恢复自身仍通过 `InitialWorkspaceOpenTask` 表达，命令行文件打开明确等待该 Task。背景更新请求不再是文件打开的前置条件。必要初始化在首帧后以 Loaded 优先级启动；状态栏和新用户引导随后调度，避免与命令注册、文件打开争用启动队列。旧 `IInitializer` 不接受取消令牌，关闭启动窗口只阻止后续步骤和窗口创建，不能中止已经开始的原生调用或服务修复。数据库与 MQTT 的现有服务修复超时保持不变，不用超时返回伪装底层操作已经停止。

初始化器发现完成后，以及循环中满足 `180 ms` 让出间隔时，启动链仍等待一次 `Background` 优先级的 Dispatcher 回调。这不是固定时长的休眠，也不表示工作区恢复、服务响应等其他异步任务全部完成。真正依赖 UI 的初始化继续由各初始化器显式调度。

`CompactMainWindow` 复用普通主窗口的工作区 XAML 和初始化链。标题栏附加失败时在同一实例恢复原生外观，工作区、文档宿主和快捷键只注册一次。标题栏门禁和回退细节见[紧凑主窗口与标题栏](../../01-user-guide/interface/main-window.md#紧凑主窗口与标题栏)。

启动进度权重先更新内存，主窗口首帧后再后台保存；首帧不等待配置文件锁或强制落盘。看门狗握手在后台单次执行，正常退出会立即发出取消/干净退出信号，握手完成后不能重新激活已退出的会话；仅握手成功后注销 Windows 重启兜底。

启动进度依据步骤和历史耗时估算，不是健康检查结果。定位“进度结束但功能不可用”时，先查具体 initializer 的日志，再查该能力的前提，不能仅依据 `PluginsLoaded`、`StartupInitializersCompleted` 或 ready 排除故障。

### 启动耗时与首次使用计时

设备详情内容采用[设备详情视图按需初始化](../../04-api-reference/engine-components/device-service-chain.md#设备详情视图按需初始化)契约。分析性能时分别记录主窗口首帧、设备卡片装配和详情首次使用，不能把延后执行的工作算作已消除。

| 日志计时 | 覆盖范围与限制 |
| --- | --- |
| `Startup to first render completed` | 从 `ProgramTimer.Start` 到主窗口首次 `ContentRendered`，独立看图计至首张图的 WPF 布局与渲染调度。桌面实际显示、工具可用和异步初始化完成需分别测量 |
| `Startup core setup completed` | 覆盖启动参数、启动记录、内置模块、主配置、日志、主题与语言。满 1 秒或启用启动跟踪时附加入口与恢复记录、模块、配置与日志、主题与语言四段耗时 |
| `Startup before host setup took` | 基础装配结束到宿主准备开始，满 1 秒或启用启动跟踪时记录。依次统计实例交接与恢复选择、启动窗口构造、显示与画面就绪、预读剩余等待。`Presentation` 含预读调度、Show 和 Dispatcher 等待，`PreloadWait` 只计尚未重叠的等待 |
| `Startup RBAC, MCP and LAN host setup` / `Startup plugin loading` | 分别覆盖运行宿主装配和外部插件加载。宿主耗时达到 1 秒时，同一行附加阶段提示和使用统计、两次 UI 让出等待、MCP 与前置对象、LAN 构造、重启交接与提供器、LAN 配置应用的分段毫秒数。插件逐项日志保留英文动作和清单原名 |
| `Slow startup initializer … completed` | 只输出耗时至少 `100 ms` 的 `IInitializer`；短初始化器不再逐项写开始、线程、队列和完成日志，失败仍单独记录 Error |
| `Device display controls generated` | `Creation` 是当前卡片构造时间，`PanelBuild` 是替换显示集合的时间，`Total` 是整个同步装配耗时；未在该调用内初始化的详情内容不计入这两个值 |
| `Device view initialized. View=…, Duration=…ms.` | 一种详情实例首次成功创建 XAML 和初始化内容的时间；可能发生在首帧前，也可能由首次切换详情或收到结果触发，应同时核对它与 `StopAndReport` 的先后 |
| `Startup initializers completed … Summed=…, Failures=…` | 从权限服务检查开始计时。该项单独记录 `Service host readiness check completed`，也计入耗时之和 `Summed` 和失败数 `Failures`。UI 检查点和调度间隙只进入总墙钟时间 |
| `Main window XAML construction` / `Main window initialized event completed` | 前者包含 Initialized 事件；后者覆盖停靠面板、工作区、布局、主题、菜单、热键和右侧入口的共同装配。日常日志不再输出这些内部子步骤及各 provider 的成功耗时 |
| `Main window creation and Show` / `Compact title bar attachment completed` | 前者覆盖工厂创建与 `Show` 返回，后者只覆盖紧凑标题栏附加；返回均不代表 `ContentRendered` 已发生 |
| `Slow main-window initializer … completed` / `Main window required initializers completed` | 单项只记录至少 `100 ms` 的主窗口初始化器，名称使用类型名；总日志记录墙钟时间、数量和捕获失败数。0 次捕获失败不证明外部设备或服务业务健康 |

默认启动日志采用上述摘要、慢项、业务健康结果和失败记录；启动页队列、Dispatcher 检查点、并行初始化器的开始/结束、短初始化器、布局成功、面板成功注册和 ColorVision 调度器包装层的重复成功信息不再写入 Info。第三方组件可继续输出自身日志。需要线程和 Dispatcher 级细分时使用下述显式启动跟踪，而不是恢复常驻噪声日志。

`ContentRendered` 是 WPF 派发的事件入口，通常以 `Input` 优先级运行；它是统一比较启动的代理指标，不是显示器或 GPU 实际呈现的时间戳。提高回调优先级、改变排队顺序或把工作移到回调之后，不能单独作为启动提速的证据。

需要细分主窗口构造至该事件入口时，可为测试进程设置 `COLORVISION_STARTUP_TRACE=1`。`StartupUiTrace` 最多保留 2048 个 Dispatcher 操作，记录工厂返回、Show 返回、Loaded、事件入口，以及队列和执行耗时。事件入口先冻结记录并卸除 Hooks，`StopAndReport` 后才序列化写文件；默认不创建跟踪对象或订阅 Hooks。`COLORVISION_STARTUP_TRACE_FILE` 指定输出 JSON，未指定时写入临时目录的 `ColorVisionStartupTrace-{进程ID}.json`。创建窗口失败或窗口提前关闭会清理订阅，文件写入失败不阻断启动。

诊断报告中的执行区间可能因嵌套 Dispatcher 重叠；尾段覆盖率使用区间并集，未覆盖时间不能直接归因为空闲或 GPU。Hooks 不覆盖 `OperationCompleted` 之后的任务 continuation、原生消息或订阅前开始的操作；晚到的 Posted 事件不生成负排队时间，超限丢弃量单独报告。跟踪开启时也细分紧凑标题栏设置步骤。Hooks、锁和诊断日志都有观察开销，因此诊断样本与关闭跟踪后的正式性能对照分别记录。

比较启动版本应使用相同配置、资源和启动入口，观察多次运行，并同时检查具体阶段及首次打开详情的成本。队列等待已经包含在覆盖其区间的总耗时内；总计时、父阶段和子阶段不能重复相加，分段相加应先选择互不重叠的边界。日志相邻时间戳的间隙只定位两条记录之间的区间；例如插件末条日志到启动窗口 Initialized 之间还包含插件收尾和窗口构造，没有更细计时就不能全归因于 UI、网络、文件读取或 JIT。构建成功、静态视觉预览或动画目标帧率也不证明实际启动提速。

## 启动记录与恢复判断

`StartupRegistryChecker` 定义在 `ColorVision/ProgramTimer.cs`，按安装目录和启动尝试保存记录，包含进程身份、版本、阶段和当前组件。仍在运行的其它尝试不会作为已退出故障读取；未完成的历史尝试转入本次恢复来源，多开进程不共用一个可相互覆盖的标志。

| 记录处理 | 含义 |
| --- | --- |
| `MarkStage` | 更新当前阶段和组件并替换旧恢复来源，例如 `LoadingPlugin`、`StartupInitializer`、`CreatingMainWindow` 和 `MainWindowInitializer` |
| `Clear` | 清理当前记录并向启动 guard 标记 ready；业务健康边界见上一节 |
| `CompleteForRecoveryRestart` | 清理当前尝试，但不据此认证新进程已成功启动；独立文件处理、更新或实例接管等路径使用它 |
| 恢复窗口取消或准备失败 | 通常保留故障来源；健康启动中显式请求 `recovery` 后取消，只清理健康的本次尝试 |

退出清理还会考虑系统关机/注销、更新交接、实例替换和向导状态。向导分支只判断“本次显示过向导且内存中的 `WizardCompletionKey=true`”，不能将记录已清除当作保存或重启成功证据。早期依赖异常的 Release guard、ServiceHost 有限观察和重复告警抑制见[启动失败与缺依赖告警](../components/startup-integrity.md)。

## 打开故障恢复与初始化向导

主窗口创建失败时，错误提示可重启到故障恢复。也可在安装目录使用 `& .\ColorVision.exe --startup-maintenance recovery` 打开该窗口。启动阶段的恢复窗口先于插件装载，可直接在 **应用更新与修复** 中安装主程序更新。主程序已运行时，可以在[应用搜索](../../04-api-reference/ui-components/search.md)中查找 **故障恢复** 或 **初始化向导**。入口来自 `StartupMaintenanceSearchProvider`，无需菜单注册。

恢复窗口在 `OnSourceInitialized` 中单独为自己的 `HwndTarget` 设置 `SoftwareOnly`。仅打开窗口不会更改进程渲染或保存偏好。用户切换 **始终使用软件渲染** 时立即写入 `HKCU\Software\ColorVision\ColorVision\Rendering\<安装目录键>` 的 `SoftwareRendering` 值，保留在启动记录之外。启动阶段继续时，在显示启动页前应用选择。运行期修改先检查维护权限和任务状态，仅对后续启动生效。白屏或一次未完成的启动均不会自动更改偏好或禁用插件。

搜索目录只提供名称、说明、别名和命令。执行时要求当前主窗口已加载且可见，并通过 `MaintenanceAccess` 对 `application` 资源检查实际动作：故障恢复使用 `maintenance.recovery.open`，初始化向导使用 `maintenance.setup.open`，默认策略均要求应用管理员。执行前重新决策，不只使用搜索结果显示时的按钮状态；两种动作可由替换策略分别决定。随后以主窗口为 Owner 居中打开对话框。打开时不要求结束运行任务，也不先重启或关闭主窗口。运行期向导使用 `runInitializers: false`，不重复首次初始化器，但步骤本身的刷新、配置或安装行为仍然保留。

### 插件列表如何产生

恢复页读取 `Plugins/` 顶层插件目录的清单、文件时间、持久禁用状态和当前安装的备份候选，不读取 `.deps.json` 或加载插件程序集。无清单和清单损坏的目录仍可显示；目录已经缺失但有备份时，显示“仅备份可恢复”，这种条目不能选来跳过或禁用。

“疑似”优先匹配上次记录中的组件键。没有匹配项时，只有 `LoadingPlugins` 和 `LoadingPlugin` 阶段会提示最近修改的已启用项。插件已加载完成或已跳过时，窗口提供白屏、黑屏的处理提示，不据此推断最近更新的插件有故障。列表中的 **验证并回退** 表示已找到备份元数据，执行还原时才会校验完整内容。

### 根据动作选择结果

| 动作 | 启动阶段 | 程序运行期间 |
| --- | --- | --- |
| 正常启动 / 返回应用 | 按常规插件策略继续 | 只关闭恢复对话框 |
| 本次跳过所选 / 安全启动 | 在依赖读取和 DLL 装载前跳过所选，或不进入插件加载器；配置不变 | 确认重启后把一次性选择交给新进程，不能卸载当前已加载的插件 |
| 永久禁用所选 | 保存禁用状态并继续启动；旧式插件也可按目录识别 | 复核任务状态后保存，留在窗口并提示下次启动生效，不关闭文档 |
| 初始化向导 | 继续启动时显示向导 | 直接打开运行期向导 |
| 主程序更新 | 检查主程序更新计划，有计划时执行更新交接 | 先完成下节的任务检查与文档准备，再启动更新 |
| 完整安装包修复 | 确认后下载当前版本的完整安装程序；无新版或检查失败时也保留修复入口 | 同样先检查并准备文档；入口可用不代表网络/安装包可用 |
| 验证并回退 | 核对当前安装及备份内容，准备外部目录替换和重启 | 先检查并准备文档，再验证和执行回退 |
| 历史版本、日志 | 通过“应用恢复”打开已下载版本与程序快照，或查看日志。浏览保留故障来源 | 执行版本回退或快照还原时检查任务并准备文档 |
| 退出 / 关闭窗口 | 终止本次常规启动 | 只关闭恢复对话框 |

恢复窗口只检查主程序版本，不执行普通“检查更新”窗口的主程序/插件合并检查。修复、插件备份与快照的制品和还原规则见[更新与程序备份](../../02-developer-guide/deployment/auto-update.md)。健康状态下主动进入的页面使用维护说明，不宣称上次启动失败。

### 运行期检查、保存与重启

执行永久禁用、临时跳过重启、更新、完整修复、插件回退或快照还原时，会复核宿主和权限，并检查 Flow 状态、Copilot 运行/排队任务及后台命令、忙碌的维护窗口和更新保护。Flow 状态不可用也会阻止动作；仅打开窗口不执行这些门禁。

更新、修复、插件回退及快照还原还需先让主工作区处理未保存文档，再按子窗口到父窗口的顺序正常关闭其它独立窗口，保存配置并复核状态。主窗口与当前操作对话框的 Owner 链保持打开。取消或保存失败会阻止业务开始；已经接受关闭的其它窗口不会因此自动恢复。

临时插件跳过的重启流程是：

1. 复核任务/更新状态，显示默认选择“否”的确认框，再复核一次。
2. 让每个窗口经过自己的 Closing 和保存/取消逻辑，子窗口先于主窗口关闭。
3. 所有窗口接受关闭后才创建子进程；子进程先等待旧进程退出，再读取配置并处理单实例。
4. 若子进程创建失败且所有窗口已关，提示手动重开并结束旧实例，避免遗留无窗口进程。取消后仍有窗口时保留应用，不影响以后普通退出的更新行为。

已提交的维护退出不附带安装预取更新，即使创建新进程失败也如此。正常退出时的更新交接仍按更新主题处理。

### 一次性启动参数

渲染兼容参数可由用户快捷方式显式传入；其余参数由维护流程生成，无需用户在重启后重复选择。这些参数不修改向导完成标记、多实例设置，也不伪造启动失败记录。

| 参数值 | 行为 |
| --- | --- |
| `--software-rendering` | 强制本次进程使用 `SoftwareOnly`，即使取消勾选也不覆盖本次参数。参数本身不写配置。无此参数时按保存的偏好选择，默认使用 WPF 的 `Default`。用户入口与远程白屏判断见[主程序启动](../../00-getting-started/first-steps.md#远程白屏时使用软件渲染兼容模式) |
| `--startup-maintenance safe-start` | 本次跳过全部外部插件 |
| `--startup-maintenance skip-plugins` 与 `--startup-skip-plugins` | 后者为一个 JSON 字符串数组参数，保留精确插件键；解析失败或空列表改走恢复页，不静默加载全部插件 |
| `--startup-maintenance setup` / `recovery` | 兼容的显式向导 / 恢复启动分支 |
| `--wait-for-process` | 在入口消费并等待指定旧进程，最多 30 秒；超时退出，后续常规启动不继续 |

真实的未完成启动记录仍会触发恢复页，safe-start / skip-plugins 不绕过它；非空跳过键按插件加载器的匹配规则处理。软件渲染只改变 WPF 当前进程的呈现路径，不改变插件、初始化、设备或业务完成语义。参数只是本机启动意图，不是远程维护授权或新进程健康凭据。

## 进入业务后的排查

| 现象 | 应核对的责任与前提 |
| --- | --- |
| 插件已装载但入口不见 | [扩展发现](../../04-api-reference/ui-components/ui-runtime-handoff.md)中的程序集过滤、provider 构造与消费者缓存；再看目标窗口和可见性 |
| 服务树或设备控件为空 | `ServiceManager` 在数据库连接可用时加载 TypeServices、TerminalServices、DeviceServices 和 GroupResources；按[设备服务链](../../04-api-reference/engine-components/device-service-chain.md)核对数据库与对象装配 |
| 数据库模板不可见 | `TemplateControl` 连接可用时发现 IITemplateLoad 并调用 Load；程序集发现、数据库和具体加载器均需核对，见[模板注册与持久化](../components/templates/design.md) |
| 设备在线但不能执行 | 按[RC 注册与就绪](../../04-api-reference/engine-components/rc-registration.md)区分连接、令牌、服务快照和设备状态 |
| 图已结束但业务未完成 | 从[Flow 执行路径](../components/engine/flow-engine.md)确认调用方。共享会话查看 `RunFinalized`，项目窗口核对本次运行后的判定、保存及协议回写 |

## 验证入口与缺口

真实启动验收应包括 Release 下的初始化耗时、外部服务健康和 WPF 呈现。成功重启、文件还原、插件装载与设备健康需在获授权的隔离安装和备份环境中分别验证。
