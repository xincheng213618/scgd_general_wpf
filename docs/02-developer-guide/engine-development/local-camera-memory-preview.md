---
knowledge_id: "engine.camera-preview-plan"
knowledge_type: "decision"
status: "planned"
summary: "规划设备视图的内存预览模式、有界转换调度和降低复制成本，给出所有权与现场验收条件。"
aliases: ["本地相机内存预览设计", "设备视图预览调度验收", "设备级Preview Publisher", "LocalFrameImagePresenter", "latest-wins", "FullCie", "RAW预览行步长", "预览与校正并发"]
code_paths: ["Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalCameraNode.cs", "Engine/ColorVision.Engine/FlowProcessing/Nodes/LocalCalibrationNode.cs", "Engine/ColorVision.Engine/Services/Devices/Camera/Local/LocalFlowFrame.cs", "Engine/ColorVision.Engine/Services/Devices/Camera/Local/LocalCameraCaptureService.cs", "Engine/ColorVision.Engine/Services/Devices/Camera/Local/LocalFrameCalibrationService.cs", "Engine/ColorVision.Engine/Services/Devices/Camera/Views/ViewCamera.xaml.cs", "Engine/ColorVision.Engine/Services/Devices/Camera/CameraLocalWindow.xaml.cs", "Engine/FlowEngineLib/Base/CVStartCFC.cs", "Engine/FlowEngineLib/Base/FlowRuntimeResources.cs", "Engine/ColorVision.Engine/Media/CVRawOpen.cs", "Engine/ColorVision.Engine/Media/CvRawLayerController.cs", "Engine/ColorVision.Engine/Services/POI/PoiMeasurementService.cs", "UI/ColorVision.ImageEditor/ImageView.xaml.cs"]
related: ["engine.index", "operations.camera"]
---

# 设备视图内存预览设计（待实施）

本方案规划设备视图的独立 Preview Publisher、Off/Raw/FullCie 模式、可取消的后台转换及更少复制的呈现路径。这些功能仍待实施。当前取图、自动刷新及历史图像重开见[相机结果契约](../../01-user-guide/devices/camera.md#查询和显示相机结果)。

## 现有入口与设计缺口

当前 `LocalCameraNode` 经 `ResultMessageBus` 通知视图按 CVRAW 路径显示，配置了自动对焦时还会请求独立预览。L/BV 本地转发和手动采集也能使用 `LocalCameraPreview` 的独立快照。本地 Live 视频沿自己的[实时帧链](../../01-user-guide/devices/camera.md#本地视频与实时伪彩)运行。

独立预览目前先复制和转换，再把每台设备的最新待显示数据交给 Dispatcher。计划需在[现有流程帧寿命契约](../../01-user-guide/devices/camera.md#流程帧的寿命与读写限制)下评估转换前合并，控制高分辨率取图的额外耗时和内存。

## 发布、转换与显示的责任

| 责任 | 计划归属与约束 |
| --- | --- |
| 取图、业务结果、是否请求预览 | LocalCameraNode；先确定 DeviceCode、FrameId、MasterId，不直接调用 WPF View |
| 按设备路由、接管请求、合并待显示帧 | 设备级 Preview Publisher；同步取得所需寿命保护，不将租约放入全局业务结果集合 |
| 生成稳定显示数据、处理 RAW/CIE 格式与方向 | 独立 LocalFrameImagePresenter；与下游写入建立明确同步或快照协议 |
| 应用图像、更新状态、释放旧视图资源 | ViewCamera 的 UI Dispatcher；提交前再次验证设备、视图生命周期及请求序号 |

预览错误只记录和呈现预览状态，不改变已有采集、文件保存或流程结果。发布不能让 UI 积压反压相机取图；同步保护、快照复制的成本也必须纳入验收，不能把“异步转换”当作零成本。

```mermaid
flowchart LR
    Capture["取图与结果身份"] --> Publish["发布时取得寿命保护"]
    Publish --> Stable["同步读取或生成独立快照"]
    Stable --> Slot["按设备保留最新待显示请求"]
    Slot --> Present["生成显示数据"]
    Present --> Commit["Dispatcher 核对身份后更新 ViewCamera"]
    Slot --> Drop["覆盖或失效时释放请求"]
    Commit --> Release["释放请求持有的帧资源"]
```

这是目标数据流，不代表这些组件已经存在。快照与合并的具体先后仍须按选定读写协议实现：淘汰请求应尽量发生在昂贵复制之前，但不能把仍可能被下游改写的帧延迟读取。

### 租约取得与释放

发布时同步 Acquire，之后 UI 更新、覆盖、拒绝、异常、窗口销毁和 Dispatcher 停止都要有唯一释放路径。不能向队列传裸帧、IntPtr，或传入等到 UI 回调时才 Acquire 的委托；流程结束时根对象可能已经释放。

同一租约保留取得时的元数据、指针和长度。校正分支切换输出后，新的缓冲由新租约读取。异步预览须将曝光等可变数组复制到显示数据，并保证读取完成后才释放该租约。

### latest-wins 的范围

同一设备最多保留一个待显示请求；新请求原子替换旧请求，立即释放被替换请求。另有正在转换/提交的请求时，它仍需要序号或 generation 检查，旧转换完成不得覆盖新图。

当前发布先检查设备详情是否存在且允许显示。关闭自动刷新会跳过自动采集的快照创建，显式手动显示仍可用。计划调度还需确定未选中标签是否跳过转换，并在视图重建、设备切换、手动打开历史图或暂停刷新后丢弃过期请求。

这个队列界限仅约束预览请求，不能保证整个流程只占一帧内存：流程 RuntimeResources 可按不同 FrameId 保留多个根引用。

## RAW 与 FullCie 接入

| 计划模式 | 预期行为 |
| --- | --- |
| Off | 不生成设备视图预览 |
| Raw | 生成独立 RAW 显示位图，作为低成本默认候选 |
| FullCie | 显示图像并保留取点、伪彩和图层所需 CIE 数据；其寿命与显示位图分别管理 |

默认 Raw 或 Off、FullCie 是否进入首版仍未定。模式名称不是已经存在的配置项。

### RAW 转换与源像素一致性

当前 RAW 到显示位图的格式转换从 `LocalCameraPreview` 定位。主面板自动对焦在回调返回之前把借用的 RAW 生成独立快照。计划 Presenter 如改用指针，须明确像素寿命和并发读写协议，分别检查源和目标行步长、长度、通道排列及非对齐宽度。

RAW 与 CIE 可能处于不同翻转状态：只翻转最终 CIE 的流程，原 RAW 不一定与 POI 坐标同向；无校正帧还可能延迟翻转。预览要选择对应方向的显示副本并明确坐标映射，不为显示提前改写下游还需使用的传感器数据。

### CIE 使用当前测量与图层契约

`CVRawOpen.TryAttachCapturedRaw` 保留内存预览的 CVRAW 身份并接入色度测量，`AttachLiveCvcie` 提供纯内存 CIE 入口。计划 FullCie 若采用指针，需要同时明确 `PoiMeasurementBuffer`、测量调用和图层读取的所有权。

替换为新内存图、文件图或清空时，应整体更新 opener、属性、工具和图层，释放旧测量 owner、取消旧图层任务，再允许新的取点/伪彩读取。图层和数组还有其它引用时不会因单个租约释放立刻消失，验收须覆盖切换后的实际资源寿命。

## 当前图与历史结果

| 文件保存 | 计划预览 | 当前显示 | 历史重新打开 |
| --- | --- | --- | --- |
| 关闭 | Off | 不发布新预览 | 无图像文件可重开 |
| 关闭 | Raw / FullCie | 稳定的当前显示副本 | 不提供通用历史重开；仅当前副本存活期间可用 |
| 开启 | Raw / FullCie | 仍走内存预览 | 历史通过保存文件重开 |

无文件主记录应标识“内存帧”，区分当前显示与已过期结果，不能伪装成普通缺失文件。第一阶段只更新当前图像，不自动激活设备 Tab，也不让结果列表长期持有帧或租约。是否加入并选中结果行另行确定。

## 内存预算与观测

以 5544 × 3692、三通道为例，按纯像素字节估算：

| 数据 | 单份大小 |
| --- | ---: |
| 16-bit RAW / 无 padding 的 Rgb48 位图 | 117.12 MiB |
| 32-bit 平面 CIE | 234.24 MiB |

每次托管复制、显示位图克隆和 CIE 快照都要按份计入。当前手动窗口会生成 RAW/CIE 托管数组，live 图层还克隆显示源；不能沿用“必有另一份 native CIE 缓冲”的旧预算假设。计划中的流程 RAW+CIE、RAW 显示位图、独立 CIE 副本和一份同尺寸位图克隆，仅这五项同时存活就约 819.85 MiB，还未计旧视图、多个流程帧、ImageView 缓冲、图层缓存及转换临时量。

该数字是条件性内存估算，不是实测峰值或已接受限额。现场需分别给 Raw/FullCie 的分辨率、帧率、并发设备数及保留策略设定字节/延迟预算，并观察 Private Bytes、Working Set、GC、待显示槽位、活动请求及丢帧数。请求有界不等于进程内存有界。

## 实施依赖与验收

先实现计划的 RAW 调度，再验证完整 CIE 与结果列表语义。实施前明确读写协议、默认模式、隐藏视图的保留策略、`AutoRefreshView` 和结果选择行为。按实际交付更新专题状态。

| 必须验证的场景 | 完成判据 |
| --- | --- |
| SaveFiles=false / true | 前者不为预览创建临时 CVRAW/CVCIE；后者文件保存及历史打开保持正确；数据库行为按当前节点契约单独确认 |
| 跨设备、视图隐藏/销毁/重新创建 | 路由正确，无效视图不保留未约定资源，旧回调不回写 |
| 根引用已释放、请求覆盖、异常与 Dispatcher 停止 | 已接管请求安全完成或丢弃，租约/快照各释放一次 |
| 预览与下游校正、CIE 重新分配并发 | 指针、长度、Metadata 和像素属于同一稳定版本，无悬空读取或混合数据 |
| 连续取图与慢转换 | 每设备待显示请求有界，旧任务不能覆盖新图；单独统计流程内保留帧 |
| RAW 格式、行步长与方向 | 1/3 通道、8/16-bit、非对齐宽度、独立颜色和翻转标记均正确 |
| FullCie 与文件图/内存图互换 | 取点、伪彩、图层和 opener 属性对应新图；旧 owner/任务及时释放 |
| 预览转换失败 | 流程业务结果不被改判，状态可诊断，不留下半更新视图 |
| 生产分辨率、多设备与长期运行 | 峰值内存、保留资源和延迟满足预先指定预算，而非只看短时平均帧率 |

实现后在目标设备验收发布、队列合并、模式切换、异步并发和 RAW 转换。运行证据随任务保留。
