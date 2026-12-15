---
knowledge_id: "ui.discovery"
knowledge_type: "topic"
status: "current"
summary: "UI 扩展发现与入口缺失排查：AssemblyHandler 的程序集过滤、类型缓存和 provider 构造；刷新程序集不重建所有消费者，入口可见不证明初始化或业务完成。"
aliases: ["插件加载了但入口没有出现", "UI运行时发现", "扩展发现", "程序集过滤", "类型扫描", "AssemblyHandler", "AssemblyService", "RegisterAssembly", "RefreshAssemblies", "ClearCaches", "GetTypes", "LoadImplementations", "ReflectionTypeLoadException", "Failed to load types from assembly", "Failed to create instance", "MenuManager"]
code_paths: ["ColorVision/App.xaml.cs", "ColorVision/BuiltInModules.cs", "UI/ColorVision.Common/Interfaces/Assembly", "UI/ColorVision.UI/AssemblyHandler.cs", "UI/ColorVision.UI/Plugins/PluginLoader.cs", "UI/ColorVision.UI/Menus/MenuManager.cs", "UI/ColorVision.UI/ConfigSetting/ConfigSettingManager.cs", "UI/ColorVision.UI/PropertyEditor/PropertyEditorHelper.cs", "UI/ColorVision.UI/StatusBar/StatusBarManager.cs", "UI/ColorVision.UI/HotKey/HotkeyService.cs", "UI/ColorVision.UI/Search/SearchManager.cs", "UI/ColorVision.UI.Desktop/Wizards/WizardWindow.xaml.cs", "UI/ColorVision.UI.Desktop/Wizards/WizardManager.cs", "UI/ColorVision.ImageEditor/EditorToolFactory.cs", "UI/ColorVision.SocketProtocol/SocketJsonDispatcher.cs", "UI/ColorVision.SocketProtocol/SocketTextDispatcher.cs", "UI/ColorVision.Scheduler/QuartzSchedulerManager.cs", "UI/ColorVision.Solution/Editor/EditorManager.cs"]
related: ["ui.index", "ui.control-catalog", "ui.configuration", "ui.settings", "ui.wizards", "ui.menus", "ui.hotkeys", "ui.search", "ui.status-bar", "plugins.model", "ui.property-grid", "ui.image-editor-context", "ui.socket-protocol", "ui.scheduler", "ui.documents", "engine.results"]
---

# UI 运行时扩展发现与排查

本页说明 DLL 已进入进程后，菜单、设置、状态栏、热键、图像工具等扩展如何进入各自的宿主。适用于“插件加载了但入口没有出现”、新类型不被扫描、刷新后仍使用旧条目等问题。插件安装、manifest 与依赖门禁归[插件装载契约](../../02-developer-guide/plugin-development/overview.md)；控件位置和新能力落点归[UI 组件目录](./control-catalog.md)。

## 按顺序定位缺失的入口

1. **确认程序集实际加载。** 记录插件 ID、目标扩展类型和当前安装目录，查本次装载日志。目录存在、缓存中有 `PluginInfo` 或阶段标记 `PluginsLoaded`，都不能证明该 DLL 本次已成功加载；先排除禁用、本次跳过和依赖失败。
2. **确认进入发现视图。** 在对应宿主核对 `AssemblyHandler.GetAssemblies()` 中的程序集及其 `Location`。主程序只扫描模块目录中登记的程序集，未登记会有警告日志；此集合还经过过滤，不等于 `AppDomain.CurrentDomain.GetAssemblies()`，显式注册也不会绕过过滤，规则见下节。
3. **确认类型可读。** 查看 `GetTypes(assembly)` 是否包含目标类型，以及 `Failed to load types from assembly` / `Unexpected error loading types from assembly` 日志。部分类型加载失败时保留可加载项，其它读取异常返回空集合；不要仅凭 DLL 已加载继续排查控件布局。
4. **确认消费方已发现并构造条目。** 按下表选择具体 manager，检查接口、构造函数、类型/实例缓存与创建日志。程序集视图变了，不代表菜单、设置或图像工具已重新扫描；构造函数失败也可能仅留下日志。
5. **确认宿主接入和显示条件。** 检查目标窗口、父级/标识、可见性、宿主资源与命令路由。条目已显示后，再按所属主题区分 `CanExecute`、注册成功、保存成功和业务完成。

正常启动的装配入口是 `ColorVision/App.xaml.cs`：先创建 `ModuleCatalog`、调用 `BuiltInModules.Register` 登记内置模块，再加载主配置；恢复选择后先显示启动窗口，再按选择装载外部 DLL；插件之间让出 UI，随后封存模块目录并进入向导或初始化器。各消费者在各自被调用时扫描，不是所有扩展在某一个时刻统一实例化。登记和封存规则见[模块登记](../../02-developer-guide/plugin-development/overview.md)。

`AssemblyService` 是可设置的 `IAssemblyService` 接口入口；生产 `AssemblyHandler` 构造时将自身设为该服务。`Application.Current.GetAssemblies()` 扩展方法也返回 AssemblyHandler 的过滤视图。隔离宿主可注入其它实现，因此阅读接口名称还不足以判断实际过滤规则。

## AssemblyHandler 的过滤与缓存

主程序用 `CreateHostCatalog` 接管登记，清除之前的独立登记和发现快照。登记内置模块后启用 `UseRegisteredAssembliesOnly()` 的未登记诊断。主程序发现范围只来自该目录登记的程序集：内置模块、`BuiltInModules` 中列出的主程序与基础库，以及 `PluginLoader` 加载后登记的插件。插件和内置模块因此走同一条发现路径；未登记的程序集即使已在进程中也不会被扫描。主程序项目引用新的第一方程序集时，必须同时在 `BuiltInModules` 或其模块的 `Register` 中登记。启用后，应用目录（`Plugins` 子目录除外）中引用 `ColorVision.Common` 或 `ColorVision.UI` 却未登记的程序集会记录 `references ColorVision extension contracts but is not registered in the module catalog` 警告。未调用该开关的宿主（测试、独立运行的插件或客户应用）仍合并 AppDomain 已加载项与登记项。

两种模式都要求程序集名称非空、非动态、有可读取的 `Location`，且位置在 `AppDomain.CurrentDomain.BaseDirectory` 之下。路径比较不区分大小写并保留目录分隔边界，不按当前工作目录判断，也不只限基础目录的第一层。

名称按不区分大小写的前缀过滤，当前排除 `System.`、`Microsoft.`、`netstandard`、`WindowsBase`、`PresentationCore`、`PresentationFramework`、`mscorlib`、`Newtonsoft`、`EntityFramework`、`log4net` 和 `HandyControl`。这些是前缀规则，不能将其中某个名字开头的业务程序集视为例外。位于其它目录的 DLL 即使已经 LoadFrom 或登记，也不能据此进入该发现视图。

| API | 缓存与返回语义 |
| --- | --- |
| `GetAssemblies()` | 返回已有快照的数组副本。首次调用执行 `RefreshAssemblies()`，其返回值也是副本 |
| `RegisterAssembly(assembly)` | 主程序只允许通过目录新增登记，独立宿主仍可直接调用。动态程序集会被拒绝。新登记项通过过滤且类型读取成功后，才补入已有快照。已有快照新增程序集或需要重试部分加载时发布 `AssembliesChanged`。每次新增登记均丢弃部分加载结果并清空通用实现类型缓存；重复登记同一程序集直接返回，不是强制重试 |
| `RefreshAssemblies()` | 合并 AppDomain 已加载项和显式登记项（只认登记模式下仅取登记项），过滤并读取类型后重建程序集快照；清空通用实现类型缓存，保留成功的程序集类型缓存。已有快照且程序集列表变化或存在待重试的部分加载时发布 `AssembliesChanged`，首次建立快照不发布 |
| `GetTypes(assembly)` | 完整加载按程序集复用只读类型快照，部分加载只复用到下一次新增登记或刷新；`ReflectionTypeLoadException` 保留特性与构造签名都能解析的可加载项，其它异常记录错误并返回空集合、不缓存。直接调用不额外执行目录/名称过滤 |
| `GetImplementationTypes(type)` | 在发现视图中返回可赋值给该接口或基类的非抽象、非开放泛型 class，按服务类型缓存只读结果，程序集集合变化时清空。不检查构造函数形态，由调用方决定如何构造 |
| `ClearCaches()` | 清空程序集快照、程序集类型缓存和通用实现类型缓存并发布 `AssembliesChanged`；保留显式登记集合，不卸载 DLL，不清理已创建对象 |

主程序登记新模块时，目录和发现快照都写入完成并释放锁后，再通知 `AssembliesChanged` 订阅者。注册失败时撤销本次目录记录。单个订阅者异常会被记录，其余订阅者仍可收到通知。订阅者只应丢弃自己的类型缓存，下次查询时重建；它不重建已显示的菜单、设置窗口或已创建的 provider。`IAssemblyService` 为 `GetTypes`、`GetImplementationTypes` 和该事件提供默认实现，其它实现不提供事件时，消费者只是不会自动失效。

`Assembly.GetTypes()` 抛出 `ReflectionTypeLoadException` 时，AssemblyHandler 记录错误并保留 `Types` 中的非空项；其中特性或构造函数签名仍引用缺失依赖的类型也会剔除并记录 `Skip partially loadable type` 警告（这类类型即使可构造，也会让消费方的 `IsDefined`、`GetCustomAttribute` 或 `GetConstructor` 抛异常），该程序集仍可进入发现视图，正常扩展不会随缺失依赖的类型一起消失。其它类型读取异常返回空集合，并使程序集无法进入新建或刷新的视图。应核对目标类型及失败日志，部分成功不证明全部扩展可用。完整加载的程序集不做该检查，成员签名引用缺失依赖时，菜单扫描会跳过该类型并记录 `Skip menu discovery` 警告，其它消费方按各自容错处理。

通用 `LoadImplementations<T>(params object?[]? args)` 要求 `T` 为接口，否则抛出 `Type parameter T must be an interface`。候选取自 `GetImplementationTypes`。缓存的是候选类型，每次调用都重新实例化。不传参数时只创建具备公共无参构造的候选，显式传参时由 `Activator` 匹配公共构造函数。单项构造异常记录 `Failed to create instance` 后继续，其它实例仍可返回。宿主启动通过 `LoadImplementationsWithDiagnostics` 接收失败类型和异常，必要初始化器即使缺少公共无参构造也计入启动失败。构造可以产生副作用，这个方法也不统一调用 `Initialize`、`Dispose` 或业务命令。

## 各消费方的发现与刷新

下表中的 API 需由实际宿主调用。只有菜单、文件打开/导出和 Solution 的编辑器、项目 Provider、项目模板与菜单贡献注册表订阅 `AssembliesChanged`；其它消费方仍各自缓存，不能用一次 `RefreshAssemblies()` 代替所有更新。

| 能力 | 发现入口与条件 | 刷新范围与所属契约 |
| --- | --- | --- |
| 菜单 | `MenuManager` 在发现视图的类型快照中筛选 `IMenuItem`、`IMenuItemProvider`、`MenuItemAttribute`，排除开放泛型和直接标注 Obsolete 的类型 | 类型快照在 `AssembliesChanged` 后丢弃，下次加载或重建菜单时重扫；已显示的菜单不会自动重建，仍需宿主调用重建。见[菜单](./menus.md) |
| 文件打开与导出 | `FileProcessorFactory` 通过 `GetImplementationTypes` 取得 `IFileOpenActionProcessor` / `IFileExporter`，按 `FileExtensionAttribute` 建立扩展名映射，`GenericFileAttribute` 导出器作为兜底 | 映射在首次使用时建立，`AssembliesChanged` 后丢弃重建；每次调用重新构造处理器，单个处理器构造失败记录警告并跳过。见[工作区与资源路由](./ColorVision.Solution.md) |
| 设置 | `ConfigSettingManager.GetAllSettings` 取 provider 和 `IConfig` 的实现类型，再读属性上的 ConfigSetting 标注 | 复用程序集实现类型缓存。目录或配置版本变化后重取条目和 `Source`，`InvalidateCache` 可手动清条目。见[设置发现与搜索](./settings.md) |
| 向导 | `WizardManager.CreateSession` 分别构造 `IWizardStep`、`IWizardInitializer`，各按 `Order` 排序 | 每个窗口使用独立列表。构造或读取顺序失败时汇总错误并阻止完成，关窗后丢弃迟到的导航结果。见[向导](./wizards.md) |
| 属性编辑 | `PropertyEditorHelper` 静态初始化注册内置映射，首次查找和目录变化后的下一次查找触发外部 IPropertyEditor 的静态构造。类型映射仍需注册 | 不是为每个实现类自动建立属性类型映射；显式 RegisterEditor、属性指定类型和元数据 provider 各有入口，实例缓存与字段选择见[PropertyGrid](./property-grid.md) |
| 状态栏 | `StatusBarManager` 按发现目录版本同步 `IStatusBarProvider`，活动文档项另来自 IActiveDocumentStatusProvider | 按控件登记和解除，已有提供者实例复用。Init 和 RefreshAll 可发现新增类型，各宿主独立取元数据。绑定值、项目变化事件和文档切换分开，见[状态栏](./status-bar.md) |
| 热键 | `HotkeyService` 独立发现 `IHotkeyProvider` / `IHotKey`，也接收显式注册 | 发现定义、设置草稿、窗口/全局注册和释放分层，菜单隐藏不会注销热键。见[快捷键](./hotkeys.md) |
| 搜索 | `SearchManager` 接收 `ISearch`、`ISearchProvider`、`IDynamicSearchProvider`、`IAsyncSearchProvider` | 所见程序集序列变化才重建 provider；常规候选刷新复用实例。静态候选、动态查询和过滤见[产品搜索](./search.md) |
| 图像打开与工具 | `IEditorToolFactory` 构造时从 `GetImplementationTypes` 取 `IImageOpen`、工具和两类右键菜单接口，类型集合在多个图像视图间复用，按接口选取可解析构造函数。打开器按扩展名分组，优先 ImageEditor 自带实现，失败时尝试其余候选 | RefreshToolBars 重建已有工具的控件，不重扫类型；当前 opener 还可覆盖工具。见[编辑器上下文](./image-editor-context.md) |
| Socket | `SocketJsonDispatcher` / `SocketTextDispatcher` 构造时分别从 `GetImplementationTypes` 取 handler；SocketManager 默认构造器创建二者 | 各自保留 handler 集合；JSON 按 EventName 路由，文本按独立规则派发。连接存在不证明业务调用，见[Socket 协议](./ColorVision.SocketProtocol.md) |
| 调度 | `QuartzSchedulerManager.Start` 从 `GetImplementationTypes` 取非抽象 IJob 类型并建立任务类型目录 | 任务恢复、触发器、运行和历史是不同阶段；从 InitializationTask、任务配置与错误记录排查。见[调度](./ColorVision.Scheduler.md) |
| Solution 编辑器 | `EditorManager` 发现 IEditor 的扩展名/通用/目录标注，也接受显式描述符注册 | 订阅 `AssembliesChanged` 后按程序集增量登记并去重（无程序集服务时退回监听 `AppDomain.AssemblyLoad`），具有自己的注册规则；不能套用菜单缓存结论。见[编辑器与文档](./editor-document-lifecycle.md) |
| 流程后处理 | `PostProcessManager` 构造时通过 `GetImplementationTypes` 创建 `IPostProcessor` 原型。元数据或构造失败只跳过该类型 | 历史配置按完整类型名匹配同一批原型。未登记的 DLL 即使已载入也不会补扫。处理器缺失时保留配置、顺序和失败策略，模块恢复并重启后重新匹配。见[流程执行](../../01-user-guide/workflow/execution.md) |

已经找到入口后的问题应转到对应契约：设置丢失查[配置持久化与重载](./configuration.md)；overlay 错位先核对底图、坐标空间及图像版本，再按[Engine 历史结果与中立算法](../engine-components/result-handoff-chain.md)分流；文件打不开先查[工作区与资源路由](./ColorVision.Solution.md)。主题外观、数据库操作和客户业务成功条件不由程序集发现证明。

## 验证入口与缺口

用无害的测试扩展依次核对程序集可见性、类型候选、实例创建和宿主呈现。实例化可执行构造器，插件装载还可能写配置。执行与持久化由各模块专题定义。
