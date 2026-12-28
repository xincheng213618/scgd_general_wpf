---
knowledge_id: "ui.wizards"
knowledge_type: "topic"
status: "current"
summary: "配置向导的步骤发现、初始化时序、前进应用和完成标记；关闭不回滚，完成标记不证明组件健康或重启成功。"
aliases: ["设置向导", "首次启动向导", "向导步骤", "向导初始化", "向导完成", "WizardWindow", "WizardManager", "WizardWindowConfig", "WizardCompletionKey", "IWizardStep", "WizardStepBase", "IWizardInitializer", "RunsBeforeInitializers", "RequestSkipWizard"]
code_paths: ["UI/ColorVision.UI.Desktop/Wizards/WizardWindow.xaml", "UI/ColorVision.UI.Desktop/Wizards/WizardWindow.xaml.cs", "UI/ColorVision.UI.Desktop/Wizards/WizardManager.cs", "UI/ColorVision.UI.Desktop/Wizards/WizardWindowConfig.cs", "UI/ColorVision.Common/Interfaces/IWizardStep.cs", "UI/ColorVision.Common/Interfaces/Window/WindowConfig.cs", "UI/ColorVision.UI/AssemblyHandler.cs", "ColorVision/App.xaml.cs", "ColorVision/StartWindow.xaml.cs", "ColorVision/Wizards/ApplicationUpdateWizardStep.cs", "ColorVision/Wizards/RecommendedSoftwareWizardStep.cs", "ColorVision/Wizards/CameraDriverWizardStep.cs", "ColorVision/ToolPlugins/CameraDriver", "Engine/ColorVision.Engine/Services/Devices/Camera/CameraDriverInstallationService.cs","Engine/ColorVision.Engine/Services/Devices/Camera/HikMvsInstallationStatus.cs"]
related: ["ui.desktop", "operations.first-run", "platform.runtime", "ui.configuration", "ui.discovery"]
---

# 配置向导：步骤、应用与完成边界

`UI/ColorVision.UI.Desktop/Wizards/` 负责通用向导窗口；`IWizardStep` 和 `IWizardInitializer` 定义在 `ColorVision.Common`，具体步骤由主程序或插件提供。向导是有副作用的配置流程，不是只读说明页；它也不是[设置窗口](./settings.md)的另一个外观。

`ColorVision/App.xaml.cs` 依据一次性维护参数、恢复选择和 `WizardCompletionKey` 设置 `ShowSetupWizardAfterPreparation`。`StartWindow` 完成启动准备后，若需要配置，就将非模态 `WizardWindow` 设为主窗口，显示后关闭启动窗口。其余情况继续常规启动。见[主程序运行时](../../03-architecture/overview/runtime.md)与[首次启动](../../00-getting-started/first-steps.md)。

运行中可通过[应用搜索](./search.md)查找“初始化向导／向导／setup”。这是搜索专用高级维护入口，不恢复普通菜单，也没有默认快捷键。执行前通过共享策略检查 `maintenance.setup.open` 动作和 `application` 资源，默认要求应用管理员；允许后直接以主窗口为 Owner 打开 `new WizardWindow(runInitializers: false)` 对话框，不确认或重启。入口不把 `WizardCompletionKey` 改为 false，也不清空现有配置；动作授权不表示窗口中后续步骤已获 Windows 权限或设备许可。运行期维护动作与启动交接见[运行时维护入口](../../03-architecture/overview/runtime.md#打开故障恢复与初始化向导)。

## 发现、排序与初始化

`WizardManager.CreateSession` 通过 `AssemblyHandler.LoadImplementationsWithDiagnostics` 从登记视图分别无参构造 `IWizardStep` 和 `IWizardInitializer`，各按 `Order` 升序排列。同一类型同时实现两个接口会分别构造。每个窗口使用自己的一组实例，打开第二个窗口不会重置第一个窗口。原 `Initialized()` 入口保留，管理器属性仅供查看最近成功发布且尚未释放的一组实例。

构造或读取 `Order` 失败时，管理器汇总类型和原因，保留先前成功的列表。窗口显示错误并禁用导航。宿主无法从构造失败的类型判断该步骤是否必需，因此不会用缺项的列表完成配置。仅出现在磁盘上、未登记或反射阶段未能取得的类型不在这项检查内。

`IWizardStep` **没有 `IsVisible` 或统一的隐藏/跳过属性**，manager 也不按可见性筛选。不要把其它菜单或属性编辑器的可见性规则套到向导，或推断“不可见步骤会连同启动初始化一起跳过”。

原无参构造保持启动行为；显式 `runInitializers: false` 仍发现并构造步骤和 initializer 对象、刷新和应用步骤，但不执行 `IWizardInitializer.Initialize` 链。它不是“只读查看”模式，步骤自己仍可能修改配置或安装软件。

默认构造下，`IWizardInitializer` 是独立的同步链，不是 `StartWindow` 执行的 `IInitializer` 链：

| 条件 | 窗口何时执行向导 initializer |
| --- | --- |
| 没有任何步骤声明 `RunsBeforeInitializers` | 延迟初始化时先运行 initializer，再显示第一步 |
| 存在先行步骤 | 前进到一个非先行步骤前，检查此前所有先行步骤的 `ConfigurationStatus`；都为 true 时运行 |
| 到完成入口仍未运行 | 当前页 Apply 成功后运行 |

`RunsBeforeInitializers` 默认等于 `IsRequired`，**不重排 `Order`**。前进门禁只检查目标页之前的先行步骤，不保证排在后面的先行步骤已经完成；实现步骤时必须一并核对实际排序。

每个 initializer 得到包含 Owner、IsFirstRun 的 context。抛出异常时，窗口显示失败类型和原因并停止本轮配置，已执行的操作不自动撤销。`RequestSkipWizard()` 会停止后续 initializer，直接保存完成标记并关闭窗口或发起重启。该请求跳过整个向导。

## 导航不是无副作用的翻页

| 动作 | 当前执行契约 |
| --- | --- |
| 显示一步 | 设置当前 DataContext、列表选择和进度，调用 `RefreshAsync()`；刷新异常只记录警告，不自动把配置状态改成失败 |
| 下一步 | 检查转换状态、索引及 `CanContinue`，先调用当前步 `ApplyAsync()`；返回 false 或抛异常时停留，否则按初始化时序前进 |
| 上一步 | 检查转换状态和索引，切到前一步并 Refresh；不 Apply 当前页，也不撤销此前操作 |
| 配置按钮 | 调用该步骤的 `Command`，实际行为由步骤实现，不能由通用窗口推断 |

默认 `CanContinue` 为 `!IsBusy && (!IsRequired || ConfigurationStatus)`，`HasError` 本身不是独立阻塞条件。`WizardStepBase.ConfigurationStatus` 初始为 true，默认 `ApplyAsync` 也返回 true；这些默认值不是配置检查或外部服务健康证据。窗口转换中的 `_isTransitioning` 与步骤自己的 `IsBusy` 也不是同一个状态。

例如，`ColorVision/Wizards/RecommendedSoftwareWizardStep.ApplyAsync` 会安装选中的推荐软件；全部取消选择也允许该步骤完成。AI 不能为了查看后一页而默认执行“下一步”，更不能将前进或后退当作安装事务的提交/撤销。

`ColorVision/Wizards/ApplicationUpdateWizardStep` 是安装服务之前的第一步（`Order=-1100`），属于 initializer 之前的可选步骤。进入时复用主程序更新元数据检查，只显示当前版本及检查结果；发现新版后，只有用户点击“更新到…”才通过现有 `AutoUpdater.StartUpdatePlan` 下载并交接更新，不检查或更新插件。断网、更新服务不可用或检查异常都允许“下一步”；失败响应携带的缓存更新计划不作为可执行的新版本。该页的“下一步”只将本次步骤标为已处理，不下载或启动更新。

显式更新前先将 `WizardCompletionKey=false` 并保存配置，因此即便从运行中的维护入口重新打开向导，更新后下次正常启动也会再次显示安装向导，从版本检查开始继续安装服务和后续配置；不把更新当作完成配置。保存失败时恢复原内存标记并阻止更新。更新交接期间禁用步骤操作和前进，防止尚在下载时完成向导覆盖该标记；下载或启动失败后恢复操作，可重试或跳过。更新制品、实际应用替换及重启仍由既有更新链路负责，保存向导标记不证明更新成功。

`CameraDriverWizardStep` 位于推荐软件之后、initializer 之前。进入时分别检测 ColorVision（QHY）和海康机器人（MVS），不连接设备，不自动下载或升级。任一家已安装即可满足可选步骤。点击“驱动安装与修复”或“常用工具 → 相机驱动”打开 `CameraDriverWindow`，按品牌选择安装或重装，可手动重新检测。

- **QHY USB** 检查 Windows 登记的 ColorVision 相机 INF 和系统目录内的 FW/IO 两个驱动文件版本。卸载注册表项只作为残留线索。安装 `ColorVisionDriver240301win10.exe` 前先断开相机 USB，外层安装器禁止自动重启，日志保存在 `LocalApplicationData/ColorVision/Logs/DriverInstallation/`。
- **海康 MVS** 检查公共文件目录下 `MVS/Runtime/Win64_x64` 的原生 `MvCameraControl.dll`、传输组件和对应的 Windows 驱动文件或驱动程序存储区。仅有托管接口库不算已安装。至少一个接口完整时显示已检测到，并列出 GigE、USB 3.0 及匹配的 CML、CXP、GEV、XoF 采集卡组件。显示的是原生运行库版本，可能与安装包版本不同。使用 `MVS_STD_5.1.0_260909.exe` 原厂交互界面选择所需接口，完成后重启 ColorVision。

点击安装或重装时，用 [LocalPackageSearch](./ColorVision.UI.Desktop.md#下载任务与文件保护) 按所选品牌的固定文件名先查工具包缓存的 `CameraDriver` 目录，再查 Everything。未找到可用包时才通过 `IDownloadService` 和已配置的下载认证从 `/download/Tool/ColorVisionDriver/` 下载并核对保存路径。浏览入口为 `/browse/Tool/ColorVisionDriver`。所有来源均沿用启动前的固定 SHA-256 检查，校验不符的本地包会跳过，取消提权不会触发下一次安装。更换制品时同步核对文件名、哈希和驱动身份。

窗口内一次仅允许一个安装任务。关闭窗口会取消后续自动安装，不终止已启动的安装程序或下载管理器任务。取消提权不记为成功，安装器退出后重新检测对应品牌，退出码为零仍需检测到有效组件。3010 或 1641 提示重启。驱动文件存在不代表设备已绑定、网络可达或采集正常。

该步骤的“下一步”明确表示跳过可选安装，只将本次步骤标为已处理，不启动安装器；远程客户端和暂不接相机的部署可因此继续 initializer。即使显示驱动已安装，也应在主程序内连接相机并验证采集。

## 完成标记、文件保存和重启是三个结果

`ConfigurationComplete_Click` 按以下顺序处理：

1. 寻找任何未完成的必需步骤；找到则跳回该步并 Refresh，结束本次完成操作。
2. 检查当前步 `CanContinue`，调用 `ApplyAsync`。成功后复查必需步骤，状态失效时返回相应步骤。
3. 如尚未运行，执行向导 initializer。正常返回后再检查必需步骤。显式请求跳过整个向导的路径见上文。
4. 计算所有步骤的 `ConfigurationStatus`，先写入 `WizardCompletionKey`，再调用 `ConfigHandler.GetInstance().SaveConfigs()`。
5. 若仍有未完成的可选项，询问是否跳过。选“不”保留已保存的 false，选“是”再确认必需步骤均已完成后置 true 并保存。
6. 调用 `CompleteWizard()` 关闭向导或发起重启。

`WizardCompletionKey=true` 表示向导已放行。用户可以跳过可选项，initializer 可以请求跳过向导，不能据此推断软件安装和设备状态。

若 `SaveConfigs` 抛异常，向导恢复本次写入前的内存完成标记，显示错误，停止关闭或重启。已经保存的配置、之前执行的步骤和外部安装操作不随之回滚。文件写入的边界见[配置持久化](./configuration.md)。

`CompleteWizard` 在自身为 `Application.Current.MainWindow` 时，先用 `Process.Start` 发起新应用进程，再 `Application.Current.Shutdown()`；否则只 `Close()`。没有等待新进程健康的交接协议。`App` 退出时清理恢复记录的有关分支依据“本次显示过向导且当前标记为 true”，也不是重启已经验证成功。

## 关闭不等于取消或恢复原状

`OnClosed` 移除当前步骤的属性订阅、清除窗口绑定并释放本次列表。排队的初始化和关窗后返回的 `RefreshAsync`、`ApplyAsync` 结果不会再推动导航、保存完成标记或重启。窗口未向步骤传递可取消 token，外部已开始的操作仍可能继续。

`WindowConfig` 挂接的 `Closing` 只更新内存中的窗口位置和尺寸，不是取消配置；进程退出还可能通过 `ConfigHandler` 的退出保存路径写入配置。关闭本身不置 `WizardCompletionKey=true`：若完成标记仍为 false，下次正常启动仍会显示向导，异常退出还可能先进入恢复分流；恢复选择也能在标记为 true 时要求重新配置。

## 源码与验证边界

| 责任 | 源码 |
| --- | --- |
| 发现、排序与按窗口发布 | `UI/ColorVision.UI.Desktop/Wizards/WizardManager.cs` |
| Refresh/Apply、initializer、完成和关闭 | `UI/ColorVision.UI.Desktop/Wizards/WizardWindow.xaml.cs` |
| 按钮、选择列表和状态显示 | `UI/ColorVision.UI.Desktop/Wizards/WizardWindow.xaml` |
| 步骤默认实现与跳过上下文 | `UI/ColorVision.Common/Interfaces/IWizardStep.cs` |
| 完成标记与窗口几何 | `UI/ColorVision.UI.Desktop/Wizards/WizardWindowConfig.cs`、`UI/ColorVision.Common/Interfaces/Window/WindowConfig.cs` |
| 启动分流与退出恢复处理 | `ColorVision/App.xaml.cs`、`ColorVision/StartWindow.xaml.cs` |
| 有副作用的步骤示例 | `ColorVision/Wizards/RecommendedSoftwareWizardStep.cs` |

下载管理器的网络过程、原厂子安装器交互和设备兼容性应在获授权的测试机核对。

用实际宿主核对发现失败、保存失败和重启交接。安装、配置写入或服务操作需要相应授权。
