---
knowledge_id: "plugins.model"
knowledge_type: "topic"
status: "current"
summary: "PluginLoader的manifest/依赖门禁、禁用缓存、程序集发现和失败边界；载入不等于provider可用，也不支持隔离卸载。"
aliases: ["插件生命周期","插件菜单为什么没出现","插件能否卸载和热更新","插件禁用后仍运行","requires","deps.json","Loaded","IPlugin","PluginManifest","PluginLoader","PluginLoaderConfig","ModuleCatalog"]
code_paths: ["ColorVision/App.xaml.cs","ColorVision/MainWindow.xaml.cs","UI/ColorVision.Common/Interfaces/IPlugin.cs","UI/ColorVision.Common/Interfaces/Assembly/ModuleCatalog.cs","UI/ColorVision.UI/Plugins/PluginManifest.cs","UI/ColorVision.UI/Plugins/PluginLoader.cs", "UI/ColorVision.UI/Plugins/PluginLoadReport.cs","UI/ColorVision.UI/Plugins/PluginLoaderConfig.cs","UI/ColorVision.UI/Plugins/PluginInfo.cs","UI/ColorVision.UI/AssemblyHandler.cs","UI/ColorVision.UI/Menus/MenuManager.cs","UI/ColorVision.UI/StatusBar/StatusBarManager.cs","UI/ColorVision.UI.Desktop/Marketplace/PluginUpdateCompatibility.cs"]
related: ["plugins.index","plugins.getting-started","ui.discovery"]
---

# 插件装载、依赖门禁与扩展发现

本页是运行时插件装载的契约：DLL 进入主进程后，由对应宿主发现扩展，而不是按 manifest 调用一套统一的插件生命周期。项目创建、HostCopy、`.cvxp` 安装/导出、打包与恢复交接见[插件产物与交付](./getting-started.md)，不把包校验规则当成运行装载器已经执行的检查。

## 主程序的装载顺序

`ColorVision/App.xaml.cs` 将工作目录设为程序基础目录，先建立 `ModuleCatalog` 并注册内置模块；正常插件阶段调用 `PluginLoader.LoadPluginsAsync`，扫描 `Plugins/` 的直接子目录。启动恢复可跳过全部插件或指定插件；装载结束后记录 `PluginsLoaded` 并 `Seal()` 目录，再进入后续窗口流程。

`PluginLoader.LoadPlugins(string path)` 本身允许传入路径，没有 `ModuleCatalog` 参数的重载不会登记模块；它仍会加载程序集并在末尾刷新 `AssemblyHandler`。这些重载不能当作隔离测试器：扫描会创建缺失目录、保存插件配置，加载及后续实例化可执行插件代码。

`ModuleCatalog` 按大小写不敏感的 `Kind:Id` 记录程序集：同一键/同一程序集重复注册幂等，同键换程序集或封存后注册会抛异常。主程序通过 `AssemblyHandler.CreateHostCatalog(BuiltInModules.Register)` 建立唯一登记入口。主程序中的插件应由加载器通过该目录登记。直接调用 `RegisterAssembly` 只允许重复确认已登记的程序集，新增程序集会抛出异常。封存后刷新缓存不会开放新的写入口，也不支持原位热替换。独立宿主仍可使用原有的 `ModuleCatalog(IAssemblyService)` 或直接登记方式。

## manifest 实际参与哪些门禁

`PluginInstallation.Discover` 对直属目录排序，每个清单只解析一次。恢复页和加载器都使用这套发现规则。装载前按去除首尾空白、忽略大小写的 ID 检查冲突，旧式目录使用目录名。同一 ID 有多个候选时，不选举其中之一，记录冲突目录并跳过装载。禁用和本次跳过仍然有效。

| 字段或文件 | 当前装载器行为 |
| --- | --- |
| `manifest.json` / `id` | 清单必须可解析，ID 必须可用作单个目录名。无效清单不会降级为无清单插件 |
| `dllpath`（`DllName`） | 使用插件目录内的相对 DLL 路径，缺省为“目录名.dll”。禁止绝对路径和上级路径段。加载后核对程序集实际位置，完成模块登记才记录为成功 |
| `requires` | 非空时与入口程序集的版本比较。无法解析、宿主版本未知或低于要求都拒绝加载。市场按所选目标宿主做相同的版本判断 |
| `manifest_version` / `version` | 装载器不以它们选择协议。市场判断已安装版本时依次取本次加载的入口 DLL 文件版本、程序集版本、当前清单的 `version`。不复用上次启动保存的程序集版本 |
| `entry_point` | 仅模型字段，装载器不据此构造入口或调用 `IPlugin.Execute()` |

插件代码与主程序同进程运行，路径和版本预检不能证明发布者身份，也没有隔离运行时权限。

### 依赖预检

1. `PluginDependencyValidator` 优先读取与入口 DLL 同路径同名的 `.deps.json`。找不到时，允许目录内唯一一份旧格式命名文件。多份文件无法唯一定位时拒绝加载。没有文件则跳过该预检。
2. 宿主按 `runtimeTarget.name` 找到目标。缺少声明时仅接受唯一目标。再按包名或 runtime 入口 DLL 选择包，允许单条历史记录。多条记录无法确定主包时拒绝加载。带清单的插件需要有效且非空的依赖集合。
3. 对名称以 `ColorVision` 开头的依赖，宿主基础目录需要存在对应 DLL，且其 AssemblyVersion 不低于依赖版本。缺文件、版本不足、非法版本字符串或读取程序集元数据失败都会拒载。
4. 此处不检查第三方依赖的完整性。旧式无清单目录只解析选中的依赖文件，不比较宿主版本。加载、类型扫描和实例化仍可能分别失败。

## 禁用状态、缓存与 legacy

`PluginLoaderConfig.Plugins` 以 manifest ID 保存插件状态，旧式插件使用目录名。启动恢复和装载器匹配保存键时忽略大小写。有清单的插件也可接续目录名保存的旧状态，目录名已被其他已安装清单作为 ID 使用时归该清单所有。旧式目录和其他清单使用同一键时沿用原有的共享状态。保存时记住实际扫描到的目录名。遇到清单暂时损坏或缺失，保留该目录对应的禁用状态。旧配置无法关联目录时，在仍有未识别目录期间保留禁用记录。仅本次发现的有效清单会进入市场安装列表。

装载器把同一插件的历史键合并到当前清单 ID（旧式插件使用当前目录名）。如有重复记录，任一条已禁用就将合并后的记录保存为禁用。插件市场的开关可重新启用这条记录。装载器先排除退役目录和本次跳过的目录，旧式插件和损坏清单也可按目录名禁用，禁用项不检查 DLL。当前退役名单包含 `EventVWR` 和 `CameraTest`。

`skipOncePluginKeys` 可按 manifest ID 或目录名匹配，匹配不区分大小写，只影响该次扫描；它不自动改写 `Enabled`。`Enabled=false` 是后续装载时的跳过条件，不是停止当前插件的命令。

缓存文件是 `PluginLoaderConfig.ConfigFilePath`：优先使用当前目录已有的 `Config`，否则在应用数据目录中选择公司配置目录，再按安装路径哈希区分 `Plugins/<hash>.json`。保存时复用 `ConfigFileStore` 的互斥锁、临时文件校验和原子替换，未修改的开关沿用其他实例刚保存的值。写入成功后同步一份 `.bak`。主文件损坏可从副本恢复，下次写回前保留原始坏文件。已有文件与备份都不可读时保留现场，停止本次插件加载，待修复后重试。恢复窗口显式禁用时会报告保存失败。

没有 manifest 的 legacy 候选尝试 `<目录名>/<目录名>.dll`，成功时可以登记模块并被后续程序集扫描发现，但该分支**不会新建对应 `PluginInfo` 缓存项**。所以管理列表不是当前进程已加载程序集的完整清单；有缓存条目也不表示 DLL 已成功加载，缓存项在实际加载前就可能建立。

## Loaded 不等于 provider 可见

“Loaded”应明确指哪个阶段。`PluginInfo.Assembly` 只在进程中保存且不序列化，版本/路径等缓存字段可能来自以前的扫描；`PluginsLoaded` 是启动阶段标记，`LastLoadCompletedWithoutFailures` 只表示最近一次报告中没有 `Failed` 结果，均不证明所有扩展已构造、初始化或可执行。

装载后的可见性继续经过程序集过滤、类型读取、provider 构造和宿主缓存，统一按[UI 扩展发现与排查](../../04-api-reference/ui-components/ui-runtime-handoff.md)核对。程序集登记不绕过目录/名称过滤，刷新程序集也不自动重建菜单或状态栏；不要将本页的装载成功当作入口已经显示。

基础 `IPlugin` 只有 `Header`、`Description`、`Execute()`；实现它或填写 `entry_point` 本身不会注册菜单、设置或状态栏。主窗口另有 `IMainWindowInitialized` 扩展：在 dispatcher 回调中按 `Order` 逐个等待 `Initialize()`，该调用抛出的异常记录后继续；它不是插件通用的 Init/Start/Stop/Unload 状态机。

## 异常、隔离与恢复边界

单个候选目录内的清单、依赖、加载或登记异常由 `PluginLoader` 捕获，记日志并在 `PluginLoadReport` 中记为 `Failed` 后继续其它目录。装载器本身不弹窗：每个目录得到一条 `Loaded` / `Disabled` / `Retired` / `Skipped` / `Failed` 结果，只有依赖版本不足、依赖检查异常和加载异常带 `UserMessage`；主程序与独立 Engine 宿主在装载结束后把这些消息合并为一个对话框。`LoadPlugins` / `LoadPluginsAsync` 返回该报告，`LastReport` 保存最近一次结果；但目录创建、外层目录枚举等并不全在该候选的 `try` 中，不能宣称任何插件目录异常都不会影响启动。类型扫描、provider 构造和主窗口初始化还发生在各自的异常边界，不能只看装载失败计数。

`Assembly.LoadFrom` 在 `ModuleCatalog.AddPlugin` 之前；后续登记失败不会撤销已经加载的程序集；主程序只扫描登记过的程序集，所以它的扩展不会被发现，而未启用只认登记模式的宿主在末尾刷新时仍可能从 AppDomain 发现它。这里没有独立进程、权限沙箱或可回收加载上下文，也没有统一卸载/撤销副作用的实现。`ClearCaches()`、禁用或删除缓存项都不卸载 DLL；不能承诺当前进程内原位热替换。

诊断从“候选目录/缓存禁用或跳过 → manifest 与 DLL → 条件性依赖预检 → 实际程序集 → 类型/实例 → 目标入口”收窄。读取配置和日志与启动插件是不同授权范围；不要为了验证本文自动加载未知 DLL、启停硬件、删除插件目录或重启用户进程。需更换/恢复磁盘产物时，按[插件交付与恢复契约](./getting-started.md)处理，不在此另建恢复流程。

## 测试覆盖与缺口

装载验收使用实际程序集及适配的 `.deps.json`。核对外部插件发现、版本门禁、扩展菜单和状态栏。

完整加载、依赖文件异常、缓存持久化、失败后残留程序集、provider 副作用及目标窗口可见性仍需专门验证。文档/路径检查通过不等于已启动插件或完成业务验收。
