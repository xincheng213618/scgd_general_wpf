---
knowledge_id: "ui.search"
knowledge_type: "topic"
status: "current"
summary: "应用搜索窗口的入口、关键词匹配、候选来源、缓存刷新与命令执行；Ctrl+F 按焦点执行局部查找，Ctrl+Shift+P 打开应用搜索。"
aliases: ["搜索框", "命令面板", "应用搜索", "独立搜索窗口", "关键词匹配", "搜索缓存", "候选目录刷新", "搜索候选", "搜索结果", "搜索刷新", "动态搜索", "网页搜索", "浏览器搜索", "Everything", "Ctrl+F", "Ctrl+Shift+P", "SearchWindow", "SearchControl", "SearchManager", "SearchQuery", "SearchResultItem", "SearchPaletteViewModel", "SearchCommandExecutor", "ContextualFindRouter", "SearchWindowHotkeyBridge", "SearchConfig", "SearchSettingsWindow", "ISearch", "ISearchMetadata", "ISearchProvider", "IDynamicSearchProvider", "IAsyncSearchProvider", "SearchMeta", "SearchType", "MenuSearchProvider", "SettingSearchProvider", "TemplateSearchProvider", "ThirdPartyAppSearchProvider", "FlowNodeDynamicSearchProvider", "EnableTemplateIndex", "EnableBrowserSearch"]
code_paths: ["UI/ColorVision.UI/Search", "UI/ColorVision.Common/Interfaces/Search", "UI/ColorVision.UI/AssemblyHandler.cs", "UI/ColorVision.UI/ConfigHandler.cs", "UI/ColorVision.UI.Desktop/Settings/SettingSearchProvider.cs", "UI/ColorVision.UI.Desktop/Settings/SettingEntryCatalog.cs", "UI/ColorVision.UI.Desktop/Settings/SettingWindow.xaml.cs", "UI/ColorVision.UI.Desktop/ThirdPartyApps/ThirdPartyAppSearchProvider.cs", "Engine/ColorVision.Engine/Templates/TemplateSearchProvider.cs", "Engine/ColorVision.Engine/Templates/Flow/Search/FlowNodeDynamicSearchProvider.cs", "Engine/ColorVision.Engine/Templates/Flow/Search/SqliteFlowNodeSearchIndex.cs", "Engine/ColorVision.Engine/Templates/Flow/Versioning/FlowCatalogService.cs", "ColorVision/MainWindow.xaml", "ColorVision/MainWindow.Hotkeys.cs", "ColorVision/Recovery/StartupMaintenanceSearchProvider.cs"]
related: ["ui.framework", "ui.discovery", "ui.menus", "ui.hotkeys", "ui.settings", "ui.common", "ui.configuration", "operations.main-window", "flow.templates", "governance.knowledge", "platform.runtime", "ui.wizards"]
---

# 应用搜索：入口、候选与执行

`UI/ColorVision.UI/Search/` 提供 ColorVision 主窗口中的功能快速入口，可找菜单命令、设置、模板、工具、流程节点，以及初始化向导和故障恢复入口；不是仓库[知识检索](../../README.md)，也不遍历磁盘文件正文。工作区文件搜索、日志全文与历史检测结果尚未统一接入这个面板。

## 入口与局部查找

通过 `MenuCommandSearch` 的默认 `Ctrl+Shift+P` 打开承载 `SearchControl` 的独立 WPF `SearchWindow`。窗口首次相对主窗口居中，使用标准标题栏，可拖动、缩放；通过 `Owner` 关联主窗口，以非模态 `Show()` 显示且 `ShowInTaskbar=false`。点击外部、失焦或移动/缩放主窗口不关闭搜索；关闭主窗口则一并关闭。具体装配见[主窗口](../../01-user-guide/interface/main-window.md)。

`MenuContextualFind` 的默认 `Ctrl+F` 按当前焦点分流：

| 焦点场景 | 行为 |
| --- | --- |
| 支持 `ApplicationCommands.Find` 的正文编辑器 | 对原焦点执行局部查找 |
| 附有 `ContextualFindRouter.LocalFindCommand` 的内容 | 执行该局部命令；已有局部命令暂不可用时不回退全应用搜索 |
| Copilot 聊天 | 宿主适配现有会话查找命令，不模拟键盘事件、不加载其它会话 |
| 普通文本/密码输入、原生 `HwndHost` | 保留局部输入语义，不强占为应用搜索；不保证每种控件自身有查找 UI |
| 没有局部查找归属的主界面 | 打开应用搜索 |
| 搜索窗口自身活动 | 聚焦现有输入框，不新增窗口；搜索仍打开但焦点回到主窗口内容时，继续按上述局部查找规则处理 |

两项动作仅以 `IHotKey` 通过[可配置快捷键](./hotkeys.md)注册，不参与菜单发现。保留 `MenuCommandSearch`、`MenuContextualFind` 类型名作为原有快捷键标识，已保存的自定义组合继续生效。`SearchWindowHotkeyBridge` 只在搜索窗口自身活动时转接这两项当前已注册、属于主宿主的应用内组合；遵守捕获门禁、改键和清空，不注册第二套快捷键。主窗口和搜索窗口均不活动时，搜索入口不激活窗口，即使用户把该动作配置为系统全局键也不会把搜索框盖到别的应用上。

从快捷键进入时，宿主保存内容区域焦点和原活动文档，而不是将后续保存、关闭等文档命令路由到搜索框。重复打开复用现有窗口及查询，只重新聚焦，不替换原命令目标。关闭时只有主窗口仍活动、原文档和宿主记住的焦点均未改变，且目标仍可用才恢复原焦点；用户切到文档 B 后不抢回 A，切到其它应用后也不强制抢回焦点。

## 展示、匹配与限额

输入框最多接受 256 个字符。分类栏可直接切换全部、功能、设置、模板、流程节点、工具和外部搜索。内部分类键依次为 `null`、`Commands`、`Settings`、`Templates`、`FlowNodes`、`Tools`、`External`。结果按行显示名称、菜单或设置路径、模板类型或流程归属，以及当前快捷键。名称与位置按原文高亮，选中项的说明在底部显示。

- 上下键选择，Enter 执行，单击结果也可执行，长按 Enter 不重复提交。单击分类后焦点回到输入框。键盘焦点位于分类栏时可用方向键切换，Enter 回到输入框。Esc 或标题栏关闭按钮关闭窗口。
- 空输入框即使聚焦也显示当前分类的提示。输入法开始组词时先隐藏提示，组合期间交给输入法处理选词、Enter 和 Esc。
- 空输入不查询动态来源或生成外部启动项。“全部”首页先列本次会话仍可执行的最近使用，再列至多 8 个可用的常用入口。`SearchHome` 按真实菜单 ID 在来源截断前提升流程模板管理、设备控制、设备配置、POI、打开文件、日志等入口。两组都为空时才展示可用的静态目录样例。最近使用只记成功返回的动作 ID，最多 10 项，不存查询文字，不持久化。其他分类可直接浏览静态结果，流程节点和外部搜索需要输入关键词。
- 非空输入默认 120 ms 防抖。开始新查询立即清空旧结果及选择接纳状态；查询版本与取消令牌共同阻止旧请求晚返回覆盖新结果，关闭也会失效所有待接纳结果。
- 加载、无结果、部分来源失败和查询失败有不同状态。不可执行项标记为不可用。默认选中首个可执行本地结果。“全部”中只有外部结果时不预选，直接按 Enter 不启动外部程序。可按 ↓ 选择、单击，或切到外部搜索分类再按 Enter。

`SearchQuery.MatchAndRank` 按空白拆词，静态候选须覆盖所有词，可跨名称、说明、别名、分类、快捷键和原 `GuidId` 命中。匹配忽略大小写，优先完整标题、前缀和包含，其次为别名和说明等字段。完整组合键按当前各个绑定单独比对，`Ctrl+S`、`Ctrl + S` 和 `Ctrl S` 都能查找保存，避免把 `Ctrl+Shift+S` 当成同一快捷键。

标题和别名允许忽略内部空格、下划线、连字符和点号，保留数字之间的小数点。例如 `White51Test` 可找到 `White51_Test`，同序连续的多词标题有加权。最近使用只给已有匹配小幅加分。别名由提供者贡献，不自动生成拼音、分词或纠错。

动态 provider 已按自己索引匹配的条目不会因可见标题不含查询词而再次被排除，但仍参与统一相关度排序。外部启动项始终排在本地结果后；相同稳定身份只保留排序优先的一项，再按来源配额与总限额截取。

`QueryAsync` 默认最多展示 60 项，调用上限为 200；每个来源最多展示 20 项。静态目录每个来源最多物化 5000 项；动态调用要求至多 21 项，用额外一项判断截断，再参与来源限额。`IsTruncated` 表示存在目录、来源或总限额，不是精确的完整匹配总数。分类是结果过滤，不是保证相应其它 provider 不运行的调度隔离。

## 来源契约、身份与刷新

旧 `ISearch`、`ISearchProvider` 与 `IDynamicSearchProvider.Search(query, limit)` 保持兼容。可选 `ISearchMetadata` 提供 `Description`、`CategoryKey`、本地化 `Category`、`Aliases` 与 `ActionId`。`SearchMeta` 实现该接口并可填写 `Context` 表示菜单或设置路径。搜索、菜单和快捷键通过同一动作的 `ActionId` 关联说明和当前键位。

`SearchResultItem` 是显示快照，仍保留原始 `ISearch Source` 供执行；它不创建自己的业务命令。身份优先为 `action:{ActionId}`，其次为 `{SearchType}:{GuidId}`，最后为提供者 ID、类型和标题的组合。`SearchMeta.GuidId` 默认为 null，扩展应明确设置稳定 ID。无 ID 的后备身份随标题/语言变化，不适合跨语言持久引用。

`SearchManager` 根据 `AssemblyHandler.GetAssemblies()` 返回的实际程序集对象序列判断发现缓存是否失效。程序集类型加载、单个提供者构造/枚举失败按来源记录后继续；可恢复的 `ReflectionTypeLoadException` 保留成功加载的类型，枚举中途失败的提供者不发布半份目录。动态 provider 异常同样隔离，返回 `FailedSources`。provider 自己吞掉的错误无法由管理器凭空识别。

开始新的搜索窗口会话或关闭搜索设置后调用 `InvalidateCatalog()`，下次取候选重新枚举静态数据，但程序集未变化时不重复扫描类型。重复聚焦尚未关闭的窗口不刷新目录或重置查询。查询期间只过滤缓存目录，快捷键标签仍从当前运行时条目读取。旧 `GetISearches()` 保留显式刷新目录语义；`GetStaticResults(refresh: true)` 也能刷新。上游程序集视图本身是否刷新、新菜单类型是否进入菜单缓存，仍受各自[插件发现](../../02-developer-guide/plugin-development/overview.md)和[菜单](./menus.md)生命周期约束。

| 来源 | 当前范围与执行 |
| --- | --- |
| `MenuSearchProvider` | 取菜单 ID 过滤后的主窗口/Global 可见、非顶层条目；读取热键展示元数据，通常保留原 ICommand，包括 RoutedCommand。`MenuClose` 明确改用已有 `CloseDocumentCommand`，不依赖当前活动搜索窗口。隐藏过滤不是业务权限保证 |
| `StartupMaintenanceSearchProvider` | 主程序集提供的搜索专用静态目录，贡献“初始化向导”和“故障恢复”，不注册菜单或快捷键。名称、说明与中英文别名可检索；显示为高级维护，类型筛选仍属于 `Commands`，受 `EnableMenuIndex` 控制 |
| `SettingSearchProvider` | 从 `SettingEntryCatalog` 的页/行元数据构建目录，不读取配置属性值或构造自定义页面；选中后打开/激活设置窗口并定位稳定设置 ID，不直接修改设置 |
| `TemplateSearchProvider` | 枚举已注册模板的名称，身份包含注册键与名称；执行时重新解析当前注册并检查名称仍存在，然后打开模板入口 |
| `ThirdPartyAppSearchProvider` | 刷新工具目录，取已授权、已安装、名称非空的工具。除名称、分组和类别外，还可按 `ThirdPartyAppInfo.SearchAliases` 检索。例如输入“消息日志”可找到“Msg记录窗口”。执行沿用 `DoubleClickCommand`，安装与业务权限仍由工具模块负责 |
| `FlowNodeDynamicSearchProvider` | 查询本地版本侧车并复核当前流程版本；执行只打开流程编辑器并定位节点，不启动流程 |
| Everything / 浏览器 | 显式外部启动入口，不将外部检索结果返回或混入本地索引 |

设置结果通过 `SettingNavigation` 定位已有窗口，或创建设置窗口并在关闭后调用通用配置保存；定位细节和页面内查找范围归[设置框架](./settings.md)。新增设置搜索不赋予更改某项设置的权限，也不保证所有自定义页面内部控件都可逐项定位。

## 异步、线程归属与尚存限制

新来源可实现 `IAsyncSearchProvider.SearchAsync(query, limit, cancellationToken)`；同时实现同步/异步接口时，`QueryAsync` 优先异步版本。调用从 UI 上下文开始，等待保留上下文，并使用 `WaitAsync(token)` 让不配合取消的异步任务不能继续占住当前查询的等待。取消并不强行终止 provider 已经开始的 I/O 或副作用；提供者仍负责合作取消和资源生命周期。

旧静态/动态 provider 可能读取 WPF 控件、绑定集合或业务单例，管理器**不会用 `Task.Run` 把它们整体搬到后台线程**。旧动态 `Search` 仍同步执行，慢查询可阻塞 UI；UI 的防抖/版本门禁不等于已解决所有来源的响应时间。`SearchDynamic` 旧 API 只调用同步提供者，新的界面走 `QueryAsync`。当前没有统一超时、provider Dispose 或后台索引构建协议。

配置按结果 `SearchType` 过滤：Menu 受 `EnableMenuIndex` 控制，包含新的设置条目；File 受 `EnableTemplateIndex` 控制，包含模板和流程节点；ThirdPartyApp 受 `EnableThirdPartyAppIndex` 控制。其它类型不经该类型开关。过滤发生在来源运行后，不保证关闭某个类型就禁止其构造或查询副作用。

Flow 首次查询仍可能延迟初始化 `FlowCatalogProvider.Shared`，在应用数据目录以 ReadWriteCreate 创建 `Config/FlowCatalog.db` 并建表。SQLite 按转义后的整段查询匹配安全投影，不是任意脚本/payload 全文搜索；获取每个流程最新已索引 revision 后还会复核当前模板版本，过滤后不继续补足。因此空结果不是数据库健康或所有模板已索引的证明，见[Flow 模板和版本侧车](../engine-components/template-flow-chain.md)。

## 提交、焦点与外部副作用

初始化向导与故障恢复不通过枚举所有 `Window` 自动发现。`ColorVision/Recovery/StartupMaintenanceSearchProvider.cs` 只提供元数据与延迟执行委托：创建提供者、枚举候选和检查 `CanExecute` 都不构造维护窗口、不读取配置值、不检查更新或重启。搜索“向导／初始化／setup／wizard”或“恢复／修复／安全启动／recovery／repair”即可定位对应条目；稳定 ID 不随界面语言改变。

选中维护条目后检查宿主和管理员权限，直接在当前实例中以主窗口为 Owner 打开对应对话框，不弹重启确认，也不关闭工作区。运行期向导不执行首次初始化链，完成只关闭子窗口；恢复窗口返回也不退出应用。只有随后明确选择安全启动、临时跳过插件等动作时才走保存、取消与重启确认，具体边界见[架构运行时](../../03-architecture/overview/runtime.md)。搜索可见不是操作获准；打开向导不清空设置，打开恢复不自动修复。

`SearchControl.Open(commandTarget, commandOwner, isCommandContextCurrent)` 接收原内容目标、明确的业务宿主与可选上下文检查；独立窗口将自己的 `Owner` 作为业务宿主传入，不把搜索窗口误当成命令所属窗口。`SubmitSelection` 仅接纳当前已完成查询中的选中项，输入法组合期间不提交。所有命令执行前检查原宿主仍有效；RoutedCommand 还检查原目标未卸载、仍在原窗口、原先可见的内容未隐藏且 DataContext 未替换，并通过宿主回调确认活动文档未改变。文档切换只拒绝旧 RoutedCommand，不禁用无关的普通应用命令。不能据此检测一切业务对象内部变化，各 provider 仍需复核自己的有效性。

仅 `CloseDocumentCommand` 在没有原内容焦点时允许使用明确的业务宿主作为后备路由，仍检查原宿主和活动文档上下文，并在关闭搜索窗口后再次复核。其它 RoutedCommand 没有内容目标时保持不可执行，不退回新焦点或任意活动窗口。

执行前检查 `CanExecute`，关闭搜索窗口后再次检查可执行性和对应目标有效性，防止关闭事件改变命令上下文；RoutedCommand 显式使用原目标执行，焦点恢复须满足上述条件。同步异常由搜索入口记录并提示，失败不记为最近使用。ICommand 仍是同步协议：某个命令内部启动异步工作或静默拒绝时，正常返回不能证明业务完成；详见[Common 命令契约](./ColorVision.Common.md)。搜索不绕过业务已有确认，也没有为缺少业务鉴权的命令自动补齐授权体系。

外部入口只在非空查询、对应开关启用时生成，查询过程不会因此自动打开外部应用：

- Everything 还要求配置路径存在。候选捕获当时的路径和查询；执行前复核启用、路径未改变且文件仍存在。`ProcessStartInfo.ArgumentList` 将 `-s` 与整个查询作为两个独立参数，不再拼接不带转义的命令字符串。路径存在不证明程序身份可信。
- 浏览器候选捕获引擎和查询；执行前复核当前开关与引擎相同。Google/Baidu/Bing URL 对查询执行 `Uri.EscapeDataString`，未知枚举值回退 Google。选中后才交给 ShellExecute，可能联网；不采集外部搜索结果。

进程启动返回不证明搜索完成或后续网络成功。外部启动失败走统一同步异常提示。其它候选的副作用由自身 Command 决定，不能把外部入口“不自动启动”推广为所有 provider 查询都无副作用。

右下角“搜索设置”按应用内搜索和外部搜索分组，可选择 Everything 程序路径。`SearchSettingsWindow` 直接绑定活 `SearchConfig`，关闭不回滚，也不直接保存。下次打开搜索时按新的来源配置显示，持久化仍走[配置服务](./configuration.md)。

相机驱动、服务安装管理和历史版本的[本地安装包查找](./ColorVision.UI.Desktop.md#下载任务与文件保护)共用 Everything 开关和路径，可在后台启动客户端。安装包路径只返回给对应窗口，不进入应用搜索候选。

## 验证入口与边界

物理键盘、各输入法和键盘布局、窗口拖动、多显示器缩放与真实业务操作仍需在明确授权的隔离环境验收；不通过设备运行、删除数据或启动浏览器来顺带测试文档。
