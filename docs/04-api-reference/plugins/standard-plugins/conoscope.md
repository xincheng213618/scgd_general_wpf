---
knowledge_id: "plugins.conoscope"
knowledge_type: "topic"
status: "current"
summary: "Conoscope 的采集、CVCIE/校正 CVRAW 首屏与 XYZ 就绪、Polar 与三种 H/V 显示、Mat 与分析快照契约；按钮成功不代表文档加载完成。"
aliases: ["锥镜图像怎么看","Conoscope 依赖哪些 DLL","锥镜采集完成没有图像","Conoscope","VAM","H/V 坐标","Horizontal-Vertical Coordinates","笛卡尔角度坐标","North Polar","East Polar","HV North Polar","HV East Polar","ConoscopeCaptureWorkflow","ConoscopeFlowCaptureResult","ConoscopeCameraCaptureResult","ConoscopeDocument","ConoscopeDocumentChangeKind","ConoscopeView","ConoscopeViewState","ConoscopeImageHost","ConoscopeHorizontalVerticalProjection","ConoscopeAnalysisSession","MeasurementCaptureAlignment","ConoscopeConfigWindow","ConoscopeGlobalReferenceStore","FocusPoiTemplateRepository","CONOSCOPE_REAL_SAMPLE"]
code_paths: ["Plugins/Conoscope","Engine/cvColorVision/cvColorVision.csproj","Engine/ColorVision.Engine/Services/Devices/Camera/Local/CalibratedRawFileReader.cs","PluginProject.HostCopy.targets"]
related: ["plugins.index","plugins.capabilities","engine.file-io","flow.session","operations.camera","ui.configuration","plugins.getting-started","engine.native-bindings"]
---

# Conoscope 图像、采集与分析

Conoscope 用于 VAM/锥镜图像观察、关注点采样、色域和对比度计算与导出。包内 README 保留入口与运行前提。

## 入口与运行依赖

宿主 Tool 菜单的 `VAM` 打开 `ConoscopeWindow`。文件、ImageEditor 右键和采集入口统一调用 `ConoscopeDocument.CanOpenFile`，接受浮点 XYZ CVCIE 和带可重放 XYZ 校正参数的三通道 CVRAW。判断依据是文件内容，与当前显示通道无关。禁止把未校正 RGB 当作 XYZ。模块定位窗口，文档页独立刷新。

`manifest.json` 要求宿主至少 1.4.18.4，以固定工位模板来源。发布版本取 `Conoscope.csproj` 生成的 DLL `FileVersion`。Windows/x64 的 `net10.0-windows` WPF 运行依赖匹配的 Engine、ImageEditor、Solution、ColorVision/cvColorVision、OpenCV 和对应的供应商库。`CVCommCore.*` / `MQTTMessageLib.*` 兼容要求见 [cvColorVision 命名空间与程序集](../../engine-components/cvColorVision.md#命名空间与程序集)。

主页无文档时保留打开、型号和观察相机，工作区显示“打开数据文件”和“前往采集”。隐藏空标签栏，采集、处理、分析和系统页仍可访问。按整个停靠布局（含浮动文档）判断是否为空，加载和切换中保持视图与导出分组。关闭最后一页返回开始页。采集期间禁用开始页入口并显示进度。保留 Ribbon 折叠选择。

数据来源与运行条件

| 来源 | 责任与前提 |
| --- | --- |
| 已有 CVCIE | 从本地文件读取内嵌通道；不要求相机硬件。文件格式、通道读取及版本限制见 [FileIO](../../engine-components/ColorVision.FileIO.md) |
| 已校正 CVRAW | 从原始像素及尾部保存的色度校正快照还原 XYZ；缓存命中时使用独立 RAW 副本，尚未落盘或仅缓存也可打开；不要求另存 CVCIE 或连接相机。只有匹配像素布局且 `CanReplay=true` 的三通道校正可用于完整分析 |
| Ribbon 测量采集 | `ConoscopeCaptureWorkflow` 调用 Engine Flow 或服务列表中的 `DeviceCamera`，需要对应模板/设备服务与结果记录 |
| MVS 观察相机 | `MVSViewManager`、`MvsCaptureSession` 和观察窗口管理预览/光栅；另需海康驱动及 `MvCameraControl.dll`，不是 Engine 测量相机的替代实现 |

打开本地文件不授权触发设备；Flow、相机采集、数据库保存和导出分别需要相应权限及现场授权。菜单出现、驱动存在或观察画面正常不证明 Engine 测量链可用。

### MVS 观察相机

窗口打开时自动查找设备。默认仅列出 CS200，其他型号可在左下角“观察相机设置”取消筛选。选定设备后依次点“打开设备”和“开始采集”。连接期间锁定设备，修改筛选会在关闭设备后刷新列表。顶部箭头收起或展开控制面板，设置旁的图标切换状态栏。空画面也可以打开或拖入本地图像检查叠加。

测试区域按直径（mm）选择，新增直径保留四位小数，重复添加会选中已有项。删完全部直径后隐藏圆圈。圆心和尺寸系数属于设置页标出的当前型号，编辑后按回车或离开输入框即可更新预览。圆的像素直径等于毫米直径除以尺寸系数（mm/px）。像素格式在下次打开设备时生效。

打开设备时，插件关闭各可用触发选择器的触发并读回确认连续采集，无法确认时关闭设备并显示错误。预览按实际收到的像素格式显示，设置的格式被相机拒绝时仍可使用相机当前格式。状态栏帧率来自相机的 `ResultingFrameRate`，图像数在实时预览接受帧后更新。空画面可用反馈日志中的触发设置、首帧、收帧错误及像素转换错误定位。

## 采集完成、文件发现与打开不是一个信号

`ConoscopeWindow` 的按钮通过 `ConoscopeCaptureWorkflow` 执行业务，再尝试打开结果。进度按钮的默认预期时间为 `20000ms`，是显示估计，不是执行超时。

| 阶段 | 当前判据 | 不代表什么 |
| --- | --- | --- |
| Flow 返回 | `FlowEngineManager.RunFlowAsync(flowTemplate)` 返回的 `FlowRunFinalizedData.Succeeded` 为真才查询测量文件。仅警告时可继续，必需后处理失败时显示原因并结束 | 仍需核对文件、显示和设备状态 |
| 相机回包 | 等待 `MsgRecordState.Success / Fail / Timeout`，只有 `Success` 继续找文件 | 不代表文件已经落地或本地可读 |
| 找到文件 | `HasFile` 表示得到非空路径；查找器接受通过头部/校正能力检查的 CVCIE 或校正 CVRAW | 不证明三个通道已完整加载或最终渲染成功 |
| 窗口操作成功 | 业务成功且有文件时调用 `OpenConoscope`，然后将按钮操作标为成功 | 不等待文档首屏或完整 XYZ 加载 |
| 文档/显示 | 由下节事件、数据状态和 View 渲染另行完成 | 与 Flow/消息状态、按钮计时结果不同 |

Flow 路径用返回结果的 `EngineResult.SerialNumber` 查询本次批次，找不到时不使用其它批次的结果。有效批次下最多查询结果10轮，每次未找到后等待300ms；只在本批次成功的图像记录中按 `Id` 倒序查找第一个可用测量文件。“光谱参考校正”在 CVRAW 矩阵写回成功后追加图像记录，因此放在流程末端时会优先打开修正后的 RAW，不再选到较早的相机结果。相机路径最多查询8轮，每次未找到后等待300ms：从当前 `MsgReturn.Data.MasterId` 查结果，整数读取失败返回0；两条链都按 `FileUrl`、`RawFile` 顺序查找；CVRAW 先检查进程内文件缓存，命中即可使用，未命中才检查磁盘，不负责下载远端 URL。

`CaptureCameraAsync` 按相机配置选择单曝光或 R/G/B 三曝光，传入选中的标定参数，以及 ID 为 `-1` 的自动曝光/JSON 模板参数。它复用的是 [Engine 相机契约](../../../01-user-guide/devices/camera.md)，Flow 执行另见 [FlowExecutionSession](../../../01-user-guide/workflow/execution.md)。

`WaitForMsgRecordAsync` 订阅状态事件后再次检查状态以缩小漏接终态的窗口，完成后退订；本层没有独立超时或取消参数，等待仍依赖上游进入三种终态。文件查询轮数也不包含之前的 Flow/消息等待时间。窗口关闭后的 `disposed` 检查可阻止继续打开结果，但不是对在途 Flow/相机请求的取消或设备停止确认。

## 文档加载、Y-first 例外与 Mat 所有权

`ConoscopeView.OpenConoscope` 清理当前显示和关注点后，在 View 的 Dispatcher 上启动 `ConoscopeDocument.OpenAsync`。打开和重试都异步读取，在 UI 线程提交首屏和加载状态。Document 新请求会取消旧请求并先释放原文档数据；失败不会自动恢复上一张图。

| OpenAsync 路径 | 提交与事件 |
| --- | --- |
| 无需联合预处理 | 读取或从 RAW 还原 Y，完成适用的单通道处理后提交 Y，发布 `InitialDisplayReady`；随后顺序加载 X、Z并补齐，发布 `DeferredChannelsReady` |
| `applyPreprocess && DustRemovalEnabled` | 先读 Y 但不发布首屏；读取 X/Z并联合预处理后一次提交 XYZ，只发布 `InitialDisplayReady` |
| 首屏前失败 | 通过 `LoadFailed(exception, initialDisplayCompleted: false)` 报告，View 显示打开错误 |
| Y 首屏已提交、后续 X/Z失败 | 保留已提交 Y，状态栏显示“仅 Y 可用”及重新加载入口，悬停可看错误原因；完整 XYZ 能力仍未就绪 |

`InitialDisplayReady` 表示对应数据已提交，不证明 WPF 渲染成功。View 收到该事件才调用 `RefreshDisplayedImage`；渲染异常另记录日志并提示。Document 对 `Changed` / `LoadFailed` / `LoadStateChanged` 逐订阅者隔离异常。状态栏跟随活动文档显示加载过程及失败状态。`RetryLoadAsync` 仅在失败且无在途加载时生效，保留打开时的处理参数并重读全部通道，避免将旧 Y 与磁盘上已修复或替换文件的新 X/Z 混合。重试会重置当前预览和关注点；已捕获曲线快照保留，成功后清除错误状态。加载内部捕获取消和一般异常，因此等待 `OpenAsync` Task 正常返回也不证明成功；调用方应结合事件及 `HasDisplayData / HasXyzData`，不能等待一个所有路径都会发出的 `DeferredChannelsReady`。

资源约束属于 Document，而不是窗口状态：

- 每个 Document 通过加载信号量串行处理异步打开请求；提交同时校验取消源身份、加载版本和取消状态，过期请求不能接管当前 Mat。它不是跨标签页的全局加载锁。
- X/Y/Z 的替换与释放由 Document 负责；View 借用引用，不另存一套生命周期。未成功提交的候选由创建路径释放。
- 联合预处理的后台委托接管 Y 后，不把令牌传给 `Task.Run` 的调度参数，保证即使调度前取消也进入委托的清理路径；工作内部仍检查取消。
- `Reload` 同步从同一源快照读取 XYZ。应用预处理和恢复原图都在候选通道上执行非正值 clamp，再按需滤波或除尘。成功后统一提交 XYZ、曝光与处理描述，失败时保留当前图像，可重新点击应用。手动重载的曝光随所读文件更新。异步打开及其重试优先使用调用者显式传入的曝光。
- `DataVersion` 随数据变化递增；ImageCenter 色差参考随数据版本失效，避免曲线/导出逐点重复扫描同一参考 ROI。

CVCIE 复用 FileIO 解析版本 1 至 3 的文件头，校验有效载荷长度，并将至少三通道的 32 位浮点文件中前三个内嵌测量平面按 64 位偏移分块读入自有 Mat。v2 文件的单平面可超过 2 GiB，仍需足够的内存容纳完整平面。分阶段加载在可校验文件身份的卷上读完 Y 后释放句柄。读取 X/Z 前在新打开的句柄上核对文件身份、变更时间和长度，随后从同一只读句柄读取两个平面。换源或修改后核对失败时保留 Y 并报告加载失败，重试会重读全部通道。无法可靠核对身份的卷、联合预处理和同步重载均使用同一只读句柄完成读取。

CVRAW 通过 Engine 的 `CalibratedRawFileReader` 读取原始像素，以文件尾部 `colorvision.calibration.color` 快照调用原生校正还原 32 位浮点 XYZ。校正与曝光均来自文件快照，加载过程保留源文件。一次加载共用同一像素和校正快照，完成或取消后释放，防止 Y 与 X/Z 来自不同版本。缺失、损坏、布局不匹配、不可重放或仅单通道亮度的校正拒绝用于 Conoscope。底层格式与读取限制见 [FileIO](../../engine-components/ColorVision.FileIO.md)。

分阶段加载先计算 Y。支持 `TryReadXzMats` 和 `M_TransformRawColorXZV1` 时，Document 随后用一次原生调用将 X/Z 写入两张自有 Mat，再按配置执行非正值 clamp 和预处理。缺少成对接口时继续依次读取 X、处理 X、读取 Z。支持直接输出的宿主将校正结果写入自有 Mat，更旧的宿主读取浮点字节平面并复制到 Mat。原生调用前后检查取消，进行中的 X/Z 调用结束后响应取消。

支持轻量检查的宿主先验证 CVRAW 文件头、校正快照和像素长度。正式加载时映射文件，或让原生校正直接读取同一份连续缓存像素。加载过程中清理缓存会停止命中该快照，像素在文档归还后释放。释放统计只计当时已释放的字节。旧宿主继续使用原有的打开检查。

## 视图状态、通道能力与轻量 Host

| 改动位置 | 状态归属与边界 |
| --- | --- |
| `ConoscopeWindow` | 管理文档和曲线会话。无活动页时禁用文档操作。 |
| `ConoscopeRibbonState` | 只绑定活动页，切页退订。参考角和自定义 u′v′ 只回写编辑过的数值。 |
| `ConoscopeView` | 协调单文档交互。`ConoscopeViewState` 保存通道、伪彩、预处理、参考、坐标和能力。 |
| `ConoscopeViewport` | 持有预览映射和掩膜，浮层与 CIE 共用一次反查。关闭范围限制即释放掩膜。 |
| `ConoscopeDocument` | 持有 XYZ，按 `DataVersion` 缓存图像中心半径 25 px 内逐像素 u′v′ 的均值。 |
| `ConoscopeReferenceSection` | 按源几何采样。直径取整像素长度，圆周取 0° 至 359°，固定 H/V 用双线性插值。 |
| `ConoscopeReferencePlotPanel` | 绘图、主题刷新和快照共享同一份 `ConoscopeReferenceSeries` 的位置、数值、通道和来源，不持有文档或 Mat。 |

`ConoscopeDocumentLayout` 遍历完整停靠树，包括分栏和浮动窗口。激活与插入使用所属面板，重复打开按文档标识定位。移动和取消关闭保留 View，`Closed` 时释放，退出时释放全部。AvalonDock 优先用共享主题，旧宿主可回退。

本页投影选择、关注点工具和色阶悬浮于图像。Ribbon 按任务分组，可横滚、收起和点页签展开。图标见 `Presentation/ConoscopeIcons.xaml`。参考图按 `ConoscopePlotTheme` 换色并保留直角图缩放。主题事件向原发布者退订。

坐标网格默认使用半透明浅灰细线、12 DIP 白色描边标注和珊瑚色参考线，标注随缩放保持屏幕字号，并约束在图像边界内。已有型号保存的字号、线宽与显示开关继续生效；默认外观调整不覆盖用户配置。


`ConoscopeChannels` 在单次操作内借用数据，统一校验显示、曲线和导出。Y 只需亮度，Contrast 还需同尺寸参考 Y，X/Z/CIE 和色差需完整 XYZ，色差还需有效参考点或同尺寸 U/V。不得用 Y 替代衍生结果。方位和极角导出沿用显示通道。高级导出按界面顺序取勾选通道，选完路径复核。

`ConoscopeImageHost` 首显和切投影时适应视场，换通道保留缩放和平移。`ConoscopeFocusToolbar` 在各投影都能适应视场，仅 Polar 可编辑关注点。编辑时按 Ctrl 拖动平移，浏览时直接拖动。`FocusCircleEditor` 管绘图与边界。

- `ResetDocument` 清空关注点、工具和模板选择。`ReplaceDisplayedImage` 换通道或伪彩时保留这些状态。
- Host 幂等释放绘图、鼠标资源并退订。Window 退订配置、参考、服务、主题事件并释放所有 View。
- 缩放、鼠标捕获和绘图留在 WPF。按状态归属提取组件，避免用 partial 共享可变字段。

测量读取当前 XYZ，包含已应用的预处理。伪彩和缩放仅用于显示。

## Polar 与三种 H/V 图像坐标

左上角可选 `Polar`、`H/V`、`North Polar`、`East Polar`，选择仅对当前页生效。后三者是三种 Horizontal-Vertical 投影，`H/V` 对应 EZCom 手册的 Azimuthal。投影要求半视场在 (0°, 90°) 内。90° 型号保留实际角度，回到 Polar 并停用投影选择，固定 H/V 恢复方位线。

极坐标图启用「显示文字」时，从圆心 `0°` 沿右侧半径标到型号最大极角。VA60 默认每 10° 标到 `60°`，空间不足时省略部分中间标签。极坐标网格默认使用黄色描线和深色轮廓。伪彩色条叠在图像视口右下方，给右侧 `0°` 方位标记留出空间。左图右键「截屏」可将当前视口保存为 PNG，包含可见的坐标刻度、参考线、关注点和伪彩色条。

`ConoscopeHorizontalVerticalProjection` 先把源极坐标写成方向分量 `x = sin(theta) cos(phi)`、`y = sin(theta) sin(phi)`、`z = cos(theta)`，再按目标系统计算 H/V；反算通过方向分量和 `atan2` 保留完整象限：

```text
H/V (Azimuthal): H = atan2(x, z), V = atan2(y, z)
North Polar:      H = atan2(x, z), V = asin(y)
East Polar:       H = asin(x),     V = atan2(y, z)

North inverse: x = cos(V) sin(H), y = sin(V),        z = cos(V) cos(H)
East inverse:  x = sin(H),        y = cos(H) sin(V), z = cos(H) cos(V)
theta = atan2(sqrt(x^2 + y^2), z), phi = atan2(y, x)
```

`theta <= MaxAngle` 有效，四角为黑。North 与 East 旋转顺序不同。按原图定伪彩范围，双线性生成边长最多 `2049px` 的方形预览。换通道、伪彩或参考线复用映射。换坐标、文件或关闭时释放旧映射。改变视场、直径或系数时，即使未限范围也同步刷新投影与探针。

源图任一边达到 `32767px` 时，H/V 预览按需分块，将反向映射转换为源图局部视图的坐标，继续使用 OpenCV 双线性取样。无效区域和越界邻点按黑色处理，额外图像分配仅随预览尺寸增长。

三种投影网格的横轴均为 H、纵轴均为 V。鼠标悬停先按当前系统从 H/V 位置反算源图坐标，再读取 Document 当前 XYZ，并同时显示系统名、H/V 与极角/方位角；右侧方位直径和极角圆周参考曲线仍在源 Polar 数据上采样，叠加到图上的参考线按当前系统的角度关系弯曲。

在任一 H/V 投影中，主页参考模式还提供 H、V：**固定 H 是竖线，沿 V 采样；固定 V 是横线，沿 H 采样**。可输入固定角度，或启用参考交互后在图像有效域内点击、拖动。切回 Polar 时恢复方位线，保留分别记录的方位角、极角及 H/V 值，不把固定角度偷换为另一种坐标。固定角输入限制在 `[-MaxAngle, MaxAngle]`，非有限输入不改变当前值。固定 H/V 曲线用直角坐标绘制，极坐标曲线显示按钮禁用。

`ConoscopeHorizontalVerticalCrossSection` 为实时曲线、快照和 CSV 反算全分辨率 Polar 坐标。XYZ 和参考图分别双线性插值后再求色差或对比度。实时步长 `0.1°`，从 `-MaxAngle` 到 `+MaxAngle`，保留末端点，必要时缩短最后一段。极角超限、越界或所需值非有限时保留 `NaN` 断口。

固定 H/V 的“导出当前”沿用步长、小数位与元数据选项，独立输出 `H (degrees),V (degrees),Value,Valid,SourceX,SourceY`；`Valid` 同时要求几何有效及通道结果有限。元数据包含源文件名、型号、投影、固定坐标、通道、单位、步长、插值方式、源几何、数据版本、实际加载/预处理参数及参考来源。它与历史方位/极角导出为不同契约。

右上角保留按钮冻结曲线，列表支持命名、勾选、比较、删除和 CSV 导出。`ConoscopeCurveSnapshot` 复制数组与元信息，不保留 Mat 或回调。仅叠加与选中快照横轴含义、投影定义和单位兼容的曲线，提示不兼容数量。方位直径与圆周始终使用源 Polar 横轴。快照 CSV 按 `R` 精度写原值，当前截线按选定步长重采样并保留指定小数位。

所有文档共享快照。关闭快照窗口仅隐藏，关闭全部源文档后仍可从主页访问。退出工作区时可保存、放弃或取消。完整路径区分同名来源，恢复时不读取源文件。

打开 CVCIE 或校正 CVRAW 后，选择“分析 → 亮度角分布”，在参数窗口选择物理量和可选填充区域，再点“生成对比曲线”。每次打开参数窗口默认亮度、镜像关闭；取消不提交任何设置或曲线，也不更改全局配置。默认向上述工作区追加 φ=0°、45°、90°、135° 四条方位直径截线及 360° 方位平均，选中平均曲线。分析始终读取提交参数时已加载的源 Y 缓冲（包含当时已应用的预处理），不依赖当前显示通道或预览投影；源中心、像素/度系数和型号视场随请求冻结。`ConoscopeAngularSnapshots` 仅保留源 Y 的 OpenCV 头引用，不克隆整幅图；切换、重新处理或关闭源文档不改变已发起的分析。分析期间再次点击入口可取消，取消不追加部分结果。此入口要求半视场在 (0°, 90°]；采样采用双线性插值，径向步长 0.1°，包括 0° 和精确视场端点。历史参考曲线和方位/极角导出的最近像素规则保持原样，所以新截线与旧导出之间不保证逐点相等。

360° 方位平均对每个非零半径按 1° 方位步长取 360 个样本，中心仅取一次；它不是四条截线的平均，也不是光通量积分。任一采样位置（开启镜像后使用对应参考位置）超出源图或插值邻域缺测，该半径保留 NaN，禁止边缘复制或只对剩余方位取平均。平均曲线在正负入射角上对称展示，这种显示不等于镜像填充。曲线元信息记录分析版本、源几何、采样规则、曝光与加载/预处理参数；同一请求内全部曲线共享捕获时间及来源路径。

“估算发光强度（cd）”使用 `Iv = Lv × A × cosθ`，假设平面发光区域内亮度近似均匀；θ 为源 Polar 入射角，使用当前 Y 亮度而非显示通道。支持圆形发光区域直径（mm，`A = π × (d/2000)²` m²）或直接面积（mm²，乘 `10⁻⁶` 转 m²）。尺寸必须有限、正数且换算面积不溢出/下溢；这里的尺寸是实际有效发光区域，不是角度图中的亮斑尺寸，也不是仪器响应校正系数。90° 端点投影因子明确为 0，缺测仍为 NaN。固定面积缩放只改变绝对强度，在峰值归一化后抵消；cos 因子改变曲线形状和 FWHM。强度快照以 `Iv` / `cd` 标识，与 `Y` / `cd/m²` 快照分开比较。

“启用遮挡区域镜像填充”支持上→下、下→上、左→右、右→左；箭头起点为参考侧，终点为替换侧。在源亮度缩略预览的目标侧拖动框选，或输入 θx/θy 矩形范围（源 Polar 平面中向右/向上为正，单位度）；默认整个目标半区，矩形须位于该半区并与圆形视场相交。橙色标记将替换的范围，蓝色虚线标记镜像参考范围；预览始终保留未填充源亮度。分析只对目标矩形与圆形视场内的射线反射采样坐标，不替换对称轴，不串联填充结果，不凭低亮度自动判断遮挡。参考位置无效则保持缺测，不回退到被遮挡值。填充基于对称假设，属于估算；开启时同时追加所选物理量的五条未填充曲线和五条镜像估算曲线，先填充采样再换算强度并计算平均，默认选中镜像平均曲线。所有派生计算不写源 Mat、源文件或原有测量；关闭选项保持默认数值采样契约。快照名称、说明、CSV 和版本 1 会话保留物理量、发光尺寸、公式、填充方向与角度范围；元信息还记录有效镜像/参考缺测射线样本数（平均曲线计完整方位采样，正负显示不重复计数）。

亮度入射角曲线（Y、cd/m²，方位直径或固定 H/V）和估算发光强度曲线（Iv、cd）显示峰值角与半高全宽 FWHM；圆周、色度和对比度曲线不计算此指标。峰值取最高有限正采样值，同高时先取最接近 0° 者，再取较小角度；不扣除基线，向两侧找包围该峰的最近 50% 交点并线性插值。选中曲线的分析参数与有效半高交点在图上方说明，交点在图中标记；缺测截断交点搜索，缺少任一交点时显示不可用及原因，多半高区域提示仅代表所选主瓣。勾选“按各曲线峰值归一化（仅显示）”可比较各自除以正峰值后的形状，没有有效正峰值的曲线跳过并提示；各快照、CSV 数值及会话文件不变，归一化开关不写入会话。

“保存会话”写入版本 1 的 `.conocurves` JSON 文件，保留名称、来源、捕获 UTC 时间、投影与横轴语义、通道、单位、处理元信息、完整精度位置/数值、勾选、颜色与当前选择。非有限数值以 JSON `null` 保存为断口，恢复为 NaN。“导入会话”先验证整份文件，再追加到当前列表，不覆盖现有曲线；重启后可从主页手动导入，不自动加载上次会话。文件上限 128 MiB、每个会话合计最多 2,000,000 个采样值，避免无界反序列化；未知版本、缺失关键字段和不等长数组会拒绝导入。保存使用同目录临时文件，成功后才替换目标。

Manual EZCom Software 第 109/111 页按线条横竖命名 Marker，第 110/112 页按固定角度命名截线；第 52 页描述跟踪，第 122–123 页明确是 VT 比较。通用命名快照是本产品的扩展，不应把这些手册章节解读成完整的通用快照生命周期定义。

边界如下：

- 三种 H/V 模式均不转换圆形关注点。存在关注点时拒绝切换，进入任一投影模式后关注点工具栏禁用；返回 Polar 后恢复。
- 现有方位、极角和高级导出仍是源 Polar 数据语义；固定 H/V 仅提供当前一条截线导出，没有 H/V 全栅格导出。
- 3D 视图仍使用源通道与 Polar 圆形掩膜，不把 H/V 预览当测量数据输入。

`ConoscopeSourceGeometry` 固定型号、源图中心、半视场与像素/度。`ConoscopeView.CreateExportContext` 供同步采样，矩阵、圆周和直径导出均使用源 Polar 几何。逗号分隔 CSV 的数字用 `InvariantCulture`，字段名、顺序和精度保持兼容。

方位和极角矩阵只存两个角度轴与文件缓冲，按角度累加和端点容差逐行取最近像素，以指定精度写 CSV。矩阵和当前截线步长默认 1°，最小 0.1°。旧配置过小取下限，非有限值取默认值，保留旧字段。直接调用导出服务拒绝过小步长。VA60 方位和径向均为 0.1° 时共 2,161,800 个值。快照保留捕获位置。高级导出可只选截面，极角不得超出当前半视场。`ConoscopeExportPlan` 固定通道、步长和精度，预览与写入共用文件名规则和采样数量，文件大小为估计值。

`ConoscopeDocumentExport` 和角分布分析在对话框返回后用 `ConoscopeMeasurementSelection` 核对图像、几何与所需参考。换图或重新处理会停止操作，补齐 X/Z 可继续。`ConoscopeExportSource` 在 UI 线程保留 XYZ 和参考图的 OpenCV 头引用。更新通道须替换 Mat。`ConoscopeExportBatch` 在后台串行写入批内文件并释放引用，不依赖 UI 回调。超过 1.5 秒显示进度，仅暂停所属工作区输入。成功自动关闭，失败或取消显示完成数，关闭工作区会取消导出。矩阵、截线及分析 CSV 由 `ConoscopeAtomicFile` 写同目录临时文件，成功才替换。

使用两个实际源文档捕获兼容曲线，关闭源文档后保存会话，再重建窗口导入并核对名称、勾选和比较结果。使用受控样本测量最小步长全量导出和多通道批次的磁盘耗时，并检查取消时既有目标文件是否保留。

- 几何精度仍受当前型号的中心、`MaxAngle` 与线性像素/度系数约束；CVCIE 文件本身没有在此层提供独立镜头畸变标定时，H/V 变换不能替代现场标定。

在实际样本中检查 H 竖线、V 横线、曲线跟踪、三投影切换、Polar 回退及快照窗口关闭重开。

亮度角分布验收需使用已确认型号和校正条件的样本，核对现场标定、遮挡区域、几何参数和真机采集。现场样本和验收输出留在独立目录。

## 配置 working copy、参考与持久化

`ConoscopeConfig` 存全局默认和型号配置。`ConoscopeSettingsEdit` 的草稿供窗口编辑和恢复默认，含 H/V 参考角。取消丢弃草稿。文档保留当前参考位置，结束关注点编辑后按型号的“启用交互”设置恢复参考线交互。

“应用并保存”检查输入并合入最新的 ND 绑定、参考和高级导出配置。`ConoscopeConfigPersistence` 调用 `ConfigHandler.TrySaveAndPublish`，写盘成功再更新活对象。写入失败可重试，已落盘却应用失败则提示重开程序核对。窗口的单独保存按钮依次写插件、窗口和 Flow 配置，后项失败不撤销前项。见[配置持久化](../../ui-components/configuration.md)。

`ConoscopeProcessingRibbonState` 在回车或失焦时只提交编辑过的滤波字段。窗口合并调度预处理和显示默认值的更新。XYZ 就绪后可重新应用到当前文档，执行前读取最新默认值。

`ConoscopeGlobalReferenceStore` 持有色差 U/V 与黑白场 Y。`ConoscopeReferenceUpdate` 将新矩阵写入独立 v1 文件，U/V 使用同一编号。配置写入成功才切换内存并通知。清除也先保存配置，只清理插件目录内同类旧编号文件。历史自定义路径只读。加载跳过损坏文件及编号冲突的 U/V。异常退出可能遗留未引用的文件。

## 关注点模板与分析快照

`ConoscopeFocusPoints` 通过 `FocusPointSampler` 临时借用 XYZ，选中读数、计算与记录共用 `FocusPointMeasurementService`。椭圆 POI 按横向半径取圆形均值，工具栏会提示。

`FocusPoiTemplateRepository` 展开列表才读库。Engine `PoiTemplateStorage` 按工位保存，SQLite 保留小数，MySQL 在同一事务写主表和整数点位，断线不改存本地。覆盖前核对原点集，过期时停止。含非圆形点、动态配置或画布尺寸不符时，只能另存圆形副本。保存成功后若刷新失败，重开列表核对。

`ConoscopeCapturePanel` 持有工作区 `ConoscopeAnalysisSession`。仅 Y 时可编辑和保存模板，XYZ 就绪且有点才可计算和记录。R/G/B 或白/黑每次记录须全部点成功，失败提示沿用的旧来源。关图后仍可计算或清空，换图、移动或预处理后需重新记录。`ConoscopeFocusPointEdit` 提交时只写改动项，改名或移动保留椭圆双轴。显式改半径按圆处理，再约束圆心。

`CanComputeGamut` 检查 R/G/B 和标准，`CanComputeContrast` 检查白/黑。`MeasurementCaptureAlignment.Align` 按以下规则配对。

- 点名同时用作 `Key` 和 `Name`，区分大小写，不比较坐标。同一记录内重名会阻止记录和计算。
- 多点取第一份多点记录顺序下的键交集。部分匹配时列出遗漏名称。无交集且等长时按顺序配对，否则报错。
- 全为单点时直接配成一组。混合时单点值用于每组。结果窗口提示顺序配对和单点复用。

色域为样本 RGB 色度三角形面积除以标准面积乘 100。对比度为白场亮度除以黑场亮度，黑场须大于 0。计算异常返回空结果和错误文本。

结果窗口提供汇总、单点与 CSV。关注点标签独立于源路径，名称含斜杠时也完整显示。变更字段须同步核对模型、窗口和 CSV。

## 本地构建、宿主复制与发布

普通构建写本地产物。从仓库根目录使用 PowerShell。

```powershell
dotnet build .\Plugins\Conoscope\Conoscope.csproj -c Release -p:Platform=x64
```

上述项目直接构建在未提供有效 `SolutionDir` 时通常只保留项目输出；一旦该属性有效，两个独立 target 会写宿主：

| target | 当前副作用 |
| --- | --- |
| 导入的 `PluginProject.HostCopy.targets / PostBuild` | 把本次主 DLL及存在的 manifest、README、CHANGELOG同步复制到宿主 Debug和Release的 `Plugins/Conoscope/`，不是只写当前配置 |
| `Conoscope.csproj / CopyHostProjectReferences` | 从 `ReferenceCopyLocalPaths` 筛选顶层 ProjectReference DLL（排除资源程序集），将其及存在的 PDB复制到两套宿主根目录，`SkipUnchangedFiles=true` |

目录根为 `ColorVision/bin/x64/Debug/net10.0-windows/` 与 `ColorVision/bin/x64/Release/net10.0-windows/`。这会更新宿主依赖，不是完全隔离的插件构建；复制文件存在也不是完整运行依赖或交付已经验证。通用插件产物、manifest和安装边界见[插件产物与交付](../../../02-developer-guide/plugin-development/getting-started.md)。

只有用户明确要求发布 Conoscope 时才执行：

```powershell
.\Scripts\package_plugin.bat Conoscope
```

wrapper 会构建、校验、上传并清理本地 `.cvxp`；不把它当本地验证命令，不使用 `--no-upload`。构建成功不代表发布成功；退出结果、远端版本与可下载包属于另一层交付证据。包内 README保留平台/依赖和风险，完整正文需要匹配版本的源码仓库。

## 测试范围与验证缺口

真实样本只读。`CONOSCOPE_RAW_SAMPLE` 指向带校正的 CVRAW，`CONOSCOPE_REAL_SAMPLE` 指向 CVCIE。未设置 `CONOSCOPE_RAW_SAMPLE` 时跳过真实 CVRAW 校验。设置 `CONOSCOPE_ANALYSIS_OUTPUT` 后，该校验会在指定目录写入 `raw-validation.json`。现场另验镜头标定、交互、Flow 批次回退、相机与文件时序、灰尘预处理及保存失败、驱动释放和峰值工作集。
