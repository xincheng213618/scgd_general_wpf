---
knowledge_id: "ui.status-bar"
knowledge_type: "topic"
status: "current"
summary: "状态栏的插件发现、活动文档通知、绑定更新、控件重建和关闭生命周期；刷新不保证发现新provider，隐藏不等于保存偏好或停止采样。"
aliases: ["状态栏", "状态栏刷新", "状态栏排序", "隐藏状态栏", "活动文档状态", "状态栏控件", "StatusBarManager", "StatusBarControl", "StatusBarMeta", "IStatusBarProvider", "IStatusBarProviderUpdatable", "IActiveDocumentStatusProvider", "StatusBarItemsChanged", "StatusBarAlignment", "StatusBarActionType", "StatusBarType"]
code_paths: ["UI/ColorVision.UI/StatusBar", "UI/ColorVision.Common/Interfaces/StatusBar", "UI/ColorVision.UI/AssemblyHandler.cs", "ColorVision/MainWindow.xaml", "ColorVision/MainWindow.xaml.cs", "ColorVision/MainWindowConfig.cs", "UI/ColorVision.Solution/SolutionStatusBarProvider.cs", "UI/ColorVision.ImageEditor/ImageView.xaml.cs", "UI/ColorVision.Scheduler/SchedulerStatusBarProvider.cs", "Plugins/SystemMonitor/SystemMonitorIStatusBarProvider.cs"]
related: ["ui.framework", "ui.discovery", "ui.common", "ui.solution", "ui.image-editor", "ui.scheduler", "plugins.system-monitor", "operations.main-window"]
---

# 状态栏：发现、刷新与宿主生命周期

`UI/ColorVision.UI/StatusBar/` 把共享 `StatusBarMeta` 呈现到 WPF 宿主；接口位于 `UI/ColorVision.Common/Interfaces/StatusBar/`。它负责发现、组合和显示，不负责证明设备、调度或后台业务已经完成。菜单、搜索和状态栏虽然都能执行命令，但各自的检查和生命周期不同。

主窗口首次渲染后通过后台优先级 dispatcher 调用 `StatusBarManager.Init(StatusBarGrid, MainWindowTarget)`；停靠管理器的 ActiveContentChanged 则把当前 ActiveContent 原对象交给 `OnActiveDocumentChanged`。窗口已经出现不代表状态栏已装配完成。

## provider 与宿主的发现、复用

每次 `Init` 清空传入的 Grid 并创建独立的 StatusBarControl。按控件实例弱登记，TargetName 仅用于筛选。相同目标的多个窗口可以并存。控件卸载、原位替换或所属窗口关闭时解除登记，重新加载时重新加入。

`Init`、重新挂载和 `RefreshAll` 在发现目录版本变化后重新核对 `IStatusBarProvider`。复用原有实例和事件订阅，仅为新增且具备公共无参构造的具体类型创建实例。离开发现视图的实例退订事件并按需 Dispose。单个提供者初始化失败会记入日志，不阻止其他类型。

每个宿主分别调用提供者获取 metadata，并按控件当前 TargetName 精确匹配或接收 Global 项。Global 不会为窗口自动添加状态栏。修改 TargetName 后可调用 `RefreshAll` 重建显示。

provider 构造不保证无副作用。例如 `SchedulerStatusBarProvider` 构造时取得 QuartzSchedulerManager；后者读取配置/统计并创建 InitializationTask，详见[调度契约](./ColorVision.Scheduler.md)。仅为核对文档而启动主窗口或枚举全部 provider，不能视为纯只读检查。

## 三条更新路径

| 变化 | 当前处理 | 不应推导的保证 |
| --- | --- | --- |
| 已有项的 Source 属性变化 | 文本控件通过 OneWay 绑定读取 BindingName；是否更新取决于源对象的通知/绑定能力 | 不要求每次数值变化都重建 metadata，也不能只改普通 metadata 属性就期待控件通知 |
| 全局 provider 的项目集合变化 | `IStatusBarProviderUpdatable.StatusBarItemsChanged` 触发重取该 provider 的 metadata，删除旧项并添加新项 | 基础 IStatusBarProvider 没有集合刷新事件；已有实例被复用，不等于项目控件被复用 |
| 活动文档切换或其内容变化 | 切换先退订旧文档事件并删除旧上下文项；直接实现 IActiveDocumentStatusProvider 的新对象被订阅并投影 | 不自动在容器的子控件或 DataContext 中寻找接口，不为每个窗口保存独立活动文档 |

新 ActiveContent 不实现接口时，只清除上一份文档项目；实现接口时，项目送到所有 TargetName 匹配的宿主。manager 仅有一个 `_currentDocumentProvider`，不是每个宿主一个。当前文档事件要求 sender 为当前 provider；它重新取 metadata，不代表业务已执行完成。

`SolutionStatusBarProvider` 绑定工作区名称。`WorkspaceOpeningStatusBarProvider` 只在打开工作区期间显示“正在打开”，点击可查看路径并取消打开。操作结束后移除该项，保留工作区名称的显示设置。

`SystemMonitorIStatusBarProvider` 用配置变化事件增删项目，数值从 monitor 绑定读取。`ImageView` 在发布新图像、清除图像或连续帧尺寸及格式变化时刷新图像信息，状态栏只读取已发布的元数据快照。

公共 Init、AddItem、RemoveItem、RefreshAll、OnActiveDocumentChanged 由宿主在 UI 线程调用。两类项目变化事件在 UI 线程直接处理，来自后台线程时投递到应用 Dispatcher，执行前复核事件来源。

## 全量、增量和失败边界

`RefreshAll` 清空手工全局项，按需同步提供者，重新读取各宿主的 metadata。LoadItems 会重建显示容器和右键菜单，提供者复用不保证保留控件状态。

单个全局提供者的事件先完整读取新项，枚举失败时保留该宿主的旧显示。读取成功再移除旧项并添加新项。单个控件创建失败只跳过该项，不整体回滚。活动文档切换先去掉旧项，读取失败记录该文档类型并清空文档区。

`AddItem` 的手工全局项仅保留到下一次显式 `RefreshAll`。`RemoveItem` 只删当前集合和显示，不修改提供者定义，随后刷新可重新出现。

## 标识、顺序和显示字段

左侧、中间和右侧分别按 Order 升序。全量装载对同 Order 保留输入顺序，增量插入放在当前同 Order 项之后。中间区域使用两侧状态项之间的剩余宽度，居中显示当前文档信息。任务计划程序入口属于右侧常驻图标组，排在该组前面。

容器使用 `Id ?? Name ?? meta.GetHashCode().ToString()` 定位。建议提供稳定且唯一的 ID。同一控件中遇到重复 ID 时保留已添加项并记录来源目标。提供者增量刷新和文档切换仅移除本次贡献的 metadata 实例，避免误删同 ID 的其他项。显式 `RemoveItem(id)` 仍按 ID 作用于所有已注册宿主。

Name 用作右键菜单标题。`ContentFactory` 可为每个宿主创建独立的内容控件，自行处理点击和弹层；若提供 Source，则作为控件的 DataContext。普通显示容器取 Description 作为 Tooltip，Source 作为 DataContext，并按以下规则呈现。

| Type | 实际显示 |
| --- | --- |
| Text | BindingName 非空则绑定文本；否则使用非空 Description |
| Icon | 先 IconContent，再 IconResourceKey；均无则走 Text 回退 |
| IconText | 图标先资源键、再 IconContent；文字用 TextBindingName ?? BindingName，不自动用 Description 补正文 |

文字默认使用 `GlobalTextBrush`，可通过 `TextForegroundResourceKey` 指定随主题切换的画刷。ColorVision 主窗口的版本号使用 `CV.Text.WorkspaceMuted`，与相邻的工作区名称区分。装配时若系统已开启高对比度，则沿用默认文字色。

`StatusBarMeta` 的 BindingName 注释仍提到 Icon 的 IsChecked，但当前 Icon 呈现没有这种绑定。Source 可以共享。IconContent 若为 UIElement，提供者每次枚举应返回新的可挂载实例。控件拒绝把已挂载的控件或图标重复添加到另一个宿主。

## 隐藏与关闭不是资源释放

右键项目勾选只改该容器 Visibility，不回写 meta.IsVisible，也不调用配置保存。IsVisible 是创建容器时的初始值；刷新/重建可能使手工隐藏项重新出现，Id 注释中的“持久化可见性偏好”不是当前实现。

“Hide Status Bar”只折叠 StatusBarControl 自身；主窗口的 IsOpenStatusBar 绑定到外层 StatusBarGrid，是另一层状态。切换外层可见性不保证重置内层折叠，LoadItems 也不主动把已折叠控件恢复为可见。

这些显示操作不改 provider 配置，也不注销事件或停止采样。SystemMonitor 的“全部状态项关闭时不创建 monitor”特指其 IsShow* 配置全为 false，不能套用到右键隐藏或宿主 Grid 折叠；采样决策归[监控插件](../plugins/standard-plugins/system-monitor.md)。

控件卸载或窗口关闭会解除宿主登记。主窗口关闭时还会清空活动文档并退订其事件。全局提供者仍可供其他窗口使用，关闭某个窗口不会停止共享服务或设备。

## 点击、弹层与定时器

普通命令分支在 MouseLeftButtonDown 中先检查 `Command.CanExecute(e)`，再 `Execute(e)`，参数是鼠标事件而非 metadata/Source；没有统一捕获业务异常或等待异步任务。这与[搜索入口](./search.md)直接 Execute 的行为不同。

ActionType=Popup 且 factory 非空时走另一条分支：悬停两秒或点击可调用 PopupContentFactory，不检查 Command.CanExecute。factory 返回 null 则不显示，抛异常没有统一隔离。弹层可以带业务按钮，例如 Solution 的取消打开或打开 Explorer；不能把悬停工厂或点击视为纯状态读取。

弹层锚点 Unloaded 时停止锚点的悬停和离开计时器，关闭仍关联的弹层。悬停弹层自身还持有独立的延时关闭状态。

## 验证入口与缺口

主要实现是 `StatusBarManager.cs`、`StatusBarControl.xaml.cs` / `.xaml`；接口、metadata 与实际 provider 路径列在元数据中。修改某个 provider 时，同时核对该业务模块，而不是仅验证图标出现。


`StatusBarLifetimeTests` 使用隔离目录和合成提供者，覆盖同目标多窗口、关闭和重新挂载、后注册类型、重复项和异常。真实 Socket、调度服务与设备状态需按业务模块单独验证。
